using DsControl.Core.Auditing;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Time;
using FluentAssertions;

namespace DsControl.Core.Tests.Devices;

public sealed class DoorControlServiceTests
{
    private const string TestPassword = "test-password-not-a-real-secret";
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Audit_health_tracker_never_ignores_a_later_low_sequence_failure()
    {
        var health = new AuditHealthTracker();

        health.RecordSuccess(sequence: 3);
        health.RecordFailure(sequence: 2);

        health.IsHealthy.Should().BeFalse();
        health.RecordSuccess(sequence: 1);
        health.IsHealthy.Should().BeFalse();
        health.RecordSuccess(sequence: 4);
        health.IsHealthy.Should().BeTrue();
    }

    [Theory]
    [InlineData(DoorCommand.AlwaysOpen)]
    [InlineData(DoorCommand.AlwaysClosed)]
    public async Task Persistent_commands_without_confirmation_are_rejected_before_lock_or_dependencies(
        DoorCommand command)
    {
        var fixture = CreateFixture();
        var held = fixture.Gateway.EnqueueExecuteLatch();
        var first = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        await held.WaitUntilEnteredAsync();
        var findCountBefore = fixture.Store.FindCount;

        var result = await fixture.Service.ExecuteAsync(
            Request(command, confirmed: false),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.SafeError.Should().StartWith(DoorControlSafeErrors.ConfirmationRequired);
        fixture.Store.FindCount.Should().Be(findCountBefore);
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.AppendCount.Should().Be(1);
        fixture.Audit.Entries.Should().ContainSingle().Which.DoorNumber.Should().Be(1);
        held.Release();
        await first;
    }

    [Theory]
    [InlineData(DoorCommand.Open)]
    [InlineData(DoorCommand.Close)]
    public async Task Momentary_commands_do_not_require_confirmation(DoorCommand command)
    {
        var fixture = CreateFixture();

        var result = await fixture.Service.ExecuteAsync(
            Request(command, confirmed: false),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Succeeded);
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Gateway.ExecuteCalls.Should().ContainSingle().Which.DoorNumber.Should().Be(1);
        fixture.Audit.Entries.Should().ContainSingle().Which.DoorNumber.Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Invalid_door_number_is_rejected_before_confirmation_or_dependencies(
        int doorNumber)
    {
        var fixture = CreateFixture();

        var result = await fixture.Service.ExecuteAsync(
            Request(
                DoorCommand.AlwaysOpen,
                doorNumber: doorNumber,
                confirmed: false),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.SafeError.Should().StartWith(DoorControlSafeErrors.InvalidRequest);
        fixture.Store.FindCount.Should().Be(0);
        fixture.Credentials.ReadCount.Should().Be(0);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.Audit.Entries.Should().ContainSingle()
            .Which.DoorNumber.Should().Be(doorNumber);
    }

    [Fact]
    public async Task Door_number_mismatch_is_rejected_before_credential_or_gateway()
    {
        var fixture = CreateFixture();

        var result = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open, doorNumber: 2),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.SafeError.Should().StartWith(DoorControlSafeErrors.InvalidRequest);
        fixture.Credentials.ReadCount.Should().Be(0);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.Audit.Entries.Should().ContainSingle().Which.DoorNumber.Should().Be(2);
    }

    public static TheoryData<GatewayCommandResult, CommandOutcome> GatewayResults => new()
    {
        {
            new GatewayCommandResult(false, ConclusiveStatus(), "arbitrary device response"),
            CommandOutcome.Failed
        },
        { new GatewayCommandResult(true, ConclusiveStatus(), null), CommandOutcome.Succeeded },
        { new GatewayCommandResult(true, null, null), CommandOutcome.AcceptedUnconfirmed },
        { new GatewayCommandResult(true, InconclusiveStatus(), null), CommandOutcome.AcceptedUnconfirmed },
        {
            new GatewayCommandResult(
                true,
                null,
                "Command dispatch outcome is unknown."),
            CommandOutcome.AcceptedUnconfirmed
        },
    };

    [Theory]
    [MemberData(nameof(GatewayResults))]
    public async Task Maps_gateway_result_without_retry(
        GatewayCommandResult gatewayResult,
        CommandOutcome expected)
    {
        var fixture = CreateFixture();
        fixture.Gateway.ExecuteHandler = (_, _, _, _) => Task.FromResult(gatewayResult);

        var result = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(expected);
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.AppendCount.Should().Be(1);
        fixture.Audit.Entries.Should().ContainSingle().Which.DoorNumber.Should().Be(1);
    }

    [Fact]
    public async Task Successful_command_preserves_outcome_when_audit_fails()
    {
        var fixture = CreateFixture();
        const string rawFailure = "audit exception containing secret material";
        fixture.Audit.AppendException = new InvalidOperationException(rawFailure);

        var result = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Succeeded);
        result.AuditDisposition.Should().Be(AuditDisposition.Failed);
        result.ToString().Should().NotContain(rawFailure);
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.AppendCount.Should().Be(1);
        fixture.Audit.AppendCanBeCanceledStates.Should().ContainSingle().Which.Should().BeTrue();
        fixture.Audit.AppendCancellationStates.Should().ContainSingle().Which.Should().BeFalse();
    }

    [Fact]
    public async Task Accepted_unconfirmed_command_preserves_outcome_when_audit_fails()
    {
        var fixture = CreateFixture();
        fixture.Gateway.ExecuteHandler = (_, _, _, _) => Task.FromResult(
            new GatewayCommandResult(true, null, "untrusted device text"));
        fixture.Audit.AppendException = new InvalidOperationException("audit failed");

        var result = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.AcceptedUnconfirmed);
        result.AuditDisposition.Should().Be(AuditDisposition.Failed);
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.AppendCount.Should().Be(1);
    }

    [Fact]
    public async Task Audit_failure_blocks_one_request_until_successful_audit_recovers_health()
    {
        var fixture = CreateFixture();
        fixture.Audit.AppendException = new InvalidOperationException("audit failed");
        var first = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        fixture.Audit.AppendException = null;

        var blocked = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);
        var recovered = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);

        first.Outcome.Should().Be(CommandOutcome.Succeeded);
        first.AuditDisposition.Should().Be(AuditDisposition.Failed);
        blocked.Outcome.Should().Be(CommandOutcome.Failed);
        blocked.SafeError.Should().StartWith(DoorControlSafeErrors.AuditUnavailable);
        blocked.AuditDisposition.Should().Be(AuditDisposition.Recorded);
        recovered.Outcome.Should().Be(CommandOutcome.Succeeded);
        recovered.AuditDisposition.Should().Be(AuditDisposition.Recorded);
        fixture.Gateway.ExecuteCount.Should().Be(2);
        fixture.Audit.AppendCount.Should().Be(3);
    }

    [Fact]
    public async Task Cancellation_audit_failure_updates_health_without_replaying_gateway()
    {
        var fixture = CreateFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Gateway.ExecuteHandler = async (_, _, _, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };
        fixture.Audit.AppendException = new InvalidOperationException("audit failed");
        using var cancellation = new CancellationTokenSource();
        var command = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        cancellation.Cancel();
        await FluentActions.Awaiting(() => command).Should().ThrowAsync<OperationCanceledException>();
        fixture.Audit.AppendException = null;
        var blocked = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);

        blocked.Outcome.Should().Be(CommandOutcome.Failed);
        blocked.SafeError.Should().StartWith(DoorControlSafeErrors.AuditUnavailable);
        blocked.AuditDisposition.Should().Be(AuditDisposition.Recorded);
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.AppendCount.Should().Be(2);
    }

    [Fact]
    public async Task Same_device_lock_is_held_until_audit_append_completes()
    {
        var fixture = CreateFixture();
        var auditLatch = fixture.Audit.EnqueueAppendLatch();
        var first = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        await auditLatch.WaitUntilEnteredAsync(TestContext.Current.CancellationToken);

        var second = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);
        try
        {
            await Task.Yield();
            fixture.Gateway.ExecuteCount.Should().Be(1);
            second.IsCompleted.Should().BeFalse();
        }
        finally
        {
            auditLatch.Release();
        }

        var results = await Task.WhenAll(first, second);
        results.Should().OnlyContain(result =>
            result.AuditDisposition == AuditDisposition.Recorded);
        fixture.Gateway.ExecuteCalls.Select(call => call.Command)
            .Should().ContainInOrder(DoorCommand.Open, DoorCommand.Close);
        fixture.Audit.Entries.Select(entry => entry.Action)
            .Should().ContainInOrder(nameof(DoorCommand.Open), nameof(DoorCommand.Close));
    }

    [Fact]
    public async Task Audit_append_timeout_is_bounded_and_marks_disposition_failed()
    {
        var fixture = CreateFixture();
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(20));
        var auditLatch = fixture.Audit.EnqueueAppendLatch();
        try
        {
            var result = await fixture.Service.ExecuteAsync(
                    Request(DoorCommand.Open),
                    TestContext.Current.CancellationToken)
                .WaitAsync(TestContext.Current.CancellationToken);

            result.Outcome.Should().Be(CommandOutcome.Succeeded);
            result.AuditDisposition.Should().Be(AuditDisposition.Failed);
            fixture.Gateway.ExecuteCount.Should().Be(1);
            fixture.Audit.AppendCanBeCanceledStates.Should().ContainSingle().Which.Should().BeTrue();
        }
        finally
        {
            auditLatch.Release();
        }
    }

    [Fact]
    public async Task Noncooperative_audit_timeout_keeps_admission_closed_until_sink_finishes()
    {
        var fixture = CreateFixture();
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(30));
        var auditLatch = fixture.Audit.EnqueueAppendLatch(honorCancellation: false);
        var first = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        await auditLatch.WaitUntilEnteredAsync(TestContext.Current.CancellationToken);

        DoorControlResult firstResult;
        try
        {
            firstResult = await first.WaitAsync(
                TimeSpan.FromMilliseconds(250),
                TestContext.Current.CancellationToken);

            var admissionTimedOut = await fixture.Service.ExecuteAsync(
                    Request(DoorCommand.Close),
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);

            firstResult.Outcome.Should().Be(CommandOutcome.Succeeded);
            firstResult.AuditDisposition.Should().Be(AuditDisposition.Failed);
            admissionTimedOut.Outcome.Should().Be(CommandOutcome.Failed);
            admissionTimedOut.SafeError.Should().StartWith(
                DoorControlSafeErrors.AuditUnavailable);
            admissionTimedOut.AuditDisposition.Should().Be(AuditDisposition.Failed);
            fixture.Gateway.ExecuteCount.Should().Be(1);
            fixture.Audit.AppendCount.Should().Be(1);
        }
        finally
        {
            auditLatch.Release();
        }

        await auditLatch.WaitUntilCompletedAsync(TestContext.Current.CancellationToken);
        var recoveryAudit = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);
        var recovered = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);

        firstResult.AuditDisposition.Should().Be(AuditDisposition.Failed);
        recoveryAudit.Outcome.Should().Be(CommandOutcome.Failed);
        recoveryAudit.SafeError.Should().StartWith(DoorControlSafeErrors.AuditUnavailable);
        recoveryAudit.AuditDisposition.Should().Be(AuditDisposition.Recorded);
        recovered.Outcome.Should().Be(CommandOutcome.Succeeded);
        recovered.AuditDisposition.Should().Be(AuditDisposition.Recorded);
        fixture.Gateway.ExecuteCount.Should().Be(2);
        fixture.Audit.AppendCount.Should().Be(3);
    }

    [Fact]
    public async Task Commands_for_same_device_are_serialized()
    {
        var fixture = CreateFixture();
        var held = fixture.Gateway.EnqueueExecuteLatch();
        var first = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        await held.WaitUntilEnteredAsync();

        var second = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close),
            TestContext.Current.CancellationToken);
        await Task.Yield();

        fixture.Gateway.ExecuteCount.Should().Be(1);
        second.IsCompleted.Should().BeFalse();
        held.Release();
        await Task.WhenAll(first, second);
        fixture.Gateway.ExecuteCount.Should().Be(2);
    }

    [Fact]
    public async Task Door_control_waits_for_shared_device_operation_lock()
    {
        var fixture = CreateFixture();
        var operationLock = new DeviceOperationLock();
        fixture.RebuildService(operationLock: operationLock);
        var held = await operationLock.AcquireAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        var command = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        try
        {
            await Task.Yield();
            fixture.Gateway.ExecuteCount.Should().Be(0);
            command.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await held.DisposeAsync();
        }

        (await command).Outcome.Should().Be(CommandOutcome.Succeeded);
        fixture.Gateway.ExecuteCount.Should().Be(1);
    }

    [Fact]
    public async Task Scheduled_command_uses_local_source_and_shares_the_manual_device_lock()
    {
        var fixture = CreateFixture();
        var held = fixture.Gateway.EnqueueExecuteLatch();
        var manual = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        await held.WaitUntilEnteredAsync();
        var scheduledExecutor = new ScheduledDoorExecutor(fixture.Service);

        var scheduled = scheduledExecutor.ExecuteAsync(
            Guid.NewGuid(),
            fixture.DeviceId,
            1,
            DoorCommand.AlwaysOpen,
            TestContext.Current.CancellationToken);
        await Task.Yield();

        fixture.Gateway.ExecuteCount.Should().Be(1);
        scheduled.IsCompleted.Should().BeFalse();
        held.Release();
        (await manual).Outcome.Should().Be(CommandOutcome.Succeeded);
        (await scheduled).Succeeded.Should().BeTrue();
        fixture.Audit.Entries.Select(entry => entry.Source)
            .Should().ContainInOrder("manual", "local-schedule");
    }

    [Fact]
    public async Task Scheduled_command_expiring_while_waiting_for_device_lock_is_not_dispatched()
    {
        var fixture = CreateFixture();
        var time = new FakeTimeProvider(Now);
        var operationLock = new DeviceOperationLock();
        fixture.RebuildService(time, operationLock: operationLock);
        var held = await operationLock.AcquireAsync(fixture.DeviceId, TestContext.Current.CancellationToken);
        var scheduled = new ScheduledDoorExecutor(fixture.Service).ExecuteAsync(Guid.NewGuid(),
            fixture.DeviceId, 1, DoorCommand.AlwaysOpen, TestContext.Current.CancellationToken,
            time.GetUtcNow().AddSeconds(1));
        try
        {
            scheduled.IsCompleted.Should().BeFalse();
            time.Advance(TimeSpan.FromSeconds(2));
        }
        finally { await held.DisposeAsync(); }

        var result = await scheduled;
        result.Succeeded.Should().BeFalse();
        result.SafeError.Should().Be(DoorControlSafeErrors.CommandExpired);
        fixture.Gateway.ExecuteCount.Should().Be(0);
    }

    [Fact]
    public async Task Unknown_audit_source_is_rejected_before_dependencies_and_is_not_persisted()
    {
        var fixture = CreateFixture();

        var result = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open, source: "untrusted-source"),
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.SafeError.Should().StartWith(DoorControlSafeErrors.InvalidRequest);
        fixture.Store.FindCount.Should().Be(0);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.Audit.Entries.Should().ContainSingle()
            .Which.Source.Should().Be("system");
    }

    [Fact]
    public async Task Commands_for_different_devices_do_not_block_each_other()
    {
        var fixture = CreateFixture();
        var other = CreateDevice(Guid.NewGuid());
        fixture.Store.Seed(other);
        fixture.Credentials.Seed(other.CredentialTarget, TestPassword);
        var held = fixture.Gateway.EnqueueExecuteLatch();
        var first = fixture.Service.ExecuteAsync(
            Request(DoorCommand.Open),
            TestContext.Current.CancellationToken);
        await held.WaitUntilEnteredAsync();

        var second = await fixture.Service.ExecuteAsync(
            Request(DoorCommand.Close, deviceId: other.Id),
            TestContext.Current.CancellationToken);

        second.Outcome.Should().Be(CommandOutcome.Succeeded);
        fixture.Gateway.ExecuteCount.Should().Be(2);
        held.Release();
        await first;
    }

    public static TheoryData<string> AuditedFailures => new()
    {
        "confirmation",
        "missing-device",
        "missing-credential",
        "gateway-rejected",
        "gateway-exception",
        "accepted-unconfirmed",
    };

    [Theory]
    [MemberData(nameof(AuditedFailures))]
    public async Task Every_control_attempt_appends_exactly_one_sanitized_correlated_audit(
        string scenario)
    {
        var fixture = CreateFixture();
        var correlationId = Guid.NewGuid();
        var request = Request(DoorCommand.Open, correlationId: correlationId);
        const string rawFailure = "raw exception with Authorization header and secret material";

        switch (scenario)
        {
            case "confirmation":
                request = Request(
                    DoorCommand.AlwaysOpen,
                    confirmed: false,
                    correlationId: correlationId);
                break;
            case "missing-device":
                request = Request(
                    DoorCommand.Open,
                    doorNumber: 7,
                    deviceId: Guid.NewGuid(),
                    correlationId: correlationId);
                break;
            case "missing-credential":
                fixture.Credentials = new DeviceCredentialStoreDouble();
                fixture.RebuildService();
                break;
            case "gateway-rejected":
                fixture.Gateway.ExecuteHandler = (_, _, _, _) => Task.FromResult(
                    new GatewayCommandResult(false, null, rawFailure));
                break;
            case "gateway-exception":
                fixture.Gateway.ExecuteHandler = (_, _, _, _) =>
                    throw new InvalidOperationException(rawFailure);
                break;
            case "accepted-unconfirmed":
                fixture.Gateway.ExecuteHandler = (_, _, _, _) => Task.FromResult(
                    new GatewayCommandResult(true, null, rawFailure));
                break;
        }

        var result = await fixture.Service.ExecuteAsync(
            request,
            TestContext.Current.CancellationToken);

        fixture.Audit.AppendCount.Should().Be(1);
        var audit = fixture.Audit.Entries.Should().ContainSingle().Subject;
        audit.CorrelationId.Should().Be(correlationId);
        audit.DoorNumber.Should().Be(request.DoorNumber);
        audit.SafeError.Should().Contain(correlationId.ToString("D"));
        audit.ToString().Should().NotContain(TestPassword);
        audit.ToString().Should().NotContain(rawFailure);
        result.SafeError.Should().NotContain(TestPassword);
        result.SafeError.Should().NotContain(rawFailure);
    }

    [Fact]
    public async Task Cancellation_during_gateway_call_is_not_retried_and_is_audited_without_canceled_token()
    {
        var fixture = CreateFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Gateway.ExecuteHandler = async (_, _, _, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };
        using var cancellation = new CancellationTokenSource();
        var correlationId = Guid.NewGuid();
        var request = Request(DoorCommand.Open, correlationId: correlationId);
        var command = fixture.Service.ExecuteAsync(
            request,
            cancellation.Token);
        await entered.Task;

        cancellation.Cancel();

        await FluentActions.Awaiting(() => command).Should().ThrowAsync<OperationCanceledException>();
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.Entries.Should().ContainSingle()
            .Which.CorrelationId.Should().Be(correlationId);
        fixture.Audit.Entries.Should().ContainSingle()
            .Which.DoorNumber.Should().Be(request.DoorNumber);
        fixture.Audit.AppendCancellationStates.Should().ContainSingle().Which.Should().BeFalse();
    }

    private static DoorFixture CreateFixture()
    {
        var fixture = new DoorFixture();
        var device = CreateDevice(fixture.DeviceId);
        fixture.Store.Seed(device);
        fixture.Credentials.Seed(device.CredentialTarget, TestPassword);
        fixture.RebuildService();
        return fixture;
    }

    private static DoorControlRequest Request(
        DoorCommand command,
        int doorNumber = 1,
        bool confirmed = true,
        Guid? deviceId = null,
        Guid? correlationId = null,
        string source = "manual") =>
        new(
            deviceId ?? DoorFixture.DefaultDeviceId,
            doorNumber,
            Guid.NewGuid(),
            command,
            confirmed,
            correlationId ?? Guid.NewGuid(),
            source);

    private static DeviceConfiguration CreateDevice(Guid id) => new(
        id,
        "Test controller",
        "https",
        "controller.test",
        443,
        "operator",
        $"DsControl/device/{id:D}",
        1,
        TimeSpan.FromSeconds(8),
        new string('A', 64),
        null,
        null,
        true,
        null);

    private static DoorStatus ConclusiveStatus() => new(
        DoorMode.Normal,
        LockState.Locked,
        MagneticState.Closed,
        Now,
        true,
        null);

    private static DoorStatus InconclusiveStatus() => ConclusiveStatus() with
    {
        IsConclusive = false,
    };

    private sealed class DoorFixture
    {
        internal static readonly Guid DefaultDeviceId = Guid.NewGuid();

        public Guid DeviceId => DefaultDeviceId;

        public DeviceStoreDouble Store { get; } = new();

        public DeviceCredentialStoreDouble Credentials { get; set; } = new();

        public HikvisionGatewayDouble Gateway { get; } = new();

        public AuditLogDouble Audit { get; } = new();

        public DoorControlService Service { get; private set; } = null!;

        public void RebuildService(
            TimeProvider? timeProvider = null,
            TimeSpan? auditTimeout = null,
            DeviceOperationLock? operationLock = null) =>
            Service = new DoorControlService(
                Store,
                Credentials,
                Gateway,
                Audit,
                timeProvider ?? new FakeTimeProvider(Now),
                auditTimeout,
                operationLock);
    }
}
