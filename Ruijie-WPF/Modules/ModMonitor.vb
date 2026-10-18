Imports System.Collections.Generic
Imports System.IO
Imports System.Threading
Imports System.Windows
Imports Microsoft.VisualBasic

Public Module ModMonitor

#Region "格式化工具"

    Public Function FormatDuration(Dur As TimeSpan) As String
        Dim Total As Integer = CInt(Math.Floor(Dur.TotalSeconds))
        If Total < 60 Then
            Return Total & "s"
        ElseIf Total < 3600 Then
            Return (Total \ 60) & "m" & (Total Mod 60) & "s"
        Else
            Dim H As Integer = Total \ 3600
            Dim M As Integer = (Total Mod 3600) \ 60
            Return H & "h" & M & "m"
        End If
    End Function

#End Region

End Module

Public Class NetworkMonitor

    Public Event LogMessage(Msg As String)
    Public Event StatusChanged(Connected As Boolean)
    Public Event SchoolStatusChanged(Reachable As Boolean)

    Private ReadOnly _Cfg As Dictionary(Of String, Object)
    Private ReadOnly _StopEvent As New ManualResetEvent(False)
    Private _WasConnected As Nullable(Of Boolean) = Nothing
    Private _ConnectedSince As Nullable(Of DateTime) = Nothing
    Private _DisconnectTime As Nullable(Of DateTime) = Nothing
    Private _DisconnectSchoolReachable As Nullable(Of Boolean) = Nothing
    Private _SchoolReachable As Nullable(Of Boolean) = Nothing
    Private ReadOnly _RecentLogs As New Queue(Of String)
    Private ReadOnly _RecentLogsLock As New Object()
    Private _Thread As Thread

    ''' <summary>
    ''' 待执行的自动重试任务（同一时刻最多一个）。
    ''' 只用内存状态 + 循环里比对时刻，不额外起定时器/线程，因此随监控线程一起结束。
    ''' </summary>
    Private ReadOnly _Retry As New ReconnectRetryState()

    Public ReadOnly Property IsCurrentlyConnected As Boolean
        Get
            Return _WasConnected.HasValue AndAlso _WasConnected.Value
        End Get
    End Property

    Public Function GetSnapshot() As (
        Connected As Boolean,
        SchoolReachable As Nullable(Of Boolean),
        Logs As String()
    )
        SyncLock _RecentLogsLock
            Return (_WasConnected.GetValueOrDefault(False), _SchoolReachable, _RecentLogs.ToArray())
        End SyncLock
    End Function

    ''' <summary>需要绕过 VPN/TUN 时绑定的本机地址；普通用户留空。</summary>
    Private ReadOnly _BindAddress As String

    Public Sub New(Cfg As Dictionary(Of String, Object), Optional BindAddress As String = "")
        _Cfg = Cfg
        _BindAddress = If(BindAddress, "")
    End Sub

    Public Sub Start()
        _StopEvent.Reset()
        _Thread = New Thread(AddressOf RunLoop) With {
            .Name = "NetworkMonitor",
            .IsBackground = True,
            .Priority = ThreadPriority.BelowNormal
        }
        _Thread.Start()
        Log("[Monitor] thread started")
    End Sub

    ''' <summary>
    ''' 请求停止，并**等待监控线程真正退出**。
    ''' 原来只 Set 停止标志就返回，线程可能还卡在一次网络探测里（最长数秒）；
    ''' 退出流程需要「停完再往下走」，否则会带着一个仍在运行的监控线程去 Shutdown。
    ''' </summary>
    Public Sub [Stop]()
        _StopEvent.Set()
        ' 退出时撤销待执行重试：监控线程结束后不会再有新的认证尝试
        _Retry.Reset()
        Dim Th = _Thread
        If Th IsNot Nothing AndAlso Th.IsAlive Then
            Try
                If Th.Join(8000) Then
                    Log("[Monitor] thread exit")
                Else
                    Log("[Monitor] stop timeout: thread still alive after 8s")
                End If
            Catch ex As Exception
                Log(ex, "[Monitor] join failed")
            End Try
        End If
        _Thread = Nothing
    End Sub

    Private Sub RunLoop()
        Dim ServerUrl As String = GetServerUrl()

        Do While Not _StopEvent.WaitOne(0)
            Try
                Dim IsConnected As Boolean = False
                Try
                    Dim CheckTimeout = Math.Max(1, Math.Min(3, GetReconnectInterval()))
                    IsConnected = TestInternet(Timeout:=CheckTimeout)
                Catch
                    IsConnected = False
                End Try

                Dim Now As DateTime = DateTime.Now
                Dim Ts As String = Now.ToString("HH:mm:ss")

                If Not _WasConnected.HasValue Then
                    _WasConnected = IsConnected
                    If IsConnected Then _ConnectedSince = Now
                    Dim Status As String = If(IsConnected, "已连接", "未连接")
                    RaiseLog("[" & Ts & "] 监控启动 - 网络" & Status)
                    RaiseStatus(IsConnected)
                    RaiseSchoolStatus(ServerUrl)

                    If Not IsConnected AndAlso GetAutoReconnect() Then
                        ' 记录中断起点，恢复/重连成功时才能算出「持续多久」。
                        ' 原实现只在运行期断线时记，启动即断网会得到「持续 未知」。
                        _DisconnectTime = Now
                        RaiseLog("[" & Ts & "] 启动时已断网，尝试连接…")
                        RunReconnectAttempt(ServerUrl, Now)
                    End If

                ElseIf _WasConnected.Value AndAlso Not IsConnected Then
                    ' ---- 断线边沿：一次中断只在这里开一次头 ----
                    RaiseStatus(False)
                    _WasConnected = False
                    _DisconnectTime = Now

                    Dim SchoolReachable = CheckSchool(ServerUrl)
                    _DisconnectSchoolReachable = SchoolReachable
                    Dim OnlineDuration As String = If(_ConnectedSince.HasValue, FormatDuration(Now - _ConnectedSince.Value), "未知")
                    Dim Reason As String = If(SchoolReachable, "认证服务器可达,疑似认证丢失", "认证服务器不可达,疑似物理断网")

                    ' 新的一次中断：退避从头开始，上一次的待执行任务作废
                    _Retry.Reset()
                    ' 单行记录。原来这里是「⚠ 网络已断开」+「⬇ 中断开始」两行写同一个事件。
                    RaiseLog(ModReconnectPolicy.FormatDisconnectLine(Ts, OnlineDuration, Reason))

                    If GetAutoReconnect() Then
                        RunReconnectAttempt(ServerUrl, Now)
                    End If

                ElseIf Not _WasConnected.Value AndAlso IsConnected Then
                    _WasConnected = True
                    _ConnectedSince = Now
                    _Retry.Reset()

                    Dim Dur As String = If(_DisconnectTime.HasValue, FormatDuration(Now - _DisconnectTime.Value), "未知")
                    Dim SchoolNow = CheckSchool(ServerUrl)
                    RaiseLog(ModReconnectPolicy.FormatRecoveryLine(Now.ToString("HH:mm:ss"), Dur, SchoolNow))
                    RaiseStatus(True)

                ElseIf Not _WasConnected.Value AndAlso Not IsConnected Then
                    ' ---- 持续断线：执行到期的重试（原实现只在断线边沿试一次，失败后永不重试）----
                    If Not GetAutoReconnect() Then
                        ' 用户关掉了开关：撤销待执行任务
                        _Retry.Reset()
                    ElseIf ModReconnectPolicy.ShouldAttemptNow(GetAutoReconnect(), IsConnected,
                                                               IsAuthenticating, _Retry, Now) Then
                        _Retry.ConsumeDue()
                        RunReconnectAttempt(ServerUrl, Now)
                    End If

                ElseIf _WasConnected.Value AndAlso IsConnected Then
                    If Not _ConnectedSince.HasValue Then _ConnectedSince = Now
                End If

                Dim Interval As Integer = Math.Max(1, GetReconnectInterval())
                Dim SleepMs As Integer = Interval * 1000
                ' 有待执行重试时不要让轮询间隔把重试时刻拖晚（配置最大 99 秒）。
                ' 已到期（RemainingMs=0）时说明本拍就该执行；若因为认证闸门被占用而没能执行，
                ' 这里退回正常轮询间隔，避免 100ms 级空转。
                If _Retry.HasPendingRetry Then
                    Dim Remain As Integer = _Retry.RemainingMs(DateTime.Now)
                    If Remain > 0 Then SleepMs = Math.Min(SleepMs, Remain)
                End If
                _StopEvent.WaitOne(SleepMs)

            Catch ex As Exception
                RaiseLog("[" & DateTime.Now.ToString("HH:mm:ss") & "] 监控线程异常: " & ex.ToString())
                _StopEvent.WaitOne(5000)
            End Try
        Loop
    End Sub

    ''' <summary>
    ''' 执行一次自动重连尝试，并按结果登记（或放弃）下一次重试。
    ''' 首次重连与后续重试都走这里 —— 「尝试 → 分类 → 登记」只有一套实现。
    ''' </summary>
    Private Sub RunReconnectAttempt(ServerUrl As String, Now As DateTime)
        ' 与手动「连接」共用同一道认证闸门：这里再挡一次，避免排队的重试
        ' 和用户刚点的连接同时发出 login 请求。
        If IsAuthenticating Then
            ' 不并发，但也不能把这次重试弄丢 —— 顺延一个轮询间隔后再来
            _Retry.DeferFor(Now, GetReconnectInterval())
            Log("[Monitor] 已有认证正在进行，本次自动重连顺延")
            Return
        End If

        Dim Outcome As ReconnectAttemptOutcome = TryReconnect(ServerUrl, Now)

        If Outcome IsNot Nothing AndAlso Outcome.Success Then
            _Retry.Reset()
            _WasConnected = True
            _ConnectedSince = DateTime.Now
            RaiseStatus(True)

            Dim Dur As String = If(_DisconnectTime.HasValue,
                                   FormatDuration(DateTime.Now - _DisconnectTime.Value), "未知")
            Dim SchoolNow As Boolean = CheckSchool(ServerUrl)
            _DisconnectSchoolReachable = SchoolNow
            ' 成功只留一行：同时带「自动重连成功」信号与中断时长
            RaiseLog(ModReconnectPolicy.FormatReconnectSuccessLine(
                     DateTime.Now.ToString("HH:mm:ss"), Dur, SchoolNow))
            Return
        End If

        Dim Kind As ReconnectRetryKind = ModReconnectPolicy.ClassifyFailure(Outcome)
        Dim FailureText As String = If(Outcome Is Nothing, "未知原因", If(Outcome.Message, "未知原因"))
        Dim Delay As Integer = _Retry.ScheduleAfterFailure(Kind, GetReconnectInterval(), DateTime.Now)
        Dim Ts As String = DateTime.Now.ToString("HH:mm:ss")

        If Kind = ReconnectRetryKind.NoRetry Then
            ' 失败只留一行：分类 + 原因 + 明确说明不再自动重试
            RaiseLog(ModReconnectPolicy.FormatNoRetryLine(Ts, FailureText))
        Else
            ' 失败只留一行：分类 + 原因 + 下次重试间隔（原来这里会再写一行「自动重连: 失败(...)」）
            RaiseLog(ModReconnectPolicy.FormatRetryLine(Ts, Kind, FailureText, Delay, _Retry.ConsecutiveFailures))
        End If
    End Sub

    ''' <summary>
    ''' 自动重连。与手动“连接”走完全相同的动态认证链：
    '''     读取最新 AppConfig → 解密密码 → PortalAccount
    '''     → ModAuthentication.Authenticate → ModPortalDiscover / ModAuth / ModCrypto → LoginPayload
    '''
    ''' 每次重连都会重新探测门户，因此不再依赖旧配置里那份过期的 queryString，
    ''' DHCP 换 IP 之后同样能拿到新的认证参数。
    ''' 由于每次都会重新读配置文件，改完学号/密码/运营商无需重启程序即可生效。
    '''
    ''' 返回值只描述本次尝试的结果（不写成功/失败日志），判定与日志由
    ''' <see cref="RunReconnectAttempt"/> 统一处理，避免同一事件被记录两次。
    ''' </summary>
    Private Function TryReconnect(ServerUrl As String, Now As DateTime) As ReconnectAttemptOutcome
        Dim Ts As String = Now.ToString("HH:mm:ss")
        ModAuthTrace.CountReconnect()
        ' 尝试编号：连续失败次数 + 1，便于在两行同名日志中区分「第几次」
        RaiseLog("[" & Ts & "] 自动重连尝试 #" & (_Retry.ConsecutiveFailures + 1) &
                 "：正在获取门户认证参数并提交认证…")

        ' ---- 1. 读取最新配置并构造运行期账号 ----
        Dim Context As RuntimeAuthContext = Nothing
        Try
            Context = BuildRuntimeAuthContext(BindAddress:=ResolveBindAddressForReconnect(Ts))
        Catch ex As Exception
            Return New ReconnectAttemptOutcome With {
                .Success = False,
                .LocalFailure = True,
                .Message = "读取配置异常 (" & ex.Message & ")"
            }
        End Try

        If Not Context.IsValid Then
            ' 账户/配置问题：本地就能判定，不发无效请求，也不该继续自动重试
            Return New ReconnectAttemptOutcome With {
                .Success = False,
                .LocalFailure = True,
                .Message = Context.ErrorMessage
            }
        End If

        ' ---- 2. 走统一认证链 ----
        Dim AuthResult As AuthenticationResult = Nothing
        Try
            AuthResult = Authenticate(Context.Account, Context.ProbeUrl, Context.Server,
                                      Context.Timeout, Context.BindAddress)
        Catch ex As Exception
            ' 异常多半是网络层抖动，按暂时性失败处理，交给上层决定是否重试
            Return New ReconnectAttemptOutcome With {
                .Success = False,
                .Message = "认证异常 (" & ex.Message & ")"
            }
        End Try

        If AuthResult IsNot Nothing AndAlso AuthResult.Success Then
            Return New ReconnectAttemptOutcome With {.Success = True, .Result = AuthResult}
        End If

        ' 失败：按 网络 / 认证参数 / 账户 / 门户 四类给出说明
        Return New ReconnectAttemptOutcome With {
            .Success = False,
            .Result = AuthResult,
            .Message = DescribeFailure(AuthResult)
        }
    End Function

    ''' <summary>
    ''' 自动重连前重新确定出口地址。
    '''
    ''' _BindAddress 是构造时记下的，一旦 DHCP 换 IP、换网卡或 Wi-Fi/有线切换就失效了。
    ''' 因此每次重连都校验一次：还在用就沿用，失效就重新解析。
    ''' 目标链路：断线 → ResolveBindAddress → Discovery → pageInfo → 加密 → Login。
    ''' </summary>
    Private Function ResolveBindAddressForReconnect(Ts As String) As String
        Try
            If Not String.IsNullOrEmpty(_BindAddress) AndAlso
               ModNetwork.IsLocalAddressPresent(_BindAddress) Then
                Return _BindAddress
            End If

            Dim Fresh As String = ModNetwork.ResolveBindAddress(GetServerUrl())
            If Not String.IsNullOrEmpty(_BindAddress) AndAlso Fresh <> _BindAddress Then
                RaiseLog("[" & Ts & "] 原出口地址已失效，自动切换到 " & If(Fresh = "", "(默认路由)", Fresh))
            End If
            Return Fresh
        Catch
            ' 解析失败退回构造时记下的值，让 BuildRuntimeAuthContext 再兜一次
            Return _BindAddress
        End Try
    End Function

    Private Sub RaiseLog(Msg As String)
        RaiseEvent LogMessage(Msg)
        DailyWrite(Msg & vbCrLf)
        SyncLock _RecentLogsLock
            _RecentLogs.Enqueue(Msg)
            While _RecentLogs.Count > 50
                _RecentLogs.Dequeue()
            End While
        End SyncLock
    End Sub

    Private Sub RaiseStatus(Connected As Boolean)
        RaiseEvent StatusChanged(Connected)
    End Sub

    Private Sub RaiseSchoolStatus(ServerUrl As String)
        Dim Reachable As Boolean = False
        Try
            Reachable = TcpProbe(ServerUrl)
        Catch
        End Try
        _SchoolReachable = Reachable
        RaiseEvent SchoolStatusChanged(Reachable)
    End Sub

    Private Function CheckSchool(ServerUrl As String) As Boolean
        Try
            Return TcpProbe(ServerUrl)
        Catch
            Return False
        End Try
    End Function

    Private Function GetServerUrl() As String
        Dim Server As String = GetDictStr(GetUrlDict(_Cfg), ConfigKeys.Server)
        If Server = "" Then Return "http://127.0.0.1"
        Return Server
    End Function

    Private Function GetAutoReconnect() As Boolean
        Return GetDictBool(GetFunctionDict(_Cfg), ConfigKeys.AutoReconnect, False)
    End Function

    Private Function GetReconnectInterval() As Integer
        Return GetDictInt(GetFunctionDict(_Cfg), ConfigKeys.ReconnectInterval, 5)
    End Function

End Class
