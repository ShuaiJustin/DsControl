using System.Collections.Concurrent;
using System.Threading.Channels;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using DsControl.Service.Composition;
using DsControl.Service.Provisioning;
using DsControl.Service.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DsControl.Service.Tests.Scheduling;

public sealed class LocalScheduleBackgroundServiceTests
{
    [Fact]
    public async Task Initializes_then_reconciles_immediately_and_on_wake_signal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var events = new ConcurrentQueue<string>();
        var initializer = new RecordingInitializer(events);
        var store = new NotifyingExecutionStore(events);
        var alerts = new TrackingAlertStore();
        var wakeSignal = new LocalScheduleWakeSignal();
        var service = CreateService(initializer, store, alerts, wakeSignal, events);

        await service.StartAsync(cancellationToken);
        try
        {
            await store.WaitForCallAsync(1, cancellationToken);
            events.Should().ContainInOrder("provision", "database", "reconcile");

            wakeSignal.Signal();

            await store.WaitForCallAsync(2, cancellationToken);
        }
        finally
        {
            await service.StopAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Reconcile_failure_activates_health_alert_and_later_success_resolves_it()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var initializer = new RecordingInitializer(new ConcurrentQueue<string>());
        var store = new NotifyingExecutionStore(
            new ConcurrentQueue<string>(),
            failuresBeforeSuccess: 1);
        var alerts = new TrackingAlertStore();
        var wakeSignal = new LocalScheduleWakeSignal();
        var service = CreateService(initializer, store, alerts, wakeSignal);

        await service.StartAsync(cancellationToken);
        try
        {
            var activated = await alerts.WaitForOperationAsync(cancellationToken);
            activated.Should().Be(("activate", LocalScheduleBackgroundService.HealthAlertCode));
            alerts.LastScheduleId.Should().BeNull();
            alerts.LastDeviceId.Should().BeNull();

            wakeSignal.Signal();

            await store.WaitForCallAsync(2, cancellationToken);
            var resolved = await alerts.WaitForOperationAsync(cancellationToken);
            resolved.Should().Be(("resolve", LocalScheduleBackgroundService.HealthAlertCode));
        }
        finally
        {
            await service.StopAsync(cancellationToken);
        }
    }

    private static LocalScheduleBackgroundService CreateService(
        IDatabaseInitializer initializer,
        IScheduleExecutionStore store,
        IScheduleAlertStore alerts,
        LocalScheduleWakeSignal wakeSignal,
        ConcurrentQueue<string>? events = null)
    {
        var runner = new LocalScheduleRunner(
            store,
            new RecordingScheduledDoorExecutor(),
            alerts,
            new RecordingRetryDelay(),
            new ScheduleEvaluator(),
            TimeProvider.System);
        return new LocalScheduleBackgroundService(
            new StartupSequencer(new RecordingProvisioner(events), initializer),
            runner,
            alerts,
            wakeSignal,
            TimeProvider.System,
            NullLogger<LocalScheduleBackgroundService>.Instance);
    }

    private sealed class RecordingProvisioner(ConcurrentQueue<string>? events) : IServiceProvisioner
    {
        public void ProtectStorage() => events?.Enqueue("provision");

        public Task ProvisionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public bool IsBootstrapAvailable => true;
    }

    private sealed class RecordingInitializer(ConcurrentQueue<string> events)
        : IDatabaseInitializer
    {
        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            events.Enqueue("database");
            return Task.CompletedTask;
        }
    }

    private sealed class NotifyingExecutionStore(
        ConcurrentQueue<string> events,
        int failuresBeforeSuccess = 0)
        : IScheduleExecutionStore
    {
        private readonly Channel<int> _calls = Channel.CreateUnbounded<int>();
        private int _callCount;

        public Task<IReadOnlyList<ScheduleExecutionItem>> ListEnabledLocalAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            events.Enqueue("reconcile");
            var call = Interlocked.Increment(ref _callCount);
            _calls.Writer.TryWrite(call);
            if (call <= failuresBeforeSuccess)
            {
                throw new InvalidOperationException("synthetic scheduler failure");
            }

            return Task.FromResult<IReadOnlyList<ScheduleExecutionItem>>([]);
        }

        public async Task WaitForCallAsync(int expected, CancellationToken cancellationToken)
        {
            while (await _calls.Reader.ReadAsync(cancellationToken) < expected)
            {
            }
        }

        public Task<ScheduleOccurrenceRecord?> FindOccurrenceAsync(
            string occurrenceKey,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ScheduleExecutionItem?> GetEnabledLocalAsync(Guid scheduleId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MarkSupersededAsync(string occurrenceKey, int attempts, DateTimeOffset observedAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryCreatePendingAsync(
            ScheduleOccurrenceRecord occurrence,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MarkCompletedAsync(
            string occurrenceKey,
            int attempts,
            DateTimeOffset completedAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MarkFailedAsync(
            string occurrenceKey,
            int attempts,
            string safeError,
            DateTimeOffset completedAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MarkUnconfirmedAsync(
            string occurrenceKey,
            int attempts,
            string safeError,
            DateTimeOffset observedAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryClaimRetryAsync(string occurrenceKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> RequestRetryAsync(
            string occurrenceKey,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TrackingAlertStore : IScheduleAlertStore
    {
        private readonly Channel<(string Operation, string Code)> _operations =
            Channel.CreateUnbounded<(string, string)>();

        public Guid? LastScheduleId { get; private set; }

        public Guid? LastDeviceId { get; private set; }

        public Task ActivateAsync(
            string code,
            Guid? scheduleId,
            Guid? deviceId,
            string safeMessage,
            DateTimeOffset observedAt,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastScheduleId = scheduleId;
            LastDeviceId = deviceId;
            _operations.Writer.TryWrite(("activate", code));
            return Task.CompletedTask;
        }

        public Task ResolveAsync(
            string code,
            Guid? scheduleId,
            DateTimeOffset observedAt,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastScheduleId = scheduleId;
            _operations.Writer.TryWrite(("resolve", code));
            return Task.CompletedTask;
        }

        public ValueTask<(string Operation, string Code)> WaitForOperationAsync(
            CancellationToken cancellationToken) =>
            _operations.Reader.ReadAsync(cancellationToken);
    }
}
