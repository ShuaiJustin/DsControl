using System.Runtime.CompilerServices;
using DsControl.Core.Auditing;
using DsControl.Core.Security;

[assembly: InternalsVisibleTo("DsControl.Core.Tests")]

namespace DsControl.Core.Devices;

public static class DoorControlSafeErrors
{
    public const string ConfirmationRequired = "confirmation-required";
    public const string InvalidRequest = "invalid-request";
    public const string DeviceNotFound = "device-not-found";
    public const string CredentialUnavailable = "credential-unavailable";
    public const string DeviceRejected = "device-rejected";
    public const string AcceptedUnconfirmed = "accepted-unconfirmed";
    public const string GatewayUnavailable = "gateway-unavailable";
    public const string OperationCanceled = "operation-canceled";
    public const string AuditUnavailable = "audit-unavailable";
    public const string CommandExpired = "command-expired";
}

public static class DoorControlSources
{
    public const string Manual = "manual";
    public const string LocalSchedule = "local-schedule";
    public const string DeviceSchedule = "device-schedule";
    public const string System = "system";
}

public enum AuditDisposition
{
    Unknown = 0,
    Recorded = 1,
    Failed = 2,
}

internal sealed class AuditHealthTracker
{
    private readonly object _sync = new();
    private int _healthy = 1;
    private long _highestFailureSequence;

    public bool IsHealthy => Volatile.Read(ref _healthy) == 1;

    public void RecordFailure(long sequence)
    {
        lock (_sync)
        {
            if (sequence > _highestFailureSequence)
            {
                _highestFailureSequence = sequence;
            }

            Volatile.Write(ref _healthy, 0);
        }
    }

    public void RecordSuccess(long sequence)
    {
        lock (_sync)
        {
            if (sequence < _highestFailureSequence)
            {
                return;
            }

            Volatile.Write(ref _healthy, 1);
        }
    }
}

public sealed record DoorControlRequest(
    Guid DeviceId,
    int DoorNumber,
    Guid? UserId,
    DoorCommand Command,
    bool Confirmed,
    Guid CorrelationId,
    string Source = DoorControlSources.Manual,
    DateTimeOffset? ValidUntilUtc = null);

public sealed record DoorControlResult(
    CommandOutcome Outcome,
    DoorStatus? Status,
    string? SafeError,
    Guid CorrelationId)
{
    public AuditDisposition AuditDisposition { get; internal set; }
}

public sealed class DoorControlService
{
    private static readonly TimeSpan DefaultAuditTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumAuditTimeout = TimeSpan.FromSeconds(30);

    private readonly IDeviceStore _deviceStore;
    private readonly IDeviceCredentialStore _credentialStore;
    private readonly IHikvisionGateway _gateway;
    private readonly IAuditLog _auditLog;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _auditTimeout;
    private readonly DeviceOperationLock _operationLock;
    private readonly SemaphoreSlim _auditLock = new(1, 1);
    private readonly AuditHealthTracker _auditHealth = new();
    private long _auditAttemptSequence;

    public bool IsHealthy => _auditHealth.IsHealthy;

    public DoorControlService(
        IDeviceStore deviceStore,
        IDeviceCredentialStore credentialStore,
        IHikvisionGateway gateway,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        TimeSpan? auditTimeout = null,
        DeviceOperationLock? operationLock = null)
    {
        _deviceStore = deviceStore ?? throw new ArgumentNullException(nameof(deviceStore));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _operationLock = operationLock ?? new DeviceOperationLock();
        _auditTimeout = auditTimeout ?? DefaultAuditTimeout;
        if (_auditTimeout <= TimeSpan.Zero || _auditTimeout > MaximumAuditTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(auditTimeout));
        }
    }

    public async Task<DoorControlResult> ExecuteAsync(
        DoorControlRequest request,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<bool>>? beforeDispatch = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var correlationId = request.CorrelationId == Guid.Empty
            ? Guid.NewGuid()
            : request.CorrelationId;
        var outcome = CommandOutcome.Failed;
        DoorStatus? status = null;
        string? safeError = null;
        var doorNumber = (int?)request.DoorNumber;
        var auditSource = IsKnownSource(request.Source)
            ? request.Source
            : DoorControlSources.System;
        IAsyncDisposable? commandLease = null;
        DoorControlResult? result = null;

        try
        {
            if (request.DeviceId == Guid.Empty
                || request.DoorNumber < 1
                || !IsKnownCommand(request.Command)
                || !IsKnownSource(request.Source))
            {
                safeError = FormatSafeError(DoorControlSafeErrors.InvalidRequest, correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            if (request.Command.RequiresConfirmation() && !request.Confirmed)
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.ConfirmationRequired,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            commandLease = await _operationLock.AcquireAsync(
                request.DeviceId,
                cancellationToken);

            if (!_auditHealth.IsHealthy)
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.AuditUnavailable,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            DeviceConfiguration? device;
            try
            {
                device = await _deviceStore.FindByIdAsync(
                    request.DeviceId,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.GatewayUnavailable,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            if (device is null || !device.Enabled)
            {
                safeError = FormatSafeError(DoorControlSafeErrors.DeviceNotFound, correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            if (request.DoorNumber != device.DoorNumber)
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.InvalidRequest,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            string? password;
            try
            {
                password = await _credentialStore.ReadPasswordAsync(
                    device.CredentialTarget,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.CredentialUnavailable,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            if (string.IsNullOrEmpty(password))
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.CredentialUnavailable,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            if (beforeDispatch is not null && !await beforeDispatch(cancellationToken)
                || request.ValidUntilUtc is { } deadline && _timeProvider.GetUtcNow() >= deadline)
            {
                safeError = FormatSafeError(DoorControlSafeErrors.CommandExpired, correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            GatewayCommandResult gatewayResult;
            try
            {
                gatewayResult = await _gateway.ExecuteAsync(
                    device.ToEndpoint(),
                    password,
                    request.Command,
                    cancellationToken,
                    request.ValidUntilUtc);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                safeError = FormatSafeError(
                    DoorControlSafeErrors.GatewayUnavailable,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            status = gatewayResult.Status;
            if (!gatewayResult.Accepted)
            {
                safeError = FormatSafeError(
                    gatewayResult.DeviceError == DoorControlSafeErrors.CommandExpired
                        ? DoorControlSafeErrors.CommandExpired : DoorControlSafeErrors.DeviceRejected,
                    correlationId);
                return result = Result(outcome, status, safeError, correlationId);
            }

            if (status?.IsConclusive == true)
            {
                outcome = CommandOutcome.Succeeded;
                return result = Result(outcome, status, null, correlationId);
            }

            outcome = CommandOutcome.AcceptedUnconfirmed;
            safeError = FormatSafeError(
                DoorControlSafeErrors.AcceptedUnconfirmed,
                correlationId);
            return result = Result(outcome, status, safeError, correlationId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            safeError = FormatSafeError(DoorControlSafeErrors.OperationCanceled, correlationId);
            throw;
        }
        finally
        {
            try
            {
                var audit = new AuditLogEntry(
                    _timeProvider.GetUtcNow(),
                    request.UserId,
                    request.DeviceId,
                    doorNumber,
                    auditSource,
                    request.Command.ToString(),
                    outcome.ToString(),
                    safeError,
                    correlationId);
                var auditDisposition = await AppendAuditAsync(audit);
                if (result is not null)
                {
                    result.AuditDisposition = auditDisposition;
                }
            }
            finally
            {
                if (commandLease is not null)
                {
                    await commandLease.DisposeAsync();
                }
            }
        }
    }

    public async Task<DoorControlResult> RecordRejectedAsync(DoorControlRequest request, string safeError)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(safeError);
        var correlationId = request.CorrelationId == Guid.Empty ? Guid.NewGuid() : request.CorrelationId;
        var result = Result(CommandOutcome.Failed, null, FormatSafeError(safeError, correlationId), correlationId);
        result.AuditDisposition = await AppendAuditAsync(new AuditLogEntry(
            _timeProvider.GetUtcNow(), request.UserId, request.DeviceId, request.DoorNumber,
            IsKnownSource(request.Source) ? request.Source : DoorControlSources.System,
            request.Command.ToString(), CommandOutcome.Failed.ToString(), result.SafeError, correlationId));
        return result;
    }

    // Call only after stopping admission and draining commands. Timed-out audit writes
    // keep this lock until their database operation really finishes.
    public async Task DrainAuditAsync(CancellationToken cancellationToken)
    {
        await _auditLock.WaitAsync(cancellationToken);
        _auditLock.Release();
    }

    private async Task<AuditDisposition> AppendAuditAsync(AuditLogEntry audit)
    {
        var sequence = Interlocked.Increment(ref _auditAttemptSequence);
        using var timeout = new CancellationTokenSource(_auditTimeout, _timeProvider);
        var auditLockHeld = false;
        Task? appendTask = null;
        try
        {
            await _auditLock.WaitAsync(timeout.Token);
            auditLockHeld = true;
            appendTask = _auditLog.AppendAsync(audit, timeout.Token);
            await appendTask.WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            _auditHealth.RecordSuccess(sequence);
            return AuditDisposition.Recorded;
        }
        catch (Exception)
        {
            _auditHealth.RecordFailure(sequence);
            if (auditLockHeld && appendTask is { IsCompleted: false })
            {
                auditLockHeld = false;
                _ = ObserveLateAppendAndReleaseLockAsync(appendTask);
            }
            else if (appendTask is not null)
            {
                _ = ObserveCompletionAsync(appendTask);
            }

            return AuditDisposition.Failed;
        }
        finally
        {
            if (auditLockHeld)
            {
                _auditLock.Release();
            }
        }
    }

    private async Task ObserveLateAppendAndReleaseLockAsync(Task appendTask)
    {
        try
        {
            await appendTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A timed-out append can no longer affect health, but its exception must be observed.
        }
        finally
        {
            _auditLock.Release();
        }
    }

    private static async Task ObserveCompletionAsync(Task operation)
    {
        try
        {
            await operation.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller already converted this failure to a stable disposition.
        }
    }

    private static bool IsKnownCommand(DoorCommand command) => command is
        DoorCommand.Open
        or DoorCommand.Close
        or DoorCommand.AlwaysOpen
        or DoorCommand.AlwaysClosed;

    private static bool IsKnownSource(string? source) => source is
        DoorControlSources.Manual
        or DoorControlSources.LocalSchedule
        or DoorControlSources.DeviceSchedule
        or DoorControlSources.System;

    private static DoorControlResult Result(
        CommandOutcome outcome,
        DoorStatus? status,
        string? safeError,
        Guid correlationId) =>
        new(outcome, status, safeError, correlationId);

    private static string FormatSafeError(string category, Guid correlationId) =>
        $"{category}; correlationId={correlationId:D}";
}
