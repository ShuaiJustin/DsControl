using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Core.Scheduling;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.ViewModels;

public sealed record SelectionOption(string Value, string Label);

public sealed class ScheduleSegmentEditorViewModel : ObservableObject
{
    private readonly Action _changed;
    private string _beginTime;
    private string _endTime;
    private string _state;

    public ScheduleSegmentEditorViewModel(ScheduleSegmentDto dto, Action changed)
    {
        _changed = changed;
        _beginTime = dto.BeginTime;
        _endTime = dto.EndTime;
        _state = dto.State;
    }

    public string BeginTime
    {
        get => _beginTime;
        set { if (SetProperty(ref _beginTime, value)) _changed(); }
    }

    public string EndTime
    {
        get => _endTime;
        set { if (SetProperty(ref _endTime, value)) _changed(); }
    }

    public string State
    {
        get => _state;
        set { if (SetProperty(ref _state, value)) _changed(); }
    }

    public ScheduleSegmentDto ToDto() => new(BeginTime, EndTime, State);
}

public sealed class WeeklyRuleEditorViewModel
{
    private readonly Action _changed;

    public WeeklyRuleEditorViewModel(
        string day,
        IEnumerable<ScheduleSegmentDto> segments,
        Action changed)
    {
        Day = day;
        _changed = changed;
        Segments = new ObservableCollection<ScheduleSegmentEditorViewModel>(
            segments.Select(segment => new ScheduleSegmentEditorViewModel(segment, changed)));
        Segments.CollectionChanged += OnCollectionChanged;
        AddSegmentCommand = new RelayCommand(AddSegment);
        RemoveSegmentCommand = new RelayCommand<ScheduleSegmentEditorViewModel>(RemoveSegment);
    }

    public string Day { get; }

    public string DayText => ScheduleEditorViewModel.DayText(Day);

    public ObservableCollection<ScheduleSegmentEditorViewModel> Segments { get; }

    public IRelayCommand AddSegmentCommand { get; }

    public IRelayCommand<ScheduleSegmentEditorViewModel> RemoveSegmentCommand { get; }

    private void AddSegment() => Segments.Add(new ScheduleSegmentEditorViewModel(
        new ScheduleSegmentDto("09:00:00", "18:00:00", "Normal"),
        _changed));

    private void RemoveSegment(ScheduleSegmentEditorViewModel? segment)
    {
        if (segment is not null) Segments.Remove(segment);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        _changed();
}

public sealed class HolidayExceptionViewModel : ObservableObject
{
    private static readonly IReadOnlyList<SelectionOption> Behaviors =
    [
        new("ClosedAllDay", "全天锁闭（禁行）"),
        new("OpenAllDay", "全天常开"),
        new("NormalAllDay", "全天常闭"),
        new("Custom", "自定义时段"),
    ];

    private readonly Action _changed;
    private string _name;
    private DateTime? _beginDate;
    private DateTime? _endDate;
    private string _behavior;

    public HolidayExceptionViewModel(HolidayExceptionDto dto, Action changed)
    {
        _changed = changed;
        _name = string.IsNullOrWhiteSpace(dto.Name)
            ? $"特殊日期 {dto.BeginDate}"
            : dto.Name;
        _beginDate = ParseDate(dto.BeginDate);
        _endDate = ParseDate(dto.EndDate);
        _behavior = DetectBehavior(dto.Segments);
        Segments = new ObservableCollection<ScheduleSegmentEditorViewModel>(
            dto.Segments.Select(segment => new ScheduleSegmentEditorViewModel(segment, changed)));
        Segments.CollectionChanged += (_, _) => changed();
        AddSegmentCommand = new RelayCommand(AddSegment);
        RemoveSegmentCommand = new RelayCommand<ScheduleSegmentEditorViewModel>(RemoveSegment);
    }

    public string Name
    {
        get => _name;
        set { if (SetProperty(ref _name, value ?? string.Empty)) _changed(); }
    }

    public DateTime? BeginDate
    {
        get => _beginDate;
        set { if (SetProperty(ref _beginDate, value)) _changed(); }
    }

    public DateTime? EndDate
    {
        get => _endDate;
        set { if (SetProperty(ref _endDate, value)) _changed(); }
    }

    public string Behavior
    {
        get => _behavior;
        set
        {
            if (!SetProperty(ref _behavior, value))
            {
                return;
            }

            ApplyBehavior(value);
            OnPropertyChanged(nameof(IsCustom));
            _changed();
        }
    }

    public bool IsCustom => Behavior == "Custom";

    public IReadOnlyList<SelectionOption> BehaviorOptions => Behaviors;

    public ObservableCollection<ScheduleSegmentEditorViewModel> Segments { get; }

    public IRelayCommand AddSegmentCommand { get; }

    public IRelayCommand<ScheduleSegmentEditorViewModel> RemoveSegmentCommand { get; }

    private void AddSegment()
    {
        if (!IsCustom)
        {
            Behavior = "Custom";
            return;
        }

        Segments.Add(new ScheduleSegmentEditorViewModel(
            new ScheduleSegmentDto("09:00:00", "18:00:00", "Normal"),
            _changed));
    }

    private void RemoveSegment(ScheduleSegmentEditorViewModel? segment)
    {
        if (segment is not null)
        {
            Segments.Remove(segment);
        }
    }

    public HolidayExceptionDto ToDto() => new(
        BeginDate?.ToString("yyyy-MM-dd") ?? string.Empty,
        EndDate?.ToString("yyyy-MM-dd") ?? string.Empty,
        Segments.Select(segment => segment.ToDto()).ToArray(),
        Name);

    private void ApplyBehavior(string behavior)
    {
        switch (behavior)
        {
            case "ClosedAllDay":
                ReplaceSegments(new ScheduleSegmentDto(
                    "00:00:00", "24:00:00", "RemainClosed"));
                break;
            case "OpenAllDay":
                ReplaceSegments(new ScheduleSegmentDto(
                    "00:00:00", "24:00:00", "RemainOpen"));
                break;
            case "NormalAllDay":
                ReplaceSegments(new ScheduleSegmentDto(
                    "00:00:00", "24:00:00", "Normal"));
                break;
            case "Custom":
                ReplaceSegments(new ScheduleSegmentDto(
                    "09:00:00", "18:00:00", "Normal"));
                break;
        }
    }

    private void ReplaceSegments(ScheduleSegmentDto segment)
    {
        Segments.Clear();
        Segments.Add(new ScheduleSegmentEditorViewModel(segment, _changed));
    }

    private static string DetectBehavior(IReadOnlyList<ScheduleSegmentDto> segments)
    {
        if (segments.Count != 1
            || segments[0].BeginTime != "00:00:00"
            || segments[0].EndTime != "24:00:00")
        {
            return "Custom";
        }

        return segments[0].State switch
        {
            "RemainClosed" => "ClosedAllDay",
            "RemainOpen" => "OpenAllDay",
            "Normal" => "NormalAllDay",
            _ => "Custom"
        };
    }

    private static DateTime? ParseDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", out var date)
            ? date.ToDateTime(TimeOnly.MinValue)
            : null;
}

public sealed class ScheduleEditorViewModel : ObservableObject
{
    private const string MissingWorkdayMessage =
        "请先配置至少一条周一至周五的工作日时间段。";

    private static readonly string[] Days =
    [
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"
    ];

    private readonly IDsControlRpc _rpc;
    private readonly SessionContext _session;
    private readonly IConfirmationService _confirmation;
    private readonly Action<ScheduleDto>? _onScheduleChanged;
    private readonly string? _deviceName;
    private Guid _id;
    private Guid _deviceId;
    private int _doorNumber;
    private string _name;
    private string _executionMode;
    private string _timeZoneId;
    private bool _enabled;
    private string _syncState;
    private string? _lastError;
    private long _revision;
    private bool _isBusy;
    private bool _resultIsError;
    private string _resultText = string.Empty;
    private int _selectedHolidayYear;
    private string _holidayImportMessage = string.Empty;
    private string _savedDefinition = string.Empty;

    public ScheduleEditorViewModel(
        IDsControlRpc rpc,
        SessionContext session,
        IConfirmationService confirmation,
        ScheduleDto schedule,
        Action<ScheduleDto>? onScheduleChanged = null,
        string? deviceName = null)
    {
        _rpc = rpc;
        _session = session;
        _confirmation = confirmation;
        _onScheduleChanged = onScheduleChanged;
        _deviceName = deviceName;
        _id = schedule.Id;
        _deviceId = schedule.DeviceId;
        _doorNumber = schedule.DoorNumber;
        _name = schedule.Name;
        _executionMode = schedule.ExecutionMode;
        _timeZoneId = schedule.TimeZoneId;
        _enabled = schedule.Enabled;
        _syncState = schedule.SyncState;
        _lastError = schedule.LastError;
        _revision = schedule.Revision;
        WeeklyRules = new ObservableCollection<WeeklyRuleEditorViewModel>(
            Days.Select(day => new WeeklyRuleEditorViewModel(
                day,
                schedule.WeeklyRules.FirstOrDefault(rule => rule.Day == day)?.Segments ?? [],
                Validate)));
        Holidays = new ObservableCollection<HolidayExceptionViewModel>(
            schedule.Holidays.Select(holiday => new HolidayExceptionViewModel(holiday, Validate)));
        Holidays.CollectionChanged += (_, _) => Validate();
        SaveCommand = new AsyncRelayCommand(SaveAsync, CanSave);
        SyncCommand = new AsyncRelayCommand(SyncAsync, CanSync);
        AddHolidayCommand = new RelayCommand(AddHoliday);
        RemoveHolidayCommand = new RelayCommand<HolidayExceptionViewModel>(RemoveHoliday);
        HolidayImportYears = ChinaPublicHolidayCalendar.SupportedYears;
        _selectedHolidayYear = HolidayImportYears.LastOrDefault();
        ImportChinaHolidaysCommand = new RelayCommand(
            ImportChinaHolidays,
            CanImportChinaHolidays);
        _savedDefinition = DefinitionJson(ToDto());
        Validate();
    }

    public ObservableCollection<WeeklyRuleEditorViewModel> WeeklyRules { get; }

    public ObservableCollection<HolidayExceptionViewModel> Holidays { get; }

    public ObservableCollection<string> ValidationMessages { get; } = [];

    public Guid DeviceId => _deviceId;

    public int DoorNumber => _doorNumber;

    public IReadOnlyList<SelectionOption> StateOptions { get; } =
    [
        new("RemainOpen", "常开"),
        new("RemainClosed", "锁闭（禁止通行）"),
        new("Normal", "常闭（刷脸通行）"),
    ];

    public string Name { get => _name; set { if (SetProperty(ref _name, value)) Validate(); } }

    public string ExecutionMode
    {
        get => _executionMode;
        set
        {
            if (SetProperty(ref _executionMode, value))
            {
                OnPropertyChanged(nameof(IsDeviceMode));
                OnPropertyChanged(nameof(IsLocalMode));
                Validate();
            }
        }
    }

    public bool IsDeviceMode
    {
        get => ExecutionMode == "Device";
        set { if (value) ExecutionMode = "Device"; }
    }

    public bool IsLocalMode
    {
        get => ExecutionMode == "Local";
        set { if (value) ExecutionMode = "Local"; }
    }

    public string TimeZoneId { get => _timeZoneId; set { if (SetProperty(ref _timeZoneId, value)) Validate(); } }

    public bool Enabled { get => _enabled; set { if (SetProperty(ref _enabled, value)) Validate(); } }

    public string SyncState
    {
        get => _syncState;
        private set
        {
            if (SetProperty(ref _syncState, value))
            {
                OnPropertyChanged(nameof(SyncStateText));
            }
        }
    }

    public string SyncStateText => HasUnsavedChanges ? "未保存" : DesktopDisplayTexts.SyncState(SyncState);

    public bool HasUnsavedChanges => DefinitionJson(ToDto()) != _savedDefinition;

    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (SetProperty(ref _lastError, value))
            {
                OnPropertyChanged(nameof(LastErrorText));
                OnPropertyChanged(nameof(LastErrorToolTipText));
            }
        }
    }

    public string LastErrorText => LocalizeError(LastError);

    public string LastErrorToolTipText => string.IsNullOrWhiteSpace(LastError)
        ? string.Empty
        : $"原始错误：{LastError}";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                NotifyCommands();
            }
        }
    }

    public string ResultText { get => _resultText; private set => SetProperty(ref _resultText, value); }

    public bool ResultIsError { get => _resultIsError; private set => SetProperty(ref _resultIsError, value); }

    private void SetResult(string text, bool isError = false)
    {
        ResultText = text;
        ResultIsError = isError;
    }

    public IAsyncRelayCommand SaveCommand { get; }

    public IAsyncRelayCommand SyncCommand { get; }

    public IRelayCommand AddHolidayCommand { get; }

    public IRelayCommand<HolidayExceptionViewModel> RemoveHolidayCommand { get; }

    public IReadOnlyList<int> HolidayImportYears { get; }
    public string HolidayCalendarCoverageText =>
        $"内置法定安排覆盖 {string.Join("、", HolidayImportYears)} 年。其他年份可点击“添加特殊日期”手工录入。";
    public string HolidayCalendarSourceText =>
        $"来源：国务院办公厅 {ChinaPublicHolidayCalendar.SourceDocumentNumber}";
    public string HolidayCalendarSourceUrl => ChinaPublicHolidayCalendar.SourceUrl;

    public int SelectedHolidayYear
    {
        get => _selectedHolidayYear;
        set
        {
            if (SetProperty(ref _selectedHolidayYear, value))
            {
                RefreshHolidayImportAvailability();
            }
        }
    }

    public string HolidayImportMessage
    {
        get => _holidayImportMessage;
        private set => SetProperty(ref _holidayImportMessage, value);
    }

    public IRelayCommand ImportChinaHolidaysCommand { get; }

    private bool CanSave() => !IsBusy && _session.IsAuthenticated && ValidationMessages.Count == 0;

    private bool CanSync() => CanSave() && _revision > 0 && !HasUnsavedChanges;

    private async Task SaveAsync()
    {
        var token = _session.Token;
        if (token is null) return;
        IsBusy = true;
        try
        {
            var saved = await _session.InvokeAsync(token, () => _rpc.SaveScheduleAsync(
                new SaveScheduleRequest(token, ToDto()),
                CancellationToken.None));
            Apply(saved);
            _savedDefinition = DefinitionJson(saved);
            OnPropertyChanged(nameof(SyncStateText));
            _onScheduleChanged?.Invoke(saved);
            SetResult(HasUnsavedChanges ? "草稿已保存，当前编辑尚未保存" : "计划草稿已保存",
                HasUnsavedChanges);
        }
        catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == 1002)
        {
            SetResult("保存计划失败：请检查是否与同门其他已启用计划存在时段、时区或待确认同步冲突", isError: true);
        }
        catch (Exception)
        {
            SetResult("保存计划失败", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SyncAsync()
    {
        if (!CanSync())
        {
            if (HasUnsavedChanges) SetResult("请先保存当前编辑的计划草稿", isError: true);
            return;
        }
        var token = _session.Token;
        if (token is null) return;
        var dto = ToDto();
        IsBusy = true;
        try
        {
            var confirmed = ExecutionMode == "Device"
                ? await _confirmation.ConfirmScheduleSyncAsync(dto, false, CancellationToken.None, _deviceName)
                : await _confirmation.ConfirmLocalScheduleActivationAsync(dto, CancellationToken.None);
            if (!confirmed) return;
            if (HasUnsavedChanges) { SetResult("请先保存当前编辑的计划草稿", isError: true); return; }
            var result = await _session.InvokeAsync(token, () => _rpc.SyncScheduleAsync(
                new SyncScheduleRequest(token, _id, false, dto.Revision),
                CancellationToken.None));
            if (result.SyncState == "PendingAdoption"
                && await _confirmation.ConfirmScheduleSyncAsync(
                    result,
                    true,
                    CancellationToken.None,
                    _deviceName))
            {
                result = await _session.InvokeAsync(token, () => _rpc.SyncScheduleAsync(
                    new SyncScheduleRequest(token, _id, true, dto.Revision),
                    CancellationToken.None));
            }

            Apply(result);
            _onScheduleChanged?.Invoke(result);
            var changed = DefinitionJson(result) != DefinitionJson(dto) || HasUnsavedChanges;
            var applied = result.SyncState is "Synced" or "Disabled";
            SetResult(
                changed
                    ? "计划内容已变化，请重新加载并核对"
                    : result.SyncState switch
                    {
                        "Synced" => "计划已生效",
                        "Disabled" => "计划已停用",
                        _ => "计划尚未同步"
                    },
                changed || !applied);
        }
        catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == 1002)
        {
            SetResult("同步计划失败：请检查是否与同门其他已启用计划存在时段、时区或待确认同步冲突", isError: true);
        }
        catch (Exception)
        {
            SetResult("同步计划失败", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void AddHoliday()
    {
        Holidays.Add(new HolidayExceptionViewModel(
            new HolidayExceptionDto(
                DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd"),
                DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd"),
                [new ScheduleSegmentDto("00:00:00", "24:00:00", "Normal")],
                "新建特殊日期"),
            Validate));
        Validate();
    }

    private void RemoveHoliday(HolidayExceptionViewModel? holiday)
    {
        if (holiday is not null && Holidays.Remove(holiday))
        {
            Validate();
        }
    }

    private void ImportChinaHolidays()
    {
        var entries = ChinaPublicHolidayCalendar.Get(SelectedHolidayYear);
        var workday = FindImportWorkday();
        if (entries.Any(entry => entry.IsMakeupWorkday) && workday is null)
        {
            HolidayImportMessage = MissingWorkdayMessage;
            return;
        }

        var ranges = Holidays
            .Where(holiday => holiday.BeginDate is not null && holiday.EndDate is not null)
            .Select(holiday => (
                Begin: DateOnly.FromDateTime(holiday.BeginDate!.Value),
                End: DateOnly.FromDateTime(holiday.EndDate!.Value)))
            .ToList();
        var added = 0;
        var skipped = 0;
        foreach (var entry in entries)
        {
            if (ranges.Any(range =>
                    entry.BeginDate <= range.End && entry.EndDate >= range.Begin))
            {
                skipped++;
                continue;
            }

            var segments = entry.IsMakeupWorkday
                ? workday!.Segments.Select(segment => segment.ToDto()).ToArray()
                : [new ScheduleSegmentDto("00:00:00", "24:00:00", "Normal")];
            var name = entry.IsMakeupWorkday
                ? $"{entry.Name}（按{workday!.DayText}）"
                : entry.Name;
            Holidays.Add(new HolidayExceptionViewModel(
                new HolidayExceptionDto(
                    entry.BeginDate.ToString("yyyy-MM-dd"),
                    entry.EndDate.ToString("yyyy-MM-dd"),
                    segments,
                    name),
                Validate));
            ranges.Add((entry.BeginDate, entry.EndDate));
            added++;
        }

        HolidayImportMessage =
            $"{SelectedHolidayYear} 年特殊日期：新增 {added} 条，跳过 {skipped} 条。";
    }

    private bool CanImportChinaHolidays()
    {
        var entries = ChinaPublicHolidayCalendar.Get(SelectedHolidayYear);
        return entries.Count > 0
            && (!entries.Any(entry => entry.IsMakeupWorkday)
                || FindImportWorkday() is not null);
    }

    private WeeklyRuleEditorViewModel? FindImportWorkday() =>
        WeeklyRules.FirstOrDefault(rule =>
            rule.Day is "Monday" or "Tuesday" or "Wednesday" or "Thursday" or "Friday"
            && rule.Segments.Count > 0
            && InspectSegments(rule.Segments).IsValid);

    private void RefreshHolidayImportAvailability()
    {
        ImportChinaHolidaysCommand?.NotifyCanExecuteChanged();
        var needsWorkday = ChinaPublicHolidayCalendar.Get(SelectedHolidayYear)
            .Any(entry => entry.IsMakeupWorkday);
        if (needsWorkday && FindImportWorkday() is null)
        {
            HolidayImportMessage = MissingWorkdayMessage;
        }
        else if (HolidayImportMessage == MissingWorkdayMessage)
        {
            HolidayImportMessage = string.Empty;
        }
    }

    private void Validate()
    {
        if (!HasUnsavedChanges && ResultText == "请先保存当前编辑的计划草稿")
        {
            SetResult(string.Empty);
        }

        OnPropertyChanged(nameof(SyncStateText));
        ValidationMessages.Clear();
        if (string.IsNullOrWhiteSpace(Name)) ValidationMessages.Add("计划名称不能为空");
        if (ExecutionMode is not ("Device" or "Local")) ValidationMessages.Add("执行模式无效");
        foreach (var rule in WeeklyRules)
        {
            ValidateSegments(rule.Segments, rule.DayText);
        }

        foreach (var holiday in Holidays)
        {
            if (string.IsNullOrWhiteSpace(holiday.Name))
            {
                ValidationMessages.Add("特殊日期名称不能为空");
            }

            if (holiday.BeginDate is null
                || holiday.EndDate is null
                || holiday.BeginDate.Value.Date > holiday.EndDate.Value.Date)
            {
                ValidationMessages.Add("特殊日期范围无效");
            }

            ValidateSegments(holiday.Segments, holiday.Name);
        }

        SaveCommand?.NotifyCanExecuteChanged();
        SyncCommand?.NotifyCanExecuteChanged();
        RefreshHolidayImportAvailability();
    }

    private void ValidateSegments(
        IEnumerable<ScheduleSegmentEditorViewModel> segments,
        string scope)
    {
        var validation = InspectSegments(segments);
        if (validation.HasInvalid)
        {
            ValidationMessages.Add($"{scope}的时间段无效");
        }

        if (validation.HasOverlap)
        {
            ValidationMessages.Add($"{scope}的时间段不能重叠");
        }

        if (validation.ExceedsLimit)
        {
            ValidationMessages.Add($"{scope}最多允许 8 个时间段");
        }
        else if (IsDeviceMode && !validation.HasInvalid && !validation.HasOverlap && validation.FilledCount > 8)
        {
            ValidationMessages.Add($"{scope}补齐未覆盖的常闭时段后超过设备 8 段上限（当前 {validation.FilledCount} 段）");
        }
    }

    private static SegmentValidation InspectSegments(
        IEnumerable<ScheduleSegmentEditorViewModel> segments)
    {
        var source = segments.ToArray();
        var parsed = new List<(int Begin, int End, DesiredDoorState State)>();
        var hasInvalid = false;
        foreach (var segment in source)
        {
            try
            {
                var begin = LocalTime.Parse(segment.BeginTime).Seconds;
                var end = LocalTime.Parse(segment.EndTime).Seconds;
                if (begin >= end || !Enum.TryParse<DesiredDoorState>(segment.State, out var state))
                {
                    throw new FormatException();
                }

                parsed.Add((begin, end, state));
            }
            catch (Exception)
            {
                hasInvalid = true;
            }
        }

        var ordered = parsed.OrderBy(segment => segment.Begin).ToArray();
        var hasOverlap = ordered
            .Zip(ordered.Skip(1))
            .Any(pair => pair.First.End > pair.Second.Begin);
        var filledCount = 0;
        if (!hasInvalid && !hasOverlap)
        {
            const int secondsPerDay = 86_400;
            DesiredDoorState? lastState = null;
            var cursor = 0;
            void AddState(DesiredDoorState state)
            {
                if (lastState != state)
                {
                    filledCount++;
                    lastState = state;
                }
            }

            foreach (var segment in ordered)
            {
                if (segment.Begin > cursor)
                {
                    AddState(DesiredDoorState.Normal);
                }

                AddState(segment.State);
                cursor = segment.End;
            }

            if (cursor < secondsPerDay)
            {
                AddState(DesiredDoorState.Normal);
            }
        }

        return new SegmentValidation(hasInvalid, hasOverlap, source.Length > 8, filledCount);
    }

    private ScheduleDto ToDto() => new(
        _id,
        _deviceId,
        _doorNumber,
        Name,
        ExecutionMode,
        TimeZoneId,
        Enabled,
        WeeklyRules
            .Where(rule => rule.Segments.Count > 0)
            .Select(rule => new WeeklyRuleDto(
                rule.Day,
                rule.Segments.Select(segment => segment.ToDto()).ToArray()))
            .ToArray(),
        Holidays.Select(holiday => holiday.ToDto()).ToArray(),
        SyncState,
        LastError,
        _revision);

    private void Apply(ScheduleDto schedule)
    {
        _id = schedule.Id;
        _revision = schedule.Revision;
        SyncState = schedule.SyncState;
        LastError = schedule.LastError;
        NotifyCommands();
    }

    private static string DefinitionJson(ScheduleDto schedule) => JsonSerializer.Serialize(
        schedule with
        {
            SyncState = string.Empty, LastError = null, Revision = 0,
            WeeklyRules = schedule.WeeklyRules.OrderBy(rule => rule.Day, StringComparer.Ordinal).ToArray(),
            Holidays = schedule.Holidays.OrderBy(holiday => holiday.BeginDate, StringComparer.Ordinal)
                .ThenBy(holiday => holiday.EndDate, StringComparer.Ordinal).ToArray()
        });

    private void NotifyCommands()
    {
        SaveCommand.NotifyCanExecuteChanged();
        SyncCommand.NotifyCanExecuteChanged();
    }

    private static string LocalizeError(string? safeError)
    {
        if (string.IsNullOrWhiteSpace(safeError))
        {
            return string.Empty;
        }

        var category = safeError.Split(';', 2, StringSplitOptions.TrimEntries)[0];
        return category switch
        {
            "DEVICE_PLAN_READBACK_MISMATCH" => "设备计划回读不一致",
            "DEVICE_PLAN_SYNC_FAILED" => "设备计划同步失败",
            "DEVICE_PLAN_WRITE_FORBIDDEN" => "设备账号无计划写入权限",
            "DEVICE_PLAN_WRITE_REJECTED" => "设备拒绝计划数据",
            "DEVICE_PLAN_ROLLBACK_FAILED" => "设备计划回滚失败",
            "DEVICE_PLAN_UNASSIGN_FAILED" => "解除设备计划失败",
            "DEVICE_PLAN_REQUIRES_RESYNC" => "设备计划需要重新同步",
            "DEVICE_SCHEDULE_OUT_OF_SYNC" => "设备计划状态不一致",
            "DEVICE_SCHEDULE_ROLLBACK_FAILED" => "设备计划回滚失败",
            _ => safeError,
        };
    }

    internal static string DayText(string day) => day switch
    {
        "Monday" => "星期一",
        "Tuesday" => "星期二",
        "Wednesday" => "星期三",
        "Thursday" => "星期四",
        "Friday" => "星期五",
        "Saturday" => "星期六",
        "Sunday" => "星期日",
        _ => day
    };

    private readonly record struct SegmentValidation(
        bool HasInvalid,
        bool HasOverlap,
        bool ExceedsLimit,
        int FilledCount)
    {
        public bool IsValid => !HasInvalid && !HasOverlap && !ExceedsLimit;
    }
}
