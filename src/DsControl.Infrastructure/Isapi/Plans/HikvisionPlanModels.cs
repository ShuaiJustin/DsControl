using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DsControl.Infrastructure.Isapi.Plans;

public sealed record TimeSegment(
    [property: JsonPropertyName("beginTime")] string BeginTime,
    [property: JsonPropertyName("endTime")] string EndTime);

public sealed record WeekPlanCfg(
    [property: JsonPropertyName("week")] string Week,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("enable")] bool Enable,
    [property: JsonPropertyName("doorStatus")] string DoorStatus,
    [property: JsonPropertyName("TimeSegment")] TimeSegment TimeSegment)
{
    public static WeekPlanCfg Disabled(string week, int id) =>
        new(week, id, false, "invalid", new TimeSegment("00:00:00", "00:00:00"));
}

public sealed record DoorStatusWeekPlanCfg(
    [property: JsonPropertyName("planNo")] int PlanNo,
    [property: JsonPropertyName("WeekPlanCfg")] IReadOnlyList<WeekPlanCfg> WeekPlanCfg)
{
    [JsonPropertyName("enable")]
    public bool Enable { get; init; } = true;
}

public sealed record HolidayPlanCfg(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("enable")] bool Enable,
    [property: JsonPropertyName("doorStatus")] string DoorStatus,
    [property: JsonPropertyName("TimeSegment")] TimeSegment TimeSegment)
{
    public static HolidayPlanCfg Disabled(int id) =>
        new(id, false, "invalid", new TimeSegment("00:00:00", "00:00:00"));
}

public sealed record DoorStatusHolidayPlanCfg(
    [property: JsonPropertyName("planNo")] int PlanNo,
    [property: JsonPropertyName("enable")] bool Enable,
    [property: JsonPropertyName("beginDate")] string BeginDate,
    [property: JsonPropertyName("endDate")] string EndDate,
    [property: JsonPropertyName("HolidayPlanCfg")] IReadOnlyList<HolidayPlanCfg> HolidayPlanCfg);

public sealed record DoorStatusHolidayGroupCfg(
    [property: JsonPropertyName("groupNo")] int GroupNo,
    [property: JsonPropertyName("enable")] bool Enable,
    [property: JsonPropertyName("groupName")] string? Name,
    [property: JsonPropertyName("holidayPlanNo")]
    [property: JsonConverter(typeof(SingleOrArrayInt32JsonConverter))]
    IReadOnlyList<int> HolidayPlanNumbers);

public sealed class SingleOrArrayInt32JsonConverter : JsonConverter<IReadOnlyList<int>>
{
    private const int MaximumItems = 256;

    public override bool HandleNull => true;

    public override IReadOnlyList<int> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return [];
        }

        if (reader.TokenType == JsonTokenType.Number)
        {
            return [reader.GetInt32()];
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return [];
            }

            var parts = value.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > MaximumItems)
            {
                throw new JsonException("Holiday plan number string is invalid.");
            }

            var parsed = new int[parts.Length];
            for (var index = 0; index < parts.Length; index++)
            {
                if (!int.TryParse(
                        parts[index],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out parsed[index]))
                {
                    throw new JsonException("Holiday plan number string is invalid.");
                }
            }

            return parsed;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected an integer or integer array.");
        }

        var values = new List<int>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number || values.Count == MaximumItems)
            {
                throw new JsonException("Holiday plan numbers are invalid.");
            }

            values.Add(reader.GetInt32());
        }

        if (reader.TokenType != JsonTokenType.EndArray)
        {
            throw new JsonException("Holiday plan number array is incomplete.");
        }

        return values;
    }

    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlyList<int> value,
        JsonSerializerOptions options)
    {
        writer.WriteStringValue(string.Join(
            ',',
            value ?? []));
    }
}

public sealed record DoorStatusPlanTemplate(
    [property: JsonPropertyName("templateNo")] int TemplateNo,
    [property: JsonPropertyName("templateName")] string? Name,
    [property: JsonPropertyName("weekPlanNo")] int WeekPlanNo,
    [property: JsonPropertyName("holidayGroupNo")]
    [property: JsonConverter(typeof(OptionalInt32JsonConverter))]
    int HolidayGroupNo)
{
    [JsonPropertyName("enable")]
    public bool Enable { get; init; } = true;
}

public sealed class OptionalInt32JsonConverter : JsonConverter<int>
{
    public override bool HandleNull => true;

    public override int Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.GetInt32();
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return 0;
            }

            if (int.TryParse(
                    value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var parsed))
            {
                return parsed;
            }
        }

        throw new JsonException("Optional integer value is invalid.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        int value,
        JsonSerializerOptions options) => writer.WriteStringValue(
            value == 0
                ? string.Empty
                : value.ToString(CultureInfo.InvariantCulture));
}

public sealed record DoorStatusPlan(
    [property: JsonIgnore] int DoorNo,
    [property: JsonIgnore] bool Enable,
    [property: JsonPropertyName("templateNo")] int PlanTemplateNo);

public sealed record DoorStatusWeekPlanCfgEnvelope(
    [property: JsonPropertyName("DoorStatusWeekPlanCfg")]
    DoorStatusWeekPlanCfg Value);

public sealed record DoorStatusHolidayPlanCfgEnvelope(
    [property: JsonPropertyName("DoorStatusHolidayPlanCfg")]
    DoorStatusHolidayPlanCfg Value);

public sealed record DoorStatusHolidayGroupCfgEnvelope(
    [property: JsonPropertyName("DoorStatusHolidayGroupCfg")]
    DoorStatusHolidayGroupCfg Value);

public sealed record DoorStatusPlanTemplateEnvelope(
    [property: JsonPropertyName("DoorStatusPlanTemplate")]
    DoorStatusPlanTemplate Value);

public sealed record DoorStatusPlanEnvelope(
    [property: JsonPropertyName("DoorStatusPlan")]
    DoorStatusPlan Value);

public sealed record HikvisionWeekPlanCapabilities
{
    public HikvisionWeekPlanCapabilities(
        int minimumPlanNumber,
        int maximumPlanNumber,
        int maximumSegmentsPerDay,
        IEnumerable<string> supportedStatuses)
    {
        if (minimumPlanNumber < 1 || maximumPlanNumber < minimumPlanNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumPlanNumber));
        }

        if (maximumSegmentsPerDay < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumSegmentsPerDay));
        }

        MinimumPlanNumber = minimumPlanNumber;
        MaximumPlanNumber = maximumPlanNumber;
        MaximumSegmentsPerDay = maximumSegmentsPerDay;
        SupportedStatuses = supportedStatuses
            .ToFrozenSet(StringComparer.Ordinal);
    }

    public int MinimumPlanNumber { get; }

    public int MaximumPlanNumber { get; }

    public int MaximumSegmentsPerDay { get; }

    public IReadOnlySet<string> SupportedStatuses { get; }

    public static HikvisionWeekPlanCapabilities VerifiedDsK1T341 => new(
        1,
        1,
        8,
        ["remainOpen", "remainClosed", "normal", "invalid"]);
}
