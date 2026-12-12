Imports Microsoft.VisualBasic
Imports System.IO
Imports System.Threading

Friend Module ModRegressionTests
    Private Class SimulatedNetwork
        Inherits CampusTransport

        Public Sample As New CampusObservation With {.Address = "192.0.2.10", .Portal = True, .NeedsLogin = True}
        Public Outcome As New ReconnectAttemptOutcome With {.Success = True}
        Public Logins, Logouts As Integer
        Public DuringProbe As Action
        Public DuringLogin As Action

        Public Overrides Function Probe() As CampusObservation
            DuringProbe?.Invoke()
            Return Sample
        End Function

        Public Overrides Function Login(Address As String) As ReconnectAttemptOutcome
            AssertEqual(Sample.Address, Address, "认证出口")
            Logins += 1
            DuringLogin?.Invoke()
            Return Outcome
        End Function

        Public Overrides Function Logout(Address As String) As LogoutResult
            AssertEqual(Sample.Address, Address, "登出出口")
            Logouts += 1
            Sample.Session = False
            Sample.NeedsLogin = True
            Return New LogoutResult With {.Status = PortalLogoutStatus.Success}
        End Function
    End Class

    Private Class Scenario
        Public Network As New SimulatedNetwork()
        Public Time As New DateTime(2026, 1, 1)
        Public Worker As New NetworkMonitor(GetDefaultConfig(), Network, Function() Time)

        Public Sub Tick(Optional Seconds As Integer = 0)
            Time = Time.AddSeconds(Seconds)
            Worker.RunCycle()
        End Sub
    End Class

    Private Sub Test_ManualLogout()
        Dim S As New Scenario()
        S.Network.Sample.Session = True
        S.Network.Sample.NeedsLogin = False
        S.Worker.Configure(True, 5)
        S.Tick()
        S.Worker.RequestConnection(False)
        S.Tick()
        For I = 1 To 3
            S.Tick(5)
        Next
        AssertEqual(1, S.Network.Logouts, "只登出一次")
        AssertEqual(0, S.Network.Logins, "主动断开保持暂停")
        S.Worker.RequestConnection(True)
        S.Tick()
        AssertEqual(1, S.Network.Logins, "手动恢复")
    End Sub

    Private Sub Test_EnableWhileOffline()
        Dim S As New Scenario()
        S.Tick()
        S.Worker.Configure(True, 1)
        S.Tick()
        S.Tick(5)
        AssertEqual(1, S.Network.Logins, "等待放行期间不得重复提交")
        AssertFalse(S.Worker.IsCurrentlyConnected, "登录响应不能代替放行确认")
        S.Network.Sample.Session = True
        S.Network.Sample.NeedsLogin = False
        S.Tick(1)
        AssertTrue(S.Worker.IsCurrentlyConnected, "确认校园会话")
        AssertEqual(1L, S.Worker.GetSnapshot().RecoveryCount, "进程确认的恢复次数")
        AssertTrue(S.Worker.GetSnapshot().Logs.Any(Function(L) L.Contains("自动重连成功")), "验收日志")
    End Sub

    Private Sub Test_ProbeAndStop()
        Dim S As New Scenario()
        S.Network.DuringProbe = Sub() S.Worker.Stop()
        S.Worker.Configure(True, 1)
        AssertThrows(Sub() S.Tick(), GetType(OperationCanceledException), "取消探测")
        AssertEqual(0, S.Network.Logins, "停止后不得进入认证")
    End Sub

    Private Sub Test_SupersedeLogin()
        Dim S As New Scenario()
        S.Network.DuringLogin = Sub() S.Worker.RequestConnection(False)
        S.Worker.Configure(True, 1)
        AssertThrows(Sub() S.Tick(), GetType(OperationCanceledException), "登出取代旧操作")
        S.Tick()
        S.Tick(60)
        AssertEqual(1, S.Network.Logouts, "保留新指令")
        AssertEqual(1, S.Network.Logins, "不重发旧操作")
        AssertFalse(S.Worker.IsCurrentlyConnected, "旧结果失效")
    End Sub

    Private Sub Test_ProbeIndependence()
        Dim S As New Scenario()
        S.Network.Sample.NeedsLogin = False
        S.Network.Sample.Internet = True
        S.Worker.Configure(True, 5)
        S.Tick()
        AssertFalse(S.Worker.IsCurrentlyConnected, "外网可达不等于校园认证")
        AssertTrue(S.Worker.GetSnapshot().SchoolReachable.Value, "门户可达")
        S.Network.Sample.Portal = False
        S.Tick(5)
        AssertFalse(S.Worker.GetSnapshot().SchoolReachable.Value, "刷新门户状态")
        AssertEqual(0, S.Network.Logins, "无门户证据不登录")
    End Sub

    Private Function Rejected(Message As String, Optional Captcha As String = "") As ReconnectAttemptOutcome
        Return New ReconnectAttemptOutcome With {
            .Message = Message, .Result = New AuthenticationResult With {
                .LoginResult = New PortalLoginResult With {.Result = "fail", .Message = Message, .ValidCodeUrl = Captcha}}}
    End Function

    Private Sub Test_Backoff()
        Dim S As New Scenario()
        S.Network.Outcome = Rejected("用户上线不超过10s，不允许抢占")
        S.Worker.Configure(True, 5)
        S.Tick()
        For Each Seconds In {12, 15, 30, 60, 120, 120}
            Dim Before = S.Network.Logins
            S.Tick(Seconds - 1)
            AssertEqual(Before, S.Network.Logins, "未到期")
            S.Tick(1)
            AssertEqual(Before + 1, S.Network.Logins, "按时恢复")
        Next
        S.Worker.Configure(False, 5)
        S.Tick(999)
        AssertEqual(7, S.Network.Logins, "关闭取消待重试")
        AssertEqual(99, NextRetryDelay(2, ReconnectRetryKind.RetryAfterPreemption, 99), "不低于用户设置")
    End Sub

    Private Sub Test_ManualFailures()
        For Each Item In {Rejected("用户名或口令有误"), Rejected("请验证", "/captcha"), Rejected("验证码错误")}
            AssertEqual(ReconnectRetryKind.NoRetry, ClassifyFailure(Item), "停止重试")
        Next
        Dim S As New Scenario()
        S.Network.Outcome = Rejected("未知业务拒绝")
        S.Worker.Configure(True, 5)
        For I = 1 To 6
            S.Tick(120)
        Next
        AssertEqual(3, S.Network.Logins, "限制连续未知拒绝")
        S.Worker.Configure(True, 5, AccountChanged:=True)
        S.Tick()
        AssertEqual(4, S.Network.Logins, "修正配置唤醒")
    End Sub

    Private Sub Test_DeferredConfirmation()
        Dim S As New Scenario()
        S.Worker.Configure(True, 5)
        S.Tick()
        S.Tick(20)
        S.Tick(4)
        AssertEqual(1, S.Network.Logins, "未放行时退避")
        S.Tick(1)
        AssertEqual(2, S.Network.Logins, "到期重试")
    End Sub

    Private Sub Test_NoPlaintext()
        For Each Body In {"{}", "{""passwordEncrypt"":false}", "{""passwordEncrypt"":""unknown""}"}
            Dim D = MakeDiscovery()
            D.PageInfo = ParsePageInfo(Body)
            Dim R = PreparePayload(NewAccount("000001", "synthetic", PortalOperator.Mobile), D)
            AssertFalse(R.Success, "加密未开启")
            AssertTrue(R.Payload Is Nothing, "不构造原密码表单")
        Next
        AssertThrows(Sub() LoginPayload(New AuthPayload(), SchoolServer, Nothing),
                     GetType(InvalidOperationException), "发送层阻止明文")
        Dim Reason As String = ""
        AssertFalse(ValidatePublicKey("1", TestModulus, Reason), "拒绝异常指数")
    End Sub

    Private Sub Test_Redirect()
        AssertEqual(PortalDiscoveryStatus.MissingParameters, ClassifyRedirect(SchoolServer & IndexPath &
                    "?wlanuserip=&nasip="), "拒绝空参数")
        AssertEqual(PortalDiscoveryStatus.InvalidLocation, ClassifyRedirect(
            "http://example.invalid/eportal/index.jsp?wlanuserip=1&nasip=2"), "拒绝未知门户")
        AssertFalse(BuildRedirectResult(302, "http://example.invalid/welcome").IsSuccess, "未知跳转")
        AssertFalse(BuildRedirectResult(200, "").IsSuccess, "普通页面")
    End Sub

    Private Sub Test_Locked()
        Dim P = WritePcConfig("locked.yml", "001", "synthetic", PortalOperator.Mobile)
        Using Stream = File.Open(P, FileMode.Open, FileAccess.Read, FileShare.Read)
            Dim R = ApplyAndSave(BlankPasswordForm("002", PortalOperator.Mobile), P)
            AssertFalse(R.Success, "锁定时保存不得报成功")
        End Using
        AssertEqual("001", LoadAppConfigFrom(P).User.UserId, "原件不变")
    End Sub

    Private Sub Test_ProtectedConfig()
        Dim P = CfgTempFile("protected.yml")
        LoadAppConfigFrom(P, True)
        AssertFalse(File.Exists(P), "只读模式不生成文件")
        For Each Raw In {"main:" & vbCrLf & "  version: 5", "broken", "main:" & vbCrLf & "  version: 4"}
            File.WriteAllText(P, Raw)
            Dim Form = BlankPasswordForm("001", PortalOperator.Mobile)
            Form.NewPassword = "synthetic"
            AssertFalse(ApplyAndSave(Form, P).Success, "拒绝覆盖异常配置")
            AssertEqual(Raw, File.ReadAllText(P), "保留原件")
        Next
        File.WriteAllText(P, SyntheticV3Config().Replace("interval: 5", "interval: 999"))
        LoadAppConfigFrom(P, True)
        AssertFalse(LegacyBackupExists(P), "只读模式不迁移")
        AssertEqual(99, LoadAppConfigFrom(P).[Function].ReconnectInterval, "首次迁移也限制范围")
    End Sub

    Private Sub Test_Settings()
        Dim P = WritePcConfig("settings.yml", "001", "synthetic", PortalOperator.Mobile)
        Dim Raw = ReadStoredProtectedPassword(P)
        File.WriteAllLines(P, File.ReadAllLines(P).Where(Function(L) Not L.Contains("reconnect_interval:")))
        SaveSettings(P, True, 42)
        AssertEqual(42, LoadAppConfigFrom(P).[Function].ReconnectInterval, "缺键补写")
        AssertEqual(Raw, ReadStoredProtectedPassword(P), "密文不变")
    End Sub

    Private Sub Test_StartupXml()
        Dim Xml = ModStartup.BuildTaskXml()
        AssertEqual(StartupState.Installed, InspectTask(Xml), "匹配当前任务")
        For Each Bad In {Xml.Replace("true</Enabled>", "false</Enabled>"), Xml.Replace("--background", "--other"),
                         Xml.Replace("LeastPrivilege", "HighestAvailable")}
            AssertEqual(StartupState.Invalid, InspectTask(Bad), "失效任务")
        Next
        AssertEqual(StartupState.Outdated, InspectTask(Xml.Replace("<Command>", "<Command>moved")), "移动位置")
    End Sub

    Private Sub Test_Stages()
        Dim Results = StageOrderForTest.ToDictionary(Function(Name) Name, Function(Name) OutcomePass)
        Results("Auto Reconnect") = OutcomeSkip
        AssertTrue(StagesPassed(Results, False), "允许明确跳过重连")
        AssertFalse(StagesPassed(Results, True), "不可意外省略")
        Results("Login") = OutcomeSkip
        AssertFalse(StagesPassed(Results, False), "不可跳过登录")
    End Sub

    Private Sub Test_Logs()
        Dim Root = IO.Path.Combine(CfgTempDir(), Guid.NewGuid().ToString("N"))
        Dim Old = PathExeFolder
        Dim Enabled = DailyWriteEnabled
        Try
            PathExeFolder = Root
            DailyWriteEnabled = True
            System.Threading.Tasks.Parallel.For(0, 400, Sub(I As Integer) DailyWrite("test-" & I & vbCrLf))
            Dim Count = Directory.GetFiles(GetLogsDir()).SelectMany(Function(P) File.ReadAllLines(P)).Distinct().Count()
            AssertEqual(400, Count, "并发日志完整")
            For Each Msg In {"userIndex=secret", "Cookie: secret", "http://example.invalid/?secret", "password=secret"}
                AssertFalse(SanitizeLog(Msg).Contains("secret"), "日志脱敏")
            Next
        Finally
            DailyWriteEnabled = Enabled
            PathExeFolder = Old
            If Directory.Exists(Root) Then Directory.Delete(Root, True)
        End Try
    End Sub

    Private Class MultipleInterfaces
        Inherits CampusTransport
        Public Visits As New List(Of String)
        Public FirstOnline As Boolean = True

        Protected Overrides Function Candidates() As List(Of String)
            Return New List(Of String) From {"192.0.2.1", "192.0.2.2"}
        End Function

        Protected Overrides Function Observe(Address As String) As CampusObservation
            Visits.Add(Address)
            Return New CampusObservation With {.Address = Address, .Internet = FirstOnline AndAlso Address = "192.0.2.1",
                .Portal = Address = "192.0.2.2", .NeedsLogin = Address = "192.0.2.2"}
        End Function
    End Class

    Private Sub Test_Selection()
        Dim Transport As New MultipleInterfaces()
        AssertEqual("192.0.2.2", Transport.Probe().Address, "外网热点不得截断校园网选择")
        Transport.Visits.Clear()
        Transport.Probe()
        AssertEqual(1, Transport.Visits.Count, "优先上次确认的校园网")
        Transport.Invalidate()
        Transport.Visits.Clear()
        Transport.FirstOnline = False
        AssertEqual("192.0.2.2", Transport.Probe().Address, "超时后继续选卡")
        AssertEqual(2, Transport.Visits.Count, "切网重选")
    End Sub

    Private Sub Test_Session()
        Dim Origin As New Uri(SchoolServer & "/eportal/redirectortosuccess.jsp")
        AssertEqual("abc", SessionIndexFromRedirect(Origin, "success.jsp?userIndex=abc"), "相对成功页")
        AssertEqual("abc", SessionIndexFromRedirect(Origin, SchoolServer & "/eportal/success.jsp?userIndex=abc"), "同源成功页")
        For Each Item In {"http://example.invalid/success.jsp?userIndex=abc", "login.jsp?userIndex=abc",
                          "success.jsp?userIndex=null", "success.jsp?notuserIndex=abc", ""}
            AssertEqual("", SessionIndexFromRedirect(Origin, Item), "无效会话")
        Next
    End Sub

    Private Sub Test_Loop()
        Dim S As New Scenario()
        S.Network.Sample.NeedsLogin = False
        Using Ready As New ManualResetEventSlim(), Released As New ManualResetEventSlim()
            S.Network.DuringProbe = Sub()
                                        Ready.Set()
                                        OperationToken.WaitHandle.WaitOne(3000)
                                        Released.Set()
                                    End Sub
            Try
                S.Worker.Start()
                AssertTrue(Ready.Wait(3000), "监控线程已开始检测")
            Finally
                AssertTrue(S.Worker.Stop(), "停止应能取消等待")
            End Try
            AssertTrue(Released.IsSet, "等待得到解除")
            AssertEqual(0, S.Network.Logins, "未认证")
        End Using
    End Sub

    Private Sub Test_ConflictingModes()
        AssertTrue(Application.HasConflictingModes({"--diagnose", "--accept"}), "只读不能混用验收")
        AssertTrue(Application.HasConflictingModes({"--test", "--apply-startup"}), "自检不能修改自启")
        AssertFalse(Application.HasConflictingModes({"--background", "--exit-test=2"}), "允许后台退出测试")
        AssertFalse(Application.HasConflictingModes({"--accept", "--accept-no-reconnect"}), "允许验收选项")
    End Sub

    Private Sub Test_CipherBlocks()
        AssertTrue(ValidCipherBlocks(New String("a"c, 512), 512), "允许较长密钥")
        AssertTrue(ValidCipherBlocks("00af ffff", 256), "允许多块、前导零")
        AssertFalse(ValidCipherBlocks("abc", 256), "数字不完整")
        AssertFalse(ValidCipherBlocks("gggg", 256), "非法字符")
        AssertFalse(ValidCipherBlocks(New String("a"c, 260), 256), "不允许超长分块")
    End Sub

    Private Sub Test_BlockedSnapshot()
        Dim S As New Scenario()
        S.Network.Outcome = New ReconnectAttemptOutcome With {
            .Message = "人工处理", .Result = New AuthenticationResult With {.Failure = AuthFailure.ValidCodeRequired}}
        S.Worker.Configure(True, 1)
        S.Tick()
        AssertTrue(S.Worker.GetSnapshot().NeedsCaptcha, "验证码状态独立于日志")
        S.Tick(60)
        AssertTrue(S.Worker.GetSnapshot().NeedsManual, "等待人工干预")
        AssertEqual(1, S.Network.Logins, "不再次提交")
        S.Network.Sample.Session = True
        S.Network.Sample.NeedsLogin = False
        S.Tick()
        AssertFalse(S.Worker.GetSnapshot().NeedsCaptcha, "恢复解除暂停")
        AssertEqual(0L, S.Worker.GetSnapshot().RecoveryCount, "外部恢复不计为自动重连")
    End Sub

    Friend Sub RegisterAll()
        RunTest("命令模式隔离", AddressOf Test_ConflictingModes)
        RunTest("验收密文分块", AddressOf Test_CipherBlocks)
        RunTest("人工处理与恢复标记", AddressOf Test_BlockedSnapshot)
        RunTest("多出口选择和切网", AddressOf Test_Selection)
        RunTest("会话证据校验", AddressOf Test_Session)
        RunTest("实际监控线程取消", AddressOf Test_Loop)
        RunTest("手动断开后保持暂停", AddressOf Test_ManualLogout)
        RunTest("离线开启与会话复核", AddressOf Test_EnableWhileOffline)
        RunTest("探测中退出", AddressOf Test_ProbeAndStop)
        RunTest("登出覆盖旧登录", AddressOf Test_SupersedeLogin)
        RunTest("外网和认证独立", AddressOf Test_ProbeIndependence)
        RunTest("重试时序及关闭", AddressOf Test_Backoff)
        RunTest("拒绝分类与恢复", AddressOf Test_ManualFailures)
        RunTest("放行超时退避", AddressOf Test_DeferredConfirmation)
        RunTest("加密条件", AddressOf Test_NoPlaintext)
        RunTest("异常重定向", AddressOf Test_Redirect)
        RunTest("配置锁定", AddressOf Test_Locked)
        RunTest("禁止异常覆盖与只读迁移", AddressOf Test_ProtectedConfig)
        RunTest("缺键和原密文", AddressOf Test_Settings)
        RunTest("任务 XML 状态", AddressOf Test_StartupXml)
        RunTest("可选验收阶段", AddressOf Test_Stages)
        RunTest("日志并发与脱敏", AddressOf Test_Logs)
    End Sub
End Module
