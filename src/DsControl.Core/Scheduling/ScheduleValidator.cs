namespace DsControl.Core.Scheduling;

public sealed class ScheduleValidator
{
    private const int MaximumNameLength = 128;

    public IReadOnlyList<ScheduleValidationError> Validate(
        ScheduleDefinition schedule,
        DeviceScheduleLimits limits)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(limits);
        var errors = new List<ScheduleValidationError>();

        if (string.IsNullOrWhiteSpace(schedule.Name)
            || schedule.Name.Length > MaximumNameLength
            || schedule.Name.Any(char.IsControl))
        {
            errors.Add(Error("NAME_INVALID", "计划名称无效。", "name"));
        }

        if (!IsKnownTimeZone(schedule.TimeZoneId))
        {
            errors.Add(Error("TIME_ZONE_INVALID", "Windows 时区无效。", "timeZoneId"));
        }

        if (schedule.DeviceId == Guid.Empty)
        {
            errors.Add(Error("DEVICE_REQUIRED", "必须选择设备。", "deviceId"));
        }

        if (schedule.DoorNumber < 1)
        {
            errors.Add(Error("DOOR_INVALID", "门编号必须大于零。", "doorNumber"));
        }

        foreach (var duplicate in schedule.WeeklyRules
                     .GroupBy(rule => rule.Day)
                     .Where(group => group.Count() > 1))
        {
            errors.Add(Error(
                "WEEKLY_DAY_DUPLICATE",
                "同一星期只能定义一条规则。",
                $"weeklyRules[{duplicate.Key}]"));
        }

        foreach (var rule in schedule.WeeklyRules)
        {
            ValidateSegments(
                rule.Segments,
                limits.MaximumSegmentsPerDay,
                schedule.Mode == ExecutionMode.Device,
                $"weeklyRules[{rule.Day}]",
                errors);
        }

        foreach (var holiday in schedule.Holidays)
        {
            var path = $"holidays[{holiday.BeginDate:yyyy-MM-dd}]";
            if ((holiday.Name.Length > 0 && string.IsNullOrWhiteSpace(holiday.Name))
                || holiday.Name.Length > MaximumNameLength
                || holiday.Name.Any(char.IsControl))
            {
                errors.Add(Error(
                    "HOLIDAY_NAME_INVALID",
                    "特殊日期名称无效。",
                    $"{path}.name"));
            }

            if (holiday.BeginDate > holiday.EndDate)
            {
                errors.Add(Error(
                    "HOLIDAY_DATE_RANGE",
                    "节假日开始日期不能晚于结束日期。",
                    path));
            }

            ValidateSegments(
                holiday.Segments,
                limits.MaximumSegmentsPerDay,
                schedule.Mode == ExecutionMode.Device,
                path,
                errors);
        }

        var orderedHolidays = schedule.Holidays
            .Where(item => item.BeginDate <= item.EndDate)
            .OrderBy(item => item.BeginDate)
            .ThenBy(item => item.EndDate)
            .ToArray();
        for (var index = 1; index < orderedHolidays.Length; index++)
        {
            if (orderedHolidays[index].BeginDate <= orderedHolidays[index - 1].EndDate)
            {
                errors.Add(Error(
                    "HOLIDAY_DATE_OVERLAP",
                    "节假日日期范围不能重叠。",
                    $"holidays[{index}]"));
            }
        }

        return errors;
    }

    public IReadOnlyList<ScheduleValidationError> ValidateConflicts(
        IEnumerable<ScheduleDefinition> schedules)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        var errors = new List<ScheduleValidationError>();
        foreach (var group in schedules
                     .Where(schedule => schedule.Enabled)
                     .GroupBy(schedule => (schedule.DeviceId, schedule.DoorNumber)))
        {
            var values = group.OrderBy(schedule => schedule.Id).ToArray();
            if (values
                    .Select(schedule => schedule.TimeZoneId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Skip(1)
                    .Any())
            {
                errors.Add(Error(
                    "SCHEDULE_TIME_ZONE_CONFLICT",
                    "Enabled schedules for one door must use one time zone.",
                    $"schedules[{values[1].Id}].timeZoneId"));
                continue;
            }

            for (var firstIndex = 0; firstIndex < values.Length; firstIndex++)
            {
                for (var secondIndex = firstIndex + 1;
                     secondIndex < values.Length;
                     secondIndex++)
                {
                    if (HasConflict(values[firstIndex], values[secondIndex]))
                    {
                        errors.Add(Error(
                            "SCHEDULE_CONFLICT",
                            "同一门的有效计划不能在重叠时间要求不同状态。",
                            $"schedules[{values[secondIndex].Id}]"));
                    }
                }
            }
        }

        return errors;
    }

    private static void ValidateSegments(
        IReadOnlyList<ScheduleSegment> segments,
        int maximumSegments,
        bool checkFilledDeviceCapacity,
        string path,
        ICollection<ScheduleValidationError> errors)
    {
        var exceededRawLimit = segments.Count > maximumSegments;
        if (exceededRawLimit)
        {
            errors.Add(Error(
                "SEGMENT_LIMIT",
                $"每天最多允许 {maximumSegments} 个有效时间段。",
                path));
        }

        var hasInvalidRange = false;
        foreach (var segment in segments)
        {
            if (segment.Begin.Seconds >= segment.End.Seconds)
            {
                hasInvalidRange = true;
                errors.Add(Error(
                    "SEGMENT_RANGE",
                    "时间段开始时间必须早于结束时间，且不能跨日。",
                    path));
            }
        }

        var ordered = segments
            .Where(segment => segment.Begin.Seconds < segment.End.Seconds)
            .OrderBy(segment => segment.Begin.Seconds)
            .ThenBy(segment => segment.End.Seconds)
            .ToArray();
        var hasOverlap = false;
        for (var index = 1; index < ordered.Length; index++)
        {
            if (ordered[index].Begin.Seconds < ordered[index - 1].End.Seconds)
            {
                hasOverlap = true;
                errors.Add(Error(
                    "SEGMENT_OVERLAP",
                    "同一天的时间段不能重叠。",
                    path));
            }
        }

        if (checkFilledDeviceCapacity
            && !exceededRawLimit
            && !hasInvalidRange
            && !hasOverlap
            && CountFilledSegments(ordered) > maximumSegments)
        {
            errors.Add(Error(
                "SEGMENT_LIMIT",
                $"补齐未覆盖的常闭时段后超过设备每天最多 {maximumSegments} 个时间段的限制。",
                path));
        }
    }

    internal static int CountFilledSegments(IReadOnlyList<ScheduleSegment> ordered)
    {
        const int secondsPerDay = 86_400;
        var count = 0;
        DesiredDoorState? lastState = null;
        var cursor = 0;

        void Add(DesiredDoorState state)
        {
            if (lastState != state)
            {
                count++;
                lastState = state;
            }
        }

        foreach (var segment in ordered)
        {
            if (segment.Begin.Seconds > cursor)
            {
                Add(DesiredDoorState.Normal);
            }

            Add(segment.State);
            cursor = segment.End.Seconds;
        }

        if (cursor < secondsPerDay)
        {
            Add(DesiredDoorState.Normal);
        }

        return count;
    }

    private static bool HasConflict(
        ScheduleDefinition first,
        ScheduleDefinition second)
    {
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            var firstSegments = first.WeeklyRules
                .FirstOrDefault(rule => rule.Day == day)
                ?.Segments ?? [];
            var secondSegments = second.WeeklyRules
                .FirstOrDefault(rule => rule.Day == day)
                ?.Segments ?? [];
            if (SegmentsConflict(firstSegments, secondSegments))
            {
                return true;
            }
        }

        return HasHolidayEffectiveConflict(first, second);
    }

    private static bool SegmentsConflict(
        IReadOnlyList<ScheduleSegment> first,
        IReadOnlyList<ScheduleSegment> second)
    {
        var boundaries = first.Concat(second)
            .Where(segment => segment.Begin.Seconds < segment.End.Seconds)
            .SelectMany(segment => new[]
            {
                segment.Begin.Seconds,
                segment.End.Seconds
            })
            .Append(0)
            .Append(86_400)
            .Distinct()
            .Order()
            .ToArray();
        return boundaries
            .Take(boundaries.Length - 1)
            .Any(boundary => EffectiveState(first, boundary)
                != EffectiveState(second, boundary));
    }

    private static DesiredDoorState EffectiveState(
        IReadOnlyList<ScheduleSegment> segments,
        int seconds) =>
        segments.FirstOrDefault(segment =>
            segment.Begin.Seconds <= seconds && seconds < segment.End.Seconds)
            ?.State ?? DesiredDoorState.Normal;

    private static bool HasHolidayEffectiveConflict(
        ScheduleDefinition first,
        ScheduleDefinition second)
    {
        var holidays = first.Holidays.Concat(second.Holidays).ToArray();
        if (holidays.Length == 0)
        {
            return false;
        }

        var boundaries = holidays
            .Where(holiday => holiday.BeginDate <= holiday.EndDate)
            .SelectMany(holiday => new[]
            {
                holiday.BeginDate.DayNumber,
                holiday.EndDate.DayNumber + 1
            })
            .Distinct()
            .Order()
            .ToArray();
        for (var boundaryIndex = 0;
             boundaryIndex < boundaries.Length - 1;
             boundaryIndex++)
        {
            var start = boundaries[boundaryIndex];
            var endExclusive = boundaries[boundaryIndex + 1];
            if (!holidays.Any(holiday =>
                    holiday.BeginDate.DayNumber <= start
                    && holiday.EndDate.DayNumber >= start))
            {
                continue;
            }

            var sampleCount = Math.Min(7, endExclusive - start);
            for (var offset = 0; offset < sampleCount; offset++)
            {
                var date = DateOnly.FromDayNumber(start + offset);
                if (SegmentsConflict(
                        GetEffectiveSegments(first, date),
                        GetEffectiveSegments(second, date)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyList<ScheduleSegment> GetEffectiveSegments(
        ScheduleDefinition schedule,
        DateOnly date)
    {
        var holiday = schedule.Holidays.FirstOrDefault(item =>
            item.BeginDate <= date && item.EndDate >= date);
        if (holiday is not null)
        {
            return holiday.Segments;
        }

        return schedule.WeeklyRules
            .FirstOrDefault(rule => rule.Day == date.DayOfWeek)
            ?.Segments
            ?? [];
    }

    private static bool IsKnownTimeZone(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(value);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static ScheduleValidationError Error(
        string code,
        string message,
        string path) =>
        new(code, message, path);
}
