namespace DsControl.Core.Scheduling;

public sealed record ManualCloseOverride(
    ScheduleDefinition Definition,
    DateOnly LocalDate,
    int BeginSeconds,
    int EndSeconds,
    DateTimeOffset ExpiresAtUtc)
{
    public bool IsActive(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(
            instant, TimeZoneInfo.FindSystemTimeZoneById(Definition.TimeZoneId));
        var seconds = (local.Hour * 3_600) + (local.Minute * 60) + local.Second;
        return DateOnly.FromDateTime(local.DateTime) == LocalDate
            && BeginSeconds <= seconds && seconds < EndSeconds && instant < ExpiresAtUtc;
    }

    public static DateTimeOffset GetPeriodEndUtc(ScheduleDefinition schedule, DateTimeOffset instant)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var seconds = (local.Hour * 3_600) + (local.Minute * 60) + local.Second;
        var segments = EffectiveSegments(schedule, date);
        var endSeconds = segments.SingleOrDefault(segment =>
            segment.Begin.Seconds <= seconds && seconds < segment.End.Seconds)?.End.Seconds
            ?? segments.Where(segment => seconds < segment.Begin.Seconds)
                .Select(segment => segment.Begin.Seconds).DefaultIfEmpty(86_400).Min();
        var end = date.ToDateTime(TimeOnly.MinValue).AddSeconds(endSeconds);
        return ConvertBoundaryToUtc(zone, end);
    }

    // ponytail: DST boundaries are resolved explicitly instead of calling
    // ConvertTimeToUtc directly, which throws for skipped local times and
    // silently picks an offset for repeated ones. A failure here would abort
    // every local schedule for that day.
    private static DateTimeOffset ConvertBoundaryToUtc(TimeZoneInfo zone, DateTime localEnd)
    {
        if (zone.IsAmbiguousTime(localEnd))
        {
            // Fall-back overlap: the wall clock shows this label twice. The period
            // ends at the later occurrence; taking the earlier one expires it an
            // hour early and the closing command is rejected as command-expired.
            return zone.GetAmbiguousTimeOffsets(localEnd)
                .Select(offset => new DateTimeOffset(localEnd, offset))
                .Max()
                .ToUniversalTime();
        }

        if (zone.IsInvalidTime(localEnd))
        {
            // Spring-forward gap: the wall clock never shows this label. The period ends at
            // the transition instant — the first valid local time after the gap. Stepping by
            // a fixed amount can overshoot (a 02:37 boundary would land on 03:07 for a
            // 15-minute step), so walk back to the last valid minute and treat the next
            // minute, interpreted with the pre-gap offset, as the transition in UTC.
            var before = localEnd;
            while (zone.IsInvalidTime(before))
            {
                before = before.AddMinutes(-1);
            }

            var transition = new DateTimeOffset(before.AddMinutes(1), zone.GetUtcOffset(before));
            return transition.ToUniversalTime();
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone));
    }

    public static ManualCloseOverride? Create(ScheduleDefinition schedule, DateTimeOffset instant)
    {
        // O(H log H + S log S) time, O(H + S) space; S is limited by the device's daily slots.
        ArgumentNullException.ThrowIfNull(schedule);
        if (!schedule.Enabled) return null;

        var local = TimeZoneInfo.ConvertTime(
            instant, TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId));
        var date = DateOnly.FromDateTime(local.DateTime);
        var seconds = (local.Hour * 3_600) + (local.Minute * 60) + local.Second;
        var holiday = FindHoliday(schedule, date);
        var segments = EffectiveSegments(schedule, date);
        var active = segments.SingleOrDefault(segment =>
            segment.Begin.Seconds <= seconds && seconds < segment.End.Seconds);
        if (active is null || active.State == DesiredDoorState.Normal) return null;

        var replacement = new List<ScheduleSegment>();
        foreach (var segment in segments.OrderBy(item => item.Begin.Seconds))
        {
            if (segment == active)
            {
                if (segment.Begin.Seconds < seconds)
                    replacement.Add(segment with { End = new LocalTime(seconds) });
                replacement.Add(new ScheduleSegment(
                    new LocalTime(seconds), segment.End, DesiredDoorState.Normal));
            }
            else replacement.Add(segment);
        }

        // Split the date range rather than expanding it into individual days.
        var holidays = schedule.Holidays.Where(item => item != holiday).ToList();
        if (holiday is not null)
        {
            if (holiday.BeginDate < date)
                holidays.Add(holiday with { EndDate = date.AddDays(-1) });
            if (date < holiday.EndDate)
                holidays.Add(holiday with { BeginDate = date.AddDays(1) });
        }
        holidays.Add(new HolidayException(date, date, replacement, "手动关门"));
        return new ManualCloseOverride(
            schedule with { Holidays = holidays.OrderBy(item => item.BeginDate).ToArray() },
            date, seconds, active.End.Seconds, GetPeriodEndUtc(schedule, instant));
    }

    private static HolidayException? FindHoliday(ScheduleDefinition schedule, DateOnly date) =>
        schedule.Holidays
            .Where(item => item.BeginDate <= date && date <= item.EndDate)
            .OrderBy(item => item.BeginDate)
            .ThenBy(item => item.EndDate)
            .FirstOrDefault();

    private static IReadOnlyList<ScheduleSegment> EffectiveSegments(ScheduleDefinition schedule, DateOnly date) =>
        FindHoliday(schedule, date)?.Segments
        ?? schedule.WeeklyRules.SingleOrDefault(rule => rule.Day == date.DayOfWeek)?.Segments
        ?? [];
}
