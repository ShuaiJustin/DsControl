using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DsControl.Core.Devices;

public sealed record DeviceEndpoint(
    Guid Id,
    string Name,
    Uri BaseUri,
    string Username,
    string CredentialTarget,
    int DoorNumber,
    string? TrustedCertificateSha256,
    TimeSpan Timeout);

public sealed record DeviceIdentity(
    string Model,
    string FirmwareVersion,
    int DoorCount);

[JsonConverter(typeof(DeviceCapabilitiesJsonConverter))]
public sealed record DeviceCapabilities
{
    public DeviceCapabilities(
        bool RemoteDoorControl,
        bool DeviceSchedules,
        IReadOnlySet<string> Commands)
    {
        this.RemoteDoorControl = RemoteDoorControl;
        this.DeviceSchedules = DeviceSchedules;
        this.Commands = Commands.ToFrozenSet(StringComparer.Ordinal);
    }

    public bool RemoteDoorControl { get; }

    public bool DeviceSchedules { get; }

    public IReadOnlySet<string> Commands { get; }
}

public sealed class DeviceCapabilitiesJsonConverter : JsonConverter<DeviceCapabilities>
{
    private const int MaximumCommands = 64;
    private const int MaximumCommandLength = 128;
    private const string InvalidCapabilitiesMessage = "Device capabilities are invalid.";

    public override DeviceCapabilities Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetProperty(root, nameof(DeviceCapabilities.RemoteDoorControl), out var remote)
            || remote.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !TryGetProperty(root, nameof(DeviceCapabilities.DeviceSchedules), out var schedules)
            || schedules.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !TryGetProperty(root, nameof(DeviceCapabilities.Commands), out var commands)
            || commands.ValueKind != JsonValueKind.Array
            || commands.GetArrayLength() > MaximumCommands)
        {
            throw new JsonException(InvalidCapabilitiesMessage);
        }

        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var command in commands.EnumerateArray())
        {
            if (command.ValueKind != JsonValueKind.String)
            {
                throw new JsonException(InvalidCapabilitiesMessage);
            }

            var value = command.GetString();
            if (!IsSafeCommand(value))
            {
                throw new JsonException(InvalidCapabilitiesMessage);
            }

            values.Add(value!);
        }

        return new DeviceCapabilities(remote.GetBoolean(), schedules.GetBoolean(), values);
    }

    public override void Write(
        Utf8JsonWriter writer,
        DeviceCapabilities value,
        JsonSerializerOptions options)
    {
        if (value.Commands.Count > MaximumCommands
            || value.Commands.Any(command => !IsSafeCommand(command)))
        {
            throw new JsonException(InvalidCapabilitiesMessage);
        }

        writer.WriteStartObject();
        writer.WriteBoolean(
            ConvertName(nameof(DeviceCapabilities.RemoteDoorControl), options),
            value.RemoteDoorControl);
        writer.WriteBoolean(
            ConvertName(nameof(DeviceCapabilities.DeviceSchedules), options),
            value.DeviceSchedules);
        writer.WritePropertyName(ConvertName(nameof(DeviceCapabilities.Commands), options));
        writer.WriteStartArray();
        foreach (var command in value.Commands.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(command);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static bool TryGetProperty(
        JsonElement root,
        string propertyName,
        out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ConvertName(string name, JsonSerializerOptions options) =>
        options.PropertyNamingPolicy?.ConvertName(name) ?? name;

    private static bool IsSafeCommand(string? command) =>
        !string.IsNullOrWhiteSpace(command)
        && command.Length <= MaximumCommandLength
        && !command.Any(char.IsControl);
}

public sealed record DoorStatus(
    DoorMode Mode,
    LockState Lock,
    MagneticState Magnetic,
    DateTimeOffset ObservedAt,
    bool IsConclusive,
    string? Detail);

public sealed record GatewayCommandResult(
    bool Accepted,
    DoorStatus? Status,
    string? DeviceError);
