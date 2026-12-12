Imports System.Windows.Threading
Imports System.Windows.Media
Imports Microsoft.VisualBasic

Public Class PageStatus

    Private Cfg As Dictionary(Of String, Object)
    Private Monitor As NetworkMonitor
    Private LogLineCount As Integer = 0
    Private NotifiedConnection As Boolean = False

    Private Sub Page_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        Cfg = SharedCfg

        Dim Interval As Integer = GetDictInt(GetFunctionDict(Cfg), ConfigKeys.ReconnectInterval, 5)
        If Interval < 1 Then Interval = 1
        If Interval > 99 Then Interval = 99
        TxtInterval.Text = Interval.ToString()
        LabInterval.Text = Interval & " 秒"

        ChkAutoReconnect.Checked = GetDictBool(GetFunctionDict(Cfg), ConfigKeys.AutoReconnect, False)

        If Not Application.SelfTest Then RefreshStartup()
        StartMonitor()
    End Sub

    ''' <summary>
    ''' 页面被卸载：真正解除订阅。
    ''' 若只清标志不 RemoveHandler，本页会被应用级的 NetworkMonitor 长期持有，
    ''' 且重新加载后会**重复订阅**（日志与状态刷新成倍触发）。
    ''' </summary>
    Private Sub Page_Unloaded(sender As Object, e As RoutedEventArgs) Handles Me.Unloaded
        DetachMonitorHandlers()
        Monitor = Nothing
    End Sub

#Region "监控"

    ''' <summary>
    ''' 记录当前实际订阅的监控实例。
    ''' RemoveHandler 必须拿到**同一个** Monitor 对象，因此不能只依赖字段 Monitor
    ''' （它在 StopMonitor 里会被清空）；也不记录委托本身 ——
    ''' 每次 AddHandler 传的都是新 Lambda，委托不相等，无法据此解除。
    ''' 改为用具名方法订阅，这样 Add/Remove 成对、可重复、不累积。
    ''' </summary>
    Private _SubscribedMonitor As NetworkMonitor

    Private Sub StartMonitor()
        Dim MainWin = TryCast(Application.Current?.MainWindow, FormMain)
        If MainWin IsNot Nothing Then
            Monitor = MainWin.BgMonitor
            NotifiedConnection = MainWin.BgNotified
        End If
        If Monitor Is Nothing Then Return

        ' 幂等：已经订阅过同一个实例就不再重复订阅
        If _SubscribedMonitor Is Monitor Then Return

        ' 换了监控实例（或首次）先解除旧订阅，避免旧实例继续回调本页
        DetachMonitorHandlers()

        _SubscribedMonitor = Monitor
        AddHandler Monitor.Changed, AddressOf OnMonitorChanged
        RenderSnapshot()
    End Sub

    Private _LastLogId As Long
    Private _RefreshQueued As Integer

    Private Sub DetachMonitorHandlers()
        If _SubscribedMonitor Is Nothing Then Return
        RemoveHandler _SubscribedMonitor.Changed, AddressOf OnMonitorChanged
        _SubscribedMonitor = Nothing
    End Sub

#End Region

#Region "状态快照"

    Private Sub OnMonitorChanged()
        If Interlocked.Exchange(_RefreshQueued, 1) = 0 Then
            Dispatcher.InvokeAsync(Sub()
                                       Interlocked.Exchange(_RefreshQueued, 0)
                                       RenderSnapshot()
                                   End Sub)
        End If
    End Sub

    Private Sub RenderSnapshot()
        If _SubscribedMonitor Is Nothing Then Return
        Dim Snap = _SubscribedMonitor.GetSnapshot()
        UpdateStatus(Snap.Connected)
        LabStatus.Text = Snap.Status
        If Not Snap.Connected AndAlso (Not Snap.SchoolReachable.HasValue OrElse Snap.Busy OrElse
            Snap.Status.Contains("未确认") OrElse Snap.Status.Contains("等待")) Then
            ShapeStatusDot.Fill = Brushes.DarkOrange
        End If
        If Snap.SchoolReachable.HasValue Then UpdateSchoolStatus(Snap.SchoolReachable.Value)
        LabInternet.Text = If(Not Snap.Internet.HasValue, "未知", If(Snap.Internet.Value, "可达", "未确认"))
        BtnConnect.IsEnabled = Not Snap.Busy
        BtnDisconnect.IsEnabled = True
        Dim Unseen = CInt(Math.Min(Snap.Logs.Length, Math.Max(0L, Snap.LogId - _LastLogId)))
        For Each Msg In Snap.Logs.Skip(Snap.Logs.Length - Unseen)
            AppendLog(Msg, False)
        Next
        _LastLogId = Snap.LogId
    End Sub

    Friend ReadOnly Property MonitorHandlerCount As Integer
        Get
            Return If(_SubscribedMonitor Is Nothing, 0, _SubscribedMonitor.SubscriberCount)
        End Get
    End Property

    ''' <summary>
    ''' 自检：强制「解除订阅 → 重新订阅」若干轮，验证订阅数不累积。
    ''' 只被 --ui-test 调用。刻意直接调用成对方法，而不是依赖 Unloaded 事件 ——
    ''' WPF 中把 Frame.Content 置空并不保证同步触发 Unloaded，用它做断言不可靠。
    ''' </summary>
    Public Function SelfTestSubscriptionCycle(Rounds As Integer) As String
        Dim Sb As New Text.StringBuilder()
        For R = 1 To Rounds
            DetachMonitorHandlers()
            Dim AfterDetach As Integer = MonitorHandlerCount
            StartMonitor()
            Dim AfterAttach As Integer = MonitorHandlerCount
            Dim Ok As Boolean = (AfterDetach = 0 AndAlso AfterAttach = 1)
            Sb.AppendLine("  第 " & R & " 轮  解除后=" & AfterDetach & "  重新订阅后=" & AfterAttach &
                          If(Ok, "   OK", "   <<< 异常"))
        Next
        Return Sb.ToString()
    End Function

    ''' <summary>
    ''' 自检：日志滚动区域的四项行为 ——
    '''   ① 新日志到来时（处于底部）自动跟随最新；
    '''   ② 用户翻到历史位置后，新日志不抢走阅读位置；
    '''   ③ 重新到底部后恢复自动跟随；
    '''   ④ 鼠标位于日志区域时滚轮能上下滚动。
    ''' 只被 --ui-test 调用。②刻意**显式先离开底部**，
    ''' 否则该断言会依赖它自己前面的执行历史，不再成立。
    ''' </summary>
    Private Function SendWheel(Delta As Integer) As Boolean
        Dim Args As New MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, Delta) With {
            .RoutedEvent = Mouse.PreviewMouseWheelEvent}
        LabLog.RaiseEvent(Args)
        Return Args.Handled
    End Function

    Friend Function SelfTestLogScroll() As String
        Dim Sb As New Text.StringBuilder()
        Dim Q As New Queue(Of Action)()
        _SelfTestLogFailures = 0

        ' 每个场景 = 「动作…动作，断言」。断言也作为一个排队项执行，
        ' 而每一步之间都会把队列跑到静默（见 RunQueuedSteps），
        ' 因此断言时布局与自动跟随回调都已经结算完毕。
        ' 关键点：连「滚到底」也要排队执行 —— 在 Dispatcher 回调里同步滚动不可靠。
        Dim Check As Action(Of Boolean, String) =
            Sub(Ok As Boolean, Line As String)
                Sb.AppendLine(Line & If(Ok, "   OK", "   <<< 异常"))
                If Not Ok Then _SelfTestLogFailures += 1
            End Sub

        ' ① 底部跟随：先滚到底，再喂日志，视图应停在新内容的末尾
        Q.Enqueue(Sub() _LogFollowTail = True)
        Q.Enqueue(Sub() ScrollLogToBottom())
        Q.Enqueue(Sub() BuildLogScenario(24))
        Q.Enqueue(Sub()
                      Dim Dist = ScrollLog.ScrollableHeight - ScrollLog.VerticalOffset
                      Check(_LogFollowTail AndAlso ScrollLog.ScrollableHeight > 0 AndAlso Dist <= LogBottomTolerance,
                            "  [1] 新日志自动跟随      跟随=" & _LogFollowTail & " 距底=" & Math.Round(Dist, 1) &
                            "   " & LogStateForTest)
                  End Sub)

        ' ② 用户滚到历史位置：新日志不得抢走阅读位置
        Q.Enqueue(Sub() SetLogOffsetForTest(0))
        Q.Enqueue(Sub() BuildLogScenario(6))
        Q.Enqueue(Sub()
                      Check((Not _LogFollowTail) AndAlso ScrollLog.VerticalOffset <= LogBottomTolerance,
                            "  [2] 历史位置不被抢走    跟随=" & _LogFollowTail &
                            " 偏移=" & Math.Round(ScrollLog.VerticalOffset, 1) & "   " & LogStateForTest)
                  End Sub)

        ' ③ 重新到底部：恢复自动跟随，新日志继续贴底
        Q.Enqueue(Sub() ScrollLogToBottom())
        Q.Enqueue(Sub() BuildLogScenario(6))
        Q.Enqueue(Sub()
                      Dim Dist = ScrollLog.ScrollableHeight - ScrollLog.VerticalOffset
                      Check(_LogFollowTail AndAlso Dist <= LogBottomTolerance,
                            "  [3] 重新到底部恢复跟随  跟随=" & _LogFollowTail & " 距底=" & Math.Round(Dist, 1) &
                            "   " & LogStateForTest)
                  End Sub)

        ' ④ 滚轮：位于日志区域时向上能看更早、向下能看更新
        ' 起点必须在**中段**：从底部再往上滚会被上限夹成原地不动（实测目标 512 > 上限 392）。
        ' 另外滚动是异步生效的（WPF 在下一轮布局落实偏移），所以每次都单独排一步、等结算后再读。
        Dim WheelMid As Double = 0
        Dim WheelUp As Double = 0
        Dim WheelDown As Double = 0
        Dim ConsumedUp As Boolean = False
        Dim ConsumedDown As Boolean = False
        Q.Enqueue(Sub() ScrollLogToBottom())
        Q.Enqueue(Sub() SetLogOffsetForTest(ScrollLog.ScrollableHeight / 2))
        Q.Enqueue(Sub() WheelMid = ScrollLog.VerticalOffset)                       ' 落定后再取起点
        Q.Enqueue(Sub() ConsumedUp = SendWheel(120))    ' 反向 = 向上（更早）
        Q.Enqueue(Sub() WheelUp = ScrollLog.VerticalOffset)
        Q.Enqueue(Sub() WheelUp = ScrollLog.VerticalOffset)                        ' 再等一轮，确保落定
        Q.Enqueue(Sub() ConsumedDown = SendWheel(-120))   ' 正向 = 向下（更新）
        Q.Enqueue(Sub() WheelDown = ScrollLog.VerticalOffset)
        Q.Enqueue(Sub() WheelDown = ScrollLog.VerticalOffset)
        Q.Enqueue(Sub()
                      Check(ConsumedUp AndAlso ConsumedDown AndAlso
                            WheelUp < WheelMid AndAlso WheelDown > WheelUp AndAlso (Not _LogFollowTail),
                            "  [4] 区域滚轮上下滚动    上滚=" & Math.Round(WheelMid - WheelUp, 1) &
                            "px 下滚=" & Math.Round(WheelDown - WheelUp, 1) &
                            "px 跟随已解除=" & (Not _LogFollowTail) &
                            "   [起点=" & Math.Round(WheelMid, 1) & " 上限=" & Math.Round(ScrollLog.ScrollableHeight, 1) &
                            " 消费=" & ConsumedUp & "/" & ConsumedDown & "]")
                  End Sub)

        ' 收尾：恢复「跟随最新」，避免自检影响界面真实状态
        Q.Enqueue(Sub() ScrollLogToBottom())

        RunQueuedSteps(Q)
        Return Sb.ToString()
    End Function

    ''' <summary>
    ''' 按顺序执行排队的步骤，**每步一轮**：每步都延后到队列里跑（等价于用户操作发生在
    ''' 布局稳定之后），跑完把队列与布局榨干，再走下一步。
    ''' 为什么必须这样：在 Dispatcher 回调内部 WPF 会推迟布局，同步 UpdateLayout
    ''' 结算不掉；测量与操作挤在同一次回调里，量到的永远是旧 extent。
    ''' 另外滚动本身也是延后生效的（下一轮布局才落实偏移），所以断言必须排在
    ''' 「动作之后的下一轮」，不能与动作同轮。
    ''' 只被自检使用，不影响生产路径。
    ''' </summary>
    Private Sub RunQueuedSteps(Steps As Queue(Of Action))
        Dim D = Dispatcher
        If D Is Nothing Then Return
        Dim N As Integer = 0
        Dim Work As Action = Nothing
        Work = Sub()
                   If Steps.Count = 0 Then Return
                   N += 1
                   Steps.Dequeue()()
                   If Steps.Count = 0 Then Return
                   D.BeginInvoke(New Action(Sub() Work()), DispatcherPriority.ContextIdle)
               End Sub
        D.BeginInvoke(New Action(Sub() Work()), DispatcherPriority.ContextIdle)

        Dim Guard As Integer = 0
        Do
            DrainQueueForTest()
            Guard += 1
        Loop While Steps.Count > 0 AndAlso Guard < 60
        DrainQueueForTest()   ' 队列静默后再来一轮，拿最终稳定值
    End Sub

    ''' <summary>
    ''' 把 Dispatcher 队列跑到空为止（含日志布局与跟随回调），等价于一次 DoEvents。
    ''' ApplicationIdle 优先级的 DispatcherFrame 会一直跑到「没有 ApplicationIdle
    ''' 及更高优先级的待办」才返回 —— 比手写循环次数可靠。
    ''' </summary>
    Private Sub DrainQueueForTest()
        Dim D = Dispatcher
        If D Is Nothing Then Return
        For Pass = 1 To 4
            Dim Frame As New DispatcherFrame()
            D.BeginInvoke(New Action(Sub() Frame.Continue = False), DispatcherPriority.ApplicationIdle)
            Dispatcher.PushFrame(Frame)
            If ScrollLog IsNot Nothing Then ScrollLog.UpdateLayout()
        Next
    End Sub

    ''' <summary>强制把日志区布局结算到底（多跑几轮，吃掉布局→滚动引发的后续布局）。</summary>
    Private Sub PumpLayoutForTest()
        If ScrollLog Is Nothing Then Return
        For Pass = 1 To 3
            ScrollLog.UpdateLayout()
        Next
    End Sub

    Private _SelfTestLogFailures As Integer = 0

    ''' <summary>本页日志自检的失败项数（0–4）。</summary>
    Public ReadOnly Property SelfTestLogFailures As Integer
        Get
            Return _SelfTestLogFailures
        End Get
    End Property

    ''' <summary>自检用：造出足够长的日志内容（生产路径会在布局完成后自动贴底）。</summary>
    Private Sub BuildLogScenario(N As Integer)
        For I As Integer = 1 To N
            AppendLog("[" & GetTimeNow() & "] 自检日志 " & I & " —— 验证滚动跟随行为")
        Next
    End Sub

    ''' <summary>自检用：把日志区滚到指定偏移，模拟用户拖动滚动条离开底部。</summary>
    Private Sub SetLogOffsetForTest(Offset As Double)
        If ScrollLog Is Nothing Then Return
        ScrollLog.ScrollToVerticalOffset(Offset)
    End Sub

    ''' <summary>自检用：一行式滚动状态，便于把每个断言点的真实数值都打出来。</summary>
    Private ReadOnly Property LogStateForTest As String
        Get
            If ScrollLog Is Nothing Then Return "(ScrollLog 未加载)"
            Return "Off=" & Math.Round(ScrollLog.VerticalOffset, 1) &
                   "/Max=" & Math.Round(ScrollLog.ScrollableHeight, 1) &
                   "(Ext=" & Math.Round(ScrollLog.ExtentHeight, 1) &
                   " Vp=" & Math.Round(ScrollLog.ViewportHeight, 1) &
                   ") 跟随=" & _LogFollowTail
        End Get
    End Property

    ''' <summary>自检用：当前日志滚动状态的可读描述。</summary>
    Public ReadOnly Property LogScrollState As String
        Get
            If ScrollLog Is Nothing Then Return "(ScrollLog 未加载)"
            Return "Offset=" & Math.Round(ScrollLog.VerticalOffset, 1) &
                   " Extent=" & Math.Round(ScrollLog.ExtentHeight, 1) &
                   " Viewport=" & Math.Round(ScrollLog.ViewportHeight, 1) &
                   " Scrollable=" & Math.Round(ScrollLog.ScrollableHeight, 1) &
                   " 跟随最新=" & _LogFollowTail
        End Get
    End Property

#End Region

#Region "状态刷新"

    Private Sub UpdateStatus(connected As Boolean)
        If connected Then
            ShapeStatusDot.Fill = New SolidColorBrush(Color.FromRgb(&H4C, &HAF, &H50))
            LabStatus.Text = "已连接"
            If Application.IsBackgroundStart AndAlso Not NotifiedConnection Then
                NotifiedConnection = True
                Dim MainWin = TryCast(Application.Current?.MainWindow, FormMain)
                If MainWin IsNot Nothing Then
                    MainWin.ShowTrayNotification("连接成功", "网络已连接")
                End If
            End If
        Else
            ShapeStatusDot.Fill = New SolidColorBrush(Color.FromRgb(&HF4, &H43, &H36))
            LabStatus.Text = "未连接"
        End If
    End Sub

    Private Sub UpdateSchoolStatus(reachable As Boolean)
        LabSchoolStatus.Text = If(reachable, "可达", "不可达")
    End Sub

#End Region

#Region "按钮事件"

    Private Sub BtnConnect_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnConnect.Click
        Monitor?.RequestConnection(True)
    End Sub

    Private Sub BtnDisconnect_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnDisconnect.Click
        Monitor?.RequestConnection(False)
    End Sub

#End Region

#Region "设置"

    ''' <summary>
    ''' 「开机自启」开关。
    ''' 状态以**实际的自启动机制**为准（计划任务，或回退态下的旧 Run 键），
    ''' 不再只是读一个注册表值。
    ''' </summary>
    Private Async Sub RefreshStartup(Optional Requested As Boolean? = Nothing)
        ChkAutoStart.IsEnabled = False
        Try
            Dim Message = Await System.Threading.Tasks.Task.Run(
                Function() As String
                    If Not Requested.HasValue Then Return ""
                    If Not Requested.Value Then Return If(ModStartup.Disable(), "", "无法关闭开机自启。")
                    Select Case ModStartup.Enable()
                        Case EnableResult.FallbackToRun
                            Return "计划任务不可用，已使用注册表启动项。"
                        Case EnableResult.Failed
                            Return "无法设置开机自启，请检查系统权限。"
                    End Select
                    Return ""
                End Function)
            ChkAutoStart.Checked = Await System.Threading.Tasks.Task.Run(Function() ModStartup.IsAutoStartEnabled())
            If Message <> "" Then MessageBox.Show(Message, "开机自启")
        Catch ex As Exception
            AppendLog("无法获取开机自启状态。")
        Finally
            ChkAutoStart.IsEnabled = True
        End Try
    End Sub

    Private Sub ChkAutoStart_Change(sender As Object, user As Boolean) Handles ChkAutoStart.Change
        If user AndAlso Not Application.SelfTest Then RefreshStartup(ChkAutoStart.Checked)
    End Sub

    Private Sub SaveOptions(Enabled As Boolean, Seconds As Integer)
        Dim Settings = GetFunctionDict(Cfg)
        Try
            SaveSettings(GetConfigPath(), Enabled, Seconds)
            Settings(ConfigKeys.AutoReconnect) = Enabled
            Settings(ConfigKeys.ReconnectInterval) = Seconds
            Monitor?.Configure(Enabled, Seconds)
            AppendLog("[" & GetTimeNow() & "] 自动重连" & If(Enabled, "开启", "关闭") & "，检测间隔 " & Seconds & " 秒")
        Catch ex As Exception
            ChkAutoReconnect.Checked = GetDictBool(Settings, ConfigKeys.AutoReconnect, False)
            Seconds = GetDictInt(Settings, ConfigKeys.ReconnectInterval, 5)
            MessageBox.Show("无法保存设置，请检查文件权限和配置格式。", "保存失败")
        End Try
        LabInterval.Text = Seconds & " 秒"
        TxtInterval.Text = Seconds.ToString()
    End Sub

    Private Sub ChkAutoReconnect_Change(sender As Object, user As Boolean) Handles ChkAutoReconnect.Change
        If user AndAlso Not Application.SelfTest Then SaveOptions(ChkAutoReconnect.Checked, GetDictInt(GetFunctionDict(Cfg), ConfigKeys.ReconnectInterval, 5))
    End Sub

    Private Sub BtnApplyInterval_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnApplyInterval.Click
        If Application.SelfTest Then Return
        Dim Seconds As Integer
        If Not Integer.TryParse(TxtInterval.Text, Seconds) OrElse Seconds < 1 OrElse Seconds > 99 Then
            TxtInterval.Text = GetDictInt(GetFunctionDict(Cfg), ConfigKeys.ReconnectInterval, 5).ToString()
            MessageBox.Show("检测间隔必须为 1 到 99 之间的整数。", "提示")
            Return
        End If
        SaveOptions(ChkAutoReconnect.Checked, Seconds)
    End Sub

#End Region

#Region "日志"

    ''' <summary>
    ''' 日志区是否处于「跟随最新日志」状态。
    ''' True  = 贴近底部，新日志到来时自动滚到最新；
    ''' False = 用户手动往上翻了，保持其阅读位置，不抢滚动条。
    ''' 初值 True：首次加载快照时就该停在最后一条。
    ''' </summary>
    Private _LogFollowTail As Boolean = True

    ''' <summary>
    ''' 判定「是否贴近底部」的容差（逻辑像素）。
    ''' 不能要求精确等于 0：换行高度是小数、DPI 缩放也会带来零点几像素的误差，
    ''' 用 == 判断会让自动跟随时灵时不灵。
    ''' </summary>
    Private Const LogBottomTolerance As Double = 8.0

    ''' <summary>滚动条本身的位置变化（用户拖拽/点击箭头/滚轮由动画改偏移）都会走到这里。</summary>
    Private Sub ScrollLog_ScrollChanged(sender As Object, e As ScrollChangedEventArgs)
        ' 只认**纵向偏移**的变化。内容变长会让 ExtentHeight / ScrollableHeight 变化，
        ' 那些不是用户操作，不能据此改变跟随状态（否则新日志一到就自己停止跟随）。
        If e.VerticalChange = 0 AndAlso e.ExtentHeightChange = 0 Then Return

        ' 【关键】程序自己滚出来的偏移变化**不能**用来判断「用户是否离开了底部」。
        ' 自动贴底会产生一次 VerticalChange，此刻偏移往往还在半路（例如从旧位置滚向新底部），
        ' IsLogNearBottom() 会判成「用户往上翻了」，于是把跟随状态解除 ——
        ' 实测故障链：贴底 → VerticalChange=-223.5 → 跟随=False → 后续新日志不再跟随。
        ' 所以自动贴底期间挂起判定，只有用户的滚动（滚轮/拖滚动条）才能解除跟随。
        If _AutoScrolling Then Return

        If e.VerticalChange <> 0 Then
            _LogFollowTail = IsLogNearBottom()
        ElseIf _LogFollowTail AndAlso e.ExtentHeightChange <> 0 Then
            ' 跟随状态下内容变长：立刻贴底，避免「先跳到旧位置再滚下来」的抖动
            ScrollLogToBottom()
        End If
    End Sub

    ''' <summary>自动贴底进行中：此间产生的偏移变化不是用户操作，不参与跟随判定。</summary>
    Private _AutoScrolling As Boolean = False

    ''' <summary>带容差的「贴近底部」判断，基于控件真实滚动状态而非猜测。</summary>
    Private Function IsLogNearBottom() As Boolean
        If ScrollLog Is Nothing Then Return True
        Dim MaxOffset As Double = ScrollLog.ScrollableHeight
        If MaxOffset <= 0 Then Return True          ' 内容不足一屏：本来就到底了
        Return (MaxOffset - ScrollLog.VerticalOffset) <= LogBottomTolerance
    End Function

    ''' <summary>
    ''' 直接定位到最底部（同步版），并恢复自动跟随。
    ''' 【两个坑，都是实测踩出来的】
    '''  1. 必须先结算布局：文本刚变长时 ScrollableHeight 还是旧值，
    '''     ScrollToEnd()/ScrollToVerticalOffset 会被旧上限夹住，看起来「滚了等于没滚」。
    '''  2. 期间要置 _AutoScrolling：程序自己造成的偏移变化不能被当成
    '''     「用户离开了底部」，否则刚恢复的跟随会立刻又被解除。
    ''' </summary>
    Public Sub ScrollLogToBottom()
        _LogFollowTail = True
        If ScrollLog Is Nothing Then Return
        _AutoScrolling = True
        ScrollLog.AutoScrolling = True
        Try
            ScrollLog.UpdateLayout()
            ScrollLog.ScrollToEnd()
            ScrollLog.ScrollToVerticalOffset(ScrollLog.ScrollableHeight)
        Finally
            ScrollLog.AutoScrolling = False
            _AutoScrolling = False
        End Try
    End Sub

    ''' <summary>
    ''' 排队贴底：等本次布局跑完再滚到最新（供内容变化后使用）。
    ''' 走 Loaded 优先级 —— 它排在 Render（真正的布局阶段）之后，
    ''' 因此回调里读到的 ExtentHeight / ScrollableHeight 已经是新内容的。
    ''' </summary>
    Private Sub FollowLogToBottom()
        Dim D = Dispatcher
        If D Is Nothing Then Return
        D.BeginInvoke(New Action(
            Sub()
                If Not _LogFollowTail Then Return
                ScrollLogToBottom()
            End Sub), DispatcherPriority.Loaded)
    End Sub

    ''' <summary>
    ''' 把一次滚轮事件交给日志区。返回 True 表示日志区**消费**了这次滚动。
    ''' 不可滚动时返回 False 且不标记 Handled —— 让事件继续冒泡给整页滚动，
    ''' 否则日志内容不足一屏时滚轮会在日志区上「失灵」。
    '''
    ''' Animated=True 走控件的 300ms 补间（用户实际操作的手感）；
    ''' Animated=False 立即到位，供自检断言使用 —— 动画还没跑完就量偏移只会量到 0。
    ''' </summary>
    Public Function ScrollLogWithWheel(Delta As Double, Optional Animated As Boolean = True) As Boolean
        If ScrollLog Is Nothing Then Return False
        If Delta = 0 Then Return False
        If ScrollLog.ScrollableHeight <= 0 Then Return False
        ' 约定：Delta 是**纵向偏移的增量**（正 = 往更新的日志滚，负 = 往更早的日志滚）。
        ' 往更早滚就说明用户离开了底部，解除跟随；两种路径的跟随语义必须一致。
        If Delta < 0 Then _LogFollowTail = False
        If Animated Then
            ScrollLog.PerformVerticalOffsetDelta(Delta)
        Else
            ' 绝对定位：不用增量，避免动画在飞时 RealOffset 是动画基准值而原地不动
            ScrollLog.SnapVerticalOffsetTo(ScrollLog.VerticalOffset + Delta)
        End If
        Return True
    End Function

    Private Sub ScrollLog_PreviewMouseWheel(sender As Object, e As MouseWheelEventArgs)
        If e.Delta = 0 Then Return
        ' WPF 的 e.Delta 正负与「偏移增量」相反：滚轮向上(正) = 看更早的日志 = 偏移减小
        If ScrollLogWithWheel(-e.Delta, Animated:=False) Then
            ' 日志区自己处理掉了，别再让外层页面跟着滚
            e.Handled = True
        End If
    End Sub

    ''' <summary>内容变化后按需把视图同步到底部（延后到布局完成再执行）。</summary>
    Private Sub AppendLog(msg As String, Optional writeToFile As Boolean = True)
        LabLog.Text &= msg & vbLf
        If writeToFile Then DailyWrite(msg & vbCrLf)
        LogLineCount += 1
        If LogLineCount > 500 Then
            Dim Lines = LabLog.Text.Split(vbLf)
            If Lines.Length > 100 Then
                LabLog.Text = String.Join(vbLf, Lines.Skip(100))
                LogLineCount -= 100
            End If
        End If
        ' 文本变了：如果还在跟随状态就滚到最新（排队到布局完成后执行）
        FollowLogToBottom()
    End Sub

    Private Sub BtnClearLog_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnClearLog.Click
        LabLog.Text = ""
        LogLineCount = 0
        ScrollLogToBottom()
    End Sub

    Private Sub BtnOpenLog_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnOpenLog.Click
        Dim LogsDir = GetLogsDir()
        Try
            If Not IO.Directory.Exists(LogsDir) Then IO.Directory.CreateDirectory(LogsDir)
        Catch
        End Try
        Diagnostics.Process.Start(LogsDir)
    End Sub

#End Region

End Class
