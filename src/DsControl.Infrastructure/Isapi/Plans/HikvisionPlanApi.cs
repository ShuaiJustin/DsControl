using System.Net;
using System.Text;
using System.Text.Json;

namespace DsControl.Infrastructure.Isapi.Plans;

public sealed class HikvisionPlanRequestException : HttpRequestException
{
    public HikvisionPlanRequestException(
        HttpStatusCode statusCode,
        string? deviceStatusCode,
        string? deviceSubStatusCode,
        string? deviceStatusString)
        : base(
            CreateMessage(
                statusCode,
                deviceStatusCode,
                deviceSubStatusCode,
                deviceStatusString),
            inner: null,
            statusCode)
    {
        DeviceStatusCode = deviceStatusCode;
        DeviceSubStatusCode = deviceSubStatusCode;
        DeviceStatusString = deviceStatusString;
    }

    public string? DeviceStatusCode { get; }

    public string? DeviceSubStatusCode { get; }

    public string? DeviceStatusString { get; }

    private static string CreateMessage(
        HttpStatusCode statusCode,
        string? deviceStatusCode,
        string? deviceSubStatusCode,
        string? deviceStatusString)
    {
        var details = new List<string>();
        Add("statusCode", deviceStatusCode);
        Add("subStatusCode", deviceSubStatusCode);
        Add("statusString", deviceStatusString);
        return $"ISAPI plan request failed (HTTP {(int)statusCode}"
            + (details.Count == 0 ? string.Empty : "; " + string.Join("; ", details))
            + ").";

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                details.Add($"{name}={value}");
            }
        }
    }
}

public sealed class HikvisionPlanApi(HttpClient client)
{
    private const int MaximumResponseBytes = 1024 * 1024;
    private const string RootPath = "/ISAPI/AccessControl/";

    public async Task<HikvisionWeekPlanCapabilities> GetWeekPlanCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(
            RootPath + "DoorStatusWeekPlanCfg/capabilities?format=json",
            cancellationToken);
        return HikvisionPlanCapabilityParser.ParseWeekPlan(body);
    }

    public async Task<DoorStatusWeekPlanCfg> GetWeekPlanAsync(
        int planNo,
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(Path("DoorStatusWeekPlanCfg", planNo), cancellationToken);
        var value = HikvisionPlanNormalizer.Normalize(
            HikvisionPlanJson.DeserializeWeekPlan(body));
        return value with { PlanNo = NormalizeResourceNumber(value.PlanNo, planNo) };
    }

    public Task PutWeekPlanAsync(
        DoorStatusWeekPlanCfg value,
        CancellationToken cancellationToken) =>
        PutBodyAsync(
            Path("DoorStatusWeekPlanCfg", value.PlanNo),
            HikvisionPlanJson.SerializeWeekPlan(value),
            cancellationToken);

    public async Task<DoorStatusHolidayPlanCfg> GetHolidayPlanAsync(
        int planNo,
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(
            Path("DoorStatusHolidayPlanCfg", planNo),
            cancellationToken);
        var value = HikvisionPlanNormalizer.Normalize(
            HikvisionPlanJson.DeserializeHolidayPlan(body));
        return value with { PlanNo = NormalizeResourceNumber(value.PlanNo, planNo) };
    }

    public Task PutHolidayPlanAsync(
        DoorStatusHolidayPlanCfg value,
        CancellationToken cancellationToken) =>
        PutBodyAsync(
            Path("DoorStatusHolidayPlanCfg", value.PlanNo),
            HikvisionPlanJson.SerializeHolidayPlan(value),
            cancellationToken);

    public async Task<DoorStatusHolidayGroupCfg> GetHolidayGroupAsync(
        int groupNo,
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(
            Path("DoorStatusHolidayGroupCfg", groupNo),
            cancellationToken);
        var value = HikvisionPlanNormalizer.Normalize(
            HikvisionPlanJson.DeserializeHolidayGroup(body));
        return value with { GroupNo = NormalizeResourceNumber(value.GroupNo, groupNo) };
    }

    public Task PutHolidayGroupAsync(
        DoorStatusHolidayGroupCfg value,
        CancellationToken cancellationToken) =>
        PutBodyAsync(
            Path("DoorStatusHolidayGroupCfg", value.GroupNo),
            HikvisionPlanJson.SerializeHolidayGroup(value),
            cancellationToken);

    public async Task<DoorStatusPlanTemplate> GetPlanTemplateAsync(
        int templateNo,
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(
            Path("DoorStatusPlanTemplate", templateNo),
            cancellationToken);
        var value = HikvisionPlanJson.DeserializePlanTemplate(body);
        return value with
        {
            TemplateNo = NormalizeResourceNumber(value.TemplateNo, templateNo)
        };
    }

    public Task PutPlanTemplateAsync(
        DoorStatusPlanTemplate value,
        CancellationToken cancellationToken) =>
        PutBodyAsync(
            Path("DoorStatusPlanTemplate", value.TemplateNo),
            HikvisionPlanJson.SerializePlanTemplate(value),
            cancellationToken);

    public async Task<DoorStatusPlan> GetDoorPlanAsync(
        int doorNo,
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(Path("DoorStatusPlan", doorNo), cancellationToken);
        var value = HikvisionPlanJson.DeserializeDoorPlan(body);
        return value with { DoorNo = NormalizeResourceNumber(value.DoorNo, doorNo) };
    }

    public Task PutDoorPlanAsync(
        DoorStatusPlan value,
        CancellationToken cancellationToken) =>
        PutBodyAsync(
            Path("DoorStatusPlan", value.DoorNo),
            HikvisionPlanJson.SerializeDoorPlan(value.Enable ? value : value with { PlanTemplateNo = 0 }),
            cancellationToken);

    private async Task<string> GetBodyAsync(
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            path,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var body = await ReadResponseBodyAsync(response, cancellationToken);
        ThrowIfFailed(response, body);
        return body;
    }

    private async Task PutBodyAsync(
        string path,
        string body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var responseBody = await ReadResponseBodyAsync(response, cancellationToken);
        ThrowIfFailed(response, responseBody);
    }

    private static async Task<string> ReadResponseBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return await ReadBoundedBodyAsync(response, cancellationToken);
        }

        try
        {
            return await ReadBoundedBodyAsync(response, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static void ThrowIfFailed(HttpResponseMessage response, string body)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var details = ReadSafeResponseStatus(body);
        throw new HikvisionPlanRequestException(
            response.StatusCode,
            details.StatusCode,
            details.SubStatusCode,
            details.StatusString);
    }

    private static SafeResponseStatus ReadSafeResponseStatus(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("ResponseStatus", out var status)
                || status.ValueKind != JsonValueKind.Object)
            {
                return new(null, null, null);
            }

            return new SafeResponseStatus(
                ReadStatus(status, "statusCode"),
                ReadStatus(status, "subStatusCode"),
                ReadStatus(status, "statusString"));
        }
        catch (JsonException)
        {
            return new(null, null, null);
        }
    }

    private static string? ReadStatus(JsonElement status, string propertyName)
    {
        if (!status.TryGetProperty(propertyName, out var property)
            || property.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
        {
            return null;
        }

        var value = property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : property.GetRawText();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sanitized = new string(value
            .Take(128)
            .Select(character => char.IsControl(character) ? '?' : character)
            .ToArray());
        return sanitized;
    }

    private sealed record SafeResponseStatus(
        string? StatusCode,
        string? SubStatusCode,
        string? StatusString);

    private static async Task<string> ReadBoundedBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaximumResponseBytes)
        {
            throw new InvalidDataException("ISAPI plan response exceeds the allowed size.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumResponseBytes)
            {
                throw new InvalidDataException("ISAPI plan response exceeds the allowed size.");
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(
                buffer.GetBuffer(),
                0,
                checked((int)buffer.Length));
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("ISAPI plan response encoding is invalid.");
        }
    }

    private static string Path(string resource, int number)
    {
        if (number < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(number));
        }

        return $"{RootPath}{resource}/{number}?format=json";
    }

    private static int NormalizeResourceNumber(int actual, int requested)
    {
        if (actual == 0)
        {
            return requested;
        }

        if (actual != requested)
        {
            throw new InvalidDataException(
                "ISAPI plan response resource number does not match the request.");
        }

        return actual;
    }
}
