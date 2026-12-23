using System.Net;
using System.Text;
using DsControl.Core.Devices;
using DsControl.Infrastructure.Isapi;
using DsControl.Infrastructure.Isapi.Plans;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Isapi.Plans;

public sealed class HikvisionIsapiPlanGatewayTests
{
    [Fact]
    public async Task Gateway_reads_capabilities_and_week_plan_through_typed_api()
    {
        var handler = new PlanGatewayHandler();
        var gateway = new HikvisionIsapiGateway(new StubHttpClientFactory(handler));
        var cancellationToken = TestContext.Current.CancellationToken;

        var capabilities = await gateway.GetWeekPlanCapabilitiesAsync(
            Endpoint(),
            "test-password",
            cancellationToken);
        var week = await gateway.GetWeekPlanAsync(
            Endpoint(),
            "test-password",
            1,
            cancellationToken);

        capabilities.MaximumSegmentsPerDay.Should().Be(8);
        week.PlanNo.Should().Be(1);
        handler.Requests.Select(request => request.PathAndQuery).Should().Equal(
            "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/capabilities?format=json",
            "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/1?format=json");
    }

    [Fact]
    public async Task Gateway_primes_digest_with_capabilities_before_single_plan_put()
    {
        var handler = new PlanGatewayHandler();
        var gateway = new HikvisionIsapiGateway(new StubHttpClientFactory(handler));
        var cancellationToken = TestContext.Current.CancellationToken;

        await gateway.PutWeekPlanAsync(
            Endpoint(),
            "test-password",
            new DoorStatusWeekPlanCfg(1, [WeekPlanCfg.Disabled("Monday", 1)]),
            cancellationToken);

        handler.Requests.Select(request => (request.Method, request.PathAndQuery)).Should().Equal(
            (HttpMethod.Get,
                "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/capabilities?format=json"),
            (HttpMethod.Put,
                "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/1?format=json"));
        handler.Requests[1].ContentType.Should().Be("application/json; charset=utf-8");
    }

    private static DeviceEndpoint Endpoint() => new(
        Guid.NewGuid(),
        "Test controller",
        new Uri("https://controller.test"),
        "device-user",
        "DsControl.Tests/device",
        1,
        new string('A', 64),
        TimeSpan.FromSeconds(3));

    private sealed class StubHttpClientFactory(HttpMessageHandler handler)
        : IIsapiHttpClientFactory
    {
        public HttpClient Create(DeviceEndpoint endpoint, string password) =>
            new(handler, disposeHandler: false)
            {
                BaseAddress = endpoint.BaseUri,
                Timeout = Timeout.InfiniteTimeSpan
            };
    }

    private sealed class PlanGatewayHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.PathAndQuery,
                request.Content?.Headers.ContentType?.ToString()));
            var path = request.RequestUri.AbsolutePath;
            var body = path.EndsWith("/capabilities", StringComparison.Ordinal)
                ? """
                  {"DoorStatusWeekPlanCfg":{"planNo":{"@min":1,"@max":1},"WeekPlanCfg":{"@maxSize":56,"doorStatus":{"@opt":"remainOpen,remainClosed,normal,invalid"}}}}
                  """
                : path.Contains("DoorStatusWeekPlanCfg/", StringComparison.Ordinal)
                    && request.Method == HttpMethod.Get
                    ? HikvisionPlanJson.SerializeWeekPlan(
                        new DoorStatusWeekPlanCfg(
                            1,
                            [WeekPlanCfg.Disabled("Monday", 1)]))
                    : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string PathAndQuery,
        string? ContentType);
}
