using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DsControl.Core.Devices;

namespace DsControl.Infrastructure.Isapi;

public static class IsapiParsers
{
    private const int MaximumPayloadCharacters = 1024 * 1024;
    private const int MaximumDocumentDepth = 32;
    private const int MaximumErrorLength = 512;

    private static readonly HashSet<string> AllowedStatusStrings = new(
        [
            "OK",
            "Invalid Operation",
            "Invalid XML Content",
            "Invalid JSON Content",
            "Method Not Allowed",
            "Not Support"
        ],
        StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedSubStatusCodes = new(
        [
            "deviceBusy",
            "badParameters",
            "badXmlContent",
            "badJsonContent",
            "noPermission",
            "notSupport",
            "methodNotAllowed",
            "invalidOperation",
            "riskPassword"
        ],
        StringComparer.Ordinal);

    private static readonly FrozenCommandSet SupportedCommands = new(
        "open",
        "close",
        "alwaysOpen",
        "alwaysClose");

    public static DeviceIdentity ParseDeviceIdentity(string xml)
    {
        var document = LoadXml(xml);
        var model = RequiredElementValue(document, "model");
        var firmwareVersion = RequiredElementValue(document, "firmwareVersion");
        var doorCountText = RequiredElementValue(document, "electroLockNum");

        if (!int.TryParse(
                doorCountText,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var doorCount)
            || doorCount < 0)
        {
            throw new InvalidDataException("ISAPI device information is invalid.");
        }

        return new DeviceIdentity(model, firmwareVersion, doorCount);
    }

    public static DeviceCapabilities ParseDeviceCapabilities(
        string accessCapabilitiesXml,
        string remoteDoorCapabilitiesXml)
    {
        var accessDocument = LoadXml(accessCapabilitiesXml);
        var remoteDocument = LoadXml(remoteDoorCapabilitiesXml);

        var remoteDoorControl = ReadBoolean(accessDocument, "isSupportRemoteControl");
        var deviceSchedules = ReadBoolean(accessDocument, "isSupportDoorStatusPlan")
            || ReadBoolean(accessDocument, "isSupportPlanTemplate")
            || ReadBoolean(accessDocument, "isSupportSchedule");

        var commands = remoteDocument
            .Descendants()
            .Where(element => element.Name.LocalName == "cmd")
            .Attributes()
            .Where(attribute => attribute.Name.LocalName == "opt")
            .SelectMany(attribute => attribute.Value.Split(',', StringSplitOptions.TrimEntries))
            .Where(SupportedCommands.Contains)
            .ToHashSet(StringComparer.Ordinal);

        return new DeviceCapabilities(remoteDoorControl, deviceSchedules, commands);
    }

    public static DoorStatus ParseDoorStatus(
        string json,
        DateTimeOffset observedAt,
        DoorCommand? requestedCommand = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaximumPayloadCharacters)
        {
            throw new JsonException("ISAPI JSON payload exceeds the allowed size.");
        }

        using var document = JsonDocument.Parse(
            json,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaximumDocumentDepth
            });

        var workStatus = document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("AcsWorkStatus", out var wrapper)
            && wrapper.ValueKind == JsonValueKind.Object
                ? wrapper
                : default;

        var mode = ReadFirstInt(workStatus, "doorStatus") switch
        {
            2 => DoorMode.RemainOpen,
            3 => DoorMode.RemainClosed,
            4 => DoorMode.Normal,
            _ => DoorMode.Unknown
        };
        var lockState = ReadFirstInt(workStatus, "doorLockStatus") switch
        {
            0 => LockState.Locked,
            1 => LockState.Unlocked,
            _ => LockState.Unknown
        };
        var magneticState = ReadFirstInt(workStatus, "magneticStatus") switch
        {
            0 => MagneticState.Open,
            1 => MagneticState.Closed,
            _ => MagneticState.Unknown
        };

        var isConclusive = requestedCommand switch
        {
            DoorCommand.Open =>
                lockState == LockState.Unlocked && magneticState == MagneticState.Open,
            DoorCommand.Close =>
                mode == DoorMode.Normal
                && lockState == LockState.Locked && magneticState == MagneticState.Closed,
            DoorCommand.AlwaysOpen =>
                mode == DoorMode.RemainOpen
                && lockState == LockState.Unlocked
                && magneticState != MagneticState.Unknown,
            DoorCommand.AlwaysClosed =>
                mode == DoorMode.RemainClosed
                && lockState == LockState.Locked
                && magneticState == MagneticState.Closed,
            _ => false
        };

        var detail = requestedCommand is not null && !isConclusive
            ? "Status did not confirm the requested command."
            : null;
        return new DoorStatus(mode, lockState, magneticState, observedAt, isConclusive, detail);
    }

    public static string CreateDoorCommandXml(DoorCommand command) =>
        new XDocument(
                new XElement(
                    "RemoteControlDoor",
                    new XElement("cmd", command.ToIsapiValue())))
            .ToString(SaveOptions.DisableFormatting);

    public static string ParseResponseStatus(string xml, string? sensitiveValue = null)
    {
        var document = LoadXml(xml);
        var fields = new (string Name, int MaximumLength)[]
        {
            ("statusCode", 32),
            ("statusString", 128),
            ("subStatusCode", 128),
            ("errorMsg", 192)
        };

        var selected = fields
            .Select(field =>
            {
                var value = OptionalElementValue(document, field.Name);
                return value is null
                    ? null
                    : $"{field.Name}={NormalizeResponseStatusField(
                        field.Name,
                        value,
                        field.MaximumLength)}";
            })
            .Where(value => value is not null)
            .Cast<string>()
            .ToArray();

        if (selected.Length == 0)
        {
            return "Device rejected the request.";
        }

        var result = string.Join("; ", selected);
        if (!string.IsNullOrEmpty(sensitiveValue))
        {
            result = result.Replace(
                sensitiveValue,
                "[redacted]",
                StringComparison.Ordinal);
        }

        return result.Length <= MaximumErrorLength
            ? result
            : result[..MaximumErrorLength];
    }

    private static XDocument LoadXml(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (xml.Length > MaximumPayloadCharacters)
        {
            throw new InvalidDataException("ISAPI XML payload exceeds the allowed size.");
        }

        try
        {
            ValidateXmlDepth(xml);
            using var textReader = new StringReader(xml);
            using var reader = XmlReader.Create(textReader, CreateXmlReaderSettings());
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (XmlException)
        {
            throw new InvalidDataException("ISAPI XML payload is invalid.");
        }
    }

    private static void ValidateXmlDepth(string xml)
    {
        try
        {
            using var textReader = new StringReader(xml);
            using var reader = XmlReader.Create(textReader, CreateXmlReaderSettings());
            while (reader.Read())
            {
                if (reader.Depth > MaximumDocumentDepth)
                {
                    throw new InvalidDataException("ISAPI XML payload exceeds the allowed depth.");
                }
            }
        }
        catch (XmlException)
        {
            throw new InvalidDataException("ISAPI XML payload is invalid.");
        }
    }

    private static XmlReaderSettings CreateXmlReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaximumPayloadCharacters,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };

    private static string RequiredElementValue(XDocument document, string localName)
    {
        var value = OptionalElementValue(document, localName);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException("ISAPI XML payload is missing required data.");
        }

        return value;
    }

    private static string? OptionalElementValue(XDocument document, string localName) =>
        document
            .Descendants()
            .FirstOrDefault(element => element.Name.LocalName == localName)
            ?.Value
            .Trim();

    private static bool ReadBoolean(XDocument document, string localName) =>
        bool.TryParse(OptionalElementValue(document, localName), out var value) && value;

    private static int? ReadFirstInt(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(propertyName, out var values)
            || values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var enumerator = values.EnumerateArray();
        if (!enumerator.MoveNext()
            || enumerator.Current.ValueKind != JsonValueKind.Number
            || !enumerator.Current.TryGetInt32(out var value))
        {
            return null;
        }

        return value;
    }

    private static string NormalizeResponseStatusField(
        string fieldName,
        string value,
        int maximumLength)
    {
        var builder = new StringBuilder(Math.Min(value.Length, maximumLength));
        foreach (var character in value)
        {
            if (builder.Length == maximumLength)
            {
                break;
            }

            builder.Append(char.IsControl(character) ? ' ' : character);
        }

        var normalized = builder.ToString().Trim();
        return fieldName switch
        {
            "statusCode" when int.TryParse(
                normalized,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var statusCode)
                && statusCode is >= 0 and <= 999 => normalized,
            "statusString" when AllowedStatusStrings.Contains(normalized) => normalized,
            "subStatusCode" when AllowedSubStatusCodes.Contains(normalized) => normalized,
            _ => "[redacted]"
        };
    }

    private sealed class FrozenCommandSet
    {
        private readonly HashSet<string> _values;

        public FrozenCommandSet(params string[] values)
        {
            _values = new HashSet<string>(values, StringComparer.Ordinal);
        }

        public bool Contains(string value) => _values.Contains(value);
    }
}
