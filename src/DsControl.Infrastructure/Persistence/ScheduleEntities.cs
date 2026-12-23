using DsControl.Core.Scheduling;

namespace DsControl.Infrastructure.Persistence;

public sealed class ScheduleEntity
{
    public Guid Id { get; set; }

    public Guid DeviceId { get; set; }

    public int DoorNumber { get; set; }

    public required string Name { get; set; }

    public ExecutionMode Mode { get; set; }

    public required string TimeZoneId { get; set; }

    public bool Enabled { get; set; }

    public ScheduleSyncState SyncState { get; set; }

    public string? LastError { get; set; }

    public long Revision { get; set; }

    public string? ActiveLocalScheduleJson { get; set; }

    public DeviceEntity? Device { get; set; }

    public ICollection<WeeklyRuleEntity> WeeklyRules { get; set; } = [];

    public ICollection<HolidayExceptionEntity> HolidayExceptions { get; set; } = [];

    public ICollection<ScheduleOccurrenceEntity> Occurrences { get; set; } = [];
}

public sealed class WeeklyRuleEntity
{
    public long Id { get; set; }

    public Guid ScheduleId { get; set; }

    public DayOfWeek DayOfWeek { get; set; }

    public ScheduleEntity? Schedule { get; set; }

    public ICollection<ScheduleSegmentEntity> Segments { get; set; } = [];
}

public sealed class HolidayExceptionEntity
{
    public long Id { get; set; }

    public Guid ScheduleId { get; set; }

    public DateOnly BeginDate { get; set; }

    public DateOnly EndDate { get; set; }

    public string Name { get; set; } = string.Empty;

    public ScheduleEntity? Schedule { get; set; }

    public ICollection<ScheduleSegmentEntity> Segments { get; set; } = [];
}

public sealed class ScheduleSegmentEntity
{
    public long Id { get; set; }

    public long? WeeklyRuleId { get; set; }

    public long? HolidayExceptionId { get; set; }

    public int BeginSeconds { get; set; }

    public int EndSeconds { get; set; }

    public DesiredDoorState DesiredState { get; set; }

    public int SortOrder { get; set; }

    public WeeklyRuleEntity? WeeklyRule { get; set; }

    public HolidayExceptionEntity? HolidayException { get; set; }
}

public sealed class ScheduleOccurrenceEntity
{
    public Guid Id { get; set; }

    public Guid ScheduleId { get; set; }

    public required string OccurrenceKey { get; set; }

    public DateTimeOffset DueAt { get; set; }

    public DesiredDoorState DesiredState { get; set; }

    public int Attempts { get; set; }

    public required string Outcome { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public ScheduleEntity? Schedule { get; set; }
}

public sealed class DevicePlanSnapshotEntity
{
    public Guid Id { get; set; }

    public Guid DeviceId { get; set; }

    public int DoorNumber { get; set; }

    public DateTimeOffset CapturedAt { get; set; }

    public required string PayloadJson { get; set; }

    public long Revision { get; set; }

    public DeviceEntity? Device { get; set; }
}

public sealed class AlertEntity
{
    public Guid Id { get; set; }

    public required string Code { get; set; }

    public required string Severity { get; set; }

    public required string Message { get; set; }

    public Guid? DeviceId { get; set; }

    public Guid? ScheduleId { get; set; }

    public bool Active { get; set; }

    public DateTimeOffset FirstSeenAt { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }

    public DateTimeOffset? AcknowledgedAt { get; set; }

    public DeviceEntity? Device { get; set; }

    public ScheduleEntity? Schedule { get; set; }
}
