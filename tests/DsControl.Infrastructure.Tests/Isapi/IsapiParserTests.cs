using System.Text.Json;
using System.Xml.Linq;
using DsControl.Core.Devices;
using DsControl.Infrastructure.Isapi;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Isapi;

public sealed class IsapiParserTests
{
    private static readonly DateTimeOffset ObservedAt =
        new(2026, 7, 15, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ParseDeviceIdentity_reads_default_namespace_elements_by_local_name()
    {
        const string xml =
            """
            <DeviceInfo xmlns="http://www.isapi.org/ver20/XMLSchema">
              <model>DS-K1T341BMW</model>
              <firmwareVersion>V3.7.20</firmwareVersion>
              <electroLockNum>1</electroLockNum>
            </DeviceInfo>
            """;

        var identity = IsapiParsers.ParseDeviceIdentity(xml);

        identity.Should().Be(new DeviceIdentity("DS-K1T341BMW", "V3.7.20", 1));
    }

    [Fact]
    public void ParseDeviceCapabilities_combines_access_flags_and_exact_remote_commands()
    {
        const string accessCapabilities =
            """
            <AccessControlCap xmlns="http://www.isapi.org/ver20/XMLSchema">
              <isSupportRemoteControl>true</isSupportRemoteControl>
              <isSupportDoorStatusPlan>true</isSupportDoorStatusPlan>
            </AccessControlCap>
            """;
        const string remoteCapabilities =
            """
            <RemoteControlDoorCap xmlns="http://www.isapi.org/ver20/XMLSchema">
              <cmd opt="open,close,alwaysOpen,alwaysClose">open</cmd>
            </RemoteControlDoorCap>
            """;

        var capabilities = IsapiParsers.ParseDeviceCapabilities(
            accessCapabilities,
            remoteCapabilities);

        capabilities.RemoteDoorControl.Should().BeTrue();
        capabilities.DeviceSchedules.Should().BeTrue();
        capabilities.Commands.Should().BeEquivalentTo(
            "open",
            "close",
            "alwaysOpen",
            "alwaysClose");
    }

    [Theory]
    [InlineData("doorStatus", 2, DoorMode.RemainOpen)]
    [InlineData("doorStatus", 3, DoorMode.RemainClosed)]
    [InlineData("doorStatus", 4, DoorMode.Normal)]
    [InlineData("doorLockStatus", 0, LockState.Locked)]
    [InlineData("doorLockStatus", 1, LockState.Unlocked)]
    [InlineData("magneticStatus", 0, MagneticState.Open)]
    [InlineData("magneticStatus", 1, MagneticState.Closed)]
    public void ParseDoorStatus_maps_known_first_array_values(
        string propertyName,
        int rawValue,
        object expected)
    {
        var json = CreateSinglePropertyStatus(propertyName, rawValue);

        var status = IsapiParsers.ParseDoorStatus(json, ObservedAt);

        switch (expected)
        {
            case DoorMode mode:
                status.Mode.Should().Be(mode);
                break;
            case LockState lockState:
                status.Lock.Should().Be(lockState);
                break;
            case MagneticState magnetic:
                status.Magnetic.Should().Be(magnetic);
                break;
            default:
                throw new InvalidOperationException("Unsupported test expectation.");
        }
        status.ObservedAt.Should().Be(ObservedAt);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"AcsWorkStatus\":{}}")]
    [InlineData("{\"AcsWorkStatus\":{\"doorStatus\":[],\"doorLockStatus\":[],\"magneticStatus\":[]}}")]
    [InlineData("{\"AcsWorkStatus\":{\"doorStatus\":\"4\",\"doorLockStatus\":[true],\"magneticStatus\":[null]}}")]
    [InlineData("{\"AcsWorkStatus\":{\"doorStatus\":[99],\"doorLockStatus\":[-1],\"magneticStatus\":[2]}}")]
    public void ParseDoorStatus_maps_missing_empty_wrong_or_out_of_range_values_to_unknown(
        string json)
    {
        var status = IsapiParsers.ParseDoorStatus(json, ObservedAt);

        status.Mode.Should().Be(DoorMode.Unknown);
        status.Lock.Should().Be(LockState.Unknown);
        status.Magnetic.Should().Be(MagneticState.Unknown);
        status.IsConclusive.Should().BeFalse();
    }

    [Theory]
    [InlineData(DoorCommand.Open, 4, 1, 0, true)]
    [InlineData(DoorCommand.Open, 4, 0, 0, false)]
    [InlineData(DoorCommand.Close, 4, 0, 1, true)]
    [InlineData(DoorCommand.Close, 4, 1, 1, false)]
    [InlineData(DoorCommand.Close, 2, 0, 1, false)]
    [InlineData(DoorCommand.Close, 3, 0, 1, false)]
    [InlineData(DoorCommand.Close, 99, 0, 1, false)]
    [InlineData(DoorCommand.AlwaysOpen, 2, 1, 0, true)]
    [InlineData(DoorCommand.AlwaysOpen, 2, 1, 1, true)]
    [InlineData(DoorCommand.AlwaysOpen, 4, 1, 0, false)]
    [InlineData(DoorCommand.AlwaysOpen, 2, 1, 99, false)]
    [InlineData(DoorCommand.AlwaysClosed, 3, 0, 1, true)]
    [InlineData(DoorCommand.AlwaysClosed, 3, 0, 0, false)]
    [InlineData(DoorCommand.AlwaysClosed, 4, 0, 1, false)]
    public void ParseDoorStatus_is_conclusive_only_for_the_requested_command(
        DoorCommand command,
        int doorMode,
        int lockState,
        int magneticState,
        bool expectedConclusive)
    {
        var status = IsapiParsers.ParseDoorStatus(
            CreateStatusJson(doorMode, lockState, magneticState),
            ObservedAt,
            command);

        status.IsConclusive.Should().Be(expectedConclusive);
    }

    [Fact]
    public void ParseDoorStatus_without_a_requested_command_is_an_observation_not_confirmation()
    {
        var status = IsapiParsers.ParseDoorStatus(
            CreateStatusJson(4, 1, 0),
            ObservedAt);

        status.Lock.Should().Be(LockState.Unlocked);
        status.Magnetic.Should().Be(MagneticState.Open);
        status.IsConclusive.Should().BeFalse();
    }

    [Theory]
    [InlineData(DoorCommand.Open, "open")]
    [InlineData(DoorCommand.Close, "close")]
    [InlineData(DoorCommand.AlwaysOpen, "alwaysOpen")]
    [InlineData(DoorCommand.AlwaysClosed, "alwaysClose")]
    public void CreateDoorCommandXml_builds_exact_structured_command(
        DoorCommand command,
        string expectedValue)
    {
        var xml = IsapiParsers.CreateDoorCommandXml(command);

        var document = XDocument.Parse(xml);
        document.Root!.Name.LocalName.Should().Be("RemoteControlDoor");
        document.Root.Elements().Should().ContainSingle();
        document.Root.Elements().Single().Name.LocalName.Should().Be("cmd");
        document.Root.Elements().Single().Value.Should().Be(expectedValue);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    public void CreateDoorCommandXml_rejects_unknown_commands(int rawCommand)
    {
        var act = () => IsapiParsers.CreateDoorCommandXml((DoorCommand)rawCommand);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ParseResponseStatus_returns_only_bounded_selected_structured_fields()
    {
        var longMessage = new string('x', 2_000);
        var xml =
            $"""
            <ResponseStatus xmlns="http://www.isapi.org/ver20/XMLSchema">
              <requestURL>/private/path?token=raw-secret</requestURL>
              <statusCode>4</statusCode>
              <statusString>Invalid Operation</statusString>
              <subStatusCode>badParameters</subStatusCode>
              <errorMsg>{longMessage}</errorMsg>
              <authorization>Digest raw-secret</authorization>
            </ResponseStatus>
            """;

        var error = IsapiParsers.ParseResponseStatus(xml);

        error.Should().Contain("statusCode=4");
        error.Should().Contain("statusString=Invalid Operation");
        error.Should().Contain("subStatusCode=badParameters");
        error.Should().Contain("errorMsg=");
        error.Should().NotContain("raw-secret");
        error.Length.Should().BeLessThanOrEqualTo(512);
    }

    [Fact]
    public void ParseResponseStatus_redacts_authentication_like_selected_field_values()
    {
        const string xml =
            """
            <ResponseStatus>
              <statusCode>4</statusCode>
              <statusString>Digest raw-secret</statusString>
              <subStatusCode>authorization=raw-secret</subStatusCode>
              <errorMsg>password=raw-secret</errorMsg>
            </ResponseStatus>
            """;

        var error = IsapiParsers.ParseResponseStatus(xml);

        error.Should().Contain("[redacted]");
        error.Should().NotContain("raw-secret");
        error.Length.Should().BeLessThanOrEqualTo(512);
    }

    [Fact]
    public void ParseResponseStatus_redacts_an_explicit_opaque_sensitive_value()
    {
        const string sensitiveValue = "fD7!pQ9#vL2@";
        const string xml =
            """
            <ResponseStatus>
              <statusCode>4</statusCode>
              <errorMsg>Rejected fD7!pQ9#vL2@ by policy</errorMsg>
            </ResponseStatus>
            """;

        var error = IsapiParsers.ParseResponseStatus(xml, sensitiveValue);

        error.Should().Contain("[redacted]");
        error.Should().NotContain(sensitiveValue);
        error.Length.Should().BeLessThanOrEqualTo(512);
    }

    [Fact]
    public void ParseResponseStatus_does_not_expose_digest_fragments_from_selected_fields()
    {
        const string xml =
            """
            <ResponseStatus>
              <statusCode>response=0123456789abcdef</statusCode>
              <statusString>cnonce=opaque-client-value</statusString>
              <subStatusCode>nonce=opaque-server-value</subStatusCode>
              <errorMsg>username=private-user</errorMsg>
            </ResponseStatus>
            """;

        var error = IsapiParsers.ParseResponseStatus(xml);

        error.Should().Contain("[redacted]");
        error.Should().NotContain("0123456789abcdef");
        error.Should().NotContain("opaque-client-value");
        error.Should().NotContain("opaque-server-value");
        error.Should().NotContain("private-user");
    }

    [Theory]
    [InlineData("<DeviceInfo><model>raw-secret</DeviceInfo>")]
    [InlineData("<!DOCTYPE DeviceInfo [<!ENTITY xxe SYSTEM \"file:///raw-secret\">]><DeviceInfo><model>&xxe;</model></DeviceInfo>")]
    public void Xml_parsers_fail_with_safe_InvalidDataException(string xml)
    {
        var act = () => IsapiParsers.ParseDeviceIdentity(xml);

        var exception = act.Should().Throw<InvalidDataException>().Which;
        exception.Message.Should().NotContain("raw-secret");
    }

    [Fact]
    public void Xml_parsers_reject_oversized_documents()
    {
        var xml = $"<DeviceInfo><model>{new string('x', (1024 * 1024) + 1)}</model></DeviceInfo>";

        var act = () => IsapiParsers.ParseDeviceIdentity(xml);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Xml_parsers_reject_excessive_depth()
    {
        var xml = string.Concat(Enumerable.Repeat("<n>", 40))
            + "value"
            + string.Concat(Enumerable.Repeat("</n>", 40));

        var act = () => IsapiParsers.ParseDeviceIdentity(xml);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Json_parser_rejects_malformed_payload_without_echoing_the_body()
    {
        const string json = "{\"AcsWorkStatus\":raw-secret}";

        var act = () => IsapiParsers.ParseDoorStatus(json, ObservedAt);

        var exception = act.Should().Throw<JsonException>().Which;
        exception.Message.Should().NotContain("raw-secret");
    }

    [Fact]
    public void Json_parser_rejects_excessive_depth()
    {
        var json = string.Concat(Enumerable.Repeat("{\"n\":", 40))
            + "0"
            + string.Concat(Enumerable.Repeat("}", 40));

        var act = () => IsapiParsers.ParseDoorStatus(json, ObservedAt);

        act.Should().Throw<JsonException>();
    }

    private static string CreateSinglePropertyStatus(string propertyName, int rawValue) =>
        $"{{\"AcsWorkStatus\":{{\"{propertyName}\":[{rawValue}]}}}}";

    private static string CreateStatusJson(int mode, int lockState, int magneticState) =>
        $"{{\"AcsWorkStatus\":{{\"doorStatus\":[{mode}],\"doorLockStatus\":[{lockState}],\"magneticStatus\":[{magneticState}]}}}}";
}
