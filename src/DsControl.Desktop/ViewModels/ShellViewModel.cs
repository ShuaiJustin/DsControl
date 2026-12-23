using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.ViewModels;

public enum ServiceConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Unavailable = 3,
}

public enum ShellPage
{
    ServiceUnavailable = 0,
    Login = 1,
    Overview = 2,
    DeviceConfiguration = 3,
    Schedules = 4,
    OperationHistory = 5,
    Alerts = 6,
}

public sealed class ShellViewModel : ObservableObject, IAsyncDisposable
{
    public static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OverviewAutoRefreshInterval = TimeSpan.FromSeconds(15);

    private readonly IRpcConnectionFactory _connectionFactory;
    private readonly IConfirmationService _confirmation;
    private readonly IFileSaveService _fileSave;
    private readonly IPortableServiceBootstrap _portableService;
    private readonly TimeSpan _startupTimeout;
    private readonly SynchronizationContext? _synchronizationContext;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private CancellationTokenSource? _navigationCancellation;
    private IRpcConnection? _connection;
    private ServiceConnectionState _connectionState;
    private ShellPage _currentPage = ShellPage.ServiceUnavailable;
    private object? _currentViewModel;
    private OverviewViewModel? _overviewViewModel;
    private string _errorMessage = string.Empty;
    private DeviceDto? _currentDevice;
    private bool _administratorExists = true;
    private int _activeAlertCount;
    private string _scheduleStatusText = "计划状态待刷新";
    private bool _isDisposed;

    public ShellViewModel(
        IRpcConnectionFactory connectionFactory,
        IConfirmationService confirmation,
        TimeSpan? startupTimeout = null,
        IFileSaveService? fileSave = null,
        IPortableServiceBootstrap? portableService = null)
    {
        _connectionFactory = connectionFactory
            ?? throw new ArgumentNullException(nameof(connectionFactory));
        _confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
        _fileSave = fileSave ?? new WpfFileSaveService();
        _portableService = portableService ?? new PortableServiceBootstrap();
        _startupTimeout = startupTimeout ?? DefaultStartupTimeout;
        _synchronizationContext = SynchronizationContext.Current;
        if (_startupTimeout <= TimeSpan.Zero || _startupTimeout > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(startupTimeout));
        }

        Session = new SessionContext();
        RetryCommand = new AsyncRelayCommand(
            () => ConnectAndBootstrapAsync(CancellationToken.None),
            () => ConnectionState == ServiceConnectionState.Unavailable);
        LogoutCommand = new AsyncRelayCommand(
            LogoutAsync,
            () => Session.IsAuthenticated && ConnectionState == ServiceConnectionState.Connected);
        ShowOverviewCommand = new AsyncRelayCommand(
            NavigateOverviewAsync,
            () => CanNavigate);
        ShowDeviceConfigurationCommand = new AsyncRelayCommand(
            NavigateDeviceConfigurationAsync,
            () => CanNavigate);
        ShowSchedulesCommand = new AsyncRelayCommand(
            NavigateSchedulesAsync,
            () => CanNavigate);
        ShowOperationHistoryCommand = new AsyncRelayCommand(
            NavigateOperationHistoryAsync,
            () => CanNavigate);
        ShowAlertsCommand = new AsyncRelayCommand(
            NavigateAlertsAsync,
            () => CanNavigate);
        Session.PropertyChanged += (_, _) => NotifyNavigationState();
        Session.Expired += (_, _) => HandleSessionExpired();
    }

    public SessionContext Session { get; }

    public string ApplicationVersionText { get; } =
        typeof(ShellViewModel).Assembly.GetName().Version is { } version
            ? $"v{version.ToString(3)}"
            : "版本未知";

    public ServiceConnectionState ConnectionState
    {
        get => _connectionState;
        private set
        {
            if (SetProperty(ref _connectionState, value))
            {
                OnPropertyChanged(nameof(ServiceStatusText));
                NotifyNavigationState();
            }
        }
    }

    public ShellPage CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (SetProperty(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(IsOverviewSelected));
                OnPropertyChanged(nameof(IsDeviceConfigurationSelected));
                OnPropertyChanged(nameof(IsSchedulesSelected));
                OnPropertyChanged(nameof(IsOperationHistorySelected));
                OnPropertyChanged(nameof(IsAlertsSelected));
                OnPropertyChanged(nameof(ShowShellChrome));
            }
        }
    }

    public object? CurrentViewModel
    {
        get => _currentViewModel;
        private set => SetProperty(ref _currentViewModel, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string ServiceStatusText => ConnectionState switch
    {
        ServiceConnectionState.Connected => "本机服务已连接",
        ServiceConnectionState.Connecting => "正在连接本机服务",
        ServiceConnectionState.Unavailable => "本机服务不可用",
        _ => "本机服务未连接",
    };

    public string DeviceStatusText => CurrentViewModel is OverviewViewModel overview
        ? overview.DeviceHealthText
        : _currentDevice is not null
            ? "设备已配置"
            : _overviewViewModel is { HasSnapshot: false } ? "状态待刷新" : "未配置设备";

    public string LastRefreshText => CurrentViewModel is OverviewViewModel overview
        ? overview.LastRefreshText
        : "尚未刷新";

    public bool ShowShellChrome => CurrentPage is ShellPage.Overview
        or ShellPage.DeviceConfiguration
        or ShellPage.Schedules
        or ShellPage.OperationHistory
        or ShellPage.Alerts;

    public bool IsOverviewSelected => CurrentPage == ShellPage.Overview;

    public bool IsDeviceConfigurationSelected =>
        CurrentPage == ShellPage.DeviceConfiguration;

    public bool IsSchedulesSelected => CurrentPage == ShellPage.Schedules;

    public bool IsOperationHistorySelected => CurrentPage == ShellPage.OperationHistory;

    public bool IsAlertsSelected => CurrentPage == ShellPage.Alerts;

    public int ActiveAlertCount
    {
        get => _activeAlertCount;
        private set
        {
            if (SetProperty(ref _activeAlertCount, value))
            {
                OnPropertyChanged(nameof(AlertStatusText));
            }
        }
    }

    public string AlertStatusText => $"{ActiveAlertCount} 个活动告警";

    public string ScheduleStatusText
    {
        get => _scheduleStatusText;
        private set => SetProperty(ref _scheduleStatusText, value);
    }

    public IAsyncRelayCommand RetryCommand { get; }

    public IAsyncRelayCommand LogoutCommand { get; }

    public IAsyncRelayCommand ShowOverviewCommand { get; }

    public IAsyncRelayCommand ShowDeviceConfigurationCommand { get; }

    public IAsyncRelayCommand ShowSchedulesCommand { get; }

    public IAsyncRelayCommand ShowOperationHistoryCommand { get; }

    public IAsyncRelayCommand ShowAlertsCommand { get; }

    private IDsControlRpc? Rpc => _connection?.Rpc;

    internal IDsControlRpc? ActiveRpc => CanNavigate ? Rpc : null;

    private bool CanNavigate =>
        Session.IsAuthenticated && ConnectionState == ServiceConnectionState.Connected;

    public Task InitializeAsync(CancellationToken cancellationToken) =>
        ConnectAndBootstrapAsync(cancellationToken);

    private string? _lastPortableDetail;

    private async Task ConnectAndBootstrapAsync(CancellationToken cancellationToken)
    {
        if (_isDisposed || ConnectionState == ServiceConnectionState.Connecting)
        {
            return;
        }

        ConnectionState = ServiceConnectionState.Connecting;
        ErrorMessage = string.Empty;
        _lastPortableDetail = null;
        IRpcConnection? attemptedConnection = null;
        try
        {
            if (_connection is not null)
            {
                var existingConnection = _connection;
                _connection = null;
                await existingConnection.DisposeAsync();
            }

            // Connect has its own timeout so a portable service auto-start can retry
            // after the first attempt cancels the connect token.
            using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetimeCancellation.Token);
            connectCancellation.CancelAfter(_startupTimeout);
            var connection = await ConnectWithPortableFallbackAsync(connectCancellation.Token, cancellationToken);
            attemptedConnection = connection;
            if (_isDisposed)
            {
                await DisposeAttemptedConnectionAsync(connection);
                ConnectionState = ServiceConnectionState.Disconnected;
                return;
            }

            using var bootstrapCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetimeCancellation.Token);
            bootstrapCancellation.CancelAfter(_startupTimeout);
            var bootstrap = await connection.Rpc.GetBootstrapStatusAsync(
                bootstrapCancellation.Token);
            if (_isDisposed)
            {
                await DisposeAttemptedConnectionAsync(connection);
                ConnectionState = ServiceConnectionState.Disconnected;
                return;
            }

            if (bootstrap.ApiVersion != ApiVersion.Current)
            {
                await DisposeAttemptedConnectionAsync(connection);
                if (_isDisposed) return;
                SetUnavailable();
                ErrorMessage = "客户端与后台服务版本不兼容，请将两者更新到同一版本后重试。";
                return;
            }

            if (connection.Completion.IsCompleted)
            {
                throw new InvalidOperationException("RPC connection closed during startup.");
            }

            _administratorExists = bootstrap.AdministratorExists;
            _connection = connection;
            ConnectionState = ServiceConnectionState.Connected;
            ShowLogin();
            MonitorConnection(connection);
        }
        catch (OperationCanceledException)
        {
            await DisposeAttemptedConnectionAsync(attemptedConnection);
            if (_isDisposed)
            {
                ConnectionState = ServiceConnectionState.Disconnected;
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                ConnectionState = ServiceConnectionState.Disconnected;
                throw;
            }

            SetUnavailable();
        }
        catch (Exception)
        {
            await DisposeAttemptedConnectionAsync(attemptedConnection);
            if (_isDisposed)
            {
                ConnectionState = ServiceConnectionState.Disconnected;
                return;
            }

            SetUnavailable();
        }
    }


    private async Task<IRpcConnection> ConnectWithPortableFallbackAsync(
        CancellationToken connectTimeout, CancellationToken caller)
    {
        try
        {
            return await _connectionFactory.ConnectAsync(connectTimeout);
        }
        catch (Exception) when (!_lifetimeCancellation.IsCancellationRequested && !_isDisposed)
        {
            // A connection timeout may launch a portable service. Explicit cancellation must not.
            caller.ThrowIfCancellationRequested();
            if (!_portableService.TryStart(out var detail))
            {
                _lastPortableDetail = detail;
                throw;
            }

            using var portableRetry = CancellationTokenSource.CreateLinkedTokenSource(
                caller, _lifetimeCancellation.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(1500), portableRetry.Token);
            portableRetry.CancelAfter(TimeSpan.FromSeconds(8));
            return await _connectionFactory.ConnectAsync(portableRetry.Token);
        }
    }


    private async Task DisposeAttemptedConnectionAsync(IRpcConnection? connection)
    {
        if (connection is null)
        {
            return;
        }

        if (ReferenceEquals(_connection, connection))
        {
            _connection = null;
        }

        await connection.DisposeAsync();
    }

    private void MonitorConnection(IRpcConnection connection) =>
        _ = MonitorConnectionAsync(connection);

    private async Task MonitorConnectionAsync(IRpcConnection connection)
    {
        try
        {
            await connection.Completion.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Completion faults also mean the local RPC channel is no longer usable.
        }

        if (_synchronizationContext is null)
        {
            HandleConnectionClosed(connection);
            return;
        }

        _synchronizationContext.Post(
            static state =>
            {
                var (shell, completedConnection) =
                    ((ShellViewModel, IRpcConnection))state!;
                shell.HandleConnectionClosed(completedConnection);
            },
            (this, connection));
    }

    private void HandleConnectionClosed(IRpcConnection connection)
    {
        if (_isDisposed || !ReferenceEquals(_connection, connection))
        {
            return;
        }

        _connection = null;
        SetUnavailable();
        _ = DisposeClosedConnectionAsync(connection);
    }

    private static async Task DisposeClosedConnectionAsync(IRpcConnection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception)
        {
            // The channel is already closed; cleanup failure must not hide the retry page.
        }
    }

    private void SetUnavailable()
    {
        CancelPendingNavigation();
        Session.Clear();
        _currentDevice = null;
        _overviewViewModel = null;
        ActiveAlertCount = 0;
        ScheduleStatusText = "计划状态待刷新";
        CurrentViewModel = null;
        CurrentPage = ShellPage.ServiceUnavailable;
        ConnectionState = ServiceConnectionState.Unavailable;
        ErrorMessage = _lastPortableDetail switch
        {
            "portable-service-start-failed" =>
                "尝试自动启动便携门禁服务（DsControl.Service.exe）失败，请检查文件权限或先安装并启动 Windows 服务“DsControl Service”，再点重试。",
            "windows-service-registered" =>
                "已安装 Windows 服务“DsControl Service”，请检查服务状态。若服务已停止，请由管理员确认后启动，再点重试。",
            "service-status-unavailable" =>
                "无法确认本机服务的注册状态，已暂停自动启动。请检查 Windows 服务权限后重试。",
            "service-process-already-running" =>
                "检测到 DsControl.Service 进程正在运行，但无法通过命名管道连接。请稍候重试或重启服务。",
            _ =>
                "无法连接到本机门禁服务。请先安装并启动 Windows 服务“DsControl Service”（安装程序会自动注册），或将 DsControl.Service.exe 放在同级目录后再点重试。",
        };
    }

    private void ShowLogin()
    {
        CancelPendingNavigation();
        var rpc = Rpc;
        if (rpc is null)
        {
            SetUnavailable();
            return;
        }

        CurrentViewModel = new LoginViewModel(
            rpc,
            Session,
            _administratorExists,
            CompleteAuthenticationAsync);
        CurrentPage = ShellPage.Login;
        ErrorMessage = string.Empty;
    }

    private async Task CompleteAuthenticationAsync()
    {
        var rpc = Rpc;
        var token = Session.Token;
        if (rpc is null || string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException("Authentication session is unavailable.");
        }

        _administratorExists = true;
        ShowOverview();
        await NavigateOverviewAsync();
    }

    private async Task NavigateOverviewAsync()
    {
        var overview = _overviewViewModel;
        if (overview is null || !CanNavigate)
        {
            return;
        }

        if (!await ConfirmLeaveCurrentPageAsync())
        {
            return;
        }

        CurrentViewModel = overview;
        CurrentPage = ShellPage.Overview;
        var cancellationToken = BeginNavigation();
        try
        {
            await overview.RefreshWithCancellationAsync(cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                _ = RunOverviewAutoRefreshAsync(overview, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunOverviewAutoRefreshAsync(
        OverviewViewModel overview,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested
                && CurrentPage == ShellPage.Overview
                && CanNavigate)
            {
                await Task.Delay(OverviewAutoRefreshInterval, cancellationToken);
                if (cancellationToken.IsCancellationRequested
                    || CurrentPage != ShellPage.Overview
                    || !CanNavigate)
                {
                    break;
                }

                await overview.SilentRefreshAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ShowOverview()
    {
        var rpc = Rpc;
        if (rpc is null)
        {
            return;
        }

        var overview = new OverviewViewModel(
            rpc,
            _confirmation,
            Session,
            () => _ = NavigateDeviceConfigurationAsync());
        overview.PropertyChanged += (_, args) =>
        {
            if (!ReferenceEquals(_overviewViewModel, overview) || !CanNavigate)
            {
                return;
            }

            if (args.PropertyName is nameof(OverviewViewModel.DoorStatus)
                or nameof(OverviewViewModel.LastRefreshAt)
                or nameof(OverviewViewModel.Device)
                or nameof(OverviewViewModel.ActiveAlertCount)
                or nameof(OverviewViewModel.HasTodayPlan))
            {
                _currentDevice = overview.Device;
                ActiveAlertCount = overview.ActiveAlertCount;
                UpdateOverviewScheduleStatus(
                    overview.TodayPlan.Select(item => item.SyncState).ToArray());
                OnPropertyChanged(nameof(DeviceStatusText));
                OnPropertyChanged(nameof(LastRefreshText));
            }
        };
        _overviewViewModel = overview;
        CurrentViewModel = overview;
        CurrentPage = ShellPage.Overview;
        OnPropertyChanged(nameof(DeviceStatusText));
        OnPropertyChanged(nameof(LastRefreshText));
    }

    private async Task<bool> EnsureDeviceSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_currentDevice is not null || _overviewViewModel?.HasSnapshot == true) return true;
        if (_overviewViewModel is not { } overview) return false;

        // An unavailable first read must never turn an existing device into a blank setup form.
        CurrentViewModel = overview;
        CurrentPage = ShellPage.Overview;
        try
        {
            await overview.RefreshWithCancellationAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (cancellationToken.IsCancellationRequested || !CanNavigate) return false;
        if (overview.HasSnapshot) return true;
        _ = RunOverviewAutoRefreshAsync(overview, cancellationToken);
        return false;
    }

    private async Task NavigateDeviceConfigurationAsync()
    {
        var rpc = Rpc;
        if (rpc is null || !CanNavigate)
        {
            return;
        }

        if (!await ConfirmLeaveCurrentPageAsync())
        {
            return;
        }

        if (!await EnsureDeviceSnapshotAsync(BeginNavigation())) return;
        CurrentViewModel = new DeviceConfigurationViewModel(
            rpc,
            Session,
            _currentDevice,
            device =>
            {
                _overviewViewModel?.InvalidateDevice(device);
                _currentDevice = device;
                ScheduleStatusText = "计划状态待刷新";
                OnPropertyChanged(nameof(DeviceStatusText));
                OnPropertyChanged(nameof(LastRefreshText));
                return Task.CompletedTask;
            });
        CurrentPage = ShellPage.DeviceConfiguration;
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    private async Task NavigateSchedulesAsync()
    {
        var rpc = Rpc;
        if (rpc is null || !CanNavigate)
        {
            return;
        }

        if (!await ConfirmLeaveCurrentPageAsync())
        {
            return;
        }

        var cancellationToken = BeginNavigation();
        if (!await EnsureDeviceSnapshotAsync(cancellationToken)) return;

        if (_currentDevice is null)
        {
            CurrentViewModel = new ScheduleSetupViewModel(() => _ = NavigateDeviceConfigurationAsync());
            CurrentPage = ShellPage.Schedules;
            return;
        }

        var schedules = new ScheduleListViewModel(
            rpc,
            _confirmation,
            Session,
            _currentDevice);
        CurrentViewModel = schedules;
        CurrentPage = ShellPage.Schedules;
        try
        {
            await schedules.InitializeAsync(cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                UpdateScheduleStatus(schedules.Schedules);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task NavigateOperationHistoryAsync()
    {
        var rpc = Rpc;
        if (rpc is null || !CanNavigate)
        {
            return;
        }

        if (!await ConfirmLeaveCurrentPageAsync())
        {
            return;
        }

        var cancellationToken = BeginNavigation();
        var history = new OperationHistoryViewModel(rpc, Session, _fileSave, _currentDevice);
        CurrentViewModel = history;
        CurrentPage = ShellPage.OperationHistory;
        try
        {
            await history.RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task NavigateAlertsAsync()
    {
        var rpc = Rpc;
        if (rpc is null || !CanNavigate)
        {
            return;
        }

        if (!await ConfirmLeaveCurrentPageAsync())
        {
            return;
        }

        var cancellationToken = BeginNavigation();
        var alerts = new AlertCenterViewModel(
            rpc,
            Session,
            count => ActiveAlertCount = count,
            OpenScheduleFromAlertAsync);
        CurrentViewModel = alerts;
        CurrentPage = ShellPage.Alerts;
        try
        {
            await alerts.InitializeAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> OpenScheduleFromAlertAsync(
        Guid scheduleId,
        CancellationToken cancellationToken)
    {
        var rpc = Rpc;
        var token = Session.Token;
        if (rpc is null || token is null || _currentDevice is null)
        {
            return false;
        }

        if (!await ConfirmLeaveCurrentPageAsync())
        {
            return true;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, BeginNavigation());
        cancellationToken = cancellation.Token;
        try
        {
            var schedule = await Session.InvokeAsync(token, () => rpc.GetScheduleAsync(token, scheduleId, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (schedule is null || schedule.DeviceId != _currentDevice.Id)
            {
                return false;
            }

            var schedules = new ScheduleListViewModel(rpc, _confirmation, Session, _currentDevice);
            await schedules.InitializeAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(schedules.ErrorMessage))
            {
                return false;
            }

            schedules.EditCommand.Execute(schedule);
            CurrentViewModel = schedules;
            CurrentPage = ShellPage.Schedules;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    /// <summary>
    /// Called by the window before it closes. Returns false when the close must be cancelled:
    /// an editor is mid-save (leaving now would drop its outcome), or it holds unsaved changes
    /// and the operator declined to discard them.
    /// </summary>
    public Task<bool> ConfirmCloseAsync() => ConfirmLeaveCurrentPageAsync();

    internal Task<bool> ConfirmUpdateAsync() =>
        Session.HasPendingOperations || ConnectionState == ServiceConnectionState.Connecting ||
        CurrentViewModel is DeviceConfigurationViewModel or OverviewViewModel { IsBusy: true } or ScheduleListViewModel { IsBusy: true }
            or LoginViewModel { IsBusy: true } or OperationHistoryViewModel { IsBusy: true }
            or AlertCenterViewModel { IsBusy: true }
            ? Task.FromResult(false) : ConfirmCloseAsync();

    /// <summary>
    /// Guards every navigation away from the current page: an editor with unsaved changes asks
    /// for an explicit discard, and an editor mid-save refuses to leave (its result would be
    /// delivered to a ViewModel nobody is looking at). Navigating to the page already shown is
    /// still confirmed for the schedules page, because that navigation replaces the list (and
    /// any open editor) with a fresh one.
    /// </summary>
    private async Task<bool> ConfirmLeaveCurrentPageAsync()
    {
        if (CurrentViewModel is DeviceConfigurationViewModel { IsBusy: true })
        {
            return false;
        }

        if (CurrentViewModel is not ScheduleListViewModel list)
        {
            return true;
        }

        var editor = list.Editor;
        if (editor is null)
        {
            return true;
        }

        if (editor.IsBusy)
        {
            return false;
        }

        if (!editor.HasUnsavedChanges)
        {
            return true;
        }

        var confirmed = await _confirmation.ConfirmDiscardScheduleChangesAsync(
            editor.Name,
            CancellationToken.None);
        return confirmed && CanNavigate && ReferenceEquals(CurrentViewModel, list);
    }

    private void UpdateOverviewScheduleStatus(IReadOnlyCollection<string> syncStates)
    {
        var enabled = syncStates.Count;
        var pending = syncStates.Count(state => state is not "Synced");
        ScheduleStatusText = enabled == 0
            ? "无定时计划"
            : $"{enabled} 个启用计划，{pending} 个待处理";
    }

    private void UpdateScheduleStatus(IEnumerable<ScheduleListItem> schedules)
    {
        var items = schedules.ToArray();
        var enabled = items.Count(schedule => schedule.Enabled);
        var pending = items.Count(schedule => schedule.Enabled
            && schedule.SyncState is not "Synced");
        ScheduleStatusText = items.Length == 0
            ? "无定时计划"
            : $"{enabled} 个启用计划，{pending} 个待处理";
    }


    private void HandleSessionExpired()
    {
        if (_isDisposed || ConnectionState != ServiceConnectionState.Connected)
        {
            return;
        }

        CancelPendingNavigation();
        _currentDevice = null;
        _overviewViewModel = null;
        ActiveAlertCount = 0;
        ScheduleStatusText = "计划状态待刷新";
        ShowLogin();
        if (CurrentViewModel is LoginViewModel login)
        {
            login.SetNotice("登录会话已超时，请重新登录。");
        }
    }

    private async Task LogoutAsync()
    {
        CancelPendingNavigation();
        var rpc = Rpc;
        var token = Session.Token;
        if (rpc is not null && !string.IsNullOrEmpty(token))
        {
            try
            {
                await rpc.LogoutAsync(token, CancellationToken.None);
            }
            catch (Exception)
            {
                // The local session is cleared even if the service connection was lost.
            }
        }

        Session.Clear();
        _currentDevice = null;
        _overviewViewModel = null;
        ActiveAlertCount = 0;
        ScheduleStatusText = "计划状态待刷新";
        ShowLogin();
    }

    private void NotifyNavigationState()
    {
        RetryCommand?.NotifyCanExecuteChanged();
        LogoutCommand?.NotifyCanExecuteChanged();
        ShowOverviewCommand?.NotifyCanExecuteChanged();
        ShowDeviceConfigurationCommand?.NotifyCanExecuteChanged();
        ShowSchedulesCommand?.NotifyCanExecuteChanged();
        ShowOperationHistoryCommand?.NotifyCanExecuteChanged();
        ShowAlertsCommand?.NotifyCanExecuteChanged();
    }

    private CancellationToken BeginNavigation()
    {
        CancelPendingNavigation();
        _navigationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token);
        return _navigationCancellation.Token;
    }

    private void CancelPendingNavigation()
    {
        _overviewViewModel?.CancelPendingRefreshes();
        _navigationCancellation?.Cancel();
        _navigationCancellation?.Dispose();
        _navigationCancellation = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        CancelPendingNavigation();
        _lifetimeCancellation.Cancel();
        Session.Clear();
        if (_connection is not null)
        {
            var connection = _connection;
            _connection = null;
            await connection.DisposeAsync();
        }

        ConnectionState = ServiceConnectionState.Disconnected;
        _lifetimeCancellation.Dispose();
    }
}
