Public Class MyScrollViewer
    Inherits ScrollViewer

    Public Sub New()
        Focusable = False
    End Sub

    Public Property DeltaMult As Double = 1

    Public Property PageHandlesWheel As Boolean
    Private ReadOnly AnimationName As String = "Scroll-" & Guid.NewGuid().ToString("N")
    Private RealOffset As Double
    Private Sub MyScrollViewer_PreviewMouseWheel(sender As Object, e As MouseWheelEventArgs) Handles Me.PreviewMouseWheel
        ' 隧道事件先到外层。遇到可滚动的子容器，留给最内层处理。
        Dim Node = TryCast(e.OriginalSource, DependencyObject)
        While Node IsNot Nothing AndAlso Node IsNot Me
            Dim Inner = TryCast(Node, ScrollViewer)
            If Inner IsNot Nothing AndAlso Inner.ScrollableHeight > 0 Then Return
            Node = If(TypeOf Node Is Visual, VisualTreeHelper.GetParent(Node), LogicalTreeHelper.GetParent(Node))
        End While
        If PageHandlesWheel Then Return
        If e.Handled Then Return
        If e.Delta = 0 OrElse ActualHeight = 0 OrElse ScrollableHeight = 0 Then Return
        Dim SourceType = e.Source.GetType
        If Content.TemplatedParent Is Nothing AndAlso (
                (GetType(ComboBox).IsAssignableFrom(SourceType) AndAlso CType(e.Source, ComboBox).IsDropDownOpen) OrElse
                (GetType(TextBox).IsAssignableFrom(SourceType) AndAlso CType(e.Source, TextBox).AcceptsReturn) OrElse
                GetType(ComboBoxItem).IsAssignableFrom(SourceType) OrElse
                TypeOf e.Source Is CheckBox) Then
            Return
        End If
        e.Handled = True
        PerformVerticalOffsetDelta(-e.Delta)
    End Sub
    Public Sub PerformVerticalOffsetDelta(Delta As Double)
        AniStart(
            AaDouble(
            Sub(AnimDelta As Double)
                ScrollToVerticalOffset(ClampOffset(RealOffset + AnimDelta))
            End Sub, Delta * DeltaMult, 300,, New AniEaseOutFluent(6)), AnimationName)
    End Sub

    ''' <summary>
    ''' 立即（不做动画）跳到**绝对**偏移。
    ''' 日志区用它而不是增量：动画在飞的时候 RealOffset 是动画基准值，
    ''' 按「增量 + 夹取」算出来的目标会偏（实测只动了 16px）。
    ''' 这里也不再自己夹取 —— ScrollToVerticalOffset 本身就会按当前 extent 夹到合法范围，
    ''' 自己夹反而会拿过期的 ExtentHeight 算出错误目标。
    ''' </summary>
    Public Sub SnapVerticalOffsetTo(Offset As Double)
        AniStop(AnimationName)
        ' 先把待办布局结算掉：偏移是相对当前 extent 夹取的，
        ' 布局还没跑时设置偏移会落在一个过期范围里（实测滚了等于没滚）。
        UpdateLayout()
        RealOffset = Offset
        ScrollToVerticalOffset(Offset)
    End Sub

    ''' <summary>把偏移夹在合法范围内（与动画路径共用同一套边界）。</summary>
    Private Function ClampOffset(Offset As Double) As Double
        Return Offset.Clamp(0, ExtentHeight - ActualHeight)
    End Function
    Private Sub MyScrollViewer_ScrollChanged(sender As Object, e As ScrollChangedEventArgs) Handles Me.ScrollChanged
        ' 自动滚动期间不要用偏移变化回写 RealOffset：
        ' 那些变化是程序自己造成的，回写会把下一次动画的基准带偏。
        If AutoScrolling Then Return
        RealOffset = VerticalOffset
    End Sub

    ''' <summary>
    ''' 由使用方（日志区）在自动贴底期间置位：告诉本控件当前偏移不是用户操作的结果。
    ''' </summary>
    Public Property AutoScrolling As Boolean = False

    Public ScrollBar As MyScrollBar
    Private Sub Load() Handles Me.Loaded
        ScrollBar = GetTemplateChild("PART_VerticalScrollBar")
    End Sub
End Class
