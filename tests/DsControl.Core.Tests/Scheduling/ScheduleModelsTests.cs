using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Core.Tests.Scheduling;

public sealed class ScheduleModelsTests
{
    [Theory]
    [InlineData("00:00:00", 0)]
    [InlineData("23:59:59", 86_399)]
    [InlineData("24:00:00", 86_400)]
    public void LocalTime_round_trips_exact_wire_format(string value, int seconds)
    {
        var parsed = LocalTime.Parse(value);

        parsed.Seconds.Should().Be(seconds);
        parsed.ToString().Should().Be(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("8:30")]
    [InlineData("24:00:01")]
    public void LocalTime_rejects_invalid_values(string value)
    {
        var act = () => LocalTime.Parse(value);

        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void Schedule_definition_copies_nested_collections_defensively()
    {
        var segments = new List<ScheduleSegment>
        {
            ScheduleFixtures.Segment(
                "08:30:00",
                "18:00:00",
                DesiredDoorState.RemainOpen)
        };
        var rules = new List<WeeklyRule>
        {
            new(DayOfWeek.Monday, segments)
        };
        var schedule = new ScheduleDefinition(
            Guid.NewGuid(),
            ScheduleFixtures.DeviceId,
            1,
            "immutable",
            ExecutionMode.Local,
            "China Standard Time",
            true,
            rules,
            []);

        segments.Clear();
        rules.Clear();

        schedule.WeeklyRules.Should().ContainSingle();
        schedule.WeeklyRules.Single().Segments.Should().ContainSingle();
    }
}
