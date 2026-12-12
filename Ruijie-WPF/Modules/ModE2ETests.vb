Imports Microsoft.VisualBasic
' 旧入口沿用原退出码，并复用有恢复保护的验收流程。
Public Module ModE2ETests

#Region "退出码"

    Public Const ExitSuccess As Integer = 0
    Public Const ExitFailed As Integer = 1
    Public Const ExitBlocked As Integer = 2

#End Region

#Region "输出小工具"


    Private Function Found(Value As Boolean) As String
        Return If(Value, "FOUND", "NOT FOUND")
    End Function

    Private Function OkFail(Value As Boolean) As String
        Return If(Value, "OK", "FAIL")
    End Function

#End Region

#Region "主流程"

    ''' <summary>
    ''' 执行一次真实端到端认证测试。
    ''' </summary>
    ''' <param name="BindAddress">需要绕过 VPN/TUN 时绑定的本机地址；普通情况留空。</param>
    ''' <param name="WithReconnect">是否包含自动重连实测（会真的制造一次断线）。</param>
    Public Function Run(Optional BindAddress As String = "",
                        Optional WithReconnect As Boolean = True,
                        Optional Timeout As Integer = 15) As Integer
        Dim Code = ModAcceptTests.Run(BindAddress, Timeout, WithReconnect AndAlso
            ModConfig.LoadAppConfigFrom(GetConfigPath(), ReadOnlyMode:=True).[Function].AutoReconnect)
        Return If(Code = ModAcceptTests.ExitNeedValidCode, ExitFailed, Code)
    End Function

#End Region

#Region "只读诊断（--diagnose）"

    ''' <summary>
    ''' 只读运行时诊断：配置 / 路由 / 探测 / 门户 / 分类。
    ''' **绝不**执行 Logout、Login 或开启 NetworkMonitor，因此不会改变网络状态。
    ''' 退出码与 E2E 一致：0 正常 / 1 有失败 / 2 配置未就绪。
    ''' </summary>
    Public Function RunDiagnose(Optional BindAddress As String = "",
                                Optional Timeout As Integer = 10) As Integer
        Console.WriteLine("=== Runtime Diagnose ===" & vbCrLf)

        Dim Problems As Integer = 0

        ' ---------- 配置 ----------
        Dim Cfg As AppConfig = Nothing
        Try
            Cfg = ModConfig.LoadAppConfigFrom(GetConfigPath(), ReadOnlyMode:=True)
        Catch ex As Exception
            Console.WriteLine("Config            : FAIL (" & ex.Message & ")")
            Console.WriteLine()
            Console.WriteLine("=== Diagnose BLOCKED (exit 2) ===")
            Return ExitBlocked
        End Try

        Console.WriteLine("Config            : OK (v" & Cfg.Version & ")")
        Console.WriteLine("User              : " & If(String.IsNullOrEmpty(Cfg.User.UserId), "missing", "configured"))
        Console.WriteLine("Password          : " & If(String.IsNullOrEmpty(Cfg.User.Password), "missing", "configured"))
        Console.WriteLine("Operator          : " & ModConfig.GetOperatorToken(Cfg.User.[Operator]))
        Console.WriteLine("AutoReconnect     : " & Cfg.[Function].AutoReconnect.ToString().ToLower() &
                          " (间隔 " & Cfg.[Function].ReconnectInterval & "s)")
        Console.WriteLine()

        If Not String.IsNullOrEmpty(Cfg.NotReadyReason) Then
            Console.WriteLine("Ready             : NO —— " & Cfg.NotReadyReason)
            Console.WriteLine()
            Console.WriteLine("=== Diagnose BLOCKED (exit 2) ===")
            Return ExitBlocked
        End If

        ' ---------- 绑定与路由 ----------
        ' 未显式指定时，报告自动解析的结果 —— 这正是 GUI「连接」实际会用的地址
        Dim Resolution As ModNetwork.BindResolution = ModNetwork.ResolveBindAddressInfo(ModConfig.SchoolServer)
        Dim Explicit As Boolean = Not String.IsNullOrEmpty(BindAddress)
        Dim Sample = New CampusTransport(BindAddress).Probe()
        Dim EffectiveBind = Sample.Address

        Console.WriteLine("BindAddress       : " & If(String.IsNullOrEmpty(EffectiveBind), "(未找到可用出口)", EffectiveBind))
        Dim Selected = Resolution.All.FirstOrDefault(Function(C) C.Address = EffectiveBind)
        Console.WriteLine("Source            : " & If(Explicit, "命令行指定", If(Selected?.InterfaceName, "未解析出可用出口")))
        Console.WriteLine("Campus            : " & Sample.Description)
        If Not Sample.Session AndAlso Not Sample.NeedsLogin Then Problems += 1
        Console.WriteLine("Candidates        : " & Resolution.Candidates & "（可用 " & Resolution.UsableCandidates & "）")
        If Not String.IsNullOrEmpty(Resolution.Note) Then
            Console.WriteLine("ResolveNote       : " & Resolution.Note)
        End If
        Console.WriteLine("Selected          : " & If(String.IsNullOrEmpty(EffectiveBind), "FAIL", "PASS"))

        ' 逐条列出候选，让「为什么没选它」一目了然
        For Each C In Resolution.All
            Console.WriteLine("    " & C.Address.PadRight(16) & " " & C.InterfaceName.PadRight(14) & " " &
                              If(C.Usable, "可用", "排除：" & C.ExcludedReason))
        Next

        Console.WriteLine("Routing           : " & DescribeBinding(EffectiveBind, Problems))
        If String.IsNullOrEmpty(EffectiveBind) Then Problems += 1
        Console.WriteLine("ProbeUrl          : " & ModPortalDiscover.DefaultProbeUrl)
        Console.WriteLine("Server            : " & ModConfig.SchoolServer)
        Console.WriteLine()

        ' ---------- 门户 TCP ----------
        If EffectiveBind = "" Then Return ExitFailed
        Dim PortalTcp As Boolean = Sample.Portal
        Console.WriteLine("Portal Server     : " & If(PortalTcp, "Reachable", "UNREACHABLE"))
        If Not PortalTcp Then Problems += 1
        Console.WriteLine()

        ' ---------- 探测 ----------
        Dim Probe As ModPortalDiscover.PortalDiscoveryResult =
            ModPortalDiscover.DiscoverRedirect(ModPortalDiscover.DefaultProbeUrl, Timeout, EffectiveBind)
        Dim ProbeFailed As Boolean = Not Probe.IsSuccess
        Console.WriteLine("Probe             : " & If(ProbeFailed, "FAILED", "OK"))
        Console.WriteLine("Probe Result      : " & Probe.Status.ToString())
        Console.WriteLine("Probe Message     : " & Probe.Message)
        If ProbeFailed Then Problems += 1
        Console.WriteLine()

        ' ---------- 完整发现 ----------
        Dim Discovery As ModPortalDiscover.PortalDiscoveryResult = Nothing
        Try
            Discovery = ModPortalDiscover.Discover(ModPortalDiscover.DefaultProbeUrl,
                                                   ModConfig.SchoolServer, Timeout, EffectiveBind, OnlyBound:=True)
        Catch ex As ModPortalDiscover.PortalDiscoveryException
            Console.WriteLine("Discovery         : FAIL (" & ex.Status.ToString() & "：" & ex.Message & ")")
            Console.WriteLine()
            Console.WriteLine("=== Diagnose FAIL (exit 1) ===")
            Return ExitFailed
        End Try

        Dim DiscoveryOk As Boolean = Discovery.IsSuccess

        ' AlreadyOnline 表示「当前已经联网」，此时门户参数本来就不需要取，
        ' 缺失不是失败。必须与真正的 FAIL 区分开，否则正常状态会被打印成一串 FAIL。
        Dim NeedPortalParams As Boolean =
            (Discovery.Status <> ModPortalDiscover.PortalDiscoveryStatus.AlreadyOnline)
        Const NotNeeded As String = "n/a (已联网，无需门户参数)"

        Console.WriteLine("Discovery         : " & OkFail(DiscoveryOk) & " (" & Discovery.Status.ToString() & ")")
        Console.WriteLine("QueryString       : " &
                          If(NeedPortalParams,
                             Found(Discovery.Redirect IsNot Nothing AndAlso Discovery.Redirect.QueryString.Length > 0),
                             NotNeeded))
        Console.WriteLine("MAC               : " &
                          If(NeedPortalParams,
                             Found(Discovery.Redirect IsNot Nothing AndAlso Not String.IsNullOrEmpty(Discovery.Redirect.Mac)),
                             NotNeeded))
        Console.WriteLine("PageInfo          : " &
                          If(NeedPortalParams, OkFail(Discovery.PageInfo IsNot Nothing), NotNeeded))
        Console.WriteLine("PublicKey         : " &
                          If(NeedPortalParams,
                             OkFail(Discovery.PageInfo IsNot Nothing AndAlso
                                    Discovery.PageInfo.PublicKeyModulus.Length > 0),
                             NotNeeded))
        Console.WriteLine("Services          : " &
                          If(NeedPortalParams,
                             OkFail(Discovery.Services IsNot Nothing AndAlso
                                    Discovery.Services.Items.Count > 0),
                             NotNeeded))
        Console.WriteLine("Message           : " & Discovery.Message)
        If Not DiscoveryOk Then Problems += 1
        Console.WriteLine()

        ' ---------- 结论 ----------
        If Problems = 0 Then
            Console.WriteLine("=== Diagnose PASS (exit 0) ===")
            Return ExitSuccess
        End If
        Console.WriteLine("=== Diagnose FAIL (exit 1)，共 " & Problems & " 项异常 ===")
        Return ExitFailed
    End Function

    ''' <summary>描述当前绑定是否指向真实网卡；未指定时提示可能被 VPN/TUN 接管。</summary>
    Private Function DescribeBinding(BindAddress As String, ByRef Problems As Integer) As String
        If String.IsNullOrEmpty(BindAddress) Then
            Return "Default route（若装有 VPN/TUN，校园网请求可能被接管）"
        End If

        Dim FoundLocal As Boolean = False
        Try
            For Each Nic In Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                If Nic.OperationalStatus <> Net.NetworkInformation.OperationalStatus.Up Then Continue For
                For Each Addr In Nic.GetIPProperties().UnicastAddresses
                    If Addr.Address.AddressFamily = Net.Sockets.AddressFamily.InterNetwork AndAlso
                       Addr.Address.ToString() = BindAddress.Trim() Then
                        FoundLocal = True
                        Return "Bound to " & Nic.Name & " (" & BindAddress & ")"
                    End If
                Next
            Next
        Catch
        End Try

        If Not FoundLocal Then
            Problems += 1
            Return "BindAddress 不是本机在用地址，已停止此出口的探测。"
        End If
        Return BindAddress
    End Function

#End Region

End Module