using System.Net;
using System.Xml.Linq;
using DsControl.Core.Devices;
using DsControl.FakeDevice;
using DsControl.Infrastructure.Isapi;
using DsControl.TestSupport.Time;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Isapi;

public sealed class HikvisionIsapiGatewayTests
{
    private static readonly DateTimeOffset ObservedAt =
        new(2026, 7, 15, 10, 15, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_does_not_put_an_expired_command_even_when_capability_read_crosses_deadline(bool alreadyExpired)
    {
        var time = new FakeTimeProvider(ObservedAt);
        var handler = new UnavailableRejectionBodyHandler(() => time.Advance(TimeSpan.FromSeconds(3)));
        var gateway = new HikvisionIsapiGateway(new StubHttpClientFactory(handler), time);
        var endpoint = new DeviceEndpoint(Guid.NewGuid(), "Deadline test", new Uri("https://controller.test"),
            "device-user", "DsControl.Tests/Deadline", 1, new string('A', 64), TimeSpan.FromSeconds(3));

        var result = await gateway.ExecuteAsync(endpoint, "test-password", DoorCommand.Close,
            TestContext.Current.CancellationToken, alreadyExpired ? ObservedAt : ObservedAt.AddSeconds(2));

        result.Accepted.Should().BeFalse();
        result.DeviceError.Should().Be(DoorControlSafeErrors.CommandExpired);
        handler.PutRequestCount.Should().Be(0);
    }

    [Fact]
    public async Task ObserveCertificate_returns_leaf_fingerprint_without_sending_http_or_credentials()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var endpoint = CreateEndpoint(host);
        var gateway = CreateGateway();

        var fingerprint = await gateway.ObserveCertificateSha256Async(
            endpoint,
            TestContext.Current.CancellationToken);

        fingerprint.Should().Be(host.FingerprintSha256);
        host.State.TotalRequestCount.Should().Be(0);
        host.State.AuthenticatedRequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Probe_reads_identity_capabilities_and_exact_commands_through_https_digest()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var (identity, capabilities) = await gateway.ProbeAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);

        identity.Should().Be(new DeviceIdentity("DS-K1T341BMW", "V3.7.20", 1));
        capabilities.RemoteDoorControl.Should().BeTrue();
        capabilities.DeviceSchedules.Should().BeTrue();
        capabilities.Commands.Should().BeEquivalentTo(
            "open",
            "close",
            "alwaysOpen",
            "alwaysClose");
        host.State.AuthenticatedRequestCount.Should().Be(3);
        host.State.TotalRequestCount.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task Probe_authenticates_utf8_digest_with_non_ascii_password()
    {
        const string password = "p\u00e4ss-\u5bc6\u7801-\ud83d\udd10";
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.ChallengeWithUtf8Digest = true;
        host.State.ExpectedPassword = password;
        var gateway = CreateGateway();

        var (identity, capabilities) = await gateway.ProbeAsync(
            CreateEndpoint(host),
            password,
            TestContext.Current.CancellationToken);

        identity.Model.Should().Be("DS-K1T341BMW");
        capabilities.RemoteDoorControl.Should().BeTrue();
        host.State.AuthenticatedRequestCount.Should().Be(3);
        host.State.PutRequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(
        DoorCommand.Open,
        "open",
        DoorMode.Normal,
        LockState.Unlocked,
        MagneticState.Open)]
    [InlineData(
        DoorCommand.Close,
        "close",
        DoorMode.Normal,
        LockState.Locked,
        MagneticState.Closed)]
    [InlineData(
        DoorCommand.AlwaysOpen,
        "alwaysOpen",
        DoorMode.RemainOpen,
        LockState.Unlocked,
        MagneticState.Closed)]
    [InlineData(
        DoorCommand.AlwaysClosed,
        "alwaysClose",
        DoorMode.RemainClosed,
        LockState.Locked,
        MagneticState.Closed)]
    public async Task Execute_sends_exact_xml_and_returns_conclusive_follow_up_status(
        DoorCommand command,
        string expectedValue,
        DoorMode expectedMode,
        LockState expectedLock,
        MagneticState expectedMagnetic)
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            command,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeTrue();
        result.DeviceError.Should().BeNull();
        result.Status.Should().NotBeNull();
        result.Status!.Mode.Should().Be(expectedMode);
        result.Status.Lock.Should().Be(expectedLock);
        result.Status.Magnetic.Should().Be(expectedMagnetic);
        result.Status.ObservedAt.Should().Be(ObservedAt);
        result.Status.IsConclusive.Should().BeTrue();
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
        host.State.CommandRecords.Should().ContainSingle();
        var record = host.State.CommandRecords.Single();
        record.Path.Should().Be("/ISAPI/AccessControl/RemoteControl/door/1");
        record.Command.Should().Be(expectedValue);
        record.ContentType.Should().Be("application/xml; charset=utf-8");
        var document = XDocument.Parse(record.Body);
        document.Descendants("cmd").Should().ContainSingle().Which.Value.Should().Be(expectedValue);
    }

    [Fact]
    public async Task GetDoorStatus_returns_observation_at_injected_time_without_claiming_confirmation()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var status = await gateway.GetDoorStatusAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);

        status.ObservedAt.Should().Be(ObservedAt);
        status.Lock.Should().Be(LockState.Locked);
        status.Magnetic.Should().Be(MagneticState.Closed);
        status.IsConclusive.Should().BeFalse();
    }

    [Fact]
    public async Task Probe_honors_caller_cancellation_during_an_authenticated_request()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Timeout,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();
        using var cancellation = new CancellationTokenSource();

        var operation = gateway.ProbeAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromSeconds(10)),
            FakeDeviceState.Password,
            cancellation.Token);
        await host.State.WaitForAuthenticatedRequestAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        var act = async () => await operation;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Probe_enforces_one_endpoint_timeout()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Timeout,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var act = () => gateway.ProbeAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromMilliseconds(250)),
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task Wrong_digest_password_fails_safely_without_echoing_the_secret()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        const string wrongPassword = "wrong-password-private";
        var gateway = CreateGateway();

        var act = () => gateway.ProbeAsync(
            CreateEndpoint(host),
            wrongPassword,
            TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<HttpRequestException>();
        exception.Which.Message.Should().Contain("authentication", Exactly.Once());
        exception.Which.ToString().Should().NotContain(wrongPassword);
        exception.Which.ToString().Should().NotContain(FakeDeviceState.Password);
        host.State.AuthenticatedRequestCount.Should().Be(0);
        host.State.TotalRequestCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Basic_only_challenge_receives_no_authorization_or_password()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.ChallengeWithBasic = true;
        var gateway = CreateGateway();

        var act = () => gateway.ProbeAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<HttpRequestException>();
        exception.Which.Message.Should().Contain("authentication");
        exception.Which.ToString().Should().NotContain(FakeDeviceState.Password);
        host.State.TotalRequestCount.Should().Be(1);
        host.State.AuthenticatedRequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Probe_parses_bounded_structured_get_rejection_without_echoing_raw_data()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Rejection,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var act = () => gateway.ProbeAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<HttpRequestException>();
        exception.Which.Message.Should().Contain("statusCode=4");
        exception.Which.Message.Should().Contain("statusString=Invalid Operation");
        exception.Which.Message.Should().Contain("subStatusCode=deviceBusy");
        exception.Which.Message.Should().NotContain("raw-header-secret");
        exception.Which.Message.Length.Should().BeLessThanOrEqualTo(512);
        exception.Which.InnerException.Should().BeNull();
        host.State.PutRequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Changed_certificate_blocks_all_operational_calls_before_any_http_request()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var endpoint = CreateEndpoint(host) with
        {
            TrustedCertificateSha256 = DifferentFingerprint(host.FingerprintSha256)
        };
        var gateway = CreateGateway();

        var probe = () => gateway.ProbeAsync(
            endpoint,
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);
        var getStatus = () => gateway.GetDoorStatusAsync(
            endpoint,
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);
        var execute = () => gateway.ExecuteAsync(
            endpoint,
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        await probe.Should().ThrowAsync<HttpRequestException>();
        await getStatus.Should().ThrowAsync<HttpRequestException>();
        await execute.Should().ThrowAsync<HttpRequestException>();
        host.State.TotalRequestCount.Should().Be(0);
        host.State.AuthenticatedRequestCount.Should().Be(0);
        host.State.PutRequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Execute_returns_bounded_structured_rejection_without_retrying_put()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Rejection,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeFalse();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Contain("statusCode=4");
        result.DeviceError.Should().Contain("subStatusCode=deviceBusy");
        result.DeviceError.Should().NotContain("raw-header-secret");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        result.DeviceError!.Length.Should().BeLessThanOrEqualTo(512);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_rejection_when_response_details_time_out_without_retrying_put()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Rejection,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.DelayRejectionBody = true;
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromSeconds(2)),
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeFalse();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be(
            "Device rejected the request; response details timed out.");
        result.DeviceError.Should().NotContain("raw-header-secret");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_rejection_when_response_details_become_unavailable()
    {
        var handler = new UnavailableRejectionBodyHandler();
        var gateway = new HikvisionIsapiGateway(
            new StubHttpClientFactory(handler),
            new FakeTimeProvider(ObservedAt));
        var endpoint = new DeviceEndpoint(
            Guid.NewGuid(),
            "Deterministic rejection",
            new Uri("https://controller.test"),
            "device-user",
            "DsControl.Tests/UnavailableBody",
            1,
            new string('A', 64),
            TimeSpan.FromSeconds(3));

        var result = await gateway.ExecuteAsync(
            endpoint,
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeFalse();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be(
            "Device rejected the request; response details were unavailable.");
        result.DeviceError.Should().NotContain("raw-header-secret");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        handler.PutRequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_propagates_caller_cancellation_while_reading_rejection_details()
    {
        using var cancellation = new CancellationTokenSource();
        // Server-side headers do not prove SendAsync has returned on the client.
        using var handler = new UnavailableRejectionBodyHandler(onRead: cancellation.Cancel);
        var gateway = new HikvisionIsapiGateway(new StubHttpClientFactory(handler), new FakeTimeProvider(ObservedAt));
        var endpoint = new DeviceEndpoint(Guid.NewGuid(), "Test device", new Uri("https://controller.test"), "device-user",
            "DsControl.Tests/CancelledBody", 1, new string('A', 64), TimeSpan.FromSeconds(10));

        var act = () => gateway.ExecuteAsync(endpoint, FakeDeviceState.Password, DoorCommand.Open, cancellation.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.PutRequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_rejection_when_response_details_are_invalid()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Rejection,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.MalformedRejectionBody = true;
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeFalse();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be(
            "Device rejected the request; response details were invalid.");
        result.DeviceError.Should().NotContain("raw-rejection-secret");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_returns_unknown_when_connection_drops_after_dispatch()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.AbortPutAfterDispatch = true;
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command dispatch outcome is unknown.");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
        host.State.CommandRecords.Should().ContainSingle();
    }

    [Fact]
    public async Task Execute_returns_unknown_when_endpoint_times_out_after_dispatch()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.DelayPutResponseAfterDispatch = true;
        var gateway = CreateGateway();

        var operation = gateway.ExecuteAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromSeconds(2)),
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);
        await host.State.WaitForPutDispatchAsync(TestContext.Current.CancellationToken);
        var result = await operation;

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command dispatch outcome is unknown.");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_returns_unknown_when_caller_cancels_after_dispatch()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.DelayPutResponseAfterDispatch = true;
        var gateway = CreateGateway();
        using var cancellation = new CancellationTokenSource();

        var operation = gateway.ExecuteAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromSeconds(10)),
            FakeDeviceState.Password,
            DoorCommand.Open,
            cancellation.Token);
        await host.State.WaitForPutDispatchAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        var result = await operation;

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command dispatch outcome is unknown.");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_propagates_caller_cancellation_before_dispatch()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var act = () => gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.Open,
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        host.State.TotalRequestCount.Should().Be(0);
        host.State.PutRequestCount.Should().Be(0);
        host.State.PutAttemptCount.Should().Be(0);
    }

    [Fact]
    public async Task Execute_preserves_acceptance_when_follow_up_status_is_malformed()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.MalformedResponse,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.Close,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command accepted; follow-up status was invalid.");
        host.State.PutRequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_acceptance_but_not_confirmation_for_inconclusive_status()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.InconclusiveStatus,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.AlwaysClosed,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeTrue();
        result.Status.Should().NotBeNull();
        result.Status!.IsConclusive.Should().BeFalse();
        result.DeviceError.Should().Be("Command accepted but status was not conclusive.");
        host.State.PutRequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_acceptance_when_follow_up_status_times_out_without_retrying_put()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Timeout,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromMilliseconds(350)),
            FakeDeviceState.Password,
            DoorCommand.AlwaysOpen,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command accepted; follow-up status timed out.");
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_acceptance_when_caller_cancels_follow_up_status()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Timeout,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();
        using var cancellation = new CancellationTokenSource();

        var operation = gateway.ExecuteAsync(
            CreateEndpoint(host, timeout: TimeSpan.FromSeconds(10)),
            FakeDeviceState.Password,
            DoorCommand.Open,
            cancellation.Token);
        await host.State.WaitForWorkStatusRequestAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        var result = await operation;

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command accepted; follow-up status was canceled.");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_preserves_acceptance_when_follow_up_status_body_aborts()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        host.State.AbortStatusBodyAfterHeaders = true;
        var gateway = CreateGateway();

        var result = await gateway.ExecuteAsync(
            CreateEndpoint(host),
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);

        result.Accepted.Should().BeTrue();
        result.Status.Should().BeNull();
        result.DeviceError.Should().Be("Command accepted; follow-up status was unavailable.");
        result.DeviceError.Should().NotContain(FakeDeviceState.Password);
        host.State.PutRequestCount.Should().Be(1);
        host.State.PutAttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task Invalid_operational_inputs_fail_before_any_request()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        AssertLoopback(host.BaseUri);
        var gateway = CreateGateway();
        var valid = CreateEndpoint(host);

        var insecure = () => gateway.GetDoorStatusAsync(
            valid with { BaseUri = new Uri($"http://127.0.0.1:{host.BaseUri.Port}") },
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);
        var invalidDoor = () => gateway.ExecuteAsync(
            valid with { DoorNumber = 0 },
            FakeDeviceState.Password,
            DoorCommand.Open,
            TestContext.Current.CancellationToken);
        var invalidTimeout = () => gateway.ProbeAsync(
            valid with { Timeout = TimeSpan.Zero },
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);
        var invalidPin = () => gateway.ProbeAsync(
            valid with { TrustedCertificateSha256 = "not-a-fingerprint" },
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);
        var invalidUsername = () => gateway.ProbeAsync(
            valid with { Username = "invalid\r\nusername" },
            FakeDeviceState.Password,
            TestContext.Current.CancellationToken);
        var unknownCommand = () => gateway.ExecuteAsync(
            valid,
            FakeDeviceState.Password,
            DoorCommand.Unknown,
            TestContext.Current.CancellationToken);

        await insecure.Should().ThrowAsync<ArgumentException>();
        await invalidDoor.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await invalidTimeout.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await invalidPin.Should().ThrowAsync<InvalidOperationException>();
        await invalidUsername.Should().ThrowAsync<ArgumentException>();
        await unknownCommand.Should().ThrowAsync<ArgumentOutOfRangeException>();
        host.State.TotalRequestCount.Should().Be(0);
    }

    private static HikvisionIsapiGateway CreateGateway() =>
        new(new IsapiHttpClientFactory(), new FakeTimeProvider(ObservedAt));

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

    private sealed class UnavailableRejectionBodyHandler(Action? onGet = null, Action? onRead = null) : HttpMessageHandler
    {
        private int _putRequestCount;

        public int PutRequestCount => Volatile.Read(ref _putRequestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Method == HttpMethod.Get)
            {
                onGet?.Invoke();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(
                        "<RemoteControlDoor><cmd opt=\"open,close,alwaysOpen,alwaysClose\" /></RemoteControlDoor>")
                });
            }

            Interlocked.Increment(ref _putRequestCount);
            var content = new StreamContent(new UnavailableReadStream(onRead));
            content.Headers.ContentLength = 2;
            return Task.FromResult(new HttpResponseMessage(
                HttpStatusCode.ServiceUnavailable)
            {
                RequestMessage = request,
                Content = content
            });
        }
    }

    private sealed class UnavailableReadStream(Action? onRead) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Synthetic response body failure.");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            onRead?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromException<int>(new IOException("Synthetic response body failure."));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private static DeviceEndpoint CreateEndpoint(
        FakeDeviceHost host,
        TimeSpan? timeout = null) =>
        new(
            Guid.NewGuid(),
            "Loopback fake device",
            host.BaseUri,
            FakeDeviceState.Username,
            "DsControl.Tests/FakeDevice",
            1,
            host.FingerprintSha256,
            timeout ?? TimeSpan.FromSeconds(3));

    private static void AssertLoopback(Uri uri)
    {
        uri.IsLoopback.Should().BeTrue(
            $"all ISAPI integration tests must remain on loopback, but received {uri.Host}");
        IPAddress.TryParse(uri.Host, out var address).Should().BeTrue();
        address.Should().Be(IPAddress.Loopback);
    }

    private static string DifferentFingerprint(string fingerprint)
    {
        var replacement = fingerprint[0] == 'A' ? 'B' : 'A';
        return replacement + fingerprint[1..];
    }
}
