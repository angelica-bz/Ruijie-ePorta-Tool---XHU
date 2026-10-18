Imports System.IO
Imports System.Diagnostics
Imports System.Text
Imports System.Runtime.InteropServices
Imports Microsoft.VisualBasic

''' <summary>
''' 启动身份日志 + GUI 越界检测。
'''
''' 为什么需要它：
'''     曾出现「任务计划以 --background 启动，但进程里存在完整主窗口、
'''     D3D 已加载、Private 147 MB」的现象，而应用日志中没有任何激活记录。
'''     当时的排查是在几分钟后回头查进程，PID 早已变化，证据链断了。
'''     所以要**在启动的第一时间**把身份写死到日志里，并在任何创建主窗口的
'''     位置留下带调用栈的记录 —— 否则下一次仍然只能靠猜。
'''
''' 本模块只做记录，不参与任何业务判定，也不改变启动行为。
''' 注意：绝不记录密码或配置内容。
''' </summary>
Public Module ModStartupIdentity

    Private _Logged As Boolean = False

    ''' <summary>是否存在尚未被消费的合法 GUI 激活请求（见 MarkUiActivation）。</summary>
    Private _UiActivationRequested As Boolean = False

    ''' <summary>本进程是否**曾经**发生过合法 GUI 激活；一旦为 True 直到进程结束。</summary>
    Private _UiActivationEverOccurred As Boolean = False

    ''' <summary>最近一次 GUI 激活的来源标注。</summary>
    Private _UiActivationCaller As String = ""

    ''' <summary>累计判定的 GUI 越界次数。</summary>
    Private _ViolationCount As Integer = 0

    ''' <summary>进程级启动身份的日志前缀，便于事后 grep。</summary>
    Public Const Prefix As String = "[StartupIdentity]"

    ''' <summary>后台模式下创建了主窗口时使用的标记。</summary>
    Public Const ViolationPrefix As String = "[StartupViolation]"

#Region "早期身份记录"

    ''' <summary>
    ''' 在启动的最早可执行位置调用一次，记录进程身份与命令行。
    ''' 写入每日日志（TraceLifecycle），因此重启后可直接复查。
    ''' </summary>
    Public Sub LogOnce()
        If _Logged Then Return
        _Logged = True

        Try
            Dim Args As String() = Environment.GetCommandLineArgs()
            ' 第 0 项是 exe 自身路径，其余才是参数
            Dim Passed As New List(Of String)
            For I As Integer = 1 To Args.Length - 1
                Passed.Add(Args(I))
            Next

            Dim HasBg As Boolean = False
            For Each A In Passed
                If String.Equals(A, "--background", StringComparison.Ordinal) Then HasBg = True
            Next

            Dim Sb As New StringBuilder()
            Sb.AppendLine(Prefix)
            Sb.AppendLine("  PID            = " & Process.GetCurrentProcess().Id.ToString())
            Sb.AppendLine("  Executable     = " & PathExe)
            Sb.AppendLine("  Arguments      = " & If(Passed.Count = 0, "(none)", String.Join(" ", Passed.ToArray())))
            Sb.AppendLine("  HasBackgroundArgument = " & HasBg.ToString())
            Sb.AppendLine("  SessionId      = " & Process.GetCurrentProcess().SessionId.ToString())
            Sb.AppendLine("  User           = " & SafeUserName())
            Sb.AppendLine("  Parent         = " & DescribeParent())
            Sb.AppendLine("  StartedAt      = " & SafeStartTime())
            Sb.AppendLine("  IsElevated     = " & SafeElevated().ToString())

            TraceLifecycle(Sb.ToString())
        Catch ex As Exception
            Log(ex, "[StartupIdentity] 记录启动身份失败")
        End Try
    End Sub

    Private Function SafeUserName() As String
        Try
            Return System.Security.Principal.WindowsIdentity.GetCurrent().Name
        Catch
            Return Environment.UserName
        End Try
    End Function

    Private Function SafeStartTime() As String
        Try
            Return Process.GetCurrentProcess().StartTime.ToString("yyyy-MM-dd HH:mm:ss.fff")
        Catch
            Return "(unavailable)"
        End Try
    End Function

    Private Function SafeElevated() As Boolean
        Try
            Return New System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(
                System.Security.Principal.WindowsBuiltInRole.Administrator)
        Catch
            Return False
        End Try
    End Function

    ''' <summary>
    ''' 描述父进程。任务计划启动时父进程应为 svchost.exe（Task Scheduler 服务），
    ''' 手动启动时通常是 explorer.exe 或某个终端 —— 据此可判断启动来源。
    '''
    ''' 实现说明：本项目**零外部依赖**（不引用 System.Management），
    ''' 因此用 NtQueryInformationProcess 取父 PID，再按 PID 找进程名。
    ''' </summary>
    Private Declare Function NtQueryInformationProcess Lib "ntdll.dll" (
        ProcessHandle As IntPtr, ProcessInformationClass As Integer,
        ByRef ProcessInformation As PROCESS_BASIC_INFORMATION,
        ProcessInformationLength As Integer, ByRef ReturnLength As Integer) As Integer

    Private Structure PROCESS_BASIC_INFORMATION
        Public Reserved1 As IntPtr
        Public PebBaseAddress As IntPtr
        Public Reserved2_0 As IntPtr
        Public Reserved2_1 As IntPtr
        Public UniqueProcessId As IntPtr
        Public InheritedFromUniqueProcessId As IntPtr
    End Structure

    Private Function DescribeParent() As String
        Try
            Dim Me_ As Process = Process.GetCurrentProcess()
            Dim Info As PROCESS_BASIC_INFORMATION
            Dim Ret As Integer
            Dim Rc As Integer = NtQueryInformationProcess(Me_.Handle, 0, Info, Marshal.SizeOf(Info), Ret)
            If Rc <> 0 Then Return "(unknown)"
            Dim Ppid As Integer = Info.InheritedFromUniqueProcessId.ToInt32()
            If Ppid <= 0 Then Return "(unknown)"
            Try
                Using Par As Process = Process.GetProcessById(Ppid)
                    Return Ppid.ToString() & " / " & Par.ProcessName & ".exe"
                End Using
            Catch
                Return Ppid.ToString() & " / (exited)"
            End Try
        Catch
        End Try
        Return "(unknown)"
    End Function

#End Region

#Region "GUI 越界检测"

    ''' <summary>
    ''' 是否存在**尚未被消费**的合法 GUI 激活请求。
    ''' 一次性令牌：只回答「当前这次窗口创建有没有授权」，创建后即被消费。
    ''' 生产路径不直接读它（LogMainWindowCreation 内部自行判定），
    ''' 只有自检需要观察令牌的消费时机，故为 Friend。
    ''' </summary>
    Friend ReadOnly Property UiActivationRequested As Boolean
        Get
            Return _UiActivationRequested
        End Get
    End Property

    ''' <summary>
    ''' 本进程是否**曾经**发生过合法 GUI 激活（一旦 True 就保持到进程结束）。
    '''
    ''' 与 <see cref="UiActivationRequested"/> 的区别：令牌会被消费，而本状态不会。
    ''' 生命周期级诊断（如后台形态快照）问的是「这个后台进程后来被用户打开过吗」，
    ''' 用一次性令牌回答就会误报 —— 窗口创建时令牌已被消费，快照再看到 FormMain
    ''' 就会把一个用户合法打开的后台实例判成 GUI 越界（实测踩过）。
    ''' </summary>
    Public ReadOnly Property UiActivationEverOccurred As Boolean
        Get
            Return _UiActivationEverOccurred
        End Get
    End Property

    ''' <summary>最近一次 GUI 激活的来源标注；未被消费时读取。</summary>
    Public ReadOnly Property UiActivationCaller As String
        Get
            Return _UiActivationCaller
        End Get
    End Property

    ''' <summary>
    ''' 本次进程生命周期内累计判定的 GUI 越界次数（供自检断言）。
    ''' </summary>
    Public ReadOnly Property ViolationCount As Integer
        Get
            Return _ViolationCount
        End Get
    End Property

    ''' <summary>
    ''' 标记「收到了一次合法的 GUI 激活请求」。
    ''' 由 ModHost.ShowMain()（托盘左键 / 托盘菜单 / 第二实例激活的唯一出口）在最前面调用。
    '''
    ''' 语义：--background 只描述**启动方式** —— 后台进程在启动阶段不应创建 FormMain，
    ''' 但用户之后主动打开界面是正常行为。因此窗口创建时是否越界，必须看
    ''' 「此刻是否存在合法的激活请求」，而不是单看 BackgroundMode 这个启动标记。
    '''
    ''' 同时置位 <see cref="UiActivationEverOccurred"/>：令牌会被消费，
    ''' 但「这个进程被用户打开过」这个事实必须留到进程结束，供生命周期级诊断使用。
    ''' </summary>
    Public Sub MarkUiActivation(Caller As String)
        _UiActivationCaller = If(String.IsNullOrEmpty(Caller), "(未标注的 GUI 激活)", Caller)
        _UiActivationRequested = True
        _UiActivationEverOccurred = True
    End Sub

    ''' <summary>
    ''' 主窗口创建时调用。记录是谁、在什么模式下创建的。
    '''
    ''' 越界判定（BackgroundMode=True 时才有意义）：
    '''     有合法 GUI 激活请求 —— 正常（用户主动打开界面），**不产生** StartupViolation；
    '''     没有该请求 —— 后台进程凭空长出窗口，是缺陷，输出 StartupViolation 与调用栈。
    ''' 激活请求是**一次性**的：被消费后清空，保证「一次激活对应一次创建」。
    ''' </summary>
    Public Sub LogMainWindowCreation(BackgroundMode As Boolean, Caller As String)
        Try
            Dim Requested As Boolean = _UiActivationRequested
            Dim CallerText As String = If(Requested, _UiActivationCaller, "(无合法激活请求)")
            Dim IsViolation As Boolean = BackgroundMode AndAlso Not Requested

            Dim Sb As New StringBuilder()
            Sb.AppendLine("[StartupMode] 创建主窗口")
            Sb.AppendLine("  StartupMode           = " & If(BackgroundMode, "Background", "Normal"))
            Sb.AppendLine("  HasBackgroundArgument = " & BackgroundMode.ToString())
            Sb.AppendLine("  FormMainCreated       = True")
            Sb.AppendLine("  Caller                = " & Caller)
            Sb.AppendLine("  UiActivationRequested = " & Requested.ToString())
            Sb.AppendLine("  UiActivationEverOccurred = " & _UiActivationEverOccurred.ToString())
            Sb.AppendLine("  UiActivationCaller    = " & CallerText)
            Sb.AppendLine("  PID                   = " & Process.GetCurrentProcess().Id.ToString())

            If IsViolation Then
                Sb.AppendLine(ViolationPrefix)
                Sb.AppendLine("  StartupMode           = Background")
                Sb.AppendLine("  FormMainCreated       = True")
                Sb.AppendLine("  UiActivationRequested = False")
                Sb.AppendLine("  UiActivationEverOccurred = False")
                Sb.AppendLine("  Note                  = 后台进程在**没有合法 GUI 激活请求**的情况下创建了主窗口；" &
                                      "请核对下方调用栈确认来源")
                Sb.AppendLine("  StackTrace            =")
                For Each Line In FilteredStack()
                    Sb.AppendLine("    " & Line)
                Next
            End If

            ' 走到这里这一次激活请求就已经被消费掉了（无论正常还是越界）
            _UiActivationRequested = False
            _UiActivationCaller = ""
            If IsViolation Then _ViolationCount += 1

            TraceLifecycle(Sb.ToString())
        Catch ex As Exception
            Log(ex, "[StartupIdentity] 记录主窗口创建失败")
        End Try
    End Sub

    ''' <summary>
    ''' 自检专用：清空激活状态与累计越界计数。
    ''' 只被 --ui-test 的启动诊断调用 —— 不重置就无法把多轮场景的计数分开。
    ''' 因此是 Friend 而非 Public：不进入生产 API 表面。
    ''' </summary>
    Friend Sub ResetDiagnostics()
        _UiActivationRequested = False
        _UiActivationEverOccurred = False
        _UiActivationCaller = ""
        _ViolationCount = 0
    End Sub

    ''' <summary>
    ''' 后台形态快照是否应判为 GUI 越界（生命周期级判定）。
    '''
    ''' 判据：进程是后台启动的、现在确实有主窗口，而且**整个生命周期内从未发生过
    ''' 合法 GUI 激活** —— 三者同时成立才说明窗口是自己长出来的。
    '''
    ''' 为什么这里用 <see cref="UiActivationEverOccurred"/> 而不是一次性令牌：
    ''' 用户点托盘打开界面后，令牌在创建窗口时就被消费掉了；快照在 45 秒后才跑，
    ''' 此时再拿令牌判断，会把一个用户合法打开的后台实例报成越界。
    ''' </summary>
    Public Function ShouldReportBackgroundGuiViolation(BackgroundMode As Boolean,
                                                       FormMainCreated As Boolean) As Boolean
        Return BackgroundMode AndAlso FormMainCreated AndAlso Not _UiActivationEverOccurred
    End Function

    ''' <summary>只保留本程序自身的帧，去掉冗长的框架栈。</summary>
    Private Function FilteredStack() As String()
        Dim Out As New List(Of String)
        Try
            Dim Raw As String() = Environment.StackTrace.Split(New String() {vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries)
            For Each L In Raw
                Dim T As String = L.Trim()
                If T.IndexOf("Ruijie", StringComparison.OrdinalIgnoreCase) >= 0 Then
                    Out.Add(T)
                End If
                If Out.Count >= 12 Then
                    Exit For
                End If
            Next
        Catch
        End Try
        If Out.Count = 0 Then Out.Add("(无法获取调用栈)")
        Return Out.ToArray()
    End Function

#End Region

End Module
