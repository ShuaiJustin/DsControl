using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Core.Devices;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.ViewModels;

public enum DeviceHealthState
{
    Unconfigured = 0,
    Online = 1,
    Offline = 2,
    CertificateUntrusted = 3,
}

public enum CommandResultState
{
    None = 0,
    Success = 1,
    Warning = 2,
    Error = 3,
}

public sealed class OverviewRecentEventItem(RecentEventDto value)
{
    public DateTimeOffset Timestamp => value.Timestamp;
    public string TimestampText => DesktopDisplayTexts.FormatDate(value.Timestamp);
    public string Operator => value.Operator;
    public string Device => value.Device;
    public string Source => value.Source;
    public string Action => value.Action;
    public string Outcome => value.Outcome;
    public string? SafeError => value.SafeError;
    public Guid CorrelationId => value.CorrelationId;
    public string SourceCode => Source;
    public string ActionCode => Action;
    public string OutcomeCode => Outcome;
    public string? ErrorCode => SafeError;
    public string ErrorToolTipText => DesktopDisplayTexts.ErrorToolTip(ErrorCode, CorrelationId);
    public string SourceText => DesktopDisplayTexts.Source(Source);
    public string ActionText => DesktopDisplayTexts.Action(Action);
    public string OutcomeText => DesktopDisplayTexts.Outcome(Outcome);
    public string ErrorText => DesktopDisplayTexts.SafeError(SafeError);
}

public sealed class OverviewTodayPlanItem(TodayPlanItemDto value)
{
    public Guid ScheduleId => value.ScheduleId;
    public string Name => value.Name;
    public string ExecutionMode => value.ExecutionMode;
    public string ExecutionModeText => DesktopDisplayTexts.ExecutionMode(value.ExecutionMode);
    public string SyncState => value.SyncState;
    public string SyncStateText => DesktopDisplayTexts.SyncState(value.SyncState);
    public string CurrentState => value.CurrentState;
    public string CurrentStateText => DesktopDisplayTexts.DoorState(value.CurrentState);
    public string? NextActionAt => value.NextActionAt;
    public string NextActionAtText => string.IsNullOrWhiteSpace(value.NextActionAt) ? "-" : value.NextActionAt!;
    public string? NextState => value.NextState;
    public string NextStateText => DesktopDisplayTexts.DoorState(value.NextState);
}

public sealed class OverviewViewModel : ObservableObject
{
    private readonly IDsControlRpc _rpc;
    private readonly IConfirmationService _confirmation;
    private readonly SessionContext _session;
    private DeviceDto? _device;
    private DoorStatus? _doorStatus;
    private bool _serviceHealthy;
    private bool _isBusy;
    private string _commandResultText = string.Empty;
    private string _refreshErrorMessage = string.Empty;
    private CommandResultState _commandResultState;
    private DateTimeOffset? _lastRefreshAt;
    private string _networkState = "Unavailable";
    private int _activeAlertCount;
    private string? _highestAlertSeverity;
    private long _refreshVersion;
    private int _activeRefreshCount;
    private CancellationTokenSource? _commandRefreshCancellation;

    public OverviewViewModel(
        IDsControlRpc rpc,
        IConfirmationService confirmation,
        SessionContext session,
        Action? configureDevice = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _session.PropertyChanged += SessionChanged;
        OpenCommand = CreateCommand(DoorCommand.Open);
        CloseCommand = CreateCommand(DoorCommand.Close);
        AlwaysOpenCommand = CreateCommand(DoorCommand.AlwaysOpen);
        AlwaysClosedCommand = CreateCommand(DoorCommand.AlwaysClosed);
        RefreshCommand = new AsyncRelayCommand(
            RefreshFromCommandAsync,
            () => !IsBusy && _session.IsAuthenticated);
        ConfigureDeviceCommand = new RelayCommand(
            configureDevice ?? (static () => { }),
            () => configureDevice is not null && IsUnconfigured);
    }

    public DeviceDto? Device
    {
        get => _device;
        private set
        {
            if (SetProperty(ref _device, value))
            {
                OnPropertyChanged(nameof(DeviceHealthText));
                OnPropertyChanged(nameof(DeviceNameText));
                OnPropertyChanged(nameof(DeviceHealthState));
                OnPropertyChanged(nameof(IsConfigured));
                OnPropertyChanged(nameof(IsUnconfigured));
                OnPropertyChanged(nameof(ControlHintText));
                ConfigureDeviceCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsConfigured => Device is not null;
    public bool IsUnconfigured => HasSnapshot && !IsConfigured;
    public bool HasSnapshot => LastRefreshAt.HasValue;

    public DoorStatus? DoorStatus
    {
        get => _doorStatus;
        private set
        {
            if (SetProperty(ref _doorStatus, value))
            {
                OnPropertyChanged(nameof(DeviceHealthText));
                OnPropertyChanged(nameof(DeviceHealthState));
                OnPropertyChanged(nameof(DoorModeText));
                OnPropertyChanged(nameof(LockText));
                OnPropertyChanged(nameof(MagneticText));
                OnPropertyChanged(nameof(ControlHintText));
            }
        }
    }

    public bool ServiceHealthy
    {
        get => _serviceHealthy;
        private set
        {
            if (SetProperty(ref _serviceHealthy, value))
            {
                OnPropertyChanged(nameof(ServiceHealthText));
                OnPropertyChanged(nameof(ControlHintText));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(ControlHintText));
                NotifyCommandStateChanged();
            }
        }
    }

    public string CommandResultText { get => _commandResultText; private set => SetProperty(ref _commandResultText, value); }
    public string RefreshErrorMessage { get => _refreshErrorMessage; private set => SetProperty(ref _refreshErrorMessage, value); }
    public CommandResultState CommandResultState { get => _commandResultState; private set => SetProperty(ref _commandResultState, value); }

    public DateTimeOffset? LastRefreshAt
    {
        get => _lastRefreshAt;
        private set
        {
            if (SetProperty(ref _lastRefreshAt, value))
            {
                OnPropertyChanged(nameof(LastRefreshText));
                OnPropertyChanged(nameof(HasSnapshot));
                OnPropertyChanged(nameof(DeviceNameText));
                OnPropertyChanged(nameof(ServiceHealthText));
                OnPropertyChanged(nameof(ControlHintText));
                OnPropertyChanged(nameof(AlertSummaryText));
                OnPropertyChanged(nameof(DeviceHealthText));
                OnPropertyChanged(nameof(IsUnconfigured));
                ConfigureDeviceCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string NetworkState
    {
        get => _networkState;
        private set
        {
            if (SetProperty(ref _networkState, value))
            {
                OnPropertyChanged(nameof(NetworkStateText));
                OnPropertyChanged(nameof(DeviceHealthText));
                OnPropertyChanged(nameof(DeviceHealthState));
                OnPropertyChanged(nameof(ControlHintText));
                NotifyCommandStateChanged();
            }
        }
    }

    public ObservableCollection<OverviewTodayPlanItem> TodayPlan { get; } = [];
    public ObservableCollection<OverviewRecentEventItem> RecentEvents { get; } = [];
    public IRelayCommand ConfigureDeviceCommand { get; }

    public int ActiveAlertCount
    {
        get => _activeAlertCount;
        private set
        {
            if (SetProperty(ref _activeAlertCount, value))
            {
                OnPropertyChanged(nameof(AlertSummaryText));
            }
        }
    }

    public string? HighestAlertSeverity
    {
        get => _highestAlertSeverity;
        private set
        {
            if (SetProperty(ref _highestAlertSeverity, value))
            {
                OnPropertyChanged(nameof(HasCriticalAlerts));
                OnPropertyChanged(nameof(AlertSummaryText));
            }
        }
    }

    public bool HasCriticalAlerts => HighestAlertSeverity == "Critical";
    public bool HasTodayPlan => TodayPlan.Count > 0;
    public bool HasRecentEvents => RecentEvents.Count > 0;
    public string DeviceNameText => Device?.Name ?? (HasSnapshot ? "未配置设备" : "设备信息待刷新");
    public string ServiceHealthText => !HasSnapshot ? "状态待刷新" : ServiceHealthy ? "服务正常" : "服务异常";
    public string NetworkStateText => NetworkState switch
    {
        "Online" => "网络在线",
        "Untrusted" => "证书未信任",
        "Unconfigured" => "未配置设备",
        "Offline" => "网络离线",
        _ => "状态待刷新",
    };

    public string AlertSummaryText => !HasSnapshot
        ? "告警状态待刷新"
        : ActiveAlertCount == 0
        ? "无活动告警"
        : $"{ActiveAlertCount} 个活动告警，最高级别 {DesktopDisplayTexts.Severity(HighestAlertSeverity)}";

    public string DeviceHealthText => !HasSnapshot
        ? "状态待刷新"
        : Device is null
        ? "未配置设备"
        : Device.CertificateSha256 is null
            ? "证书未信任"
            : NetworkState != "Online"
                ? "设备离线"
                : "设备在线";

    public DeviceHealthState DeviceHealthState => Device is null
        ? DeviceHealthState.Unconfigured
        : Device.CertificateSha256 is null
            ? DeviceHealthState.CertificateUntrusted
            : NetworkState != "Online"
                ? DeviceHealthState.Offline
                : DeviceHealthState.Online;

    public string DoorModeText => DoorStatus?.Mode switch
    {
        DoorMode.Normal => "常闭（授权通行）",
        DoorMode.RemainOpen => "常开（门保持开启）",
        DoorMode.RemainClosed => "锁闭（禁止通行）",
        _ => "未知",
    };

    public string LockText => DoorStatus?.Lock switch
    {
        LockState.Locked => "已锁定",
        LockState.Unlocked => "已解锁",
        _ => "未知",
    };

    public string MagneticText => DoorStatus?.Magnetic switch
    {
        MagneticState.Open => "门已打开",
        MagneticState.Closed => "门已关闭",
        _ => "未知",
    };

    public string LastRefreshText => LastRefreshAt is null
        ? "尚未刷新"
        : $"最后刷新 {DesktopDisplayTexts.FormatDate(LastRefreshAt.Value)}";

    public string ControlHintText
    {
        get
        {
            if (Device is null)
            {
                return HasSnapshot
                    ? "配置设备后可执行手动控制。"
                    : "尚未获取设备配置，请先刷新概览。";
            }

            if (!ServiceHealthy)
            {
                return "本机服务异常，暂时无法执行门控命令。";
            }

            if (Device.CertificateSha256 is null)
            {
                return "请先在设备配置中观察并信任 HTTPS 证书。";
            }

            if (NetworkState != "Online")
            {
                return "设备离线或网络异常时无法执行门控命令。";
            }

            if (DoorStatus is null)
            {
                return "尚未读取到门状态，请先刷新概览。";
            }

            if (!Device.Enabled)
            {
                return "设备已禁用，无法执行门控命令。";
            }

            if (IsBusy)
            {
                return "操作进行中，请稍候。";
            }

            if (DoorStatus.Mode == DoorMode.RemainClosed)
            {
                return "当前锁闭禁行：普通刷卡/刷脸无法通行。";
            }

            if (DoorStatus.Mode == DoorMode.RemainOpen)
            {
                return "当前常开：门锁保持开启。计划到点或手动「关门」可退出常开。";
            }

            return DoorStatus.Mode == DoorMode.Normal
                ? "当前常闭：授权刷卡/刷脸可临时开锁，随后按设备开门时长锁回。"
                : "当前门模式未知，请刷新状态。";
        }
    }

    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand CloseCommand { get; }
    public IAsyncRelayCommand AlwaysOpenCommand { get; }
    public IAsyncRelayCommand AlwaysClosedCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }

    public void Apply(OverviewResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.NetworkState == "Unavailable")
        {
            ApplyRefreshFailure();
            return;
        }

        RefreshErrorMessage = response.NetworkState == "Offline"
            ? response.DoorStatus is null
                ? "设备离线，当前门状态不可用。"
                : "设备离线，显示的是上次成功读取的门状态。"
            : string.Empty;
        Device = response.Device;
        DoorStatus = response.DoorStatus;
        ServiceHealthy = response.ServiceHealthy;
        NetworkState = response.NetworkState;
        LastRefreshAt = response.RefreshedAt;
        TodayPlan.Clear();
        foreach (var item in response.TodayPlan)
        {
            TodayPlan.Add(new OverviewTodayPlanItem(item));
        }

        RecentEvents.Clear();
        foreach (var item in response.RecentEvents)
        {
            RecentEvents.Add(new OverviewRecentEventItem(item));
        }

        ActiveAlertCount = response.ActiveAlertCount;
        HighestAlertSeverity = response.HighestAlertSeverity;
        OnPropertyChanged(nameof(HasTodayPlan));
        OnPropertyChanged(nameof(HasRecentEvents));
        OnPropertyChanged(nameof(ControlHintText));
        NotifyCommandStateChanged();
    }

    public Task RefreshAsync() => RefreshWithCancellationAsync(CancellationToken.None);

    public async Task SilentRefreshAsync(CancellationToken cancellationToken)
    {
        var token = _session.Token;
        if (IsBusy || string.IsNullOrEmpty(token))
        {
            return;
        }

        var version = Volatile.Read(ref _refreshVersion);
        try
        {
            var response = await _session.InvokeAsync(
                token, () => _rpc.PollOverviewAsync(token, cancellationToken), renew: false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsBusy && version == Volatile.Read(ref _refreshVersion))
            {
                Apply(response);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            if (!IsBusy && version == Volatile.Read(ref _refreshVersion))
            {
                ApplyRefreshFailure();
            }
        }
    }

    internal void CancelPendingRefreshes()
    {
        Interlocked.Increment(ref _refreshVersion);
        Interlocked.Exchange(ref _commandRefreshCancellation, null)?.Cancel();
    }

    internal void InvalidateDevice(DeviceDto device)
    {
        CancelPendingRefreshes();
        Device = device;
        DoorStatus = null;
        NetworkState = "Unavailable";
        LastRefreshAt = null;
        CommandResultState = CommandResultState.None;
        CommandResultText = string.Empty;
        RefreshErrorMessage = string.Empty;
        TodayPlan.Clear();
        RecentEvents.Clear();
        OnPropertyChanged(nameof(HasTodayPlan));
        OnPropertyChanged(nameof(HasRecentEvents));
        NotifyCommandStateChanged();
    }

    private async Task RefreshFromCommandAsync()
    {
        using var cancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref _commandRefreshCancellation, cancellation)?.Cancel();
        try
        {
            await RefreshWithCancellationAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            Interlocked.CompareExchange(ref _commandRefreshCancellation, null, cancellation);
        }
    }

    public async Task RefreshWithCancellationAsync(CancellationToken cancellationToken)
    {
        var token = _session.Token;
        if (string.IsNullOrEmpty(token) || (IsBusy && Volatile.Read(ref _activeRefreshCount) == 0))
        {
            return;
        }

        var version = Interlocked.Increment(ref _refreshVersion);
        Interlocked.Increment(ref _activeRefreshCount);
        RefreshErrorMessage = string.Empty;
        IsBusy = true;
        try
        {
            var response = await _session.InvokeAsync(token, () => _rpc.GetOverviewAsync(token, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (version == Volatile.Read(ref _refreshVersion))
            {
                Apply(response);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            if (version == Volatile.Read(ref _refreshVersion))
            {
                ApplyRefreshFailure();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeRefreshCount) == 0)
            {
                IsBusy = false;
            }
        }
    }

    private IAsyncRelayCommand CreateCommand(DoorCommand command) =>
        new AsyncRelayCommand(() => ExecuteAsync(command), CanControl);

    private bool CanControl() =>
        !IsBusy
        && _session.IsAuthenticated
        && ServiceHealthy
        && NetworkState == "Online"
        && Device is { Enabled: true, CertificateSha256: not null }
        && DoorStatus is not null;

    private async Task ExecuteAsync(DoorCommand command)
    {
        var device = Device;
        var token = _session.Token;
        if (!CanControl() || device is null || string.IsNullOrEmpty(token))
        {
            return;
        }

        var version = Interlocked.Increment(ref _refreshVersion);
        IsBusy = true;
        DoorCommandResponse result;
        try
        {
            var confirmed = false;
            if (command.RequiresConfirmation())
            {
                confirmed = await _confirmation.ConfirmDoorStateChangeAsync(
                    device, command, CancellationToken.None);
                if (!confirmed || version != Volatile.Read(ref _refreshVersion))
                {
                    IsBusy = false;
                    return;
                }
            }

            result = await _session.InvokeAsync(token, () => _rpc.ExecuteDoorCommandAsync(
                new DoorCommandRequest(token, device.Id, device.DoorNumber, command, confirmed),
                CancellationToken.None));
        }
        catch (Exception)
        {
            CommandResultState = CommandResultState.Error;
            CommandResultText = "操作失败；服务通信异常。";
            IsBusy = false;
            return;
        }

        if (version != Volatile.Read(ref _refreshVersion))
        {
            IsBusy = false;
            return;
        }

        SetCommandResult(result);
        try
        {
            var response = await _session.InvokeAsync(token, () => _rpc.GetOverviewAsync(token, CancellationToken.None));
            if (version == Volatile.Read(ref _refreshVersion))
            {
                Apply(response);
            }
        }
        catch (Exception)
        {
            if (version == Volatile.Read(ref _refreshVersion))
            {
                ApplyRefreshFailure();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyRefreshFailure()
    {
        RefreshErrorMessage = HasSnapshot
            ? "刷新失败；已保留上次成功状态。"
            : "刷新失败，尚未获取概览状态，请重试。";
    }

    private void SetCommandResult(DoorCommandResponse result)
    {
        var correlation = result.CorrelationId == Guid.Empty
            ? string.Empty
            : $" 关联编号：{result.CorrelationId:D}";
        var detail = DesktopDisplayTexts.SafeError(result.Error);
        var detailSuffix = string.IsNullOrEmpty(detail)
            ? string.Empty
            : $" {detail}";
        switch (result.Outcome)
        {
            case CommandOutcome.Succeeded:
                CommandResultState = CommandResultState.Success;
                CommandResultText = $"操作成功。{correlation}";
                break;
            case CommandOutcome.AcceptedUnconfirmed:
                CommandResultState = CommandResultState.Warning;
                CommandResultText = $"命令已受理，但未确认设备最终状态。{detailSuffix}{correlation}";
                break;
            default:
                CommandResultState = CommandResultState.Error;
                CommandResultText = $"操作失败。{detailSuffix}{correlation}";
                break;
        }
    }

    private void SessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SessionContext.IsAuthenticated))
        {
            return;
        }

        NotifyCommandStateChanged();
        if (!_session.IsAuthenticated)
        {
            _session.PropertyChanged -= SessionChanged;
        }
    }

    private void NotifyCommandStateChanged()
    {
        OpenCommand?.NotifyCanExecuteChanged();
        CloseCommand?.NotifyCanExecuteChanged();
        AlwaysOpenCommand?.NotifyCanExecuteChanged();
        AlwaysClosedCommand?.NotifyCanExecuteChanged();
        RefreshCommand?.NotifyCanExecuteChanged();
    }
}
