using DsControl.Contracts;
using DsControl.Core.Auditing;
using DsControl.Core.Backup;
using DsControl.Core.Devices;
using StreamJsonRpc;

namespace DsControl.Service.Rpc;

public sealed partial class DsControlRpcService
{
    public async Task<IReadOnlyList<BackupInfo>> ListBackupsAsync(string sessionToken, CancellationToken cancellationToken)
    {
        using var lease = _maintenance.Enter();
        _ = RequireSession(sessionToken);
        try
        {
            return await Require(_backups).ListAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable); }
    }

    public async Task<BackupInfo> CreateBackupAsync(string sessionToken, CancellationToken cancellationToken)
    {
        using var lease = _maintenance.Enter();
        var user = RequireSession(sessionToken).UserId!.Value;
        try
        {
            var copy = await Require(_backups).CreateAsync(BackupReason.Manual, cancellationToken);
            await AuditBackupAsync(user, "CreateBackup", "Succeeded");
            return copy;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            await AuditBackupAsync(user, "CreateBackup", "Failed", RpcSafeErrors.StorageUnavailable);
            throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
        }
    }

    public async Task RestoreBackupAsync(RestoreBackupRequest request, CancellationToken cancellationToken)
    {
        Guid user;
        using (_maintenance.Enter())
        {
            if (request is null) throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
            user = RequireSession(request.SessionToken).UserId!.Value;
            if (request.Confirmation != "恢复" || string.IsNullOrWhiteSpace(request.FileName)
                || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
                throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);

            try
            {
                var login = await _authentication.LoginAsync(request.Username, request.Password, cancellationToken);
                if (!login.Succeeded || login.UserId != user)
                {
                    await AuditBackupAsync(user, "RestoreBackup", "Rejected", RpcSafeErrors.InvalidCredentials);
                    throw RpcError(RpcErrorCodes.ReauthenticationFailed, RpcSafeErrors.InvalidCredentials);
                }
            }
            catch (LocalRpcException) { throw; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable); }
        }

        using (await _maintenance.EnterMaintenanceAsync(cancellationToken))
        {
            await _doorControl.DrainAuditAsync(cancellationToken);
            // Another restore or a logout could have invalidated the caller while we waited.
            _ = RequireSession(request.SessionToken);
            try
            {
                await Require(_backups).RestoreAsync(request.FileName, cancellationToken);
            }
            catch (BackupRecoveryRequiredException)
            {
                _maintenance.BlockForRecovery();
                InvalidateDatabaseState();
                _logger?.LogCritical("Database restore could not be verified. RPC and scheduling are blocked.");
                throw RpcError(RpcErrorCodes.DatabaseRecoveryRequired, RpcSafeErrors.DatabaseRecoveryRequired);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                await AuditBackupAsync(user, "RestoreBackup", "Failed", RpcSafeErrors.StorageUnavailable);
                throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
            }

            InvalidateDatabaseState();
            await AuditBackupAsync(user, "RestoreBackup", "Succeeded");
        }
        _scheduleWakeSignal?.Signal();
    }

    private void InvalidateDatabaseState()
    {
        _sessions.RevokeAll();
        _configuration.ClearObservations();
        lock (_lastDoorStatusLock)
        {
            _lastDoorKey = null;
            _lastDoorStatus = null;
        }
    }

    private async Task AuditBackupAsync(Guid userId, string action, string outcome, string? error = null)
    {
        if (_auditLog is null) return;
        try
        {
            await _auditLog.AppendAsync(new AuditLogEntry(_timeProvider.GetUtcNow(), userId, null, null,
                DoorControlSources.System, action, outcome, error, Guid.NewGuid()), CancellationToken.None);
        }
        catch (Exception)
        {
            // A committed file operation cannot safely be reported as retryable.
            _logger?.LogError("Audit write failed for {Action} with outcome {Outcome}.", action, outcome);
        }
    }
}
