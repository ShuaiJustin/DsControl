using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Core.Tests.Scheduling;

public sealed class ScheduleEvaluatorTests
{
    private readonly ScheduleEvaluator _evaluator = new();

    [Fact]
    public void Holiday_replaces_weekly_rule_for_matching_date()
    {
        var schedule = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1));

        var state = _evaluator.GetDesiredState(
            schedule,
            new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.FromHours(8)));

        state.Should().Be(DesiredDoorState.RemainClosed);
    }

    [Theory]
    [InlineData(8, 29, DesiredDoorState.RemainClosed)]
    [InlineData(8, 30, DesiredDoorState.RemainOpen)]
    [InlineData(17, 59, DesiredDoorState.RemainOpen)]
    [InlineData(18, 0, DesiredDoorState.RemainClosed)]
    public void Segment_boundaries_are_begin_inclusive_and_end_exclusive(
        int hour,
        int minute,
        DesiredDoorState expected)
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();

        var state = _evaluator.GetDesiredState(
            schedule,
            new DateTimeOffset(2026, 7, 15, hour, minute, 0, TimeSpan.FromHours(8)));

        state.Should().Be(expected);
    }

    [Fact]
    public void Uncovered_time_restores_normal_access()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "10:00:00",
                DesiredDoorState.RemainOpen));

        var state = _evaluator.GetDesiredState(
            schedule,
            new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.FromHours(8)));

        state.Should().Be(DesiredDoorState.Normal);
    }

    [Fact]
    public void Missing_weekly_rule_restores_normal_access()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "10:00:00",
                DesiredDoorState.RemainOpen));

        var state = _evaluator.GetDesiredState(
            schedule,
            new DateTimeOffset(2026, 7, 19, 12, 0, 0, TimeSpan.FromHours(8)));

        state.Should().Be(DesiredDoorState.Normal);
    }

    [Fact]
    public void Empty_holiday_restores_normal_access_instead_of_weekly_state()
    {
        var date = new DateOnly(2026, 7, 15);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays = [new HolidayException(date, date, [])]
        };

        var state = _evaluator.GetDesiredState(
            schedule,
            new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.FromHours(8)));

        state.Should().Be(DesiredDoorState.Normal);
    }

    [Fact]
    public void Uncovered_gap_after_a_segment_uses_the_gap_start_for_occurrence_identity()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "10:00:00",
                DesiredDoorState.RemainOpen));

        var evaluation = _evaluator.Evaluate(
            schedule,
            new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.FromHours(8)));

        evaluation.State.Should().Be(DesiredDoorState.Normal);
        evaluation.SegmentBeginSeconds.Should().Be(10 * 3_600);
    }

    [Fact]
    public void Fall_back_repeated_local_time_gets_distinct_chronological_occurrence_indexes()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            TimeZoneId = "Eastern Standard Time",
            WeeklyRules =
            [
                new WeeklyRule(DayOfWeek.Sunday,
                    [ScheduleFixtures.Segment("01:00:00", "02:00:00", DesiredDoorState.RemainOpen)])
            ]
        };

        var firstPass = _evaluator.Evaluate(
            schedule,
            new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero));
        var secondPass = _evaluator.Evaluate(
            schedule,
            new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero));

        firstPass.LocalDate.Should().Be(new DateOnly(2026, 11, 1));
        secondPass.LocalDate.Should().Be(firstPass.LocalDate);
        firstPass.State.Should().Be(DesiredDoorState.RemainOpen);
        secondPass.State.Should().Be(firstPass.State);
        firstPass.OccurrenceIndex.Should().Be(0);
        secondPass.OccurrenceIndex.Should().Be(1);
    }
}
