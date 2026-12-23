using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.ViewModels;

public sealed class ScheduleListItem(ScheduleDto schedule)
{
    public ScheduleDto Schedule => schedule;
    public Guid Id => schedule.Id;
    public string Name => schedule.Name;
    public string ExecutionMode => schedule.ExecutionMode;
    public string ExecutionModeText => DesktopDisplayTexts.ExecutionMode(schedule.ExecutionMode);
    public string SyncState => schedule.SyncState;
    public string SyncStateText => DesktopDisplayTexts.SyncState(schedule.SyncState);
    public bool Enabled => schedule.Enabled;
}

public sealed class ScheduleListViewModel : ObservableObject
{
    private readonly IDsControlRpc _rpc;
    private readonly IConfirmationService _confirmation;
    private readonly SessionContext _session;
    private readonly DeviceDto _device;
    private ScheduleEditorViewModel? _editor;
    private bool _isBusy;
    private string _errorMessage = string.Empty;

    public ScheduleListViewModel(
        IDsControlRpc rpc,
        IConfirmationService confirmation,
        SessionContext session,
        DeviceDto device)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _device = device ?? throw new ArgumentNullException(nameof(device));
        RefreshCommand = new AsyncRelayCommand(
            () => InitializeAsync(CancellationToken.None),
            () => !_isBusy && _session.IsAuthenticated);
        NewCommand = new RelayCommand(OpenNew, () => !_isBusy && _session.IsAuthenticated);
        EditCommand = new RelayCommand<ScheduleDto>(OpenEditor);
        DeleteCommand = new AsyncRelayCommand<ScheduleListItem>(DeleteAsync);
        CloseEditorCommand = new AsyncRelayCommand(CloseEditorAsync);
    }

    public ObservableCollection<ScheduleListItem> Schedules { get; } = [];

    public ScheduleEditorViewModel? Editor
    {
        get => _editor;
        private set
        {
            if (SetProperty(ref _editor, value))
            {
                OnPropertyChanged(nameof(IsEditing));
            }
        }
    }

    public bool IsEditing => Editor is not null;
    public string DeviceName => _device.Name;
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IRelayCommand NewCommand { get; }
    public IRelayCommand<ScheduleDto> EditCommand { get; }
    public IAsyncRelayCommand<ScheduleListItem> DeleteCommand { get; }
    public IAsyncRelayCommand CloseEditorCommand { get; }
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var token = _session.Token;
        if (token is null || _isBusy)
        {
            return;
        }

        IsBusy = true;
        NotifyCommands();
        ErrorMessage = string.Empty;
        try
        {
            var schedules = await _session.InvokeAsync(token, () => _rpc.ListSchedulesAsync(token, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            Schedules.Clear();
            foreach (var schedule in schedules.OrderBy(schedule => schedule.Name))
            {
                Schedules.Add(new ScheduleListItem(schedule));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ErrorMessage = "读取定时计划失败。";
        }
        finally
        {
            IsBusy = false;
            NotifyCommands();
        }
    }

    private void OpenNew() => OpenEditor(new ScheduleDto(
        Guid.NewGuid(),
        _device.Id,
        _device.DoorNumber,
        "新定时计划",
        "Device",
        "China Standard Time",
        true,
        [],
        [],
        "Draft",
        null,
        0));

    private void OpenEditor(ScheduleDto? schedule)
    {
        if (schedule is null)
        {
            return;
        }

        Editor = new ScheduleEditorViewModel(
            _rpc,
            _session,
            _confirmation,
            schedule,
            UpsertSchedule,
            _device.Name);
    }

    private async Task CloseEditorAsync()
    {
        var editor = Editor;
        if (editor is null)
        {
            return;
        }

        if (editor.IsBusy)
        {
            // A save or sync is in flight; closing now would drop its result silently.
            return;
        }

        if (editor.HasUnsavedChanges
            && !await _confirmation.ConfirmDiscardScheduleChangesAsync(
                editor.Name,
                CancellationToken.None))
        {
            // Keep editing: the form is the most expensive thing this screen holds.
            return;
        }

        Editor = null;
        await RefreshListAfterEditorClosedAsync();
    }

    private async Task RefreshListAfterEditorClosedAsync()
    {
        try
        {
            await InitializeAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // Keep the last known list; editor close must not surface load failures twice.
        }
    }

    private void UpsertSchedule(ScheduleDto schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var existing = Schedules.FirstOrDefault(item => item.Id == schedule.Id);
        if (existing is not null)
        {
            var index = Schedules.IndexOf(existing);
            Schedules[index] = new ScheduleListItem(schedule);
            return;
        }

        var item = new ScheduleListItem(schedule);
        var insertAt = 0;
        while (insertAt < Schedules.Count
            && string.Compare(Schedules[insertAt].Name, schedule.Name, StringComparison.CurrentCulture) < 0)
        {
            insertAt++;
        }

        Schedules.Insert(insertAt, item);
    }

    private async Task DeleteAsync(ScheduleListItem? item)
    {
        var token = _session.Token;
        if (item is null || token is null)
        {
            return;
        }

        var schedule = item.Schedule;
        if (!await _confirmation.ConfirmScheduleDeleteAsync(schedule, CancellationToken.None))
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            if (await _session.InvokeAsync(token, () => _rpc.DeleteScheduleAsync(token, schedule.Id, CancellationToken.None)))
            {
                Schedules.Remove(item);
            }
            else
            {
                ErrorMessage = "删除计划失败；已同步的设备计划需要先解除设备分配。";
            }
        }
        catch (Exception)
        {
            ErrorMessage = "删除计划失败。";
        }
    }

    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        NewCommand.NotifyCanExecuteChanged();
    }
}
