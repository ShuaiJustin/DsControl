using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Core.Tests.Scheduling;

public sealed class ManualCloseOverrideTests
{
    private readonly ScheduleEvaluator _evaluator = new();
    private static readonly DateTimeOffset MondayTen =
        new(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(DesiredDoorState.RemainOpen)]
    [InlineData(DesiredDoorState.RemainClosed)]
    public void Override_expires_at_period_end_and_preserves_other_days(DesiredDoorState original)
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("09:00:00", "18:00:00", original),
            ScheduleFixtures.Segment("18:00:00", "24:00:00", DesiredDoorState.RemainClosed));

        var temporary = ManualCloseOverride.Create(schedule, MondayTen)!;

        temporary.Definition.WeeklyRules.Should().BeEquivalentTo(schedule.WeeklyRules);
        StateAt(temporary.Definition, MondayTen.AddSeconds(-1)).Should().Be(original);
        StateAt(temporary.Definition, MondayTen).Should().Be(DesiredDoorState.Normal);
        StateAt(temporary.Definition, MondayTen.AddHours(8).AddSeconds(-1)).Should().Be(DesiredDoorState.Normal);
        StateAt(temporary.Definition, MondayTen.AddHours(8)).Should().Be(DesiredDoorState.RemainClosed);
        StateAt(temporary.Definition, MondayTen.AddDays(7)).Should().Be(original);
        temporary.IsActive(MondayTen.AddHours(8)).Should().BeFalse();
        ManualCloseOverride.Create(temporary.Definition, MondayTen.AddMinutes(1)).Should().BeNull();
        new ScheduleValidator().Validate(temporary.Definition, DeviceScheduleLimits.Hikvision341).Should().BeEmpty();
    }

    [Fact]
    public void Holiday_range_is_split_without_falling_back_to_weekly_rules()
    {
        var originalHoliday = new HolidayException(new DateOnly(2026, 7, 12), new DateOnly(2026, 7, 14),
            [ScheduleFixtures.Segment("00:00:00", "24:00:00", DesiredDoorState.RemainClosed)], "Holiday");
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with { Holidays = [originalHoliday] };

        var temporary = ManualCloseOverride.Create(schedule, MondayTen)!;

        temporary.Definition.Holidays.Should().HaveCount(3);
        StateAt(temporary.Definition, MondayTen.AddDays(-1)).Should().Be(DesiredDoorState.RemainClosed);
        StateAt(temporary.Definition, MondayTen.AddDays(1)).Should().Be(DesiredDoorState.RemainClosed);
        StateAt(temporary.Definition, MondayTen.AddHours(13)).Should().Be(DesiredDoorState.Normal);
        temporary.IsActive(MondayTen.AddHours(14)).Should().BeFalse();
        temporary.Definition.Holidays.Where(item => item.BeginDate != new DateOnly(2026, 7, 13))
            .Should().OnlyContain(item => item.Name == originalHoliday.Name
                && item.Segments.SequenceEqual(originalHoliday.Segments));
        new ScheduleValidator().Validate(temporary.Definition, DeviceScheduleLimits.Hikvision341).Should().BeEmpty();
    }

    [Fact]
    public void Empty_holiday_normal_gap_and_disabled_schedule_need_no_override()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays = [new HolidayException(new DateOnly(2026, 7, 13), new DateOnly(2026, 7, 13), [])]
        };
        ManualCloseOverride.Create(schedule, MondayTen).Should().BeNull();
        ManualCloseOverride.Create(schedule with { Enabled = false }, MondayTen).Should().BeNull();
        ManualCloseOverride.Create(ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("09:00:00", "10:00:00", DesiredDoorState.RemainOpen)), MondayTen)
            .Should().BeNull();
    }

    [Fact]
    public void Period_start_does_not_create_zero_length_segments_and_uses_schedule_time_zone()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("10:00:00", "18:00:00", DesiredDoorState.RemainOpen));
        var temporary = ManualCloseOverride.Create(schedule, MondayTen.ToUniversalTime())!;

        temporary.LocalDate.Should().Be(new DateOnly(2026, 7, 13));
        temporary.Definition.Holidays.Should().ContainSingle().Which.Segments
            .Should().ContainSingle().Which.State.Should().Be(DesiredDoorState.Normal);
    }

    [Fact]
    public void Deadline_also_limits_normal_gaps_and_midnight_periods()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("09:00:00", "10:00:00", DesiredDoorState.RemainOpen),
            ScheduleFixtures.Segment("18:00:00", "24:00:00", DesiredDoorState.RemainClosed));

        ManualCloseOverride.GetPeriodEndUtc(schedule, MondayTen).Should().Be(MondayTen.AddHours(8));
        ManualCloseOverride.GetPeriodEndUtc(schedule, MondayTen.AddHours(10)).Should().Be(MondayTen.AddHours(14));
        ManualCloseOverride.Create(schedule, MondayTen.AddHours(10))!.ExpiresAtUtc.Should().Be(MondayTen.AddHours(14));
    }

    [Fact]
    public void Period_end_inside_spring_forward_gap_resolves_to_the_transition_instant()
    {
        var schedule = DstSchedule(DayOfWeek.Sunday, "02:30:00");
        var instant = new DateTimeOffset(2026, 3, 8, 8, 30, 0, TimeSpan.Zero);
        var expected = new DateTimeOffset(2026, 3, 8, 10, 0, 0, TimeSpan.Zero);

        ManualCloseOverride.GetPeriodEndUtc(schedule, instant).Should().Be(expected);
        ManualCloseOverride.Create(schedule, instant)!.ExpiresAtUtc.Should().Be(expected);
    }

    [Fact]
    public void Period_end_at_a_nonaligned_time_inside_the_gap_still_resolves_exactly()
    {
        // 02:37 does not exist on 2026-03-08 in Pacific time; a fixed-step search would
        // overshoot the transition (a 15-minute step lands on 03:07). The boundary must be
        // the transition itself: 03:00 local, i.e. 10:00Z.
        var schedule = DstSchedule(DayOfWeek.Sunday, "02:37:00");
        var instant = new DateTimeOffset(2026, 3, 8, 8, 37, 0, TimeSpan.Zero);
        var expected = new DateTimeOffset(2026, 3, 8, 10, 0, 0, TimeSpan.Zero);

        ManualCloseOverride.GetPeriodEndUtc(schedule, instant).Should().Be(expected);
        ManualCloseOverride.Create(schedule, instant)!.ExpiresAtUtc.Should().Be(expected);
    }

    [Fact]
    public void Period_end_inside_fall_back_overlap_uses_the_later_occurrence()
    {
        var schedule = DstSchedule(DayOfWeek.Sunday, "01:30:00");
        var instant = new DateTimeOffset(2026, 11, 1, 7, 30, 0, TimeSpan.Zero);
        var expected = new DateTimeOffset(2026, 11, 1, 9, 30, 0, TimeSpan.Zero);

        ManualCloseOverride.GetPeriodEndUtc(schedule, instant).Should().Be(expected);
        ManualCloseOverride.Create(schedule, instant)!.ExpiresAtUtc.Should().Be(expected);
    }

    private static ScheduleDefinition DstSchedule(DayOfWeek day, string end) => new(
        Guid.Parse("5D9E3F2A-1C4B-4A6D-9E8F-0A1B2C3D4E5F"),
        ScheduleFixtures.DeviceId,
        1,
        "DST",
        ExecutionMode.Local,
        OperatingSystem.IsWindows() ? "Pacific Standard Time" : "America/New_York",
        true,
        [new WeeklyRule(day, [ScheduleFixtures.Segment("00:00:00", end, DesiredDoorState.RemainOpen)])],
        []);

    private DesiredDoorState StateAt(ScheduleDefinition schedule, DateTimeOffset instant) =>
        _evaluator.GetDesiredState(schedule, instant);
}
