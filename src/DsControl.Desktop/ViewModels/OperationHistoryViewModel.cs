using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.ViewModels;

public sealed class AuditHistoryRow(AuditItemDto value)
{
    public long Id => value.Id;
    public DateTimeOffset Timestamp => value.Timestamp;
    public string TimestampText => DesktopDisplayTexts.FormatDate(value.Timestamp);
    public string Operator => value.Operator;
    public string Device => value.Device;
    public int? DoorNumber => value.DoorNumber;
    public string Source => value.Source;
    public string Action => value.Action;
    public string Outcome => value.Outcome;
    public string? SafeError => value.SafeError;
    public Guid CorrelationId => value.CorrelationId;
    public string SourceText => DesktopDisplayTexts.Source(value.Source);
    public string ActionText => DesktopDisplayTexts.Action(value.Action);
    public string OutcomeText => DesktopDisplayTexts.Outcome(value.Outcome);
    public string ErrorText => DesktopDisplayTexts.SafeError(value.SafeError);
    public string ErrorToolTipText => DesktopDisplayTexts.ErrorToolTip(value.SafeError, value.CorrelationId);
    public string CorrelationText => value.CorrelationId.ToString("D");
}

public sealed class OperationHistoryViewModel : ObservableObject
{
    private const int PageSize = 100;
    private readonly IDsControlRpc _rpc;
    private readonly SessionContext _session;
    private readonly IFileSaveService _fileSave;
    private DateTime? _fromDate;
    private DateTime? _toDate;
    private string _userIdFilter = string.Empty;
    private string _deviceIdFilter = string.Empty;
    private string _sourceFilter = string.Empty;
    private string _actionFilter = string.Empty;
    private string _outcomeFilter = string.Empty;
    private int _pageNumber = 1;
    private int _totalCount;
    private bool _isBusy;
    private string _errorMessage = string.Empty;
    private string _resultMessage = string.Empty;
    private long _queryVersion;
    private AuditQueryRequest? _appliedRequest;
    private bool _hasPendingFilters;

    public OperationHistoryViewModel(
        IDsControlRpc rpc,
        SessionContext session,
        IFileSaveService fileSave,
        DeviceDto? currentDevice = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _fileSave = fileSave ?? throw new ArgumentNullException(nameof(fileSave));
        DeviceOptions = currentDevice is null
            ? [new(string.Empty, "全部设备")]
            : [new(string.Empty, "全部设备"), new(currentDevice.Id.ToString("D"), currentDevice.Name)];
        RefreshCommand = new AsyncRelayCommand(
            () => RefreshAsync(),
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        ExportCommand = new AsyncRelayCommand(ExportAsync, () => _appliedRequest is not null && !IsBusy);
        PreviousPageCommand = new AsyncRelayCommand(
            () => MovePageAsync(-1),
            () => HasPreviousPage && !_isBusy);
        NextPageCommand = new AsyncRelayCommand(
            () => MovePageAsync(1),
            () => HasNextPage && !_isBusy);
    }

    public ObservableCollection<AuditHistoryRow> Rows { get; } = [];

    public IReadOnlyList<SelectionOption> SourceOptions { get; } =
    [
        new(string.Empty, "全部来源"),
        new("manual", "手动控制"),
        new("local-schedule", "本机计划"),
        new("device-schedule", "设备计划"),
        new("system", "系统"),
    ];

    public IReadOnlyList<SelectionOption> ActionOptions { get; } =
    [
        new(string.Empty, "全部动作"),
        new("Open", "开门"),
        new("Close", "关门"),
        new("AlwaysOpen", "设为常开"),
        new("AlwaysClosed", "锁闭禁行"),
        new("CreateBackup", "创建备份"),
        new("RestoreBackup", "恢复备份"),
        new("SaveSchedule", "保存计划"),
        new("DeleteSchedule", "删除计划"),
        new("SyncSchedule", "同步计划"),
        new("UnassignSchedule", "解除设备计划"),
        new("ManualCloseOverride", "临时恢复授权通行"),
    ];

    public IReadOnlyList<SelectionOption> DeviceOptions { get; }

    public IReadOnlyList<SelectionOption> OutcomeOptions { get; } =
    [
        new(string.Empty, "全部结果"),
        new("Succeeded", "成功"),
        new("Failed", "失败"),
        new("Canceled", "已取消"),
        new("AcceptedUnconfirmed", "已受理，状态未确认"),
    ];

    public DateTime? FromDate { get => _fromDate; set => SetFilterDate(ref _fromDate, value); }
    public DateTime? ToDate { get => _toDate; set => SetFilterDate(ref _toDate, value); }
    public string UserIdFilter { get => _userIdFilter; set => SetFilter(ref _userIdFilter, value); }
    public string DeviceIdFilter { get => _deviceIdFilter; set => SetFilter(ref _deviceIdFilter, value); }
    public string SourceFilter { get => _sourceFilter; set => SetFilter(ref _sourceFilter, value); }
    public string ActionFilter { get => _actionFilter; set => SetFilter(ref _actionFilter, value); }
    public string OutcomeFilter { get => _outcomeFilter; set => SetFilter(ref _outcomeFilter, value); }

    public int PageNumber
    {
        get => _pageNumber;
        set
        {
            var normalized = Math.Max(1, value);
            if (SetProperty(ref _pageNumber, normalized))
            {
                NotifyPaging();
            }
        }
    }

    public int TotalCount
    {
        get => _totalCount;
        private set
        {
            if (SetProperty(ref _totalCount, value))
            {
                NotifyPaging();
            }
        }
    }

    public int TotalPages => Math.Max(1, (TotalCount + PageSize - 1) / PageSize);
    public bool HasPreviousPage => PageNumber > 1;
    public bool HasNextPage => PageNumber < TotalPages;
    public string PageText => $"第 {PageNumber} / {TotalPages} 页，共 {TotalCount} 条";
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public string ResultMessage { get => _resultMessage; private set => SetProperty(ref _resultMessage, value); }
    public string FilterHintText => _hasPendingFilters
        ? "筛选条件已修改，请点击查询。分页和导出使用上次查询成功的条件。"
        : string.Empty;
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand ExportCommand { get; }
    public IAsyncRelayCommand PreviousPageCommand { get; }
    public IAsyncRelayCommand NextPageCommand { get; }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!TryCreateRequest(1, out var request))
        {
            Interlocked.Increment(ref _queryVersion);
            IsBusy = false;
            NotifyPaging();
            return;
        }

        await QueryAsync(request, applyFilters: true, cancellationToken);
    }

    private async Task QueryAsync(AuditQueryRequest request, bool applyFilters, CancellationToken cancellationToken)
    {
        var version = Interlocked.Increment(ref _queryVersion);
        IsBusy = true;
        ErrorMessage = string.Empty;
        ResultMessage = string.Empty;
        NotifyPaging();
        try
        {
            var response = await _session.InvokeAsync(request.SessionToken, () => _rpc.QueryAuditAsync(request, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (version != Volatile.Read(ref _queryVersion))
            {
                return;
            }

            Rows.Clear();
            foreach (var row in response.Items)
            {
                Rows.Add(new AuditHistoryRow(row));
            }

            PageNumber = response.PageNumber;
            TotalCount = response.TotalCount;
            _appliedRequest = request;
            if (applyFilters)
            {
                _hasPendingFilters = false;
                OnPropertyChanged(nameof(FilterHintText));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (version == Volatile.Read(ref _queryVersion))
            {
                ErrorMessage = "读取操作记录失败。";
            }
        }
        finally
        {
            if (version == Volatile.Read(ref _queryVersion))
            {
                IsBusy = false;
                NotifyPaging();
            }
        }
    }

    private async Task ExportAsync()
    {
        if (_appliedRequest is not { } applied || _session.Token is not { } token || IsBusy)
        {
            ErrorMessage = "请先成功查询操作记录，再导出。";
            return;
        }

        var request = applied with { SessionToken = token, PageNumber = 1 };
        IsBusy = true;
        ErrorMessage = string.Empty;
        ResultMessage = string.Empty;
        NotifyPaging();
        try
        {
            var bytes = await _session.InvokeAsync(request.SessionToken, () => _rpc.ExportAuditCsvAsync(request, CancellationToken.None));
            var saved = await _fileSave.SaveAsync(
                $"门禁操作记录_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                bytes,
                CancellationToken.None);
            ResultMessage = saved ? "操作记录已导出。" : string.Empty;
        }
        catch (Exception)
        {
            ErrorMessage = "导出操作记录失败。";
        }
        finally
        {
            IsBusy = false;
            NotifyPaging();
        }
    }

    private async Task MovePageAsync(int delta)
    {
        if (_appliedRequest is not { } applied || _session.Token is not { } token || IsBusy)
        {
            return;
        }

        var page = PageNumber + delta;
        if (page < 1 || page > TotalPages)
        {
            return;
        }

        await QueryAsync(applied with { SessionToken = token, PageNumber = page },
            applyFilters: false, CancellationToken.None);
    }

    private bool TryCreateRequest(int pageNumber, out AuditQueryRequest request)
    {
        request = null!;
        var token = _session.Token;
        if (token is null)
        {
            ErrorMessage = "登录会话已失效。";
            return false;
        }

        if (!TryConvertDate(FromDate, endOfDay: false, out var from)
            || !TryConvertDate(ToDate, endOfDay: true, out var to)
            || from > to)
        {
            ErrorMessage = "日期范围无效。";
            return false;
        }

        if (!TryParseGuid(UserIdFilter, out var userId)
            || !TryParseGuid(DeviceIdFilter, out var deviceId))
        {
            ErrorMessage = "操作者或设备标识无效。";
            return false;
        }

        request = new AuditQueryRequest(
            token, from, to, userId, deviceId,
            Normalize(SourceFilter), Normalize(ActionFilter), Normalize(OutcomeFilter),
            pageNumber, PageSize);
        return true;
    }

    private static bool TryConvertDate(DateTime? value, bool endOfDay, out DateTimeOffset? result)
    {
        result = null;
        if (value is null)
        {
            return true;
        }

        var local = DateOnly.FromDateTime(value.Value)
            .ToDateTime(endOfDay ? TimeOnly.MaxValue : TimeOnly.MinValue);
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        var utcTicks = local.Ticks - offset.Ticks;
        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        result = new DateTimeOffset(local, offset);
        return true;
    }

    private static bool TryParseGuid(string value, out Guid? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!Guid.TryParse(value.Trim(), out var parsed))
        {
            return false;
        }

        result = parsed;
        return true;
    }

    private static string? Normalize(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void SetFilter(ref string field, string value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (SetProperty(ref field, value ?? string.Empty, propertyName))
        {
            InvalidateFilters();
        }
    }

    private void SetFilterDate(ref DateTime? field, DateTime? value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (SetProperty(ref field, value, propertyName))
        {
            InvalidateFilters();
        }
    }

    private void InvalidateFilters()
    {
        Interlocked.Increment(ref _queryVersion);
        IsBusy = false;
        _hasPendingFilters = true;
        OnPropertyChanged(nameof(FilterHintText));
        ResultMessage = string.Empty;
        NotifyPaging();
    }

    private void NotifyPaging()
    {
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(HasPreviousPage));
        OnPropertyChanged(nameof(HasNextPage));
        OnPropertyChanged(nameof(PageText));
        PreviousPageCommand?.NotifyCanExecuteChanged();
        NextPageCommand?.NotifyCanExecuteChanged();
        ExportCommand?.NotifyCanExecuteChanged();
    }
}
