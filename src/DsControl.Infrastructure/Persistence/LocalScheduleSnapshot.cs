using System.Text.Json;
using DsControl.Core.Scheduling;

namespace DsControl.Infrastructure.Persistence;

internal sealed record LocalScheduleSnapshot(
    long Revision, Guid Id, Guid DeviceId, int DoorNumber, string Name, string TimeZoneId,
    LocalScheduleSnapshot.Week[] WeeklyRules, LocalScheduleSnapshot.Holiday[] Holidays)
{
    internal sealed record Segment(int BeginSeconds, int EndSeconds, DesiredDoorState State)
    {
        public ScheduleSegment ToDefinition() => new(new LocalTime(BeginSeconds), new LocalTime(EndSeconds), State);
        public static Segment From(ScheduleSegment value) => new(value.Begin.Seconds, value.End.Seconds, value.State);
    }

    internal sealed record Week(DayOfWeek Day, Segment[] Segments);
    internal sealed record Holiday(DateOnly BeginDate, DateOnly EndDate, string Name, Segment[] Segments);

    public static string Serialize(ScheduleDefinition definition, long revision) => JsonSerializer.Serialize(
        new LocalScheduleSnapshot(revision, definition.Id, definition.DeviceId, definition.DoorNumber,
            definition.Name, definition.TimeZoneId,
            definition.WeeklyRules.Select(rule => new Week(rule.Day, rule.Segments.Select(Segment.From).ToArray())).ToArray(),
            definition.Holidays.Select(holiday => new Holiday(holiday.BeginDate, holiday.EndDate, holiday.Name,
                holiday.Segments.Select(Segment.From).ToArray())).ToArray()));

    public static ScheduleExecutionItem Deserialize(string json)
    {
        var snapshot = JsonSerializer.Deserialize<LocalScheduleSnapshot>(json)
            ?? throw new InvalidDataException("Local activation snapshot is missing.");
        var definition = new ScheduleDefinition(snapshot.Id, snapshot.DeviceId, snapshot.DoorNumber,
            snapshot.Name, ExecutionMode.Local, snapshot.TimeZoneId, true,
            snapshot.WeeklyRules.Select(rule => new WeeklyRule(rule.Day, rule.Segments.Select(segment => segment.ToDefinition()))),
            snapshot.Holidays.Select(holiday => new HolidayException(holiday.BeginDate, holiday.EndDate,
                holiday.Segments.Select(segment => segment.ToDefinition()), holiday.Name)));
        if (snapshot.Revision < 1 || new ScheduleValidator().Validate(definition, DeviceScheduleLimits.Hikvision341).Count > 0)
            throw new InvalidDataException("Local activation snapshot is invalid.");
        return new ScheduleExecutionItem(definition, snapshot.Revision);
    }
}
