Imports Microsoft.VisualBasic

' 每轮只接受一个出口上的证据，公网可达本身不能证明校园会话存在。
Friend Class CampusObservation
    Public Address As String = ""
    Public Portal As Boolean
    Public Internet As Boolean
    Public Session As Boolean
    Public NeedsLogin As Boolean

    Public ReadOnly Property Description As String
        Get
            If Address = "" Then Return "未找到可用的物理网卡"
            If NeedsLogin Then Return "校园网未认证"
            If Session Then Return If(Internet, "校园网已连接", "校园网已认证，外网未确认")
            If Internet Then Return "外网可达，校园认证未确认"
            If Not Portal Then Return "校园门户不可达"
            Return "校园认证状态待确认"
        End Get
    End Property
End Class

Friend Class CampusTransport
    Private ReadOnly _Explicit As String
    Private _Preferred As String = ""
    Private _Choices As List(Of String)
    Private ReadOnly _Age As System.Diagnostics.Stopwatch = System.Diagnostics.Stopwatch.StartNew()
    Private _RefreshAt As Long
    Private _InternetAt As Long
    Private _LastInternet As Boolean
    Private _InternetAddress As String = ""
    Private _Confirmed As String = ""

    Public Sub New(Optional BindAddress As String = "")
        _Explicit = If(BindAddress, "")
    End Sub

    Public Overridable Sub Invalidate()
        _Choices = Nothing
        _InternetAddress = ""
        _Preferred = ""
        _Confirmed = ""
        ClearSession()
    End Sub

    Protected Overridable Function Candidates() As List(Of String)
        If _Explicit.Length = 0 Then Return BuildProbeCandidates("")
        If Not IsLocalAddressPresent(_Explicit) Then Return New List(Of String)
        Return New List(Of String) From {_Explicit}
    End Function

    Public Overridable Function Probe() As CampusObservation
        If _Choices Is Nothing OrElse _Age.ElapsedMilliseconds >= _RefreshAt Then
            _Choices = Candidates()
            _RefreshAt = _Age.ElapsedMilliseconds + 30000
        End If
        Dim Best As New CampusObservation()
        Dim Budget = Diagnostics.Stopwatch.StartNew()
        For Each Address In _Choices.OrderByDescending(Function(A) A = _Preferred)
            OperationToken.ThrowIfCancellationRequested()
            If Budget.Elapsed.TotalSeconds >= 12 Then Exit For
            Dim Sample = Observe(Address)
            If Sample.Session OrElse Sample.NeedsLogin Then
                If _Preferred <> "" AndAlso _Preferred <> Address Then ClearSession()
                _Preferred = Address
                Return Sample
            End If
            If Best.Address = "" OrElse (Sample.Portal AndAlso Not Best.Portal) OrElse
               (Sample.Portal = Best.Portal AndAlso Sample.Internet) Then Best = Sample
        Next
        Return Best
    End Function

    Protected Overridable Function Observe(Address As String) As CampusObservation
        Dim Result As New CampusObservation With {.Address = Address}
        ' 成功取得会话时已证明门户可达，避免再发 TCP 请求。公网状态单独低频复核。
        Dim Index = TryDiscoverCurrentUserIndex(SchoolServer, 2, Address)
        Result.Session = Not String.IsNullOrEmpty(Index)
        Result.Portal = Result.Session OrElse TcpProbe(SchoolServer, 1, Address)
        If Not Result.Session OrElse _InternetAddress <> Address OrElse _Age.ElapsedMilliseconds >= _InternetAt Then
            _LastInternet = TestInternet(Timeout:=2, BindAddress:=Address)
            _InternetAddress = Address
            _InternetAt = _Age.ElapsedMilliseconds + 15000
        End If
        Result.Internet = _LastInternet
        If Not Result.Portal Then Return Result
        If Result.Session Then
            _Confirmed = Address
            Return Result
        End If
        Dim Redirect = DiscoverRedirect(DefaultProbeUrl, 2, Address)
        Result.NeedsLogin = Redirect.NeedsAuthentication
        If Result.NeedsLogin AndAlso _Confirmed = Address Then _Confirmed = ""
        ' 某些门户不提供索引，此时需要本进程真实登录成功和同一出口放行两项证据。
        Result.Session = Not Result.NeedsLogin AndAlso _Confirmed = Address AndAlso
                         (Result.Internet OrElse Redirect.Status = PortalDiscoveryStatus.AlreadyOnline)
        Return Result
    End Function

    Public Overridable Function Login(Address As String) As ReconnectAttemptOutcome
        Dim Context = BuildRuntimeAuthContext(LoadAppConfigFrom(GetConfigPath(), ReadOnlyMode:=True),
                                              BindAddress:=Address)
        If Not Context.IsValid Then Return New ReconnectAttemptOutcome With {
            .LocalFailure = True, .Message = Context.ErrorMessage}
        OperationToken.ThrowIfCancellationRequested()
        Dim Result = Authenticate(Context.Account, Context.ProbeUrl, Context.Server, Context.Timeout,
                                  Address, OnlyBound:=True)
        If Result.Success AndAlso Result.LoginResult IsNot Nothing Then
            _Confirmed = Address
            _InternetAddress = ""
        End If
        Return New ReconnectAttemptOutcome With {
            .Result = Result, .Success = Result.Success AndAlso Result.LoginResult IsNot Nothing,
            .Message = If(Result.Success, "等待同一网卡确认校园会话", DescribeFailure(Result))}
    End Function

    Public Overridable Function Logout(Address As String) As LogoutResult
        Dim Result = LogoutAuthenticated(BindAddress:=Address)
        If Result.Success Then
            _Confirmed = ""
            _InternetAddress = ""
        End If
        Return Result
    End Function
End Class
