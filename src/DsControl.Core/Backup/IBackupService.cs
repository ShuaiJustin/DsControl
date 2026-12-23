namespace DsControl.Core.Backup;

public enum BackupReason
{
    Daily,
    PreMigration,
    Manual,
    PreRestore
}

public sealed record BackupInfo(
    string FileName, BackupReason Reason, DateTimeOffset CreatedAt, long SizeBytes);

public interface IBackupService
{
    Task<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken cancellationToken);
    Task<BackupInfo> CreateAsync(BackupReason reason, CancellationToken cancellationToken);

    // Caller verifies the administrator and drains database users under the maintenance lock.
    Task RestoreAsync(string fileName, CancellationToken cancellationToken);
}

// The live file cannot be identified as either a verified restore or a verified rollback.
public sealed class BackupRecoveryRequiredException(Exception? inner = null)
    : Exception("Manual database recovery is required.", inner);
