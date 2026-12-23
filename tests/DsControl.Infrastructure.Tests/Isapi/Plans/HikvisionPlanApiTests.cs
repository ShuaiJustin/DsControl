using System.Net;
using System.Text;
using System.Text.Json;
using DsControl.Infrastructure.Isapi.Plans;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Isapi.Plans;

public sealed class HikvisionPlanApiTests
{
    [Fact]
    public async Task Disabled_legacy_snapshot_keeps_original_number_but_writes_zero_to_firmware()
    {
        var saved = HikvisionPlanJson.SerializeDoorPlan(new DoorStatusPlan(1, false, 4));
        var restored = HikvisionPlanJson.DeserializeDoorPlan(saved);
        restored.Enable.Should().BeFalse();
        restored.PlanTemplateNo.Should().Be(4);
        var handler = new RecordingPlanHandler(_ => JsonResponse("{}"));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://controller.test") };

        await new HikvisionPlanApi(client).PutDoorPlanAsync(
            restored with { DoorNo = 1 }, TestContext.Current.CancellationToken);

        handler.Requests.Should().ContainSingle().Which.Body.Should()
            .Be("""{"DoorStatusPlan":{"templateNo":0}}""");
    }

    [Fact]
    public async Task Get_operations_use_exact_json_paths_and_normalize_readback()
    {
        var handler = new RecordingPlanHandler(CreateGetResponse);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://controller.test")
        };
        var api = new HikvisionPlanApi(client);
        var cancellationToken = TestContext.Current.CancellationToken;

        var week = await api.GetWeekPlanAsync(1, cancellationToken);
        var holiday = await api.GetHolidayPlanAsync(2, cancellationToken);
        var group = await api.GetHolidayGroupAsync(3, cancellationToken);
        var template = await api.GetPlanTemplateAsync(4, cancellationToken);
        var door = await api.GetDoorPlanAsync(5, cancellationToken);

        handler.Requests.Select(request => request.PathAndQuery).Should().Equal(
            "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/1?format=json",
            "/ISAPI/AccessControl/DoorStatusHolidayPlanCfg/2?format=json",
            "/ISAPI/AccessControl/DoorStatusHolidayGroupCfg/3?format=json",
            "/ISAPI/AccessControl/DoorStatusPlanTemplate/4?format=json",
            "/ISAPI/AccessControl/DoorStatusPlan/5?format=json");
        week.WeekPlanCfg.Select(slot => (slot.Week, slot.Id)).Should().Equal(
            ("Monday", 1),
            ("Sunday", 2));
        holiday.HolidayPlanCfg.Select(slot => slot.Id).Should().Equal(1, 2);
        group.HolidayPlanNumbers.Should().Equal(1, 2);
        template.TemplateNo.Should().Be(4);
        door.DoorNo.Should().Be(5);
    }

    [Fact]
    public async Task Put_operations_send_typed_json_to_exact_paths()
    {
        var handler = new RecordingPlanHandler(_ => JsonResponse("{}"));
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://controller.test")
        };
        var api = new HikvisionPlanApi(client);
        var cancellationToken = TestContext.Current.CancellationToken;

        await api.PutWeekPlanAsync(
            new DoorStatusWeekPlanCfg(1, [WeekPlanCfg.Disabled("Monday", 1)]),
            cancellationToken);
        await api.PutHolidayPlanAsync(
            new DoorStatusHolidayPlanCfg(
                2,
                true,
                "2026-10-01",
                "2026-10-01",
                [HolidayPlanCfg.Disabled(1)]),
            cancellationToken);
        await api.PutHolidayGroupAsync(
            new DoorStatusHolidayGroupCfg(3, true, "DsControl:test", [2, 1]),
            cancellationToken);
        await api.PutPlanTemplateAsync(
            new DoorStatusPlanTemplate(4, "DsControl:test", 1, 3),
            cancellationToken);
        await api.PutDoorPlanAsync(
            new DoorStatusPlan(5, true, 4),
            cancellationToken);

        handler.Requests.Select(request => request.PathAndQuery).Should().Equal(
            "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/1?format=json",
            "/ISAPI/AccessControl/DoorStatusHolidayPlanCfg/2?format=json",
            "/ISAPI/AccessControl/DoorStatusHolidayGroupCfg/3?format=json",
            "/ISAPI/AccessControl/DoorStatusPlanTemplate/4?format=json",
            "/ISAPI/AccessControl/DoorStatusPlan/5?format=json");
        handler.Requests.Should().OnlyContain(request =>
            request.Method == HttpMethod.Put
            && request.ContentType == "application/json; charset=utf-8");
        handler.Requests.Select(request => RootName(request.Body!)).Should().Equal(
            "DoorStatusWeekPlanCfg",
            "DoorStatusHolidayPlanCfg",
            "DoorStatusHolidayGroupCfg",
            "DoorStatusPlanTemplate",
            "DoorStatusPlan");
    }

    [Fact]
    public async Task Get_uses_requested_identity_when_device_omits_resource_numbers()
    {
        var handler = new RecordingPlanHandler(CreateZeroIdentityResponse);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://controller.test")
        };
        var api = new HikvisionPlanApi(client);
        var cancellationToken = TestContext.Current.CancellationToken;

        var week = await api.GetWeekPlanAsync(1, cancellationToken);
        var holiday = await api.GetHolidayPlanAsync(1, cancellationToken);
        var group = await api.GetHolidayGroupAsync(1, cancellationToken);
        var template = await api.GetPlanTemplateAsync(1, cancellationToken);
        var door = await api.GetDoorPlanAsync(1, cancellationToken);

        week.PlanNo.Should().Be(1);
        holiday.PlanNo.Should().Be(1);
        group.GroupNo.Should().Be(1);
        template.TemplateNo.Should().Be(1);
        door.DoorNo.Should().Be(1);
        door.PlanTemplateNo.Should().Be(0);
    }

    [Fact]
    public async Task Put_failure_preserves_safe_device_status_without_raw_response_data()
    {
        var handler = new RecordingPlanHandler(_ => new HttpResponseMessage(
            HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """
                {"ResponseStatus":{"statusCode":4,"statusString":"Invalid Operation","subStatusCode":"badJsonContent"},"secret":"must-not-leak"}
                """,
                Encoding.UTF8,
                "application/json")
        });
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://controller.test")
        };
        var api = new HikvisionPlanApi(client);

        var act = () => api.PutDoorPlanAsync(
            new DoorStatusPlan(1, true, 1),
            TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowExactlyAsync<HikvisionPlanRequestException>();
        exception.Which.DeviceSubStatusCode.Should().Be("badJsonContent");
        exception.Which.Message.Should().Contain("400");
        exception.Which.Message.Should().Contain("badJsonContent");
        exception.Which.Message.Should().NotContain("must-not-leak");
    }

    [Fact]
    public async Task Put_failure_preserves_http_status_when_error_body_is_oversized()
    {
        var handler = new RecordingPlanHandler(_ => new HttpResponseMessage(
            HttpStatusCode.Forbidden)
        {
            Content = new ByteArrayContent(new byte[(1024 * 1024) + 1])
        });
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://controller.test")
        };
        var api = new HikvisionPlanApi(client);

        var act = () => api.PutDoorPlanAsync(
            new DoorStatusPlan(1, true, 1),
            TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowExactlyAsync<HikvisionPlanRequestException>();
        exception.Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        exception.Which.DeviceStatusCode.Should().BeNull();
        exception.Which.DeviceSubStatusCode.Should().BeNull();
    }

    private static HttpResponseMessage CreateGetResponse(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path switch
        {
            var value when value.Contains("DoorStatusWeekPlanCfg", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeWeekPlan(
                    new DoorStatusWeekPlanCfg(
                        1,
                        [
                            WeekPlanCfg.Disabled("Sunday", 2),
                            WeekPlanCfg.Disabled("Monday", 1)
                        ]))),
            var value when value.Contains("DoorStatusHolidayPlanCfg", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeHolidayPlan(
                    new DoorStatusHolidayPlanCfg(
                        2,
                        true,
                        "2026-10-01",
                        "2026-10-01",
                        [HolidayPlanCfg.Disabled(2), HolidayPlanCfg.Disabled(1)]))),
            var value when value.Contains("DoorStatusHolidayGroupCfg", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeHolidayGroup(
                    new DoorStatusHolidayGroupCfg(3, true, "DsControl:test", [2, 1]))),
            var value when value.Contains("DoorStatusPlanTemplate", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializePlanTemplate(
                    new DoorStatusPlanTemplate(4, "DsControl:test", 1, 3))),
            var value when value.Contains("DoorStatusPlan", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeDoorPlan(
                    new DoorStatusPlan(5, true, 4))),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private static HttpResponseMessage CreateZeroIdentityResponse(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path switch
        {
            var value when value.Contains("DoorStatusWeekPlanCfg", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeWeekPlan(
                    new DoorStatusWeekPlanCfg(0, [WeekPlanCfg.Disabled("Monday", 1)]))),
            var value when value.Contains("DoorStatusHolidayPlanCfg", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeHolidayPlan(
                    new DoorStatusHolidayPlanCfg(
                        0,
                        false,
                        "2026-01-01",
                        "2026-01-01",
                        []))),
            var value when value.Contains("DoorStatusHolidayGroupCfg", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeHolidayGroup(
                    new DoorStatusHolidayGroupCfg(0, false, "", []))),
            var value when value.Contains("DoorStatusPlanTemplate", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializePlanTemplate(
                    new DoorStatusPlanTemplate(0, "", 1, 1))),
            var value when value.Contains("DoorStatusPlan", StringComparison.Ordinal) =>
                JsonResponse(HikvisionPlanJson.SerializeDoorPlan(
                    new DoorStatusPlan(0, false, 0))),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private static HttpResponseMessage JsonResponse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static string RootName(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().Single().Name;
    }

    private sealed class RecordingPlanHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.PathAndQuery,
                request.Content?.Headers.ContentType?.ToString(),
                body));
            return responseFactory(request);
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string PathAndQuery,
        string? ContentType,
        string? Body);
}
