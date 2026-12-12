Imports Microsoft.VisualBasic

''' <summary>
''' 自动重连的**重试策略**：失败分类、延迟计算、待重试状态机。
'''
''' 为什么单独成模块：
'''   1. 「失败后还要不要再试、隔多久再试」是纯决策，埋在 NetworkMonitor 的线程循环里
'''      既无法离线验证，也容易被后续改动悄悄破坏；
'''   2. 项目零外部依赖、没有 DI 容器，所以用「纯函数 + 纯状态类 + 外部传入 Now」
'''      代替调度器抽象 —— 生产代码和离线测试调用的是**同一份实现**，
'''      不是两套各自演化的模拟逻辑。
'''
''' 语义约定：
'''   · 在线转离线时先复核一次，确认需要认证后再重连；
'''   · 失败后由 <see cref="ReconnectRetryState"/> 登记**一个**待执行重试，
'''     由监控循环在到期的那一拍执行，因此不需要额外定时器/线程；
'''   · 门户「用户上线不超过10s，不允许抢占」是服务端保护窗口：
'''     首次重试不早于 12 秒，之后按 15/30/60/120 秒退避，上限 120 秒；
'''   · 配置项 reconnect_interval 的真实语义是监控轮询间隔及自动重试下限。暂时性失败首次重试沿用它，
'''     连续失败后改用退避，避免 1 秒级配置把认证请求打得太密。
''' </summary>
Public Module ModReconnectPolicy

    ''' <summary>门户抢占保护窗口对应的最小重试延迟（秒）。门户保护 10 秒，留 2 秒余量。</summary>
    Public Const PreemptionMinDelaySeconds As Integer = 12

    ''' <summary>任何重试间隔的上限（秒）。</summary>
    Public Const MaxRetryDelaySeconds As Integer = 120

    ' 连续失败第 2 次起的退避阶梯（首次单独处理）
    Private ReadOnly BackoffSteps As Integer() = {15, 30, 60, 120}

    ''' <summary>
    ''' 门户「用户上线不超过10s，不允许抢占」这类抢占保护。
    ''' 判定基于门户返回的可读 message，不依赖具体标点与数字写法。
    ''' </summary>
    Public Function IsPreemptionMessage(Message As String) As Boolean
        If String.IsNullOrEmpty(Message) Then Return False
        If Message.Contains("不允许抢占") OrElse Message.Contains("禁止抢占") Then Return True
        Return Message.Contains("上线") AndAlso
               (Message.Contains("10s") OrElse Message.Contains("10秒") OrElse Message.Contains("10 秒"))
    End Function

    ''' <summary>
    ''' 把一次失败的认证尝试归类为：不可自动恢复 / 暂时性可重试 / 抢占保护窗口。
    ''' 只依据现有的认证失败模型（<see cref="AuthFailure"/>、门户发现状态、
    ''' 门户返回的 message），不新增第二套错误码。
    ''' </summary>
    Public Function ClassifyFailure(Outcome As ReconnectAttemptOutcome) As ReconnectRetryKind
        ' 未知情况一律按可重试处理：宁可多试一次，也不要一次偶发就把重连停掉
        If Outcome Is Nothing Then Return ReconnectRetryKind.Retry

        ' 本地配置/账户问题（没有学号、密码解密失败、运营商无效……）重试没有意义
        If Outcome.LocalFailure Then Return ReconnectRetryKind.NoRetry

        Dim Result As AuthenticationResult = Outcome.Result
        If Result Is Nothing Then Return ReconnectRetryKind.Retry

        ' ---- 门户明确返回的业务失败优先看：抢占保护是最典型的可重试场景 ----
        If Result.LoginResult IsNot Nothing AndAlso
           (Not String.IsNullOrEmpty(Result.LoginResult.ValidCodeUrl) OrElse IsCredentialRejection(Result)) Then
            Return ReconnectRetryKind.NoRetry
        End If
        If Result.LoginResult IsNot Nothing AndAlso IsPreemptionMessage(Result.LoginResult.Message) Then
            Return ReconnectRetryKind.RetryAfterPreemption
        End If

        ' ---- 需要用户亲自处理的失败：重试只会反复失败并刷日志 ----
        Select Case Result.Failure
            Case AuthFailure.MissingUserId,
                 AuthFailure.MissingPassword,
                 AuthFailure.InvalidOperator,
                 AuthFailure.ValidCodeRequired,
                 AuthFailure.ServiceNotAvailable, AuthFailure.MissingPublicKey,
                 AuthFailure.InvalidPublicKey, AuthFailure.PasswordEncryptFailed
                Return ReconnectRetryKind.NoRetry
        End Select

        ' 其余（网络探测失败/超时、门户暂时不可达、门户响应异常、未知异常）继续重试
        Return ReconnectRetryKind.Retry
    End Function

    ''' <summary>门户对账号本身的拒绝（密码错误、用户名不能为空、账号不存在等）。</summary>
    Private Function IsCredentialRejection(Result As AuthenticationResult) As Boolean
        If Result Is Nothing OrElse Result.LoginResult Is Nothing Then Return False
        Dim Msg As String = If(Result.LoginResult.Message, "")
        If Msg.Length = 0 Then Return False
        For Each Keyword In {"验证码", "口令有误", "口令错误", "密码有误", "密码错误", "密码不正确",
                             "用户名不能为空", "用户不存在", "账号不存在", "学号不存在", "账号被锁", "账户锁定"}
            If Msg.Contains(Keyword) Then Return True
        Next
        Return False
    End Function

    ''' <summary>
    ''' 计算下一次重试间隔（秒）。Failures 是**连续失败次数**（本次失败算第几次）。
    ''' 返回 0 表示不再重试。
    ''' </summary>
    Public Function NextRetryDelay(Failures As Integer, Kind As ReconnectRetryKind,
                                   ConfigIntervalSeconds As Integer) As Integer
        If Kind = ReconnectRetryKind.NoRetry Then Return 0

        Dim Cfg As Integer = Math.Min(99, Math.Max(1, ConfigIntervalSeconds))
        If Failures < 1 Then Failures = 1

        ' 首次重试：抢占保护必须留足窗口；其它暂时性失败沿用配置的轮询间隔
        If Failures = 1 Then
            If Kind = ReconnectRetryKind.RetryAfterPreemption Then
                Return Math.Max(PreemptionMinDelaySeconds, Cfg)
            End If
            Return Cfg
        End If

        ' 连续失败：统一走退避阶梯，避免固定短间隔反复打门户
        Dim Index As Integer = Math.Min(Failures - 2, BackoffSteps.Length - 1)
        Dim Backoff As Integer = BackoffSteps(Index)
        Backoff = Math.Max(Backoff, Cfg)
        Return Math.Min(MaxRetryDelaySeconds, Backoff)
    End Function

    ''' <summary>
    ''' 是否应当**现在**执行一次自动重连尝试。
    ''' 生产循环与离线测试共用它，因此「关开关 / 已联网 / 手动认证进行中」
    ''' 这几条取消条件只有一处实现。
    ''' </summary>
    Public Function ShouldAttemptNow(AutoReconnectEnabled As Boolean,
                                     Connected As Boolean,
                                     Authenticating As Boolean,
                                     State As ReconnectRetryState,
                                     Now As DateTime) As Boolean
        If Not AutoReconnectEnabled Then Return False
        If Connected Then Return False
        If Authenticating Then Return False
        If State Is Nothing Then Return False
        Return State.IsDue(Now)
    End Function

#Region "日志文本（每个事件只产生一行）"

    ''' <summary>失败分类在日志里的固定标签。</summary>
    Public Function DescribeKind(Kind As ReconnectRetryKind) As String
        Select Case Kind
            Case ReconnectRetryKind.RetryAfterPreemption
                Return "抢占保护"
            Case ReconnectRetryKind.NoRetry
                Return "需人工处理"
            Case Else
                Return "暂时性失败"
        End Select
    End Function

    ''' <summary>中断开始。同时替代原来的「⚠ 网络已断开」，避免同一事件写两行。</summary>
    Public Function FormatDisconnectLine(Ts As String, OnlineDuration As String, Reason As String) As String
        Return "[" & Ts & "] ⬇ 中断开始 | 已在线 " & OnlineDuration & " | " & Reason
    End Function

    ''' <summary>网络自行恢复。保留「网络已恢复」这一既有可读信号。</summary>
    Public Function FormatRecoveryLine(Ts As String, Duration As String, SchoolReachable As Boolean) As String
        Return "[" & Ts & "] ⬆ 中断结束(自行恢复) | 网络已恢复 | 持续 " & Duration &
               " | 认证服务器: " & If(SchoolReachable, "可达", "不可达")
    End Function

    ''' <summary>自动重连成功。保留「自动重连成功」这一既有可读信号（验收脚本按它判定）。</summary>
    Public Function FormatReconnectSuccessLine(Ts As String, Duration As String, SchoolReachable As Boolean) As String
        Return "[" & Ts & "] ⬆ 中断结束(自动重连) | 自动重连成功 | 持续 " & Duration &
               " | 认证服务器: " & If(SchoolReachable, "可达", "不可达")
    End Function

    ''' <summary>自动重连失败且会继续重试：一行内交代失败分类、原因与下次计划。</summary>
    Public Function FormatRetryLine(Ts As String, Kind As ReconnectRetryKind, FailureText As String,
                                    DelaySeconds As Integer, Failures As Integer) As String
        Return "[" & Ts & "] 自动重连失败[" & DescribeKind(Kind) & "]: " & FailureText &
               "；将在 " & DelaySeconds & " 秒后重试（连续失败 " & Failures & " 次）"
    End Function

    ''' <summary>自动重连失败且不再重试（需要用户处理）。</summary>
    Public Function FormatNoRetryLine(Ts As String, FailureText As String) As String
        Return "[" & Ts & "] 自动重连失败[" & DescribeKind(ReconnectRetryKind.NoRetry) & "]: " & FailureText &
               "；该错误无法自动恢复，已停止自动重试，请检查配置后手动连接"
    End Function

#End Region

End Module

''' <summary>重试归类结果。</summary>
Public Enum ReconnectRetryKind
    ''' <summary>无法自动恢复，需要用户处理（配置 / 账户 / 验证码 / 账号被拒）。</summary>
    NoRetry = 0
    ''' <summary>暂时性失败（网络 / 门户短暂不可用），可继续重试。</summary>
    Retry = 1
    ''' <summary>门户抢占保护窗口，可重试但必须等待窗口过去。</summary>
    RetryAfterPreemption = 2
End Enum

''' <summary>
''' 一次自动重连尝试的结果。比直接返回 Boolean 多带「为什么失败」，
''' 供上层做重试决策；不含任何敏感值。
''' </summary>
Public Class ReconnectAttemptOutcome
    Public Property Success As Boolean
    ''' <summary>可直接写入日志的失败说明。</summary>
    Public Property Message As String = ""
    ''' <summary>
    ''' True 表示本地就能判定、重试无意义（配置缺失、密码无法解密、运营商无效等）。
    ''' </summary>
    Public Property LocalFailure As Boolean
    ''' <summary>认证链结果；本地失败或抛异常时为 Nothing。</summary>
    Public Property Result As AuthenticationResult
End Class

''' <summary>
''' 待重试任务的状态。**同一时刻最多只有一个**待执行重试：
''' 已登记时再次失败不会叠加第二个（见 <see cref="ScheduleAfterFailure"/>）。
'''
''' 纯内存状态 + 外部传入 Now，因此可以用可控时钟做离线测试，
''' 不需要 Thread.Sleep，也不需要真的起线程。
''' </summary>
Public Class ReconnectRetryState

    Private _Failures As Integer = 0
    Private _NextAt As Nullable(Of DateTime) = Nothing
    Private _LastDelay As Integer = 0
    Private _ScheduledCount As Integer = 0

    ''' <summary>连续失败次数（成功后清零）。</summary>
    Public ReadOnly Property ConsecutiveFailures As Integer
        Get
            Return _Failures
        End Get
    End Property

    ''' <summary>是否已登记待执行重试。</summary>
    Public ReadOnly Property HasPendingRetry As Boolean
        Get
            Return _NextAt.HasValue
        End Get
    End Property

    ''' <summary>下一次重试的时刻；无待执行任务时为 Nothing。</summary>
    Public ReadOnly Property NextRetryAt As Nullable(Of DateTime)
        Get
            Return _NextAt
        End Get
    End Property

    ''' <summary>最近一次登记的间隔（秒）。</summary>
    Public ReadOnly Property LastDelaySeconds As Integer
        Get
            Return _LastDelay
        End Get
    End Property

    ''' <summary>诊断计数：累计登记过多少次重试任务（用于确认一次中断只登记一个）。</summary>
    Public ReadOnly Property ScheduledCount As Integer
        Get
            Return _ScheduledCount
        End Get
    End Property

    ''' <summary>清空状态：成功、网络自行恢复、关闭自动重连、程序退出时调用。</summary>
    Public Sub Reset()
        _Failures = 0
        _NextAt = Nothing
        _LastDelay = 0
        _ScheduledCount = 0
    End Sub

    ''' <summary>
    ''' 登记一次重试；返回延迟秒数（0 = 不再重试）。
    ''' 若已有待执行任务则不重复登记，直接返回上次的间隔 ——
    ''' 这是「同一中断事件不会重复创建重试任务」的保证。
    ''' </summary>
    Public Function ScheduleAfterFailure(Kind As ReconnectRetryKind,
                                         ConfigIntervalSeconds As Integer,
                                         Now As DateTime) As Integer
        If Kind = ReconnectRetryKind.NoRetry Then
            _NextAt = Nothing
            _LastDelay = 0
            Return 0
        End If

        If _NextAt.HasValue Then Return _LastDelay

        _Failures += 1
        Dim Delay As Integer = ModReconnectPolicy.NextRetryDelay(_Failures, Kind, ConfigIntervalSeconds)
        _NextAt = Now.AddSeconds(Delay)
        _LastDelay = Delay
        _ScheduledCount += 1
        Return Delay
    End Function

    ''' <summary>
    ''' 顺延一次（不增加失败次数）：例如手动认证正在进行、此刻不能并发提交认证。
    ''' 仍然只保留一个待执行任务。
    ''' </summary>
    Public Sub DeferFor(Now As DateTime, Seconds As Integer)
        Dim Delay As Integer = Math.Max(1, Seconds)
        _NextAt = Now.AddSeconds(Delay)
        _LastDelay = Delay
    End Sub

    ''' <summary>是否已到重试时刻。</summary>
    Public Function IsDue(Now As DateTime) As Boolean
        Return _NextAt.HasValue AndAlso Now >= _NextAt.Value
    End Function

    ''' <summary>
    ''' 取出到期的重试：清掉待执行标记（失败会重新登记、成功则整体 Reset）。
    ''' 在真正执行尝试**之前**调用，保证同一时刻只有一个在途任务。
    ''' </summary>
    Public Sub ConsumeDue()
        _NextAt = Nothing
    End Sub

    ''' <summary>距离下次重试还剩多少毫秒（无待执行任务时返回 0）。</summary>
    Public Function RemainingMs(Now As DateTime) As Integer
        If Not _NextAt.HasValue Then Return 0
        Dim Ms As Double = (_NextAt.Value - Now).TotalMilliseconds
        If Ms <= 0 Then Return 0
        Return CInt(Math.Min(Integer.MaxValue, Ms))
    End Function

End Class
