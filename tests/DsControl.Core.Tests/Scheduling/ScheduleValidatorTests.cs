using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Core.Tests.Scheduling;

public sealed class ScheduleValidatorTests
{
    private readonly ScheduleValidator _validator = new();

    [Fact]
    public void Overlapping_segments_are_rejected_without_mutating_input_order()
    {
        var later = ScheduleFixtures.Segment(
            "11:00:00",
            "18:00:00",
            DesiredDoorState.RemainClosed);
        var earlier = ScheduleFixtures.Segment(
            "08:00:00",
            "12:00:00",
            DesiredDoorState.RemainOpen);
        var schedule = ScheduleFixtures.WithMondaySegments(later, earlier);

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "SEGMENT_OVERLAP");
        schedule.WeeklyRules.Single().Segments.Should().Equal(later, earlier);
    }

    [Fact]
    public void Begin_at_or_after_end_is_rejected()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "18:00:00",
                "08:00:00",
                DesiredDoorState.RemainOpen));

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "SEGMENT_RANGE");
    }

    [Fact]
    public void Device_segment_limit_is_enforced()
    {
        var segments = Enumerable.Range(0, 9)
            .Select(index => new ScheduleSegment(
                new LocalTime(index * 600),
                new LocalTime((index + 1) * 600),
                DesiredDoorState.RemainClosed))
            .ToArray();
        var schedule = ScheduleFixtures.WithMondaySegments(segments);

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "SEGMENT_LIMIT");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Missing/Windows Time Zone")]
    public void Missing_or_unknown_time_zone_is_rejected(string timeZoneId)
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            TimeZoneId = timeZoneId
        };

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "TIME_ZONE_INVALID");
    }

    [Fact]
    public void Holiday_begin_after_end_is_rejected()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays =
            [
                new HolidayException(
                    new DateOnly(2026, 10, 2),
                    new DateOnly(2026, 10, 1),
                    [])
            ]
        };

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "HOLIDAY_DATE_RANGE");
    }

    [Fact]
    public void Holiday_name_over_128_characters_is_rejected()
    {
        var date = new DateOnly(2026, 10, 1);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays = [new HolidayException(date, date, [], new string('节', 129))]
        };

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "HOLIDAY_NAME_INVALID");
    }

    [Fact]
    public void Holiday_name_with_control_characters_is_rejected()
    {
        var date = new DateOnly(2026, 10, 1);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays = [new HolidayException(date, date, [], "国庆节\n安排")]
        };

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "HOLIDAY_NAME_INVALID");
    }

    [Fact]
    public void Holiday_name_with_only_whitespace_is_rejected()
    {
        var date = new DateOnly(2026, 10, 1);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays = [new HolidayException(date, date, [], "   ")]
        };

        var errors = _validator.Validate(schedule, DeviceScheduleLimits.Hikvision341);

        errors.Should().ContainSingle(error => error.Code == "HOLIDAY_NAME_INVALID");
    }

    [Fact]
    public void Conflicting_enabled_schedules_for_the_same_door_are_rejected()
    {
        var first = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "08:00:00",
                "12:00:00",
                DesiredDoorState.RemainOpen));
        var second = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "10:00:00",
                "13:00:00",
                DesiredDoorState.RemainClosed)) with
        {
            Id = Guid.Parse("C5E037D6-F391-4CC0-81ED-A20DD404655D"),
            Mode = ExecutionMode.Device
        };

        var errors = _validator.ValidateConflicts([first, second]);

        errors.Should().ContainSingle(error => error.Code == "SCHEDULE_CONFLICT");
    }

    [Fact]
    public void Matching_effective_states_and_disabled_schedules_do_not_conflict()
    {
        var first = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "08:00:00",
                "12:00:00",
                DesiredDoorState.RemainOpen));
        var sameState = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "08:00:00",
                "12:00:00",
                DesiredDoorState.RemainOpen)) with
        {
            Id = Guid.NewGuid()
        };
        var disabledOpposite = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "10:00:00",
                "13:00:00",
                DesiredDoorState.RemainClosed)) with
        {
            Id = Guid.NewGuid(),
            Enabled = false
        };

        _validator.ValidateConflicts([first, sameState, disabledOpposite])
            .Should().BeEmpty();
    }

    [Fact]
    public void Implicit_normal_periods_conflict_with_another_schedules_open_period()
    {
        var wider = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "08:00:00",
                "18:00:00",
                DesiredDoorState.RemainOpen));
        var narrower = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "17:00:00",
                DesiredDoorState.RemainOpen)) with
        {
            Id = Guid.NewGuid(),
            Mode = ExecutionMode.Device
        };

        var errors = _validator.ValidateConflicts([wider, narrower]);

        errors.Should().ContainSingle(error => error.Code == "SCHEDULE_CONFLICT");
    }

    [Fact]
    public void Missing_weekly_rule_conflicts_with_another_schedules_open_period()
    {
        var noMondayRule = ScheduleFixtures.WithMondaySegments() with
        {
            Id = Guid.NewGuid()
        };
        var mondayOpen = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "17:00:00",
                DesiredDoorState.RemainOpen));

        var errors = _validator.ValidateConflicts([noMondayRule, mondayOpen]);

        errors.Should().ContainSingle(error => error.Code == "SCHEDULE_CONFLICT");
    }

    [Theory]
    [InlineData(DesiredDoorState.Normal, false)]
    [InlineData(DesiredDoorState.RemainClosed, true)]
    public void Implicit_normal_periods_match_only_explicit_normal_state(
        DesiredDoorState state,
        bool conflicts)
    {
        var implicitNormal = ScheduleFixtures.WithMondaySegments();
        var explicitState = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("00:00:00", "24:00:00", state)) with
        {
            Id = Guid.NewGuid(),
            Mode = ExecutionMode.Device
        };

        var errors = _validator.ValidateConflicts([implicitNormal, explicitState]);

        errors.Any(error => error.Code == "SCHEDULE_CONFLICT").Should().Be(conflicts);
    }

    [Fact]
    public void Enabled_schedules_for_the_same_door_must_use_one_time_zone()
    {
        var china = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "17:00:00",
                DesiredDoorState.RemainOpen));
        var utc = china with
        {
            Id = Guid.NewGuid(),
            TimeZoneId = "UTC"
        };

        var errors = _validator.ValidateConflicts([china, utc]);

        errors.Should().ContainSingle(
            error => error.Code == "SCHEDULE_TIME_ZONE_CONFLICT");
    }

    [Fact]
    public void Holiday_override_conflicts_with_other_schedules_weekly_state()
    {
        var holidayDate = new DateOnly(2026, 10, 1);
        var holidayOpen = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(holidayDate) with
        {
            Holidays =
            [
                new HolidayException(
                    holidayDate,
                    holidayDate,
                    [ScheduleFixtures.Segment(
                        "00:00:00",
                        "24:00:00",
                        DesiredDoorState.RemainOpen)])
            ],
            WeeklyRules =
            [
                new WeeklyRule(
                    DayOfWeek.Thursday,
                    [ScheduleFixtures.Segment(
                        "00:00:00",
                        "24:00:00",
                        DesiredDoorState.RemainClosed)])
            ]
        };
        var weeklyClosed = ScheduleFixtures.WithMondaySegments() with
        {
            Id = Guid.NewGuid(),
            WeeklyRules =
            [
                new WeeklyRule(
                    DayOfWeek.Thursday,
                    [ScheduleFixtures.Segment(
                        "00:00:00",
                        "24:00:00",
                        DesiredDoorState.RemainClosed)])
            ]
        };

        var errors = _validator.ValidateConflicts([holidayOpen, weeklyClosed]);

        errors.Should().ContainSingle(error => error.Code == "SCHEDULE_CONFLICT");
    }
}
