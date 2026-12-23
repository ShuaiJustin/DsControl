using System.Globalization;
using DsControl.Core.Authentication;
using DsControl.Core.Backup;
using DsControl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Backup;

public sealed class SqliteBackupService(ServicePaths paths, TimeProvider timeProvider) : IBackupService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _directory = GetBackupDirectory(paths);
    private const string Timestamp = "yyyyMMdd-HHmmss";

    public static string GetBackupDirectory(ServicePaths paths)
    {
        // Only the installed layout owns a sibling backups directory. Custom databases
        // must not share retention or permissions, even if their parent is named "data".
        return paths.DatabasePath.Equals(ServicePaths.DefaultDatabasePath, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetDirectoryName(paths.DatabaseDirectory)!, "backups")
            : Path.Combine(paths.DatabaseDirectory, Path.GetFileName(paths.DatabasePath) + ".backups");
    }

    public async Task<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectory();
            return EnumerateFiles().OrderByDescending(item => item.CreatedAt).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BackupInfo> CreateAsync(BackupReason reason, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectory();
            return await CreateCopyAsync(reason, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestoreAsync(string fileName, CancellationToken cancellationToken)
    {
        if (!TryParseName(fileName, out _, out _))
            throw new ArgumentException("A managed backup name is required.", nameof(fileName));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectory();
            var source = Path.Combine(_directory, fileName);
            RequireRegularFile(source);
            RequireNoSidecars(source);

            var stage = Path.Combine(paths.DatabaseDirectory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                // Validate and upgrade only a private copy. Migration failures and cancellation
                // therefore need no rollback and cannot leave the live file partly migrated.
                File.Copy(source, stage);
                await VerifyAsync(stage, cancellationToken);
                await MigrateCandidateAsync(stage, cancellationToken);
                await VerifyAsync(stage, cancellationToken);
                await CreateCopyAsync(BackupReason.PreRestore, cancellationToken);
                await PrepareForReplaceAsync(stage, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                await ReplaceVerifiedAsync(paths, stage, VerifyAsync);
            }
            finally
            {
                // Cleanup must never obscure a committed result or a recovery-required failure.
                try { DeleteTemporaryFiles(stage); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static async Task ReplaceVerifiedAsync(ServicePaths target, string stage,
        Func<string, CancellationToken, Task> verify)
    {
        // The marker survives a process crash. Startup must not open an unverified database.
        var previous = stage + ".previous";
        var pending = false;
        try
        {
            using (var marker = new FileStream(target.RestoreMarkerPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                pending = true;
                marker.WriteByte(1);
                marker.Flush(flushToDisk: true);
            }

            // Same-volume atomic swap. Cancellation is unsafe past this point.
            File.Replace(stage, target.DatabasePath, previous);
            try
            {
                await verify(target.DatabasePath, CancellationToken.None);
            }
            catch
            {
                RequireNoSidecars(target.DatabasePath);
                File.Replace(previous, target.DatabasePath, null);
                await VerifyAsync(target.DatabasePath, CancellationToken.None);
                File.Delete(target.RestoreMarkerPath);
                pending = false;
                throw;
            }

            File.Delete(target.RestoreMarkerPath);
        }
        catch (Exception error) when (pending || File.Exists(target.RestoreMarkerPath))
        {
            throw new BackupRecoveryRequiredException(error);
        }

        try { File.Delete(previous); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<BackupInfo> CreateCopyAsync(BackupReason reason, CancellationToken ct)
    {
        var prefix = Prefix(reason);
        RequireRegularFile(paths.DatabasePath);
        var stage = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var source = Connection(paths.DatabasePath, SqliteOpenMode.ReadOnly))
            await using (var target = Connection(stage, SqliteOpenMode.ReadWriteCreate))
            {
                await source.OpenAsync(ct);
                await target.OpenAsync(ct);
                source.BackupDatabase(target);
                await UseSingleFileAsync(target, ct);
            }

            await VerifyAsync(stage, ct);
            RequireNoSidecars(stage);
            ct.ThrowIfCancellationRequested();

            // Keep conventional second-resolution names, with a precise suffix when multiple
            // requests arrive within the same second (including clocks with coarse resolution).
            var utc = timeProvider.GetUtcNow();
            var fileName = $"{prefix}-{utc.ToString(Timestamp, CultureInfo.InvariantCulture)}.db";
            while (File.Exists(Path.Combine(_directory, fileName)))
            {
                utc = utc.AddTicks(1);
                fileName = $"{prefix}-{utc.ToString(Timestamp + "-fffffff", CultureInfo.InvariantCulture)}.db";
            }

            var finalPath = Path.Combine(_directory, fileName);
            File.Move(stage, finalPath);
            var result = ReadInfo(new FileInfo(finalPath))!;
            var keep = reason switch
            {
                BackupReason.Daily => 7,
                BackupReason.PreMigration => 5,
                _ => int.MaxValue
            };
            if (keep != int.MaxValue)
            {
                foreach (var stale in EnumerateFiles().Where(item => item.Reason == reason && item != result)
                             .OrderByDescending(item => item.CreatedAt).Skip(keep - 1))
                    File.Delete(Path.Combine(_directory, stale.FileName));
            }
            return result;
        }
        finally
        {
            DeleteTemporaryFiles(stage);
        }
    }

    private async Task PrepareForReplaceAsync(string stage, CancellationToken ct)
    {
        // Drop only the service's pool. A busy WAL or any surviving journal means the database
        // is not quiescent. Refuse the swap instead of deleting a possibly committed transaction.
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        SqliteConnection.ClearPool(pool);
        bool useWal;
        await using (var live = Connection(paths.DatabasePath, SqliteOpenMode.ReadWrite))
        {
            await live.OpenAsync(ct);
            await using var checkpoint = live.CreateCommand();
            checkpoint.CommandText = "PRAGMA journal_mode";
            useWal = await checkpoint.ExecuteScalarAsync(ct) is "wal";
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            if (await checkpoint.ExecuteScalarAsync(ct) is not 0L)
                throw new InvalidOperationException("Database checkpoint is busy.");
        }
        RequireNoSidecars(paths.DatabasePath);

        // Backups are portable single files. Preserve the live database's concurrency mode
        // on the private candidate, so a journal conversion failure cannot affect the live DB.
        if (useWal)
        {
            await using var candidate = Connection(stage, SqliteOpenMode.ReadWrite);
            await candidate.OpenAsync(ct);
            await using var enableWal = candidate.CreateCommand();
            enableWal.CommandText = "PRAGMA journal_mode=WAL";
            if (await enableWal.ExecuteScalarAsync(ct) is not "wal")
                throw new InvalidDataException("Cannot enable WAL on the restored database.");
        }
        RequireNoSidecars(stage);
    }

    private static async Task MigrateCandidateAsync(string file, CancellationToken ct)
    {
        await using var connection = Connection(file, SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(ct);
        await using var context = new DsControlDbContext(
            new DbContextOptionsBuilder<DsControlDbContext>().UseSqlite(connection).Options);
        var applied = (await context.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (applied.Length == 0 || !context.Database.GetMigrations().Take(applied.Length).SequenceEqual(applied))
            throw new InvalidDataException("Unrecognized database migration history.");

        await context.Database.MigrateAsync(ct);
        await AppendOnlyAuditGuard.ApplyAsync(context, ct);

        // A valid SQLite file can still be a foreign, incomplete or newer application schema.
        // Resolve all mapped columns from trusted model metadata without scanning business rows.
        foreach (var table in context.Model.GetRelationalModel().Tables)
        {
            await using var probe = connection.CreateCommand();
            var columns = string.Join(",", table.Columns.Select(column => $"t.\"{column.Name}\""));
            probe.CommandText = $"SELECT {columns} FROM \"{table.Name}\" AS t LIMIT 0";
            await probe.ExecuteNonQueryAsync(ct);
        }
        if (!await HasReachableAdministratorAsync(context, ct))
            throw new InvalidDataException("A restore requires a usable administrator account.");

        await UseSingleFileAsync(connection, ct);
    }

    private static async Task<bool> HasReachableAdministratorAsync(DsControlDbContext context, CancellationToken ct)
    {
        // Login trims and normalizes in .NET, then looks up the account using SQLite's collation.
        // SQL trim alone misses tabs and permits padded names that can never be looked up.
        var accounts = await context.Users.AsNoTracking()
            .Where(user => user.Enabled && user.Id != Guid.Empty
                && user.Username.Length <= AuthenticationService.MaximumUsernameLength
                && user.PasswordHash.Length == Pbkdf2PasswordHasher.OutputSize
                && user.Salt.Length == Pbkdf2PasswordHasher.SaltSize)
            .Select(user => new { user.Id, user.Username })
            .ToListAsync(ct);
        foreach (var account in accounts)
        {
            var normalized = AuthenticationService.NormalizeUsername(account.Username);
            if (!string.IsNullOrEmpty(normalized) && normalized.Length <= AuthenticationService.MaximumUsernameLength
                && await context.Users.AnyAsync(user => user.Id == account.Id && user.Username == normalized, ct))
                return true;
        }
        return false;
    }

    private static async Task VerifyAsync(string file, CancellationToken ct)
    {
        await using var connection = Connection(file, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(ct);
        await using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        if (await check.ExecuteScalarAsync(ct) is not "ok")
            throw new InvalidDataException("Database integrity check failed.");
        check.CommandText = "PRAGMA foreign_key_check";
        if (await check.ExecuteScalarAsync(ct) is not null)
            throw new InvalidDataException("Database foreign key check failed.");
    }

    private static async Task UseSingleFileAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE";
        if (await command.ExecuteScalarAsync(ct) is not "delete")
            throw new InvalidDataException("Cannot close the backup journal.");
    }

    private static SqliteConnection Connection(string file, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false }.ToString());

    private void EnsureDirectory()
    {
        var directory = Directory.CreateDirectory(_directory);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid backup directory.");
    }

    private static void RequireRegularFile(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length == 0 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid database file.");
    }

    private static void RequireNoSidecars(string path)
    {
        if (File.Exists(path + "-wal") || File.Exists(path + "-shm") || File.Exists(path + "-journal"))
            throw new InvalidDataException("Database is still in use or has a pending journal.");
    }

    private static void DeleteTemporaryFiles(string path)
    {
        File.Delete(path);
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
        File.Delete(path + "-journal");
    }

    private IEnumerable<BackupInfo> EnumerateFiles() =>
        new DirectoryInfo(_directory).EnumerateFiles("*.db")
            .Select(ReadInfo).OfType<BackupInfo>();

    private static BackupInfo? ReadInfo(FileInfo file) =>
        (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length > 0
        && TryParseName(file.Name, out var reason, out var createdAt)
            ? new BackupInfo(file.Name, reason, createdAt, file.Length)
            : null;

    private static string Prefix(BackupReason reason) => reason switch
    {
        BackupReason.Daily => "daily",
        BackupReason.PreMigration => "pre-migration",
        BackupReason.Manual => "manual",
        BackupReason.PreRestore => "pre-restore",
        _ => throw new ArgumentOutOfRangeException(nameof(reason))
    };

    private static bool TryParseName(string name, out BackupReason reason, out DateTimeOffset createdAt)
    {
        reason = default;
        createdAt = default;
        if (string.IsNullOrEmpty(name) || !name.EndsWith(".db", StringComparison.Ordinal))
            return false;
        foreach (var kind in Enum.GetValues<BackupReason>())
        {
            var prefix = Prefix(kind) + "-";
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length <= prefix.Length + 3)
                continue;
            reason = kind;
            var stamp = name[prefix.Length..^3];
            return DateTimeOffset.TryParseExact(stamp, [Timestamp, Timestamp + "-fffffff"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out createdAt);
        }
        return false;
    }
}
