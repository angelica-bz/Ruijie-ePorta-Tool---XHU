Imports Microsoft.VisualBasic

''' <summary>
''' ModReconnectTests：自动重连重试策略的离线测试。
'''
''' 这些用例直接调用生产代码里的 <see cref="ModReconnectPolicy"/> 与
''' <see cref="ReconnectRetryState"/>（NetworkMonitor 用的就是同一份），
''' 不是另写一套模拟实现；时间由参数注入，因此不需要 Thread.Sleep。
''' </summary>
Public Module ModReconnectTests

#Region "夹具"

    ''' <summary>门户明确返回业务失败（例如抢占保护、密码错误）。</summary>
    Private Function PortalMessageResult(Message As String) As AuthenticationResult
        Return New AuthenticationResult With {
            .Success = False,
            .Message = Message,
            .LoginResult = New PortalLoginResult With {.Result = "fail", .Message = Message}
        }
    End Function

    ''' <summary>门户发现阶段失败（网络层）。</summary>
    Private Function DiscoveryFailure(Status As ModPortalDiscover.PortalDiscoveryStatus, Msg As String) As AuthenticationResult
        Return New AuthenticationResult With {
            .Success = False,
            .Message = Msg,
            .DiscoveryStatus = Status,
            .Failure = AuthFailure.MissingDiscovery
        }
    End Function

    Private Function AuthOutcome(Result As AuthenticationResult) As ReconnectAttemptOutcome
        Return New ReconnectAttemptOutcome With {
            .Success = False,
            .Result = Result,
            .Message = DescribeFailure(Result)
        }
    End Function

    Private Function LocalOutcome(Msg As String) As ReconnectAttemptOutcome
        Return New ReconnectAttemptOutcome With {.Success = False, .LocalFailure = True, .Message = Msg}
    End Function

    Private ReadOnly T0 As New DateTime(2026, 1, 1, 12, 0, 0)

#End Region

#Region "失败分类"

    ''' <summary>
    ''' 门户「用户上线不超过10s，不允许抢占」是服务端保护窗口，属于**可重试**失败，
    ''' 而且必须走抢占保护分支（延迟至少 12 秒）。
    ''' </summary>
    Private Sub Test_RcPreemptionIsRetryable()
        Dim Msg As String = "用户上线不超过10s，不允许抢占!"
        AssertTrue(ModReconnectPolicy.IsPreemptionMessage(Msg), "应识别为抢占保护消息")

        Dim Kind = ModReconnectPolicy.ClassifyFailure(AuthOutcome(PortalMessageResult(Msg)))
        AssertEqual(ReconnectRetryKind.RetryAfterPreemption, Kind, "抢占保护应归类为可重试（抢占分支）")

        ' 各种写法都要识别（门户文案可能变标点/空格）
        AssertTrue(ModReconnectPolicy.IsPreemptionMessage("不允许抢占"), "缺少数字也应识别")
        AssertTrue(ModReconnectPolicy.IsPreemptionMessage("用户上线不超过10秒，不允许抢占"), "中文秒也应识别")
        ' 反向：绝不能把密码错误当成抢占
        AssertFalse(ModReconnectPolicy.IsPreemptionMessage("密码错误"), "密码错误不是抢占保护")
    End Sub

    ''' <summary>暂时性网络失败可重试；需要用户介入的失败不重试。</summary>
    Private Sub Test_RcTransientVsFatal()
        Dim Timeout = DiscoveryFailure(ModPortalDiscover.PortalDiscoveryStatus.Timeout, "网络探测超时")
        AssertEqual(ReconnectRetryKind.Retry, ModReconnectPolicy.ClassifyFailure(AuthOutcome(Timeout)),
                    "网络超时应可重试")

        Dim ReqFailed = DiscoveryFailure(ModPortalDiscover.PortalDiscoveryStatus.PortalRequestFailed, "接口异常")
        AssertEqual(ReconnectRetryKind.Retry, ModReconnectPolicy.ClassifyFailure(AuthOutcome(ReqFailed)),
                    "门户接口暂时失败应可重试")

        ' 本地配置问题
        AssertEqual(ReconnectRetryKind.NoRetry, ModReconnectPolicy.ClassifyFailure(LocalOutcome("没有保存学号")),
                    "本地配置问题不应重试")

        ' 需要验证码
        Dim Code As New AuthenticationResult With {
            .Success = False,
            .Failure = AuthFailure.ValidCodeRequired,
            .Message = "请输入验证码"
        }
        AssertEqual(ReconnectRetryKind.NoRetry, ModReconnectPolicy.ClassifyFailure(AuthOutcome(Code)),
                    "需要验证码不应自动重试")

        ' 门户明确拒绝账号
        Dim BadPwd = PortalMessageResult("密码错误")
        AssertEqual(ReconnectRetryKind.NoRetry, ModReconnectPolicy.ClassifyFailure(AuthOutcome(BadPwd)),
                    "密码错误不应自动重试")

        ' 未知异常（Result 为空）按可重试处理，避免偶发就把重连停掉
        AssertEqual(ReconnectRetryKind.Retry, ModReconnectPolicy.ClassifyFailure(Nothing),
                    "未知异常应可重试")
    End Sub

#End Region

#Region "延迟策略"

    ''' <summary>抢占保护的首次重试必须至少 12 秒，且不超过上限。</summary>
    Private Sub Test_RcPreemptionFirstDelayAtLeast12()
        For Each Cfg In {1, 5, 12, 30, 99}
            Dim D = ModReconnectPolicy.NextRetryDelay(1, ReconnectRetryKind.RetryAfterPreemption, Cfg)
            AssertTrue(D >= 12, "配置 " & Cfg & " 秒时间隔应不小于 12 秒，实际 " & D)
            AssertTrue(D <= 120, "间隔不得超过 120 秒，实际 " & D)
        Next
        AssertTrue(ModReconnectPolicy.PreemptionMinDelaySeconds >= 12, "常量本身也不得低于 12")
    End Sub

    ''' <summary>连续失败按 15/30/60/120 退避，到顶后保持 120。</summary>
    Private Sub Test_RcBackoffAfterRepeatedFailures()
        Dim D2 = ModReconnectPolicy.NextRetryDelay(2, ReconnectRetryKind.RetryAfterPreemption, 5)
        Dim D3 = ModReconnectPolicy.NextRetryDelay(3, ReconnectRetryKind.RetryAfterPreemption, 5)
        Dim D4 = ModReconnectPolicy.NextRetryDelay(4, ReconnectRetryKind.RetryAfterPreemption, 5)
        Dim D5 = ModReconnectPolicy.NextRetryDelay(5, ReconnectRetryKind.RetryAfterPreemption, 5)
        Dim D9 = ModReconnectPolicy.NextRetryDelay(9, ReconnectRetryKind.RetryAfterPreemption, 5)

        AssertEqual(15, D2, "第 2 次失败后应为 15 秒")
        AssertEqual(30, D3, "第 3 次失败后应为 30 秒")
        AssertEqual(60, D4, "第 4 次失败后应为 60 秒")
        AssertEqual(120, D5, "第 5 次失败后应为 120 秒")
        AssertEqual(120, D9, "超过阶梯后应封顶 120 秒")

        ' 单调不减，且始终不超过上限
        Dim Prev As Integer = 0
        For N = 1 To 10
            Dim D = ModReconnectPolicy.NextRetryDelay(N, ReconnectRetryKind.RetryAfterPreemption, 5)
            AssertTrue(D >= Prev, "间隔应单调不减（第 " & N & " 次）")
            AssertTrue(D <= 120, "间隔应封顶 120 秒（第 " & N & " 次）")
            Prev = D
        Next
    End Sub

    ''' <summary>不重试的失败不应给出延迟。</summary>
    Private Sub Test_RcNoRetryHasNoDelay()
        AssertEqual(0, ModReconnectPolicy.NextRetryDelay(1, ReconnectRetryKind.NoRetry, 5),
                    "不可恢复的失败不应有重试间隔")
        AssertEqual(0, ModReconnectPolicy.NextRetryDelay(7, ReconnectRetryKind.NoRetry, 5),
                    "无论第几次都不应安排重试")
    End Sub

    ''' <summary>
    ''' reconnect_interval 的真实语义是监控轮询间隔：暂时性失败的首次重试沿用它，
    ''' 这样既保留原有配置语义，又不会让 1 秒级配置把认证请求打得太密。
    ''' </summary>
    Private Sub Test_RcConfigIntervalSemantics()
        AssertEqual(5, ModReconnectPolicy.NextRetryDelay(1, ReconnectRetryKind.Retry, 5), "首次应沿用配置间隔")
        AssertEqual(1, ModReconnectPolicy.NextRetryDelay(1, ReconnectRetryKind.Retry, 1), "配置 1 秒时首次为 1 秒")
        AssertEqual(99, ModReconnectPolicy.NextRetryDelay(1, ReconnectRetryKind.Retry, 99), "配置 99 秒时首次为 99 秒")
        ' 连续失败后仍会退避，不会一直是 1 秒
        AssertTrue(ModReconnectPolicy.NextRetryDelay(2, ReconnectRetryKind.Retry, 1) >= 15,
                   "连续失败后应退避，避免 1 秒级配置反复打门户")
    End Sub

#End Region

#Region "重试状态机"

    ''' <summary>首次失败后必须登记一个待执行重试，且到点才执行。</summary>
    Private Sub Test_RcFirstFailureSchedulesRetry()
        Dim St As New ReconnectRetryState()
        Dim Delay = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)

        AssertTrue(Delay > 0, "首次失败后应登记重试")
        AssertTrue(St.HasPendingRetry, "应存在待执行任务")
        AssertEqual(1, St.ConsecutiveFailures, "连续失败次数应为 1")
        AssertEqual(1, St.ScheduledCount, "应只登记了 1 个任务")
        AssertFalse(St.IsDue(T0), "刚登记时不应立即到期")
        AssertTrue(St.IsDue(T0.AddSeconds(Delay)), "到点后应到期")
        AssertTrue(St.RemainingMs(T0) > 0, "未到点时应有剩余时间")
    End Sub

    ''' <summary>同一中断事件重复失败只保留一个待执行任务（不叠加）。</summary>
    Private Sub Test_RcSinglePendingTask()
        Dim St As New ReconnectRetryState()
        Dim D1 = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)
        Dim FirstAt = St.NextRetryAt
        ' 模拟同一事件被重复处理：再次登记
        Dim D2 = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0.AddSeconds(1))

        AssertEqual(D1, D2, "已登记时不应重新计算延迟")
        AssertEqual(1, St.ScheduledCount, "同一时刻只能有一个待执行任务")
        AssertEqual(FirstAt, St.NextRetryAt, "下一次重试时刻不应被改写")
        AssertEqual(1, St.ConsecutiveFailures, "重复登记不累加失败次数")
    End Sub

    ''' <summary>两次真实失败应产生两次登记（消费后重新登记），并累加失败次数。</summary>
    Private Sub Test_RcTwoRealAttempts()
        Dim St As New ReconnectRetryState()
        Dim D1 = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)
        St.ConsumeDue()
        AssertFalse(St.HasPendingRetry, "消费后不应再有待执行任务")

        Dim D2 = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0.AddSeconds(D1))
        AssertEqual(2, St.ScheduledCount, "两次真实失败应登记两次")
        AssertEqual(2, St.ConsecutiveFailures, "失败次数应累加")
        AssertTrue(D2 >= D1, "第二次间隔不应短于第一次")
    End Sub

    ''' <summary>成功后取消待重试任务并重置退避状态。</summary>
    Private Sub Test_RcSuccessResets()
        Dim St As New ReconnectRetryState()
        St.ScheduleAfterFailure(ReconnectRetryKind.RetryAfterPreemption, 5, T0)
        AssertTrue(St.HasPendingRetry, "前置条件：应有待执行任务")

        St.Reset()
        AssertFalse(St.HasPendingRetry, "成功后应取消待重试任务")
        AssertEqual(0, St.ConsecutiveFailures, "成功后应重置连续失败次数")
        AssertEqual(0, St.ScheduledCount, "成功后应清空登记计数")

        ' 重置后再次失败，应从「首次」策略重新开始（抢占仍是 ≥12 秒）
        Dim D = St.ScheduleAfterFailure(ReconnectRetryKind.RetryAfterPreemption, 5, T0)
        AssertTrue(D >= 12, "退避应从头开始")
        AssertEqual(1, St.ConsecutiveFailures, "应从第 1 次重新计数")
    End Sub

    ''' <summary>不可恢复的失败不得留下待执行任务。</summary>
    Private Sub Test_RcNoRetryClearsPending()
        Dim St As New ReconnectRetryState()
        St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)
        St.ConsumeDue()
        Dim D = St.ScheduleAfterFailure(ReconnectRetryKind.NoRetry, 5, T0.AddSeconds(20))
        AssertEqual(0, D, "不重试时延迟应为 0")
        AssertFalse(St.HasPendingRetry, "不重试时不应留下待执行任务")
    End Sub

    ''' <summary>关闭自动重连后不得执行待重试任务（ShouldAttemptNow 是生产循环用的同一个判断）。</summary>
    Private Sub Test_RcDisabledSkipsRetry()
        Dim St As New ReconnectRetryState()
        Dim D = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)
        Dim Due = T0.AddSeconds(D)

        AssertTrue(ModReconnectPolicy.ShouldAttemptNow(True, False, False, St, Due),
                   "开着开关且到点时应执行")
        AssertFalse(ModReconnectPolicy.ShouldAttemptNow(False, False, False, St, Due),
                    "关闭自动重连后不得执行")
        AssertFalse(ModReconnectPolicy.ShouldAttemptNow(True, True, False, St, Due),
                    "已联网时不得执行")
    End Sub

    ''' <summary>程序退出（Stop 会 Reset）后不得继续执行重试任务。</summary>
    Private Sub Test_RcExitClearsRetry()
        Dim St As New ReconnectRetryState()
        Dim D = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)
        Dim Due = T0.AddSeconds(D)

        ' NetworkMonitor.Stop() 做的就是这件事：撤销待执行任务
        St.Reset()
        AssertFalse(St.HasPendingRetry, "退出后不应留下待执行任务")
        AssertFalse(ModReconnectPolicy.ShouldAttemptNow(True, False, False, St, Due),
                    "退出后即使到点也不得执行")
    End Sub

    ''' <summary>手动连接进行中时，自动重连不得并发提交认证（ShouldAttemptNow 的 Authenticating 分支）。</summary>
    Private Sub Test_RcNoConcurrentAuth()
        Dim St As New ReconnectRetryState()
        Dim D = St.ScheduleAfterFailure(ReconnectRetryKind.Retry, 5, T0)
        Dim Due = T0.AddSeconds(D)

        AssertFalse(ModReconnectPolicy.ShouldAttemptNow(True, False, True, St, Due),
                    "已有认证在执行时不应再发起自动重连")
        AssertTrue(ModReconnectPolicy.ShouldAttemptNow(True, False, False, St, Due),
                   "认证结束后应恢复执行")

        ' 生产与手动连接共用同一道闸门：这里再确认闸门语义没被改坏
        AssertTrue(TryBeginAuthentication(), "应能占住认证闸门")
        AssertFalse(TryBeginAuthentication(), "已被占用时不得再次占住（保证同一时刻只有一个 login）")
        EndAuthentication()
        AssertTrue(TryBeginAuthentication(), "释放后应能再次占住")
        EndAuthentication()
    End Sub

#End Region

#Region "日志：一个事件一行"

    ''' <summary>
    ''' 一个事件只应产生一行日志，且各事件标记互斥。
    ''' 同时锁定已删除的重复写法：原来的第二次写入固定是「  自动重连: 失败 (…」，
    ''' 以及断线时会额外写一行「⚠ 网络已断开」。这些都不应再出现。
    ''' </summary>
    Private Sub Test_RcOneLinePerEvent()
        Dim Lines As String() = {
            ModReconnectPolicy.FormatDisconnectLine("12:00:00", "5m0s", "认证服务器可达,疑似认证丢失"),
            ModReconnectPolicy.FormatRecoveryLine("12:00:00", "22s", True),
            ModReconnectPolicy.FormatReconnectSuccessLine("12:00:00", "0s", True),
            ModReconnectPolicy.FormatRetryLine("12:00:00", ReconnectRetryKind.RetryAfterPreemption,
                                               "门户返回：用户上线不超过10s，不允许抢占!", 12, 1),
            ModReconnectPolicy.FormatNoRetryLine("12:00:00", "账户问题：本地没有保存密码，请在配置页填写。")
        }

        For Each Line In Lines
            AssertTrue(Line.Length > 0, "日志行不能为空")
            AssertFalse(Line.Contains(vbCrLf), "一个事件只能是一行（不允许内嵌换行）")
            AssertFalse(Line.Contains(vbLf), "一个事件只能是一行（不允许内嵌换行）")
            AssertFalse(Line.Contains("自动重连: 失败 ("), "不得再出现旧的重复写入文案：" & Line)
            AssertFalse(Line.Contains("⚠ 网络已断开"), "断线不再额外写一行 ⚠ 网络已断开：" & Line)
        Next

        ' 各事件的标记互斥，不会把另一个事件写进同一行
        AssertTrue(Lines(0).Contains("中断开始"), "断线行应带 中断开始")
        AssertFalse(Lines(0).Contains("自动重连成功"), "断线行不应带成功标记")
        AssertTrue(Lines(1).Contains("网络已恢复"), "恢复行应带 网络已恢复")
        AssertFalse(Lines(1).Contains("中断开始"), "恢复行不应带 中断开始")
        AssertTrue(Lines(2).Contains("自动重连成功"), "成功行应带 自动重连成功（验收脚本按它判定）")
        AssertFalse(Lines(2).Contains("中断开始"), "成功行不应带 中断开始")
        AssertTrue(Lines(3).Contains("自动重连失败"), "失败行应带 自动重连失败")
        AssertTrue(Lines(3).Contains("秒后重试"), "失败行应带下次计划")
        AssertTrue(Lines(3).Contains("[" & "抢占保护" & "]"), "失败行应带失败分类标签")
        AssertTrue(Lines(4).Contains("[" & "需人工处理" & "]"), "不重试的失败应标明需人工处理")
    End Sub

    ''' <summary>两次真实尝试即使正文相同，也要能被区分（编号/次数不同），不能互相覆盖。</summary>
    Private Sub Test_RcTwoAttemptsKeepSeparateLogs()
        Dim L1 = ModReconnectPolicy.FormatRetryLine("12:00:00", ReconnectRetryKind.Retry, "网络探测超时", 5, 1)
        Dim L2 = ModReconnectPolicy.FormatRetryLine("12:00:00", ReconnectRetryKind.Retry, "网络探测超时", 15, 2)

        AssertFalse(L1 = L2, "两次尝试的日志不能完全相同")
        AssertTrue(L1.Contains("连续失败 1 次"), "第一次应标明连续失败 1 次")
        AssertTrue(L2.Contains("连续失败 2 次"), "第二次应标明连续失败 2 次")
        AssertTrue(L1.Contains("自动重连失败") AndAlso L2.Contains("自动重连失败"), "两次都应保留失败记录")
    End Sub

    ''' <summary>网络恢复后，恢复行只留一行且状态收敛（无待重试、退避归零）。</summary>
    Private Sub Test_RcRecoveryConverges()
        Dim St As New ReconnectRetryState()
        St.ScheduleAfterFailure(ReconnectRetryKind.RetryAfterPreemption, 5, T0)
        AssertTrue(St.HasPendingRetry, "前置条件：失败后应有待重试")

        ' 网络自行恢复时监控做的两件事：清状态 + 写一行恢复日志
        St.Reset()
        Dim Line = ModReconnectPolicy.FormatRecoveryLine("12:00:22", "22s", True)

        AssertFalse(St.HasPendingRetry, "恢复后不应再有待重试任务")
        AssertEqual(0, St.ConsecutiveFailures, "恢复后退避应归零")
        AssertTrue(Line.Contains("网络已恢复"), "恢复行应可辨识")
        AssertFalse(Line.Contains("自动重连成功"), "自行恢复不应记成自动重连成功")
        AssertTrue(Line.Contains("持续 22s"), "恢复行应带中断时长")
    End Sub

#End Region

#Region "注册"

    Friend Sub RegisterAll()
        RunTest("门户 10 秒抢占保护错误被分类为可重试", AddressOf Test_RcPreemptionIsRetryable)
        RunTest("暂时性失败可重试、需用户处理的失败不重试", AddressOf Test_RcTransientVsFatal)
        RunTest("首次认证失败后会登记后续重试", AddressOf Test_RcFirstFailureSchedulesRetry)
        RunTest("抢占保护错误的首次延迟不少于 12 秒", AddressOf Test_RcPreemptionFirstDelayAtLeast12)
        RunTest("连续失败后按退避策略继续重试", AddressOf Test_RcBackoffAfterRepeatedFailures)
        RunTest("不可恢复的失败不安排重试", AddressOf Test_RcNoRetryHasNoDelay)
        RunTest("重连间隔配置语义：首次沿用、连续失败退避", AddressOf Test_RcConfigIntervalSemantics)
        RunTest("认证成功后取消待重试任务并重置退避状态", AddressOf Test_RcSuccessResets)
        RunTest("自动重连关闭后不执行待重试任务", AddressOf Test_RcDisabledSkipsRetry)
        RunTest("程序退出后不会继续执行重试任务", AddressOf Test_RcExitClearsRetry)
        RunTest("自动重连与手动连接不会并发提交认证请求", AddressOf Test_RcNoConcurrentAuth)
        RunTest("同一中断事件不会重复创建重试任务", AddressOf Test_RcSinglePendingTask)
        RunTest("两次真实尝试仍分别保留日志记录", AddressOf Test_RcTwoAttemptsKeepSeparateLogs)
        RunTest("单次状态变化不会重复订阅或重复写入日志", AddressOf Test_RcOneLinePerEvent)
        RunTest("网络恢复后重连状态和日志正常收敛", AddressOf Test_RcRecoveryConverges)
        RunTest("两次真实失败分别登记重试", AddressOf Test_RcTwoRealAttempts)
    End Sub

#End Region

End Module
