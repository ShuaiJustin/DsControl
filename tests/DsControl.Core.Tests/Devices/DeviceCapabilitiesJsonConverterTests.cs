using System.Text.Json;
using DsControl.Core.Devices;
using FluentAssertions;

namespace DsControl.Core.Tests.Devices;

public sealed class DeviceCapabilitiesJsonConverterTests
{
    public static IEnumerable<object[]> InvalidCommands()
    {
        yield return
        [
            Enumerable.Range(0, 65)
                .Select(index => $"command-{index:D2}")
                .ToHashSet(StringComparer.Ordinal),
        ];
        yield return [new HashSet<string>([new string('x', 129)], StringComparer.Ordinal)];
        yield return [new HashSet<string>(["open\n"], StringComparer.Ordinal)];
        yield return [new HashSet<string>([" "], StringComparer.Ordinal)];
    }

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public void Write_rejects_invalid_commands_symmetrically(
        IReadOnlySet<string> commands)
    {
        var capabilities = new DeviceCapabilities(true, false, commands);
        var converter = new DeviceCapabilitiesJsonConverter();
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);

        var act = () => converter.Write(
            writer,
            capabilities,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        act.Should().Throw<JsonException>()
            .WithMessage("Device capabilities are invalid.");
        stream.Length.Should().Be(0);
    }
}
