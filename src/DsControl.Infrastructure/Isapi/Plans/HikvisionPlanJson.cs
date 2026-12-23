using System.Text.Json;
using System.Text.Json.Serialization;

namespace DsControl.Infrastructure.Isapi.Plans;

public static class HikvisionPlanJson
{
    private const int MaximumPayloadCharacters = 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowTrailingCommas = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        WriteIndented = false
    };

    public static string SerializeWeekPlan(DoorStatusWeekPlanCfg value) =>
        JsonSerializer.Serialize(new DoorStatusWeekPlanCfgEnvelope(value), Options);

    public static DoorStatusWeekPlanCfg DeserializeWeekPlan(string json) =>
        Deserialize<DoorStatusWeekPlanCfgEnvelope>(json).Value;

    public static string SerializeHolidayPlan(DoorStatusHolidayPlanCfg value) =>
        JsonSerializer.Serialize(new DoorStatusHolidayPlanCfgEnvelope(value), Options);

    public static DoorStatusHolidayPlanCfg DeserializeHolidayPlan(string json) =>
        Deserialize<DoorStatusHolidayPlanCfgEnvelope>(json).Value;

    public static string SerializeHolidayGroup(DoorStatusHolidayGroupCfg value) =>
        JsonSerializer.Serialize(
            new DoorStatusHolidayGroupCfgEnvelope(value with
            {
                Name = value.Name ?? string.Empty
            }),
            Options);

    public static DoorStatusHolidayGroupCfg DeserializeHolidayGroup(string json)
    {
        var value = Deserialize<DoorStatusHolidayGroupCfgEnvelope>(json).Value;
        return value.Name is not null
            ? value
            : value with
            {
                Name = ReadLegacyName(json, "DoorStatusHolidayGroupCfg")
            };
    }

    public static string SerializePlanTemplate(DoorStatusPlanTemplate value) =>
        JsonSerializer.Serialize(
            new DoorStatusPlanTemplateEnvelope(value with
            {
                Name = value.Name ?? string.Empty
            }),
            Options);

    public static DoorStatusPlanTemplate DeserializePlanTemplate(string json)
    {
        var value = Deserialize<DoorStatusPlanTemplateEnvelope>(json).Value;
        return value.Name is not null
            ? value
            : value with
            {
                Name = ReadLegacyName(json, "DoorStatusPlanTemplate")
            };
    }

    public static string SerializeDoorPlan(DoorStatusPlan value)
    {
        // Legacy controllers can keep the old number while explicitly disabling it.
        // Preserve that distinction for snapshot and readback comparisons.
        if (!value.Enable && value.PlanTemplateNo != 0)
            return JsonSerializer.Serialize(new
            {
                DoorStatusPlan = new { enable = false, planTemplateNo = value.PlanTemplateNo }
            }, Options);
        return JsonSerializer.Serialize(new DoorStatusPlanEnvelope(value), Options);
    }

    public static DoorStatusPlan DeserializeDoorPlan(string json)
    {
        var value = Deserialize<DoorStatusPlanEnvelope>(json).Value;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.GetProperty("DoorStatusPlan");
        var templateNumber = value.PlanTemplateNo;
        if (root.TryGetProperty("planTemplateNo", out var legacyTemplateNumber))
        {
            templateNumber = legacyTemplateNumber.GetInt32();
            if (root.TryGetProperty("templateNo", out _) && templateNumber != value.PlanTemplateNo)
                throw new JsonException("Conflicting door plan references.");
        }
        else if (!root.TryGetProperty("templateNo", out _))
            throw new JsonException("Missing door plan reference.");

        var doorNumber = root.TryGetProperty("doorNo", out var legacyDoorNumber)
            ? legacyDoorNumber.GetInt32()
            : value.DoorNo;
        var enabled = root.TryGetProperty("enable", out var legacyEnable)
            ? legacyEnable.GetBoolean()
            : templateNumber != 0;
        if (templateNumber < 0 || enabled && templateNumber == 0)
            throw new JsonException("Invalid door plan reference.");
        return new DoorStatusPlan(doorNumber, enabled, templateNumber);
    }

    private static string? ReadLegacyName(string json, string rootPropertyName)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.GetProperty(rootPropertyName);
        if (!root.TryGetProperty("name", out var name)
            || name.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (name.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("Legacy plan name is invalid.");
        }

        return name.GetString();
    }

    private static T Deserialize<T>(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaximumPayloadCharacters)
        {
            throw new JsonException("ISAPI plan payload exceeds the allowed size.");
        }

        return JsonSerializer.Deserialize<T>(json, Options)
            ?? throw new JsonException("ISAPI plan payload is empty.");
    }
}
