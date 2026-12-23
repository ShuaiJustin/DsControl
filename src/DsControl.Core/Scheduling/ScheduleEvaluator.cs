namespace DsControl.Core.Scheduling;

public sealed record ScheduleEvaluation(
    DesiredDoorState State,
    DateOnly LocalDate,
    int SegmentBeginSeconds,
    int OccurrenceIndex = 0);

public sealed class ScheduleEvaluator
{
    public DesiredDoorState GetDesiredState(
        ScheduleDefinition schedule,
        DateTimeOffset instant)
    {
        return Evaluate(schedule, instant).State;
    }

    public ScheduleEvaluation Evaluate(
        ScheduleDefinition schedule,
        DateTimeOffset instant)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(instant, timeZone);
        var localDate = DateOnly.FromDateTime(local.DateTime);
        var seconds = (local.Hour * 3_600) + (local.Minute * 60) + local.Second;
        // A fall-back transition repeats local-time labels. Use the actual offset to keep
        // the first chronological pass at index 0 and the second pass at index 1.
        var occurrenceIndex = GetOccurrenceIndex(timeZone, local);

        var holiday = schedule.Holidays
            .Where(item => item.BeginDate <= localDate && item.EndDate >= localDate)
            .OrderBy(item => item.BeginDate)
            .ThenBy(item => item.EndDate)
            .FirstOrDefault();
        var segments = holiday?.Segments
            ?? schedule.WeeklyRules
                .FirstOrDefault(rule => rule.Day == local.DayOfWeek)
                ?.Segments;

        if (segments is null)
        {
            return new ScheduleEvaluation(
                DesiredDoorState.Normal,
                localDate,
                0,
                occurrenceIndex);
        }

        var match = segments.FirstOrDefault(segment =>
            segment.Begin.Seconds <= seconds && seconds < segment.End.Seconds);
        if (match is not null)
        {
            return new ScheduleEvaluation(
                match.State,
                localDate,
                match.Begin.Seconds,
                occurrenceIndex);
        }

        var gapBegin = segments
            .Where(segment => segment.End.Seconds <= seconds)
            .Select(segment => segment.End.Seconds)
            .DefaultIfEmpty(0)
            .Max();
        return new ScheduleEvaluation(
            DesiredDoorState.Normal,
            localDate,
            gapBegin,
            occurrenceIndex);
    }

    private static int GetOccurrenceIndex(TimeZoneInfo timeZone, DateTimeOffset local)
    {
        if (!timeZone.IsAmbiguousTime(local))
        {
            return 0;
        }

        var offsets = timeZone.GetAmbiguousTimeOffsets(local.DateTime);
        var firstPassOffset = offsets.Max();
        return local.Offset == firstPassOffset ? 0 : 1;
    }
}
