using DsControl.Core.Scheduling;

namespace DsControl.Infrastructure.Isapi.Plans;

public static class HikvisionPlanNormalizer
{
    private static readonly IReadOnlyDictionary<string, int> DayOrder =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Monday"] = 1,
            ["Tuesday"] = 2,
            ["Wednesday"] = 3,
            ["Thursday"] = 4,
            ["Friday"] = 5,
            ["Saturday"] = 6,
            ["Sunday"] = 7
        };

    public static DoorStatusWeekPlanCfg Normalize(DoorStatusWeekPlanCfg value) =>
        value with
        {
            WeekPlanCfg = value.WeekPlanCfg
                .Select(slot => slot with
                {
                    TimeSegment = Normalize(slot.TimeSegment)
                })
                .OrderBy(slot => DayOrder.TryGetValue(slot.Week, out var order)
                    ? order
                    : int.MaxValue)
                .ThenBy(slot => slot.Id)
                .ToArray()
        };

    public static DoorStatusHolidayPlanCfg Normalize(DoorStatusHolidayPlanCfg value) =>
        value with
        {
            BeginDate = NormalizeDate(value.BeginDate),
            EndDate = NormalizeDate(value.EndDate),
            HolidayPlanCfg = value.HolidayPlanCfg
                .Select(slot => slot with
                {
                    TimeSegment = Normalize(slot.TimeSegment)
                })
                .OrderBy(slot => slot.Id)
                .ToArray()
        };

    public static DoorStatusHolidayGroupCfg Normalize(DoorStatusHolidayGroupCfg value) =>
        value with
        {
            HolidayPlanNumbers = value.HolidayPlanNumbers
                .Order()
                .ToArray()
        };

    private static TimeSegment Normalize(TimeSegment value) => new(
        LocalTime.Parse(value.BeginTime).ToString(),
        LocalTime.Parse(value.EndTime).ToString());

    private static string NormalizeDate(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd").ToString("yyyy-MM-dd");
}
