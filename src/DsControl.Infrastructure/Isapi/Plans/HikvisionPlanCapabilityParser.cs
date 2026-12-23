using System.Globalization;
using System.Text.Json;

namespace DsControl.Infrastructure.Isapi.Plans;

public static class HikvisionPlanCapabilityParser
{
    private const int MaximumPayloadCharacters = 1024 * 1024;

    public static HikvisionWeekPlanCapabilities ParseWeekPlan(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaximumPayloadCharacters)
        {
            throw new JsonException("ISAPI capability payload exceeds the allowed size.");
        }

        using var document = JsonDocument.Parse(
            json,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        if (!document.RootElement.TryGetProperty("DoorStatusWeekPlanCfg", out var root))
        {
            throw new JsonException("ISAPI week-plan capabilities are missing the root object.");
        }

        if (!root.TryGetProperty("planNo", out var planNo)
            || !TryReadInt(planNo, "@min", out var minimum)
            || !TryReadInt(planNo, "@max", out var maximum))
        {
            throw new JsonException("ISAPI week-plan capabilities have invalid plan bounds.");
        }

        if (!root.TryGetProperty("WeekPlanCfg", out var weekPlan)
            || !TryReadMaximumSegments(weekPlan, out var maximumSlots)
            || maximumSlots < 1)
        {
            throw new JsonException("ISAPI week-plan capabilities have an invalid segment limit.");
        }

        var maximumSegmentsPerDay = maximumSlots > 8 && maximumSlots % 7 == 0
            ? maximumSlots / 7
            : maximumSlots;

        if (!weekPlan.TryGetProperty("doorStatus", out var doorStatus)
            || !TryReadOptions(doorStatus, out var statuses))
        {
            throw new JsonException("ISAPI week-plan capabilities have invalid status options.");
        }

        return new HikvisionWeekPlanCapabilities(
            minimum,
            maximum,
            maximumSegmentsPerDay,
            statuses);
    }

    private static bool TryReadInt(
        JsonElement parent,
        string propertyName,
        out int value)
    {
        value = 0;
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(propertyName, out var element))
        {
            return false;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetInt32(out value),
            JsonValueKind.String => int.TryParse(
                element.GetString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out value),
            _ => false
        };
    }

    private static bool TryReadMaximumSegments(
        JsonElement weekPlan,
        out int maximum)
    {
        if (TryReadInt(weekPlan, "@maxSize", out maximum))
        {
            return true;
        }

        return weekPlan.ValueKind == JsonValueKind.Object
            && weekPlan.TryGetProperty("id", out var id)
            && TryReadInt(id, "@max", out maximum);
    }

    private static bool TryReadOptions(
        JsonElement parent,
        out IReadOnlyList<string> values)
    {
        values = [];
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty("@opt", out var options))
        {
            return false;
        }

        if (options.ValueKind == JsonValueKind.String)
        {
            values = options.GetString()?
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                ?? [];
            return values.Count > 0;
        }

        if (options.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsed = new List<string>();
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(option.GetString()))
            {
                return false;
            }

            parsed.Add(option.GetString()!);
        }

        values = parsed;
        return values.Count > 0;
    }
}
