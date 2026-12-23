using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;

namespace DsControl.Desktop.ViewModels;

public sealed class AlertListItem(AlertDto value)
{
    public AlertDto Value => value;
    public Guid Id => value.Id;
    public string Code => value.Code;
    public string Severity => value.Severity;
    public string SeverityText => DesktopDisplayTexts.Severity(value.Severity);
    public string Message => value.Message;
    public Guid? DeviceId => value.DeviceId;
    public Guid? ScheduleId => value.ScheduleId;
    public bool HasSchedule => value.ScheduleId is not null;
    public DateTimeOffset FirstSeenAt => value.FirstSeenAt;
    public DateTimeOffset LastSeenAt => value.LastSeenAt;
    public string LastSeenAtText => DesktopDisplayTexts.FormatDate(value.LastSeenAt);
    public DateTimeOffset? AcknowledgedAt => value.AcknowledgedAt;
}

public sealed class AlertCenterViewModel : ObservableObject
{
    private readonly IDsControlRpc _rpc;
    private readonly SessionContext _session;
    private readonly Action<int>? _activeCountChanged;
    private readonly Func<Guid, CancellationToken, Task<bool>>? _openSchedule;
    private bool _isBusy;
    private string _errorMessage = string.Empty;

    public AlertCenterViewModel(
        IDsControlRpc rpc,
        SessionContext session,
        Action<int>? activeCountChanged = null,
        Func<Guid, CancellationToken, Task<bool>>? openSchedule = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _activeCountChanged = activeCountChanged;
        _openSchedule = openSchedule;
        RefreshCommand = new AsyncRelayCommand(
            () => InitializeAsync(CancellationToken.None),
            () => !_isBusy && _session.IsAuthenticated);
        AcknowledgeCommand = new AsyncRelayCommand<AlertListItem>(
            AcknowledgeAsync,
            alert => alert is { AcknowledgedAt: null });
        OpenCommand = new AsyncRelayCommand<AlertListItem>(
            OpenAsync,
            alert => alert is { ScheduleId: not null } && _openSchedule is not null);
    }

    public ObservableCollection<AlertListItem> Alerts { get; } = [];
    public int UnacknowledgedCount => Alerts.Count(alert => alert.AcknowledgedAt is null);

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand<AlertListItem> AcknowledgeCommand { get; }
    public IAsyncRelayCommand<AlertListItem> OpenCommand { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var token = _session.Token;
        if (token is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var alerts = await _session.InvokeAsync(token, () => _rpc.ListActiveAlertsAsync(token, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            Alerts.Clear();
            foreach (var alert in alerts.OrderByDescending(alert => alert.LastSeenAt))
            {
                Alerts.Add(new AlertListItem(alert));
            }

            OnPropertyChanged(nameof(UnacknowledgedCount));
            _activeCountChanged?.Invoke(Alerts.Count);
            AcknowledgeCommand.NotifyCanExecuteChanged();
            OpenCommand.NotifyCanExecuteChanged();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ErrorMessage = "读取活动告警失败。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AcknowledgeAsync(AlertListItem? alert)
    {
        var token = _session.Token;
        if (alert is null || token is null || alert.AcknowledgedAt is not null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            if (await _session.InvokeAsync(token, () => _rpc.AcknowledgeAlertAsync(
                    new AcknowledgeAlertRequest(token, alert.Id),
                    CancellationToken.None)))
            {
                var index = Alerts.IndexOf(alert);
                if (index >= 0)
                {
                    Alerts[index] = new AlertListItem(
                        alert.Value with { AcknowledgedAt = DateTimeOffset.Now });
                }

                OnPropertyChanged(nameof(UnacknowledgedCount));
                _activeCountChanged?.Invoke(Alerts.Count);
                AcknowledgeCommand.NotifyCanExecuteChanged();
            }
            else
            {
                ErrorMessage = "确认告警失败。";
            }
        }
        catch (Exception)
        {
            ErrorMessage = "确认告警失败。";
        }
    }

    private async Task OpenAsync(AlertListItem? alert)
    {
        if (alert?.ScheduleId is not { } scheduleId || _openSchedule is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            if (!await _openSchedule(scheduleId, CancellationToken.None))
            {
                ErrorMessage = "关联计划不可用或读取失败，请刷新告警后重试“打开关联计划”。";
            }
        }
        catch (Exception)
        {
            ErrorMessage = "读取关联计划失败，请重试“打开关联计划”。";
        }
    }
}
