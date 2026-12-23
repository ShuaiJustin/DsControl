using DsControl.Core.Authentication;
using DsControl.Core.Backup;
using DsControl.Core.Scheduling;
using DsControl.Service.Composition;

namespace DsControl.Service.Scheduling;

public sealed class DailyBackupService(
    IStartupSequencer startup,
    MaintenanceGate maintenance,
    IUserStore users,
    IBackupService backups,
    IScheduleAlertStore alerts,
    TimeProvider time,
    ILogger<DailyBackupService> logger) : BackgroundService
{
    private const string Failure = "DAILY_BACKUP_FAILED";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await startup.WaitForStartupAsync(stoppingToken);
                await CheckAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { logger.LogError("Daily backup check failed."); }
            await Task.Delay(TimeSpan.FromMinutes(15), time, stoppingToken);
        }
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        using var lease = maintenance.TryEnter();
        if (lease is null) return;
        try
        {
            if (!await users.AdministratorExistsAsync(ct)) return;
            var today = time.GetLocalNow().Date;
            var files = await backups.ListAsync(ct);
            if (!files.Any(copy => copy.Reason == BackupReason.Daily
                && TimeZoneInfo.ConvertTime(copy.CreatedAt, time.LocalTimeZone).Date == today))
                await backups.CreateAsync(BackupReason.Daily, ct);
            await alerts.ResolveAsync(Failure, null, time.GetUtcNow(), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger.LogError("Daily backup failed.");
            await alerts.ActivateAsync(Failure, null, null, Failure, time.GetUtcNow(), ct);
        }
    }
}
