using System.Globalization;

namespace DsControl.Core.Scheduling;

public enum ExecutionMode
{
    Device = 1,
    Local = 2
}

public enum DesiredDoorState
{
    RemainOpen = 1,
    RemainClosed = 2,
    Normal = 3
}

public enum ScheduleSyncState
{
    Draft = 1,
    PendingAdoption = 2,
    Synced = 3,
    OutOfSync = 4,
    Disabled = 5
}

public readonly record struct LocalTime
{
    public LocalTime(int seconds)
    {
        if (seconds is < 0 or > 86_400)
        {
            throw new ArgumentOutOfRangeException(
                nameof(seconds),
                "Local time must be between 00:00:00 and 24:00:00.");
        }

        Seconds = seconds;
    }

    public int Seconds { get; }

    public static LocalTime Parse(string value)
    {
        if (string.Equals(value, "24:00:00", StringComparison.Ordinal))
        {
            return new LocalTime(86_400);
        }

        if (value is null
            || !TimeOnly.TryParseExact(
                value,
                "HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            throw new FormatException("Local time must use HH:mm:ss format.");
        }

        return new LocalTime(
            (parsed.Hour * 3_600) + (parsed.Minute * 60) + parsed.Second);
    }

    public override string ToString() =>
        Seconds == 86_400
            ? "24:00:00"
            : TimeOnly
                .FromTimeSpan(TimeSpan.FromSeconds(Seconds))
                .ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}

public sealed record ScheduleSegment(
    LocalTime Begin,
    LocalTime End,
    DesiredDoorState State);

public sealed record WeeklyRule
{
    public WeeklyRule(
        DayOfWeek day,
        IEnumerable<ScheduleSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        Day = day;
        Segments = segments.ToArray();
    }

    public DayOfWeek Day { get; init; }

    public IReadOnlyList<ScheduleSegment> Segments { get; init; }
}

public sealed record HolidayException
{
    public HolidayException(
        DateOnly beginDate,
        DateOnly endDate,
        IEnumerable<ScheduleSegment> segments,
        string name = "")
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(name);
        BeginDate = beginDate;
        EndDate = endDate;
        Segments = segments.ToArray();
        Name = name;
    }

    public DateOnly BeginDate { get; init; }

    public DateOnly EndDate { get; init; }

    public IReadOnlyList<ScheduleSegment> Segments { get; init; }

    public string Name { get; init; }
}

public sealed record ScheduleDefinition
{
    public ScheduleDefinition(
        Guid id,
        Guid deviceId,
        int doorNumber,
        string name,
        ExecutionMode mode,
        string timeZoneId,
        bool enabled,
        IEnumerable<WeeklyRule> weeklyRules,
        IEnumerable<HolidayException> holidays)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(timeZoneId);
        ArgumentNullException.ThrowIfNull(weeklyRules);
        ArgumentNullException.ThrowIfNull(holidays);

        Id = id;
        DeviceId = deviceId;
        DoorNumber = doorNumber;
        Name = name;
        Mode = mode;
        TimeZoneId = timeZoneId;
        Enabled = enabled;
        WeeklyRules = weeklyRules
            .Select(rule => new WeeklyRule(rule.Day, rule.Segments))
            .ToArray();
        Holidays = holidays
            .Select(holiday => new HolidayException(
                holiday.BeginDate,
                holiday.EndDate,
                holiday.Segments,
                holiday.Name))
            .ToArray();
    }

    public Guid Id { get; init; }

    public Guid DeviceId { get; init; }

    public int DoorNumber { get; init; }

    public string Name { get; init; }

    public ExecutionMode Mode { get; init; }

    public string TimeZoneId { get; init; }

    public bool Enabled { get; init; }

    public IReadOnlyList<WeeklyRule> WeeklyRules { get; init; }

    public IReadOnlyList<HolidayException> Holidays { get; init; }
}

public sealed record DeviceScheduleLimits(
    int MaximumSegmentsPerDay,
    int MinimumPlanNumber,
    int MaximumPlanNumber)
{
    public static DeviceScheduleLimits Hikvision341 { get; } = new(8, 1, 1);
}

public sealed record ScheduleValidationError(
    string Code,
    string Message,
    string Path);
