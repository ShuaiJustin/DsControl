using DsControl.Core.Devices;
using FluentAssertions;

namespace DsControl.Core.Tests.Devices;

public sealed class DoorCommandTests
{
    [Theory]
    [InlineData(DoorCommand.Open, false)]
    [InlineData(DoorCommand.Close, false)]
    [InlineData(DoorCommand.AlwaysOpen, true)]
    [InlineData(DoorCommand.AlwaysClosed, true)]
    public void RequiresConfirmation_ReturnsExpectedValue(DoorCommand command, bool expected)
    {
        command.RequiresConfirmation().Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    public void RequiresConfirmation_RejectsUnknownOrUndefinedValues(int rawValue)
    {
        var command = (DoorCommand)rawValue;

        var act = () => command.RequiresConfirmation();

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(DoorCommand.Open, "open")]
    [InlineData(DoorCommand.Close, "close")]
    [InlineData(DoorCommand.AlwaysOpen, "alwaysOpen")]
    [InlineData(DoorCommand.AlwaysClosed, "alwaysClose")]
    public void ToIsapiValue_ReturnsExactWireValue(DoorCommand command, string expected)
    {
        command.ToIsapiValue().Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    public void ToIsapiValue_RejectsUnknownOrUndefinedValues(int rawValue)
    {
        var command = (DoorCommand)rawValue;

        var act = () => command.ToIsapiValue();

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DeviceCapabilities_CopiesCommandsDefensively()
    {
        var source = new HashSet<string>(StringComparer.Ordinal) { "open" };
        var capabilities = new DeviceCapabilities(true, false, source);

        source.Clear();
        source.Add("close");

        capabilities.Commands.Should().ContainSingle().Which.Should().Be("open");
    }

    [Fact]
    public void DeviceCapabilities_UsesOrdinalComparison()
    {
        var source = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Open" };
        var capabilities = new DeviceCapabilities(true, false, source);

        capabilities.Commands.Contains("Open").Should().BeTrue();
        capabilities.Commands.Contains("open").Should().BeFalse();
    }

    [Fact]
    public void DeviceCapabilities_DeduplicatesCommandSet()
    {
        var source = new HashSet<string>(StringComparer.Ordinal) { "open", "open", "close" };

        var capabilities = new DeviceCapabilities(true, false, source);

        capabilities.Commands.Should().BeEquivalentTo("open", "close");
    }
}
