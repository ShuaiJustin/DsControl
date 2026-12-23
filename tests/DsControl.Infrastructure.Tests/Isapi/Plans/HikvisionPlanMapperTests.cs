using System.Text.Json;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Isapi.Plans;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Isapi.Plans;

public sealed class HikvisionPlanMapperTests
{
    [Fact]
    public void Week_plan_serialization_includes_device_required_enable_flag()
    {
        var json = HikvisionPlanJson.SerializeWeekPlan(
            new DoorStatusWeekPlanCfg(
                1,
                [WeekPlanCfg.Disabled("Monday", 1)]));

        using var document = JsonDocument.Parse(json);
        document.RootElement
            .GetProperty("DoorStatusWeekPlanCfg")
            .GetProperty("enable")
            .GetBoolean()
            .Should()
            .BeTrue();
    }

    [Fact]
    public void Week_plan_deserialization_defaults_legacy_payload_to_enabled()
    {
        const string legacyJson = """
            {
              "DoorStatusWeekPlanCfg": {
                "planNo": 1,
                "WeekPlanCfg": []
              }
            }
            """;

        var restored = HikvisionPlanJson.DeserializeWeekPlan(legacyJson);
        var rewritten = HikvisionPlanJson.SerializeWeekPlan(restored);

        using var document = JsonDocument.Parse(rewritten);
        document.RootElement
            .GetProperty("DoorStatusWeekPlanCfg")
            .GetProperty("enable")
            .GetBoolean()
            .Should()
            .BeTrue();
    }

    [Fact]
    public void Week_plan_normalization_preserves_explicit_disabled_flag()
    {
        const string json = """
            {
              "DoorStatusWeekPlanCfg": {
                "enable": false,
                "WeekPlanCfg": []
              }
            }
            """;

        var normalized = HikvisionPlanNormalizer.Normalize(
            HikvisionPlanJson.DeserializeWeekPlan(json));

        normalized.Enable.Should().BeFalse();
    }

    [Fact]
    public void Holiday_group_uses_firmware_write_shape_and_round_trips_multiple_plans()
    {
        var json = HikvisionPlanJson.SerializeHolidayGroup(
            new DoorStatusHolidayGroupCfg(1, true, "DsC:test", [1, 2, 13]));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.GetProperty("DoorStatusHolidayGroupCfg");
        root.GetProperty("groupName").GetString().Should().Be("DsC:test");
        root.GetProperty("holidayPlanNo").GetString().Should().Be("1,2,13");
        root.TryGetProperty("name", out _).Should().BeFalse();

        var restored = HikvisionPlanJson.DeserializeHolidayGroup(json);
        restored.Name.Should().Be("DsC:test");
        restored.HolidayPlanNumbers.Should().Equal(1, 2, 13);
    }

    [Fact]
    public void Plan_template_uses_firmware_write_shape()
    {
        var json = HikvisionPlanJson.SerializePlanTemplate(
            new DoorStatusPlanTemplate(1, "DsC:test", 1, 1));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.GetProperty("DoorStatusPlanTemplate");
        root.GetProperty("enable").GetBoolean().Should().BeTrue();
        root.GetProperty("templateName").GetString().Should().Be("DsC:test");
        root.GetProperty("holidayGroupNo").GetString().Should().Be("1");
        root.TryGetProperty("name", out _).Should().BeFalse();
    }

    [Fact]
    public void Door_assignment_uses_firmware_write_shape()
    {
        var json = HikvisionPlanJson.SerializeDoorPlan(
            new DoorStatusPlan(1, true, 1));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.GetProperty("DoorStatusPlan");
        root.EnumerateObject().Select(property => property.Name)
            .Should().Equal("templateNo");
        root.GetProperty("templateNo").GetInt32().Should().Be(1);
    }

    [Fact]
    public void Capability_parser_accepts_device_per_day_segment_limit_shape()
    {
        const string json = """
            {
              "DoorStatusWeekPlanCfg": {
                "planNo": { "@min": 1, "@max": 1 },
                "WeekPlanCfg": {
                  "@maxSize": 8,
                  "doorStatus": { "@opt": "remainOpen,remainClosed,normal,invalid" }
                }
              }
            }
            """;

        var capabilities = HikvisionPlanCapabilityParser.ParseWeekPlan(json);

        capabilities.MaximumSegmentsPerDay.Should().Be(8);
    }

    [Fact]
    public void Capability_parser_accepts_segment_limit_on_slot_identifier()
    {
        const string json = """
            {
              "DoorStatusWeekPlanCfg": {
                "planNo": { "@min": 1, "@max": 1 },
                "WeekPlanCfg": {
                  "id": { "@min": 1, "@max": 8 },
                  "doorStatus": { "@opt": "remainOpen,remainClosed,normal,invalid" }
                }
              }
            }
            """;

        var capabilities = HikvisionPlanCapabilityParser.ParseWeekPlan(json);

        capabilities.MaximumSegmentsPerDay.Should().Be(8);
    }

    [Fact]
    public void Holiday_group_preserves_legacy_name_and_single_plan_number()
    {
        const string json = """
            {
              "DoorStatusHolidayGroupCfg": {
                "groupNo": 1,
                "enable": true,
                "name": "Existing group",
                "holidayPlanNo": 1
              }
            }
            """;

        var group = HikvisionPlanJson.DeserializeHolidayGroup(json);
        var rewritten = HikvisionPlanJson.SerializeHolidayGroup(group);

        group.Name.Should().Be("Existing group");
        group.HolidayPlanNumbers.Should().Equal(1);
        using var document = JsonDocument.Parse(rewritten);
        document.RootElement.GetProperty("DoorStatusHolidayGroupCfg")
            .GetProperty("groupName").GetString().Should().Be("Existing group");
    }

    [Fact]
    public void Holiday_group_accepts_comma_separated_plan_numbers_from_device()
    {
        const string json = """
            {
              "DoorStatusHolidayGroupCfg": {
                "enable": true,
                "groupName": "Existing group",
                "holidayPlanNo": "1,2,13"
              }
            }
            """;

        var group = HikvisionPlanJson.DeserializeHolidayGroup(json);

        group.Name.Should().Be("Existing group");
        group.HolidayPlanNumbers.Should().Equal(1, 2, 13);
    }

    [Fact]
    public void Holiday_group_accepts_null_when_no_holiday_plan_is_assigned()
    {
        const string json = """
            {
              "DoorStatusHolidayGroupCfg": {
                "groupNo": 1,
                "enable": false,
                "name": "Existing group",
                "holidayPlanNo": null
              }
            }
            """;

        var group = HikvisionPlanJson.DeserializeHolidayGroup(json);

        group.HolidayPlanNumbers.Should().BeEmpty();
    }

    [Fact]
    public void Holiday_group_accepts_empty_string_when_no_holiday_plan_is_assigned()
    {
        const string json = """
            {
              "DoorStatusHolidayGroupCfg": {
                "groupNo": 1,
                "enable": false,
                "name": "Existing group",
                "holidayPlanNo": ""
              }
            }
            """;

        var group = HikvisionPlanJson.DeserializeHolidayGroup(json);

        group.HolidayPlanNumbers.Should().BeEmpty();
    }

    [Fact]
    public void Plan_template_preserves_legacy_name_and_empty_group_assignment()
    {
        const string json = """
            {
              "DoorStatusPlanTemplate": {
                "templateNo": 1,
                "name": "Existing template",
                "weekPlanNo": 1,
                "holidayGroupNo": ""
              }
            }
            """;

        var template = HikvisionPlanJson.DeserializePlanTemplate(json);
        var rewritten = HikvisionPlanJson.SerializePlanTemplate(template);

        template.Name.Should().Be("Existing template");
        template.HolidayGroupNo.Should().Be(0);
        using var document = JsonDocument.Parse(rewritten);
        document.RootElement.GetProperty("DoorStatusPlanTemplate")
            .GetProperty("templateName").GetString().Should().Be("Existing template");
    }

    [Fact]
    public void Door_assignment_accepts_device_and_legacy_shapes()
    {
        const string deviceJson = """
            { "DoorStatusPlan": { "templateNo": 1 } }
            """;
        const string legacyJson = """
            { "DoorStatusPlan": { "doorNo": 1, "enable": true, "planTemplateNo": 1 } }
            """;

        var device = HikvisionPlanJson.DeserializeDoorPlan(deviceJson);
        var legacy = HikvisionPlanJson.DeserializeDoorPlan(legacyJson);

        device.Enable.Should().BeTrue();
        device.PlanTemplateNo.Should().Be(1);
        legacy.Should().Be(new DoorStatusPlan(1, true, 1));
    }

    [Fact]
    public void Week_mapper_emits_56_ordered_slots_and_exact_status_values()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();

        var mapped = new HikvisionPlanMapper().MapWeekPlan(schedule, 1);

        mapped.PlanNo.Should().Be(1);
        mapped.WeekPlanCfg.Should().HaveCount(56);
        mapped.WeekPlanCfg.Take(8).Select(slot => (slot.Week, slot.Id))
            .Should().Equal(
                ("Monday", 1),
                ("Monday", 2),
                ("Monday", 3),
                ("Monday", 4),
                ("Monday", 5),
                ("Monday", 6),
                ("Monday", 7),
                ("Monday", 8));
        mapped.WeekPlanCfg.Single(slot => slot.Week == "Monday" && slot.Id == 1)
            .Should().BeEquivalentTo(
                new WeekPlanCfg(
                    "Monday",
                    1,
                    true,
                    "remainClosed",
                    new TimeSegment("00:00:00", "08:30:00")));
        mapped.WeekPlanCfg.Single(slot => slot.Week == "Monday" && slot.Id == 2)
            .DoorStatus.Should().Be("remainOpen");
        mapped.WeekPlanCfg.Single(slot => slot.Week == "Monday" && slot.Id == 3)
            .DoorStatus.Should().Be("remainClosed");
        mapped.WeekPlanCfg.Single(slot => slot.Week == "Sunday" && slot.Id == 1)
            .Should().BeEquivalentTo(
                new WeekPlanCfg(
                    "Sunday",
                    1,
                    true,
                    "normal",
                    new TimeSegment("00:00:00", "24:00:00")));
        mapped.WeekPlanCfg.Single(slot => slot.Week == "Sunday" && slot.Id == 2)
            .Should().BeEquivalentTo(WeekPlanCfg.Disabled("Sunday", 2));
    }

    [Fact]
    public void Week_mapper_fills_uncovered_time_with_normal_segments()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "17:00:00",
                DesiredDoorState.RemainOpen));

        var monday = new HikvisionPlanMapper()
            .MapWeekPlan(schedule, 1)
            .WeekPlanCfg
            .Where(slot => slot.Week == "Monday" && slot.Enable)
            .ToArray();

        monday.Select(slot => (slot.DoorStatus, slot.TimeSegment.BeginTime, slot.TimeSegment.EndTime))
            .Should().Equal(
                ("normal", "00:00:00", "09:00:00"),
                ("remainOpen", "09:00:00", "17:00:00"),
                ("normal", "17:00:00", "24:00:00"));
    }

    [Theory]
    [InlineData(0, 8, 59, false)]
    [InlineData(0, 9, 0, false)]
    [InlineData(0, 16, 59, false)]
    [InlineData(0, 17, 0, false)]
    [InlineData(1, 12, 0, false)]
    [InlineData(6, 12, 0, false)]
    [InlineData(0, 9, 30, true)]
    [InlineData(0, 10, 0, true)]
    [InlineData(0, 11, 59, true)]
    [InlineData(0, 12, 0, true)]
    public void Local_evaluation_matches_device_plan_at_boundaries_and_uncovered_times(
        int dayOffset,
        int hour,
        int minute,
        bool holiday)
    {
        var date = new DateOnly(2026, 7, 13).AddDays(dayOffset);
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("09:00:00", "17:00:00", DesiredDoorState.RemainOpen));
        if (holiday)
        {
            schedule = schedule with
            {
                Holidays =
                [
                    new HolidayException(date, date,
                    [ScheduleFixtures.Segment("10:00:00", "12:00:00", DesiredDoorState.RemainClosed)])
                ]
            };
        }

        var mapper = new HikvisionPlanMapper();
        var seconds = (hour * 3_600) + (minute * 60);
        var deviceState = holiday
            ? mapper.MapHolidayPlans(schedule, 1).Single().HolidayPlanCfg
                .Single(slot => slot.Enable
                    && LocalTime.Parse(slot.TimeSegment.BeginTime).Seconds <= seconds
                    && seconds < LocalTime.Parse(slot.TimeSegment.EndTime).Seconds).DoorStatus
            : mapper.MapWeekPlan(schedule, 1).WeekPlanCfg
                .Single(slot => slot.Enable
                    && slot.Week == date.DayOfWeek.ToString()
                    && LocalTime.Parse(slot.TimeSegment.BeginTime).Seconds <= seconds
                    && seconds < LocalTime.Parse(slot.TimeSegment.EndTime).Seconds).DoorStatus;
        var expected = deviceState switch
        {
            "remainOpen" => DesiredDoorState.RemainOpen,
            "remainClosed" => DesiredDoorState.RemainClosed,
            "normal" => DesiredDoorState.Normal,
            _ => throw new InvalidOperationException("Unexpected device state.")
        };
        var instant = new DateTimeOffset(
            date.Year, date.Month, date.Day, hour, minute, 0, TimeSpan.FromHours(8));

        new ScheduleEvaluator().GetDesiredState(schedule, instant).Should().Be(expected);
    }

    [Fact]
    public void Week_mapper_rejects_more_than_device_limit_after_gap_filling()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment("01:00:00", "02:00:00", DesiredDoorState.RemainOpen),
            ScheduleFixtures.Segment("03:00:00", "04:00:00", DesiredDoorState.RemainClosed),
            ScheduleFixtures.Segment("05:00:00", "06:00:00", DesiredDoorState.RemainOpen),
            ScheduleFixtures.Segment("07:00:00", "08:00:00", DesiredDoorState.RemainClosed),
            ScheduleFixtures.Segment("09:00:00", "10:00:00", DesiredDoorState.RemainOpen));

        var act = () => new HikvisionPlanMapper().MapWeekPlan(schedule, 1);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*8*");
    }

    [Fact]
    public void Holiday_mapper_emits_eight_slots_with_full_day_closed_override()
    {
        var schedule = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1));

        var plans = new HikvisionPlanMapper().MapHolidayPlans(schedule, 1);

        plans.Should().ContainSingle();
        var plan = plans[0];
        plan.PlanNo.Should().Be(1);
        plan.Enable.Should().BeTrue();
        plan.BeginDate.Should().Be("2026-10-01");
        plan.EndDate.Should().Be("2026-10-01");
        plan.HolidayPlanCfg.Should().HaveCount(8);
        plan.HolidayPlanCfg[0].Should().BeEquivalentTo(
            new HolidayPlanCfg(
                1,
                true,
                "remainClosed",
                new TimeSegment("00:00:00", "24:00:00")));
        plan.HolidayPlanCfg[1].Should().BeEquivalentTo(HolidayPlanCfg.Disabled(2));
    }

    [Fact]
    public void Manual_close_override_maps_to_one_date_normal_access_then_original_period()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        var temporary = ManualCloseOverride.Create(schedule,
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8)))!;
        var mapper = new HikvisionPlanMapper();

        var holiday = mapper.MapHolidayPlans(temporary.Definition, 1).Single();

        holiday.BeginDate.Should().Be("2026-07-13");
        holiday.EndDate.Should().Be(holiday.BeginDate);
        holiday.HolidayPlanCfg.Where(slot => slot.Enable)
            .Select(slot => (slot.DoorStatus, slot.TimeSegment.BeginTime, slot.TimeSegment.EndTime))
            .Should().Equal(
                ("remainClosed", "00:00:00", "08:30:00"),
                ("remainOpen", "08:30:00", "10:00:00"),
                ("normal", "10:00:00", "18:00:00"),
                ("remainClosed", "18:00:00", "24:00:00"));
        mapper.MapWeekPlan(temporary.Definition, 1)
            .Should().BeEquivalentTo(mapper.MapWeekPlan(schedule, 1));
    }

    [Theory]
    [InlineData(DesiredDoorState.Normal, "normal")]
    [InlineData(DesiredDoorState.RemainClosed, "remainClosed")]
    public void Holiday_payload_preserves_normal_access_and_explicit_prohibition(
        DesiredDoorState state,
        string deviceStatus)
    {
        var original = ScheduleFixtures.WeekdaysOpen0830To1800();
        var schedule = original with
        {
            Holidays = [new HolidayException(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 7),
                [ScheduleFixtures.Segment("00:00:00", "24:00:00", state)], "国庆节")]
        };
        var mapper = new HikvisionPlanMapper();

        var plan = mapper.MapHolidayPlans(schedule, 1).Single();
        var payload = HikvisionPlanJson.SerializeHolidayPlan(plan);
        using var document = JsonDocument.Parse(payload);
        var holiday = document.RootElement.GetProperty("DoorStatusHolidayPlanCfg");

        holiday.GetProperty("beginDate").GetString().Should().Be("2026-10-01");
        holiday.GetProperty("endDate").GetString().Should().Be("2026-10-07");
        holiday.GetProperty("HolidayPlanCfg")[0].GetProperty("doorStatus")
            .GetString().Should().Be(deviceStatus);
        plan.HolidayPlanCfg.Where(slot => slot.Enable).Should().ContainSingle().Which
            .Should().BeEquivalentTo(new HolidayPlanCfg(1, true, deviceStatus,
                new TimeSegment("00:00:00", "24:00:00")));
        HikvisionPlanJson.DeserializeHolidayPlan(payload).Should().BeEquivalentTo(plan);
        mapper.MapWeekPlan(schedule, 1).Should().BeEquivalentTo(mapper.MapWeekPlan(original, 1));
        new ScheduleEvaluator().GetDesiredState(schedule,
            new DateTimeOffset(2026, 10, 8, 10, 0, 0, TimeSpan.FromHours(8)))
            .Should().Be(DesiredDoorState.RemainOpen);
    }

    [Fact]
    public void Typed_week_payload_round_trips_with_exact_device_property_names()
    {
        var expected = new HikvisionPlanMapper().MapWeekPlan(
            ScheduleFixtures.WeekdaysOpen0830To1800(),
            1);

        var json = HikvisionPlanJson.SerializeWeekPlan(expected);
        var restored = HikvisionPlanJson.DeserializeWeekPlan(json);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.GetProperty("DoorStatusWeekPlanCfg");
        root.GetProperty("planNo").GetInt32().Should().Be(1);
        var first = root.GetProperty("WeekPlanCfg")[0];
        first.GetProperty("week").GetString().Should().Be("Monday");
        first.GetProperty("TimeSegment").GetProperty("beginTime")
            .GetString().Should().Be("00:00:00");
        restored.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
    }

    [Fact]
    public void Capability_parser_reads_verified_limits_and_status_options()
    {
        const string json = """
            {
              "DoorStatusWeekPlanCfg": {
                "planNo": { "@min": 1, "@max": 1 },
                "WeekPlanCfg": {
                  "@maxSize": 56,
                  "doorStatus": { "@opt": "remainOpen,remainClosed,normal,invalid" }
                }
              }
            }
            """;

        var capabilities = HikvisionPlanCapabilityParser.ParseWeekPlan(json);

        capabilities.MinimumPlanNumber.Should().Be(1);
        capabilities.MaximumPlanNumber.Should().Be(1);
        capabilities.MaximumSegmentsPerDay.Should().Be(8);
        capabilities.SupportedStatuses.Should().BeEquivalentTo(
            "remainOpen",
            "remainClosed",
            "normal",
            "invalid");
    }
}
