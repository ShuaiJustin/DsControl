using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using DsControl.Core.Security;

namespace DsControl.Core.Devices;

public enum DeviceConfigurationError
{
    Unknown = 0,
    None = 1,
    InvalidInput = 2,
    DeviceNotFound = 3,
    StorageUnavailable = 4,
    GatewayUnavailable = 5,
    CertificateObservationInvalid = 6,
    CertificateObservationRequired = 7,
    CertificateObservationMismatch = 8,
    CertificateNotTrusted = 9,
    CredentialUnavailable = 10,
    CredentialConflict = 11,
    DeviceConflict = 12,
}

public enum CredentialState
{
    Unknown = 0,
    Unchanged = 1,
    Committed = 2,
    Restored = 3,
    CleanupRequired = 4,
}

public sealed class DeviceCredentialRecoveryCanceledException : OperationCanceledException
{
    public DeviceCredentialRecoveryCanceledException(
        CredentialState credentialState,
        CancellationToken cancellationToken)
        : base(
            "Device credential recovery requires attention.",
            cancellationToken)
    {
        CredentialState = credentialState;
    }

    public CredentialState CredentialState { get; }
}

public sealed record DeviceConfigurationInput(
    Guid Id,
    string Name,
    string Scheme,
    string Host,
    int Port,
    int DoorNumber,
    string Username,
    TimeSpan Timeout,
    bool Enabled,
    bool CreateOnly = false);

public sealed record DeviceConfigurationOperationResult(
    bool Succeeded,
    DeviceConfiguration? Device,
    DeviceConfigurationError Error,
    CredentialState CredentialState);

public sealed record DeviceCertificateObservationResult(
    bool Succeeded,
    string? FingerprintSha256,
    DeviceConfigurationError Error);

public sealed class DeviceConfigurationService
{
    public const int MaximumNameLength = 128;
    public const int MaximumHostLength = 255;
    public const int MaximumUsernameLength = 128;
    public const int MaximumPasswordLength = 255;

    private const int Sha256HexLength = 64;
    private const string RequiredScheme = "https";
    private const string CredentialTargetPrefix = "DsControl/device/";
    private static readonly TimeSpan MinimumTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultCredentialRecoveryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumCredentialRecoveryTimeout = TimeSpan.FromSeconds(30);

    private readonly IDeviceStore _deviceStore;
    private readonly IDeviceCredentialStore _credentialStore;
    private readonly IHikvisionGateway _gateway;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _credentialRecoveryTimeout;
    private readonly DeviceOperationLock _operationLock;
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, CertificateObservation> _observations = new();

    public void ClearObservations() => _observations.Clear();
    private readonly ConcurrentDictionary<Guid, PendingCredentialOperation>
        _credentialQuarantines = new();

    public DeviceConfigurationService(
        IDeviceStore deviceStore,
        IDeviceCredentialStore credentialStore,
        IHikvisionGateway gateway,
        TimeProvider timeProvider,
        TimeSpan? credentialRecoveryTimeout = null,
        DeviceOperationLock? operationLock = null)
    {
        _deviceStore = deviceStore ?? throw new ArgumentNullException(nameof(deviceStore));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _operationLock = operationLock ?? new DeviceOperationLock();
        _credentialRecoveryTimeout =
            credentialRecoveryTimeout ?? DefaultCredentialRecoveryTimeout;
        if (_credentialRecoveryTimeout <= TimeSpan.Zero
            || _credentialRecoveryTimeout > MaximumCredentialRecoveryTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(credentialRecoveryTimeout));
        }
    }

    public async Task<DeviceConfigurationOperationResult> SaveAsync(
        DeviceConfigurationInput? input,
        string? password,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalize(input, password, out var normalized, out var replaceCredential))
        {
            return Failure(DeviceConfigurationError.InvalidInput);
        }

        var createLockTaken = false;
        if (normalized.CreateOnly)
        {
            await _createLock.WaitAsync(cancellationToken);
            createLockTaken = true;
        }

        IAsyncDisposable deviceLease;
        try
        {
            deviceLease = await _operationLock.AcquireAsync(
                normalized.Id,
                cancellationToken);
        }
        catch
        {
            if (createLockTaken)
            {
                _createLock.Release();
            }

            throw;
        }

        try
        {
            if (TryGetCredentialQuarantine(normalized.Id, out var quarantineState))
            {
                return Failure(
                    DeviceConfigurationError.StorageUnavailable,
                    quarantineState);
            }

            if (normalized.CreateOnly && normalized.Enabled)
            {
                DeviceConfiguration? visible;
                try
                {
                    visible = await _deviceStore.FindVisibleAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Failure(DeviceConfigurationError.StorageUnavailable);
                }

                if (visible is not null)
                {
                    return Failure(DeviceConfigurationError.DeviceConflict);
                }
            }

            DeviceConfiguration? existing;
            try
            {
                existing = await _deviceStore.FindByIdAsync(normalized.Id, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Failure(DeviceConfigurationError.StorageUnavailable);
            }

            if (normalized.CreateOnly && existing is not null)
            {
                return Failure(DeviceConfigurationError.DeviceConflict);
            }

            var endpointChanged = existing is not null && !EndpointMatches(existing, normalized);
            var credentialTarget = CreateCredentialTarget(normalized.Id);
            var migratingCredential = existing is not null
                && !string.Equals(
                    existing.CredentialTarget,
                    credentialTarget,
                    StringComparison.Ordinal);
            if (!replaceCredential && (existing is null || migratingCredential))
            {
                return Failure(DeviceConfigurationError.InvalidInput);
            }

            if (!replaceCredential)
            {
                try
                {
                    if (string.IsNullOrEmpty(await _credentialStore.ReadPasswordAsync(
                            credentialTarget,
                            cancellationToken)))
                    {
                        return Failure(DeviceConfigurationError.CredentialUnavailable);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Failure(DeviceConfigurationError.StorageUnavailable);
                }
            }

            string? previousPassword = null;
            if (replaceCredential && existing is not null && !migratingCredential)
            {
                try
                {
                    previousPassword = await _credentialStore.ReadPasswordAsync(
                        credentialTarget,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Failure(DeviceConfigurationError.StorageUnavailable);
                }
            }
            else if (replaceCredential && (existing is null || migratingCredential))
            {
                string? conflictingPassword;
                try
                {
                    conflictingPassword = await _credentialStore.ReadPasswordAsync(
                        credentialTarget,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Failure(
                        DeviceConfigurationError.StorageUnavailable,
                        CredentialState.Unknown);
                }

                if (conflictingPassword is not null)
                {
                    return Failure(
                        DeviceConfigurationError.CredentialConflict,
                        CredentialState.Unknown);
                }
            }

            var device = new DeviceConfiguration(
                normalized.Id,
                normalized.Name,
                RequiredScheme,
                normalized.Host,
                normalized.Port,
                normalized.Username,
                credentialTarget,
                normalized.DoorNumber,
                normalized.Timeout,
                endpointChanged ? null : existing?.TrustedCertificateSha256,
                endpointChanged ? null : existing?.Identity,
                endpointChanged ? null : existing?.Capabilities,
                normalized.Enabled,
                endpointChanged ? null : existing?.LastConnectedAt);

            var credentialWritten = false;
            try
            {
                if (replaceCredential)
                {
                    await _credentialStore.WriteAsync(
                        device.CredentialTarget,
                        device.Username,
                        password!,
                        cancellationToken);
                    credentialWritten = true;
                }

                await _deviceStore.UpsertAsync(device, cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                if (credentialWritten)
                {
                    var credentialState = await RestoreCredentialAsync(
                        normalized.Id,
                        existing,
                        credentialTarget,
                        previousPassword);
                    if (credentialState is CredentialState.CleanupRequired or CredentialState.Unknown)
                    {
                        throw new DeviceCredentialRecoveryCanceledException(
                            credentialState,
                            cancellationToken);
                    }
                }

                throw;
            }
            catch (DeviceStoreConflictException)
            {
                if (credentialWritten)
                {
                    var credentialState = await RestoreCredentialAsync(
                        normalized.Id,
                        existing,
                        credentialTarget,
                        previousPassword);
                    return Failure(
                        DeviceConfigurationError.DeviceConflict,
                        credentialState);
                }

                return Failure(DeviceConfigurationError.DeviceConflict);
            }
            catch (Exception)
            {
                if (credentialWritten)
                {
                    var credentialState = await RestoreCredentialAsync(
                        normalized.Id,
                        existing,
                        credentialTarget,
                        previousPassword);
                    return Failure(
                        DeviceConfigurationError.StorageUnavailable,
                        credentialState);
                }

                return Failure(
                    DeviceConfigurationError.StorageUnavailable,
                    replaceCredential ? CredentialState.Unknown : CredentialState.Unchanged);
            }

            var committedCredentialState = replaceCredential
                ? CredentialState.Committed
                : CredentialState.Unchanged;
            if (migratingCredential)
            {
                if (IsSafelyOwnedCredentialTarget(existing!.CredentialTarget, normalized.Id))
                {
                    if (!await TryDeleteCredentialAsync(
                            normalized.Id,
                            existing.CredentialTarget))
                    {
                        committedCredentialState = CredentialState.CleanupRequired;
                    }
                }
                else
                {
                    committedCredentialState = CredentialState.CleanupRequired;
                }
            }

            if (existing is null || endpointChanged)
            {
                _observations.TryRemove(device.Id, out _);
            }

            return Success(device, committedCredentialState);
        }
        finally
        {
            await deviceLease.DisposeAsync();
            if (createLockTaken)
            {
                _createLock.Release();
            }
        }
    }

    public async Task<DeviceCertificateObservationResult> ObserveCertificateAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty)
        {
            return ObservationFailure(DeviceConfigurationError.InvalidInput);
        }

        var deviceLease = await _operationLock.AcquireAsync(deviceId, cancellationToken);
        try
        {
            _observations.TryRemove(deviceId, out _);
            var device = await FindDeviceAsync(deviceId, cancellationToken);
            if (device.Error != DeviceConfigurationError.None)
            {
                return ObservationFailure(device.Error);
            }

            string fingerprint;
            try
            {
                fingerprint = await _gateway.ObserveCertificateSha256Async(
                    device.Device!.ToEndpoint(),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return ObservationFailure(DeviceConfigurationError.GatewayUnavailable);
            }

            if (!IsSha256Fingerprint(fingerprint))
            {
                return ObservationFailure(DeviceConfigurationError.CertificateObservationInvalid);
            }

            _observations[deviceId] = new CertificateObservation(
                EndpointKey.From(device.Device!),
                fingerprint);
            return new DeviceCertificateObservationResult(
                true,
                fingerprint,
                DeviceConfigurationError.None);
        }
        finally
        {
            await deviceLease.DisposeAsync();
        }
    }

    public async Task<DeviceConfigurationOperationResult> TrustObservedCertificateAsync(
        Guid deviceId,
        string? fingerprintSha256,
        CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty || !IsSha256Fingerprint(fingerprintSha256))
        {
            return Failure(DeviceConfigurationError.InvalidInput);
        }

        var deviceLease = await _operationLock.AcquireAsync(deviceId, cancellationToken);
        try
        {
            var found = await FindDeviceAsync(deviceId, cancellationToken);
            if (found.Error != DeviceConfigurationError.None)
            {
                return Failure(found.Error);
            }

            if (!_observations.TryGetValue(deviceId, out var observation)
                || observation.Endpoint != EndpointKey.From(found.Device!))
            {
                return Failure(DeviceConfigurationError.CertificateObservationRequired);
            }

            if (!string.Equals(
                    observation.FingerprintSha256,
                    fingerprintSha256,
                    StringComparison.Ordinal))
            {
                return Failure(DeviceConfigurationError.CertificateObservationMismatch);
            }

            var trusted = found.Device! with
            {
                TrustedCertificateSha256 = observation.FingerprintSha256,
            };

            try
            {
                await _deviceStore.UpsertAsync(trusted, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Failure(DeviceConfigurationError.StorageUnavailable);
            }

            return Success(trusted);
        }
        finally
        {
            await deviceLease.DisposeAsync();
        }
    }

    public async Task<DeviceConfigurationOperationResult> ProbeAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty)
        {
            return Failure(DeviceConfigurationError.InvalidInput);
        }

        var deviceLease = await _operationLock.AcquireAsync(deviceId, cancellationToken);
        try
        {
            if (TryGetCredentialQuarantine(deviceId, out var quarantineState))
            {
                return Failure(
                    DeviceConfigurationError.StorageUnavailable,
                    quarantineState);
            }

            var found = await FindDeviceAsync(deviceId, cancellationToken);
            if (found.Error != DeviceConfigurationError.None)
            {
                return Failure(found.Error);
            }

            var device = found.Device!;
            if (device.TrustedCertificateSha256 is null
                || !_observations.TryGetValue(deviceId, out var observation)
                || observation.Endpoint != EndpointKey.From(device)
                || !string.Equals(
                    observation.FingerprintSha256,
                    device.TrustedCertificateSha256,
                    StringComparison.Ordinal))
            {
                return Failure(DeviceConfigurationError.CertificateNotTrusted);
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
                return Failure(DeviceConfigurationError.StorageUnavailable);
            }

            if (string.IsNullOrEmpty(password))
            {
                return Failure(DeviceConfigurationError.CredentialUnavailable);
            }

            (DeviceIdentity Identity, DeviceCapabilities Capabilities) probe;
            try
            {
                probe = await _gateway.ProbeAsync(
                    device.ToEndpoint(),
                    password,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Failure(DeviceConfigurationError.GatewayUnavailable);
            }

            if (!IsValidIdentity(probe.Identity)
                || probe.Capabilities is null
                || device.DoorNumber > probe.Identity.DoorCount)
            {
                return Failure(DeviceConfigurationError.GatewayUnavailable);
            }

            var updated = device with
            {
                Identity = probe.Identity,
                Capabilities = probe.Capabilities,
                LastConnectedAt = _timeProvider.GetUtcNow(),
            };

            try
            {
                await _deviceStore.UpsertAsync(updated, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Failure(DeviceConfigurationError.StorageUnavailable);
            }

            return Success(updated);
        }
        finally
        {
            await deviceLease.DisposeAsync();
        }
    }

    private async Task<CredentialState> RestoreCredentialAsync(
        Guid deviceId,
        DeviceConfiguration? existing,
        string credentialTarget,
        string? previousPassword)
    {
        var restoresExistingPassword = existing is not null
            && string.Equals(
                existing.CredentialTarget,
                credentialTarget,
                StringComparison.Ordinal)
            && previousPassword is not null;
        var failureState = restoresExistingPassword
            ? CredentialState.Unknown
            : CredentialState.CleanupRequired;
        var completed = restoresExistingPassword
            ? await TryCompleteCredentialOperationAsync(
                deviceId,
                failureState,
                token =>
                    _credentialStore.WriteAsync(
                        credentialTarget,
                        existing!.Username,
                        previousPassword!,
                        token))
            : await TryCompleteCredentialOperationAsync(
                deviceId,
                failureState,
                token =>
                    _credentialStore.DeleteAsync(credentialTarget, token));
        if (completed)
        {
            return CredentialState.Restored;
        }

        return failureState;
    }

    private Task<bool> TryDeleteCredentialAsync(
        Guid deviceId,
        string credentialTarget) =>
        TryCompleteCredentialOperationAsync(
            deviceId,
            CredentialState.CleanupRequired,
            token =>
                _credentialStore.DeleteAsync(credentialTarget, token));

    private async Task<bool> TryCompleteCredentialOperationAsync(
        Guid deviceId,
        CredentialState failureState,
        Func<CancellationToken, Task> operation)
    {
        Task? operationTask = null;
        using var timeout = new CancellationTokenSource(
            _credentialRecoveryTimeout,
            _timeProvider);
        try
        {
            operationTask = operation(timeout.Token);
            await operationTask.WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception)
        {
            if (operationTask is not null)
            {
                if (timeout.IsCancellationRequested)
                {
                    QuarantineCredentialOperation(
                        deviceId,
                        operationTask,
                        failureState);
                }
                else
                {
                    _ = ObserveCredentialOperationAsync(operationTask);
                }
            }

            return false;
        }
    }

    private bool TryGetCredentialQuarantine(
        Guid deviceId,
        out CredentialState credentialState)
    {
        while (_credentialQuarantines.TryGetValue(deviceId, out var quarantine))
        {
            if (!quarantine.Operation.IsCompletedSuccessfully)
            {
                credentialState = quarantine.CredentialState;
                return true;
            }

            RemoveCredentialQuarantine(deviceId, quarantine);
        }

        credentialState = CredentialState.Unchanged;
        return false;
    }

    private void QuarantineCredentialOperation(
        Guid deviceId,
        Task operation,
        CredentialState credentialState)
    {
        var quarantine = new PendingCredentialOperation(operation, credentialState);
        if (_credentialQuarantines.TryAdd(deviceId, quarantine))
        {
            _ = ObserveCredentialOperationAsync(deviceId, quarantine);
            return;
        }

        _ = ObserveCredentialOperationAsync(operation);
    }

    private async Task ObserveCredentialOperationAsync(
        Guid deviceId,
        PendingCredentialOperation quarantine)
    {
        try
        {
            await quarantine.Operation.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        RemoveCredentialQuarantine(deviceId, quarantine);
    }

    private void RemoveCredentialQuarantine(
        Guid deviceId,
        PendingCredentialOperation quarantine) =>
        ((ICollection<KeyValuePair<Guid, PendingCredentialOperation>>)
            _credentialQuarantines).Remove(new(deviceId, quarantine));

    private static async Task ObserveCredentialOperationAsync(Task operation)
    {
        try
        {
            await operation.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The stable result already reports recovery or cleanup uncertainty.
        }
    }

    private async Task<(DeviceConfiguration? Device, DeviceConfigurationError Error)> FindDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var device = await _deviceStore.FindByIdAsync(deviceId, cancellationToken);
            return device is null
                ? (null, DeviceConfigurationError.DeviceNotFound)
                : (device, DeviceConfigurationError.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, DeviceConfigurationError.StorageUnavailable);
        }
    }

    private static bool TryNormalize(
        DeviceConfigurationInput? input,
        string? password,
        out DeviceConfigurationInput normalized,
        out bool replaceCredential)
    {
        normalized = null!;
        replaceCredential = password?.Length > 0;
        if (input is null
            || password is null
            || input.Id == Guid.Empty
            || !string.Equals(input.Scheme, RequiredScheme, StringComparison.OrdinalIgnoreCase)
            || !TryNormalizeHost(input.Host, out var host)
            || input.Port is < 1 or > 65_535
            || input.DoorNumber < 1
            || input.Timeout < MinimumTimeout
            || input.Timeout > MaximumTimeout
            || !IsBoundedText(input.Name, MaximumNameLength)
            || !IsBoundedText(input.Username, MaximumUsernameLength)
            || (replaceCredential && string.IsNullOrWhiteSpace(password))
            || password?.Length > MaximumPasswordLength)
        {
            return false;
        }

        normalized = input with
        {
            Name = input.Name.Trim(),
            Scheme = RequiredScheme,
            Host = host,
            Username = input.Username.Trim(),
        };
        return true;
    }

    private static bool TryNormalizeHost(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
            || value.Length > MaximumHostLength
            || value.IndexOfAny(['@', '/', '\\', '?', '#']) >= 0)
        {
            return false;
        }

        if (IPAddress.TryParse(value, out var address))
        {
            normalized = address.ToString();
            return true;
        }

        if (value.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var dnsHost = value;
        if (dnsHost[^1] == '.')
        {
            dnsHost = dnsHost[..^1];
            if (dnsHost.Length == 0 || dnsHost[^1] == '.')
            {
                return false;
            }
        }

        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(dnsHost);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (ascii.Length is < 1 or > 253)
        {
            return false;
        }

        foreach (var label in ascii.Split('.'))
        {
            if (label.Length is < 1 or > 63
                || label[0] == '-'
                || label[^1] == '-'
                || label.Any(static character =>
                    !(character is >= 'a' and <= 'z'
                        or >= 'A' and <= 'Z'
                        or >= '0' and <= '9'
                        or '-')))
            {
                return false;
            }
        }

        normalized = ascii.ToLowerInvariant();
        return true;
    }

    private static bool IsBoundedText(string? value, int maximumLength) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= maximumLength
        && !value.Any(char.IsControl)
        && !string.IsNullOrWhiteSpace(value.Trim());

    private static bool IsSha256Fingerprint(string? value) =>
        value is { Length: Sha256HexLength }
        && value.All(static character =>
            character is >= '0' and <= '9'
                or >= 'A' and <= 'F'
                or >= 'a' and <= 'f');

    private static bool IsValidIdentity(DeviceIdentity? identity) =>
        identity is not null
        && IsBoundedText(identity.Model, 128)
        && IsBoundedText(identity.FirmwareVersion, 128)
        && identity.DoorCount >= 1;

    private static bool EndpointMatches(
        DeviceConfiguration existing,
        DeviceConfigurationInput input) =>
        EndpointKey.From(existing) == new EndpointKey(
            input.Scheme,
            input.Host,
            input.Port);

    private static string CreateCredentialTarget(Guid deviceId) =>
        $"{CredentialTargetPrefix}{deviceId:D}";

    private static bool IsSafelyOwnedCredentialTarget(string target, Guid deviceId)
    {
        if (!target.StartsWith(CredentialTargetPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = target[CredentialTargetPrefix.Length..];
        if (!string.Equals(suffix, suffix.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        return TryParseKnownGuidFormat(suffix, out var parsed) && parsed == deviceId;
    }

    private static bool TryParseKnownGuidFormat(string value, out Guid parsed)
    {
        foreach (var format in new[] { "D", "N", "B", "P" })
        {
            if (Guid.TryParseExact(value, format, out parsed))
            {
                return true;
            }
        }

        parsed = Guid.Empty;
        return false;
    }

    private static DeviceConfigurationOperationResult Success(
        DeviceConfiguration device,
        CredentialState credentialState = CredentialState.Unchanged) =>
        new(true, device, DeviceConfigurationError.None, credentialState);

    private static DeviceConfigurationOperationResult Failure(
        DeviceConfigurationError error,
        CredentialState credentialState = CredentialState.Unchanged) =>
        new(false, null, error, credentialState);

    private static DeviceCertificateObservationResult ObservationFailure(
        DeviceConfigurationError error) =>
        new(false, null, error);

    private sealed record CertificateObservation(
        EndpointKey Endpoint,
        string FingerprintSha256);

    private sealed class PendingCredentialOperation
    {
        public PendingCredentialOperation(
            Task operation,
            CredentialState credentialState)
        {
            Operation = operation;
            CredentialState = credentialState;
        }

        public Task Operation { get; }

        public CredentialState CredentialState { get; }
    }

    private readonly record struct EndpointKey(string Scheme, string Host, int Port)
    {
        public static EndpointKey From(DeviceConfiguration device) => new(
            device.Scheme.ToLowerInvariant(),
            device.Address.ToLowerInvariant(),
            device.Port);
    }
}
