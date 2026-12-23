using DsControl.Core.Scheduling;

namespace DsControl.Infrastructure.Isapi.Plans;

public sealed class HikvisionPlanMapper
{
    private const int SecondsPerDay = 86_400;
    private static readonly (DayOfWeek Day, string DeviceName)[] OrderedDays =
    [
        (DayOfWeek.Monday, "Monday"),
        (DayOfWeek.Tuesday, "Tuesday"),
        (DayOfWeek.Wednesday, "Wednesday"),
        (DayOfWeek.Thursday, "Thursday"),
        (DayOfWeek.Friday, "Friday"),
        (DayOfWeek.Saturday, "Saturday"),
        (DayOfWeek.Sunday, "Sunday")
    ];

    public DoorStatusWeekPlanCfg MapWeekPlan(
        ScheduleDefinition schedule,
        int planNo,
        HikvisionWeekPlanCapabilities? capabilities = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        capabilities ??= HikvisionWeekPlanCapabilities.VerifiedDsK1T341;
        if (planNo < capabilities.MinimumPlanNumber
            || planNo > capabilities.MaximumPlanNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(planNo));
        }

        var slots = new List<WeekPlanCfg>(
            OrderedDays.Length * capabilities.MaximumSegmentsPerDay);
        foreach (var (day, deviceName) in OrderedDays)
        {
            var segments = schedule.WeeklyRules
                .SingleOrDefault(rule => rule.Day == day)
                ?.Segments ?? [];
            var covered = FillGaps(segments);
            EnsureSupported(covered, capabilities);
            EnsureLimit(covered.Count, capabilities.MaximumSegmentsPerDay, deviceName);
            slots.AddRange(covered.Select((segment, index) => new WeekPlanCfg(
                deviceName,
                index + 1,
                true,
                MapState(segment.State),
                new TimeSegment(segment.Begin.ToString(), segment.End.ToString()))));
            for (var id = covered.Count + 1;
                 id <= capabilities.MaximumSegmentsPerDay;
                 id++)
            {
                slots.Add(WeekPlanCfg.Disabled(deviceName, id));
            }
        }

        return new DoorStatusWeekPlanCfg(planNo, slots);
    }

    public IReadOnlyList<DoorStatusHolidayPlanCfg> MapHolidayPlans(
        ScheduleDefinition schedule,
        int firstPlanNo,
        int maximumSegmentsPerPlan = 8)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (firstPlanNo < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(firstPlanNo));
        }

        if (maximumSegmentsPerPlan < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumSegmentsPerPlan));
        }

        return schedule.Holidays
            .OrderBy(holiday => holiday.BeginDate)
            .ThenBy(holiday => holiday.EndDate)
            .Select((holiday, index) => MapHolidayPlan(
                holiday,
                checked(firstPlanNo + index),
                maximumSegmentsPerPlan))
            .ToArray();
    }

    private static DoorStatusHolidayPlanCfg MapHolidayPlan(
        HolidayException holiday,
        int planNo,
        int maximumSegmentsPerPlan)
    {
        var covered = FillGaps(holiday.Segments);
        EnsureLimit(covered.Count, maximumSegmentsPerPlan, $"holiday {holiday.BeginDate:yyyy-MM-dd}");
        var slots = covered
            .Select((segment, index) => new HolidayPlanCfg(
                index + 1,
                true,
                MapState(segment.State),
                new TimeSegment(segment.Begin.ToString(), segment.End.ToString())))
            .ToList();
        for (var id = slots.Count + 1; id <= maximumSegmentsPerPlan; id++)
        {
            slots.Add(HolidayPlanCfg.Disabled(id));
        }

        return new DoorStatusHolidayPlanCfg(
            planNo,
            true,
            holiday.BeginDate.ToString("yyyy-MM-dd"),
            holiday.EndDate.ToString("yyyy-MM-dd"),
            slots);
    }

    private static IReadOnlyList<ScheduleSegment> FillGaps(
        IReadOnlyList<ScheduleSegment> source)
    {
        var ordered = source
            .OrderBy(segment => segment.Begin.Seconds)
            .ThenBy(segment => segment.End.Seconds)
            .ToArray();
        var filled = new List<ScheduleSegment>();
        var cursor = 0;
        foreach (var segment in ordered)
        {
            if (segment.Begin.Seconds < cursor
                || segment.Begin.Seconds >= segment.End.Seconds
                || segment.End.Seconds > SecondsPerDay)
            {
                throw new InvalidOperationException("Schedule segments are invalid or overlap.");
            }

            if (segment.Begin.Seconds > cursor)
            {
                AddMerged(filled, new ScheduleSegment(
                    new LocalTime(cursor),
                    segment.Begin,
                    DesiredDoorState.Normal));
            }

            AddMerged(filled, segment);
            cursor = segment.End.Seconds;
        }

        if (cursor < SecondsPerDay)
        {
            AddMerged(filled, new ScheduleSegment(
                new LocalTime(cursor),
                new LocalTime(SecondsPerDay),
                DesiredDoorState.Normal));
        }

        return filled;
    }

    private static void AddMerged(
        List<ScheduleSegment> segments,
        ScheduleSegment candidate)
    {
        if (segments.Count > 0
            && segments[^1].State == candidate.State
            && segments[^1].End == candidate.Begin)
        {
            segments[^1] = segments[^1] with { End = candidate.End };
            return;
        }

        segments.Add(candidate);
    }

    private static void EnsureSupported(
        IEnumerable<ScheduleSegment> segments,
        HikvisionWeekPlanCapabilities capabilities)
    {
        if (segments.Any(segment =>
                !capabilities.SupportedStatuses.Contains(MapState(segment.State))))
        {
            throw new InvalidOperationException("The device does not support a required door status.");
        }
    }

    private static void EnsureLimit(int count, int maximum, string scope)
    {
        if (count > maximum)
        {
            throw new InvalidOperationException(
                $"The mapped {scope} plan requires {count} segments; the device limit is {maximum}.");
        }
    }

    private static string MapState(DesiredDoorState state) => state switch
    {
        DesiredDoorState.RemainOpen => "remainOpen",
        DesiredDoorState.RemainClosed => "remainClosed",
        DesiredDoorState.Normal => "normal",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };
}
