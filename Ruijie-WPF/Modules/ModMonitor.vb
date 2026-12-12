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
    Public Event StatusChanged(Connected As Boolean)
    Public Event Changed()

    Friend ReadOnly Property SubscriberCount As Integer
        Get
            Dim Handlers = ChangedEvent
            Return If(Handlers Is Nothing, 0, Handlers.GetInvocationList().Length)
        End Get
    End Property
    Private ReadOnly _Gate As New Object()
    Private ReadOnly _Wake As New AutoResetEvent(False)
    Private ReadOnly _Transport As CampusTransport
    Private ReadOnly _Retry As New ReconnectRetryState()
    Private ReadOnly _Clock As Func(Of DateTime)
    Private ReadOnly _Elapsed As System.Diagnostics.Stopwatch = System.Diagnostics.Stopwatch.StartNew()
    Private ReadOnly _RecentLogs As New Queue(Of String)
    Private _LogId As Long
    Private _Thread As Thread
    Private _Operation As CancellationTokenSource
    Private _Stopping As Boolean
    Private _Auto As Boolean
    Private _Interval As Integer
    Private _Paused As Boolean
    Private _Reset As Boolean
    Private _NetworkChanged As Boolean
    Private _Revision As Long
    Private _Command As String = ""
    Private _WasConnected As Boolean?
    Private _SchoolReachable As Boolean?
    Private _Status As String = "检测中…"
    Private _Address As String = ""
    Private _Internet As Boolean?
    Private _Busy As Boolean

    ' 以下状态仅在监控线程上修改。
    Private _RecoveryCount As Long
    Private _Blocked As Boolean
    Private _NeedsCaptcha As Boolean
    Private _VerifyUntil As DateTime?
    Private _VerifyingAuto As Boolean
    Private _LostAt As DateTime?
    Private _Since As DateTime?
    Private _UnknownFailures As Integer

    Public Sub New(Cfg As Dictionary(Of String, Object), Optional BindAddress As String = "")
        Me.New(Cfg, New CampusTransport(BindAddress), Nothing)
    End Sub

    Friend Sub New(Cfg As Dictionary(Of String, Object), Transport As CampusTransport, Clock As Func(Of DateTime))
        _Transport = Transport
        _Clock = If(Clock, Function() New DateTime(2000, 1, 1).Add(_Elapsed.Elapsed))
        _Auto = GetDictBool(GetFunctionDict(Cfg), ConfigKeys.AutoReconnect, False)
        _Interval = Math.Max(1, Math.Min(99, GetDictInt(GetFunctionDict(Cfg), ConfigKeys.ReconnectInterval, 5)))
    End Sub

    Public ReadOnly Property IsCurrentlyConnected As Boolean
        Get
            SyncLock _Gate
                Return _WasConnected.GetValueOrDefault()
            End SyncLock
        End Get
    End Property

    Public Function GetSnapshot() As (Connected As Boolean, SchoolReachable As Boolean?, Logs As String(),
                                       LogId As Long, Status As String, Internet As Boolean?, Busy As Boolean, Address As String,
                                       RecoveryCount As Long, NeedsManual As Boolean, NeedsCaptcha As Boolean)
        SyncLock _Gate
            Return (_WasConnected.GetValueOrDefault(), _SchoolReachable, _RecentLogs.ToArray(),
                    _LogId, _Status, _Internet, _Busy, _Address, _RecoveryCount, _Blocked, _NeedsCaptcha)
        End SyncLock
    End Function

    Public Sub Start()
        SyncLock _Gate
            If _Thread IsNot Nothing AndAlso _Thread.IsAlive Then Return
            _Stopping = False
            _Reset = True
            _Thread = New Thread(AddressOf RunLoop) With {.Name = "NetworkMonitor", .IsBackground = True}
            AddHandler Net.NetworkInformation.NetworkChange.NetworkAddressChanged, AddressOf NetworkChanged
            _Thread.Start()
        End SyncLock
    End Sub

    Public Function [Stop]() As Boolean
        Dim Worker As Thread
        SyncLock _Gate
            _Stopping = True
            Worker = _Thread
            _Command = ""
            Interrupt()
        End SyncLock
        RemoveHandler Net.NetworkInformation.NetworkChange.NetworkAddressChanged, AddressOf NetworkChanged
        Return Worker Is Nothing OrElse Not Worker.IsAlive OrElse
               (Worker IsNot Thread.CurrentThread AndAlso Worker.Join(4000))
    End Function

    Private Sub Interrupt()
        _Revision += 1
        _Operation?.Cancel()
        _Wake.Set()
    End Sub

    Private Sub NetworkChanged(Sender As Object, Args As EventArgs)
        SyncLock _Gate
            _NetworkChanged = True
            Interrupt()
        End SyncLock
    End Sub

    Public Sub Configure(Enabled As Boolean, Seconds As Integer, Optional AccountChanged As Boolean = False)
        SyncLock _Gate
            If Enabled AndAlso Not _Auto Then _Paused = False
            _Reset = _Reset OrElse AccountChanged OrElse _Auto <> Enabled
            If AccountChanged Then _NetworkChanged = True
            _Auto = Enabled
            _Interval = Math.Max(1, Math.Min(99, Seconds))
            If _Reset Then
                Interrupt()
            Else
                _Wake.Set()
            End If
        End SyncLock
    End Sub

    Public Sub RequestConnection(Connect As Boolean)
        SyncLock _Gate
            If _Stopping Then Return
            _Paused = Not Connect
            _Command = If(Connect, "connect", "disconnect")
            _Reset = True
            Interrupt()
        End SyncLock
    End Sub

    Private Sub RunLoop()
        Do
            Dim WaitMs As Integer = 2000
            Try
                WaitMs = RunCycle()
            Catch ex As OperationCanceledException
                ' 新指令或退出取代了旧操作。
            Catch ex As Exception
                RaiseLog("监控异常，将重新检测（" & ex.GetType().Name & "）")
            End Try
            SyncLock _Gate
                If _Stopping Then Exit Do
            End SyncLock
            _Wake.WaitOne(WaitMs)
        Loop
    End Sub

    ' 每轮先取得不可变的设置和指令，网络调用期间不持有界面锁。
    Friend Function RunCycle() As Integer
        Dim Command As String, Enabled, Paused, Reset, Invalidate As Boolean
        Dim Interval As Integer, Revision As Long
        Using Source As New CancellationTokenSource()
            SyncLock _Gate
                If _Stopping Then Return 0
                _Operation = Source
                Command = _Command
                Enabled = _Auto
                Paused = _Paused
                Interval = _Interval
                Reset = _Reset
                Invalidate = _NetworkChanged
                _NetworkChanged = False
                _Reset = False
                Revision = _Revision
            End SyncLock
            ModNetwork.OperationToken = Source.Token
            Try
                If Reset Then
                    ResetRetry()
                End If
                If Invalidate Then _Transport.Invalidate()
                If Command <> "" Then SetStatus(If(Paused, "断开中…", "连接中…"), True)
                Dim Sample = _Transport.Probe()
                Source.Token.ThrowIfCancellationRequested()
                If Command = "disconnect" Then
                    Dim Result As LogoutResult
                    If Sample.Address = "" OrElse Not Sample.Portal Then
                        Result = New LogoutResult With {.Message = "校园门户不可达，未能断开。"}
                    Else
                        Result = _Transport.Logout(Sample.Address)
                    End If
                    Source.Token.ThrowIfCancellationRequested()
                    RaiseLog(If(Result.Success, "已提交断开请求", Result.Message) & "，本次运行已暂停自动重连。")
                    If Result.Success Then Sample.Session = False
                    Publish(Sample, If(Result.Success, "已主动断开", Sample.Description) & "（自动重连已暂停）")
                    Return 1000
                End If
                Return Evaluate(Sample, Command = "connect", Enabled AndAlso Not Paused, Paused, Interval)
            Finally
                ModNetwork.OperationToken = Nothing
                SyncLock _Gate
                    _Operation = Nothing
                    If _Revision = Revision Then _Command = ""
                    _Busy = False
                End SyncLock
                If Command <> "" Then RaiseEvent Changed()
            End Try
        End Using
    End Function

    Private Function Evaluate(Sample As CampusObservation, Manual As Boolean, Automatic As Boolean,
                              Paused As Boolean, Interval As Integer) As Integer
        Dim Current = _Clock.Invoke()
        Dim WasOnline = IsCurrentlyConnected
        Dim Initial = Not _WasConnected.HasValue
        Dim Delay = Interval * 1000
        Dim Label = Sample.Description
        If Paused Then Label &= "（自动重连已暂停）"
        If Initial Then RaiseLog("监控启动 · " & Label)
        If Sample.Session Then
            If Not WasOnline Then
                _Since = Current
                If _LostAt.HasValue Then
                    Dim Duration = FormatDuration(Current - _LostAt.Value)
                    If _VerifyUntil.HasValue AndAlso _VerifyingAuto Then
                        SyncLock _Gate
                            _RecoveryCount += 1
                        End SyncLock
                        RaiseLog(FormatReconnectSuccessLine(GetTimeNow(), Duration, Sample.Portal))
                    Else
                        RaiseLog(FormatRecoveryLine(GetTimeNow(), Duration, Sample.Portal))
                    End If
                End If
            End If
            If Manual Then RaiseLog("当前校园网会话已在线。")
            _LostAt = Nothing
            ResetRetry()
            Publish(Sample, Label)
            Return Delay
        End If

        If Not _LostAt.HasValue Then _LostAt = Current
        If WasOnline AndAlso Not Paused Then
            RaiseLog(FormatDisconnectLine(GetTimeNow(), If(_Since.HasValue, FormatDuration(Current - _Since.Value), "未知"), Label))
            If Not Manual Then
                Publish(Sample, "正在复核连接…")
                Return 1000
            End If
        End If
        If _VerifyUntil.HasValue Then
            If Current < _VerifyUntil.Value Then
                Publish(Sample, "等待校园网放行…")
                Return 1500
            End If
            _VerifyUntil = Nothing
            If Automatic Then
                Schedule(New ReconnectAttemptOutcome With {.Message = "登录后未确认校园会话"}, Interval)
            Else
                RaiseLog("登录后未确认校园会话，请检查网络。")
            End If
        End If

        If Manual AndAlso Not Sample.NeedsLogin Then RaiseLog(Label & "，未取得校园认证参数，未提交账号。")
        If Not Manual AndAlso _Blocked Then Label &= "（需人工处理）"
        If _Retry.HasPendingRetry AndAlso Not _Retry.IsDue(Current) Then
            Label &= "（等待重试）"
            Delay = Math.Min(Delay, Math.Max(1, _Retry.RemainingMs(Current)))
        End If
        Publish(Sample, Label)
        If Not Sample.NeedsLogin OrElse Not (Manual OrElse (Automatic AndAlso Not _Blocked)) Then Return Delay
        If Not Manual AndAlso _Retry.HasPendingRetry AndAlso
           Not ShouldAttemptNow(Automatic, Sample.Session, IsAuthenticating, _Retry, Current) Then Return Delay
        _Retry.ConsumeDue()
        SetStatus("正在认证…", Manual)
        If Not Manual Then CountReconnect()
        RaiseLog(If(Manual, "手动连接", "自动重连尝试 #" & (_Retry.ConsecutiveFailures + 1)) & "，正在获取认证参数…")
        OperationToken.ThrowIfCancellationRequested()
        Dim Outcome = _Transport.Login(Sample.Address)
        OperationToken.ThrowIfCancellationRequested()
        If Outcome.Success Then
            _VerifyingAuto = Not Manual
            _VerifyUntil = _Clock.Invoke().AddSeconds(20)
            SetStatus("等待校园网放行…", False)
            Return 1000
        End If
        If Manual AndAlso Not Automatic Then
            RaiseLog("连接失败：" & Outcome.Message)
            BlockRetry(True, Outcome)
        Else
            Schedule(Outcome, Interval)
        End If
        SetStatus(If(_Blocked, "认证已暂停，请检查日志", "认证失败，等待重试"), False)
        Return If(_Blocked, Delay, Math.Min(Delay, _Retry.LastDelaySeconds * 1000))
    End Function

    Private Sub Schedule(Outcome As ReconnectAttemptOutcome, Interval As Integer)
        Dim Kind = ClassifyFailure(Outcome)
        If Kind = ReconnectRetryKind.Retry AndAlso Outcome.Result?.LoginResult IsNot Nothing AndAlso
           String.Equals(Outcome.Result.LoginResult.Result, "fail", StringComparison.OrdinalIgnoreCase) Then
            _UnknownFailures += 1
            If _UnknownFailures >= 3 Then Kind = ReconnectRetryKind.NoRetry
        End If
        Dim Delay = _Retry.ScheduleAfterFailure(Kind, Interval, _Clock.Invoke())
        BlockRetry(Kind = ReconnectRetryKind.NoRetry, Outcome)
        RaiseLog(If(_Blocked, FormatNoRetryLine(GetTimeNow(), Outcome.Message),
                    FormatRetryLine(GetTimeNow(), Kind, Outcome.Message, Delay, _Retry.ConsecutiveFailures)))
    End Sub

    Private Sub BlockRetry(Blocked As Boolean, Optional Outcome As ReconnectAttemptOutcome = Nothing)
        SyncLock _Gate
            _Blocked = Blocked
            _NeedsCaptcha = Blocked AndAlso Outcome?.Result IsNot Nothing AndAlso
                            (Outcome.Result.Failure = AuthFailure.ValidCodeRequired OrElse
                             Not String.IsNullOrEmpty(Outcome.Result.LoginResult?.ValidCodeUrl))
        End SyncLock
    End Sub

    Private Sub ResetRetry()
        BlockRetry(False)
        _Retry.Reset()
        _UnknownFailures = 0
        _VerifyUntil = Nothing
    End Sub

    Private Sub SetStatus(Label As String, Busy As Boolean)
        SyncLock _Gate
            _Status = Label
            _Busy = Busy
        End SyncLock
        RaiseEvent Changed()
    End Sub

    Private Sub Publish(Sample As CampusObservation, Label As String)
        OperationToken.ThrowIfCancellationRequested()
        Dim Transition As Boolean
        SyncLock _Gate
            Transition = Not _WasConnected.HasValue OrElse _WasConnected.Value <> Sample.Session
            If Not Transition AndAlso _Status = Label AndAlso _SchoolReachable.GetValueOrDefault() = Sample.Portal AndAlso
               _Internet.GetValueOrDefault() = Sample.Internet AndAlso _Address = Sample.Address Then Return
            _WasConnected = Sample.Session
            _Address = Sample.Address
            _SchoolReachable = Sample.Portal
            _Internet = Sample.Internet
            _Status = Label
        End SyncLock
        If Transition Then RaiseEvent StatusChanged(Sample.Session)
        RaiseEvent Changed()
    End Sub

    Private Sub RaiseLog(Msg As String)
        Msg = SanitizeLog(Msg)
        If Not Msg.StartsWith("[") Then Msg = "[" & GetTimeNow() & "] " & Msg
        SyncLock _Gate
            _LogId += 1
            _RecentLogs.Enqueue(Msg)
            While _RecentLogs.Count > 50
                _RecentLogs.Dequeue()
            End While
        End SyncLock
        DailyWrite(Msg & vbCrLf)
        RaiseEvent Changed()
    End Sub
End Class
