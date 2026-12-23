using DsControl.Core.Scheduling;

namespace DsControl.TestSupport.Scheduling;

public static class ScheduleFixtures
{
    public static readonly Guid DeviceId = Guid.Parse("A260B676-5D8D-42E2-8F8D-3B6F991CA9C1");

    public static ScheduleDefinition WeekdaysOpen0830To1800(
        Guid? id = null,
        ExecutionMode mode = ExecutionMode.Local,
        bool enabled = true)
    {
        var weekdayRules = new[]
        {
            DayOfWeek.Monday,
            DayOfWeek.Tuesday,
            DayOfWeek.Wednesday,
            DayOfWeek.Thursday,
            DayOfWeek.Friday
        }.Select(day => new WeeklyRule(day, StandardDaySegments())).ToArray();

        return new ScheduleDefinition(
            id ?? Guid.Parse("F087CE91-6E77-4533-AC0F-C67FE76371F0"),
            DeviceId,
            1,
            "工作日开放",
            mode,
            "China Standard Time",
            enabled,
            weekdayRules,
            []);
    }

    public static ScheduleDefinition WeekdaysOpenWithClosedHoliday(DateOnly holiday)
    {
        var schedule = WeekdaysOpen0830To1800();
        return schedule with
        {
            Holidays =
            [
                new HolidayException(
                    holiday,
                    holiday,
                    [Segment("00:00:00", "24:00:00", DesiredDoorState.RemainClosed)])
            ]
        };
    }

    public static ScheduleDefinition WithMondaySegments(params ScheduleSegment[] segments) =>
        new(
            Guid.Parse("0C47A83D-06A9-4071-B098-56A73BC9040A"),
            DeviceId,
            1,
            "测试计划",
            ExecutionMode.Local,
            "China Standard Time",
            true,
            [new WeeklyRule(DayOfWeek.Monday, segments)],
            []);

    public static ScheduleSegment Segment(
        string begin,
        string end,
        DesiredDoorState state) =>
        new(LocalTime.Parse(begin), LocalTime.Parse(end), state);

    private static IReadOnlyList<ScheduleSegment> StandardDaySegments() =>
    [
        Segment("00:00:00", "08:30:00", DesiredDoorState.RemainClosed),
        Segment("08:30:00", "18:00:00", DesiredDoorState.RemainOpen),
        Segment("18:00:00", "24:00:00", DesiredDoorState.RemainClosed)
    ];
}
