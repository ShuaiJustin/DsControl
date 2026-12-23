using System.Threading.Channels;
using DsControl.Core.Scheduling;
using DsControl.Service.Composition;

namespace DsControl.Service.Scheduling;

public sealed class SystemRetryDelay(TimeProvider timeProvider) : IRetryDelay
{
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, timeProvider, cancellationToken);
}

public sealed class LocalScheduleWakeSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    public void Signal() => _channel.Writer.TryWrite(true);

    internal ValueTask<bool> WaitAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAsync(cancellationToken);
}

public sealed class LocalScheduleBackgroundService : BackgroundService
{
    public const string HealthAlertCode = "SCHEDULER_UNHEALTHY";
    private const string HealthSafeMessage = "SCHEDULER_RECONCILIATION_FAILED";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly MaintenanceGate _maintenance;
    private readonly IStartupSequencer _startup;
    private readonly LocalScheduleRunner _runner;
    private readonly IScheduleAlertStore _alerts;
    private readonly LocalScheduleWakeSignal _wakeSignal;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LocalScheduleBackgroundService> _logger;

    public LocalScheduleBackgroundService(
        IStartupSequencer startup,
        LocalScheduleRunner runner,
        IScheduleAlertStore alerts,
        LocalScheduleWakeSignal wakeSignal,
        TimeProvider timeProvider,
        ILogger<LocalScheduleBackgroundService> logger,
        MaintenanceGate? maintenance = null)
    {
        _maintenance = maintenance ?? new MaintenanceGate();
        _startup = startup ?? throw new ArgumentNullException(nameof(startup));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _alerts = alerts ?? throw new ArgumentNullException(nameof(alerts));
        _wakeSignal = wakeSignal ?? throw new ArgumentNullException(nameof(wakeSignal));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Security provisioning (directory ACL, bootstrap credential) must be done before the
        // scheduler starts trusting the database it reads from.
        await WaitForStartupAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            await ReconcileSafelyAsync(stoppingToken);
            await WaitForNextRunAsync(stoppingToken);
        }
    }

    private async Task WaitForStartupAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _startup.WaitForStartupAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                _logger.LogError("The schedule database initialization failed.");
                await WaitForNextRunAsync(stoppingToken);
            }
        }
    }

    private async Task ReconcileSafelyAsync(CancellationToken stoppingToken)
    {
        using var lease = _maintenance.TryEnter();
        if (lease is null) return;
        try
        {
            await _runner.ReconcileAsync(stoppingToken);
            await TryResolveHealthAlertAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _logger.LogError("The local schedule reconciliation failed.");
            await TryActivateHealthAlertAsync(stoppingToken);
        }
    }

    private async Task TryActivateHealthAlertAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _alerts.ActivateAsync(
                HealthAlertCode,
                null,
                null,
                HealthSafeMessage,
                _timeProvider.GetUtcNow(),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _logger.LogError("The scheduler health alert could not be persisted.");
        }
    }

    private async Task TryResolveHealthAlertAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _alerts.ResolveAsync(
                HealthAlertCode,
                null,
                _timeProvider.GetUtcNow(),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _logger.LogError("The scheduler health alert could not be resolved.");
        }
    }

    private async Task WaitForNextRunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, _timeProvider);
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken);
        var tick = timer.WaitForNextTickAsync(waitCancellation.Token).AsTask();
        var wake = _wakeSignal.WaitAsync(waitCancellation.Token).AsTask();
        await Task.WhenAny(tick, wake);
        await waitCancellation.CancelAsync();
        await IgnoreExpectedCancellationAsync(tick, stoppingToken);
        await IgnoreExpectedCancellationAsync(wake, stoppingToken);
        stoppingToken.ThrowIfCancellationRequested();
    }

    private static async Task IgnoreExpectedCancellationAsync(
        Task operation,
        CancellationToken stoppingToken)
    {
        try
        {
            await operation;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
        }
    }
}
