using DsControl.Contracts;
using DsControl.Core.Backup;
using DsControl.Service.Composition;
using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.Core.Security;
using DsControl.Infrastructure.Persistence;
using DsControl.Infrastructure.Security;
using DsControl.Service.Provisioning;
using DsControl.Service.Scheduling;
using StreamJsonRpc;

namespace DsControl.Service.Rpc;

public static class RpcErrorCodes
{
    public const int AuthenticationRequired = 1001;
    public const int InvalidRequest = 1002;
    public const int DeviceNotFound = 1003;
    public const int ServiceUnhealthy = 1004;
    public const int CredentialRecoveryRequired = 1005;
    public const int CertificateTrustRequired = 1006;
    public const int GatewayUnavailable = 1007;
    public const int DeviceConflict = 1008;
    public const int CredentialUnavailable = 1009;
    public const int StorageUnavailable = 1010;
    public const int MaintenanceMode = 1011;
    public const int ReauthenticationFailed = 1012;
    public const int DatabaseRecoveryRequired = 1013;
}

public static class RpcSafeErrors
{
    public const string AuthenticationRequired = "AUTH_REQUIRED";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string AdministratorAlreadyExists = "ADMINISTRATOR_EXISTS";
    public const string BootstrapTokenRequired = "BOOTSTRAP_TOKEN_REQUIRED";
    public const string DeviceNotFound = "DEVICE_NOT_FOUND";
    public const string ServiceUnhealthy = "SERVICE_UNHEALTHY";
    public const string CredentialRecoveryRequired = "CREDENTIAL_RECOVERY_REQUIRED";
    public const string CertificateObservationRequired = "CERTIFICATE_OBSERVATION_REQUIRED";
    public const string CertificateObservationMismatch = "CERTIFICATE_OBSERVATION_MISMATCH";
    public const string CertificateNotTrusted = "CERTIFICATE_NOT_TRUSTED";
    public const string CredentialUnavailable = "CREDENTIAL_UNAVAILABLE";
    public const string GatewayUnavailable = "GATEWAY_UNAVAILABLE";
    public const string ConfirmationRequired = "CONFIRMATION_REQUIRED";
    public const string AcceptedUnconfirmed = "ACCEPTED_UNCONFIRMED";
    public const string DeviceRejected = "DEVICE_REJECTED";
    public const string OperationCanceled = "OPERATION_CANCELED";
    public const string AuditUnavailable = "AUDIT_UNAVAILABLE";
    public const string DeviceConflict = "DEVICE_CONFLICT";
    public const string StorageUnavailable = "STORAGE_UNAVAILABLE";
    public const string MaintenanceMode = "MAINTENANCE_MODE";
    public const string DatabaseRecoveryRequired = "DATABASE_RECOVERY_REQUIRED";
    public const string ManualCloseOverrideFailed = "MANUAL_CLOSE_OVERRIDE_FAILED";
    public const string ManualCloseOverrideExpired = "MANUAL_CLOSE_OVERRIDE_EXPIRED";
}

public sealed partial class DsControlRpcService : IDsControlRpc
{
    private readonly ILogger<DsControlRpcService>? _logger;
    private readonly IBackupService? _backups;
    private readonly MaintenanceGate _maintenance;
    private readonly IUserStore _userStore;
    private readonly AuthenticationService _authentication;
    private readonly SessionStore _sessions;
    private readonly DeviceConfigurationService _configuration;
    private readonly DoorControlService _doorControl;
    private readonly IDeviceStore _deviceStore;
    private readonly IDeviceCredentialStore _credentialStore;
    private readonly IHikvisionGateway _gateway;
    private readonly EfScheduleStore? _scheduleStore;
    private readonly IScheduleExecutionStore? _scheduleExecutionStore;
    private readonly DevicePlanSyncService? _devicePlanSync;
    private readonly ScheduleValidator? _scheduleValidator;
    private readonly LocalScheduleWakeSignal? _scheduleWakeSignal;
    private readonly EfAuditQueryStore? _auditQueryStore;
    private readonly AuditCsvExporter? _auditCsvExporter;
    private readonly EfAlertQueryStore? _alertQueryStore;
    private readonly IAuditLog? _auditLog;
    private readonly TimeProvider _timeProvider;
    private readonly DeviceOperationLock _deviceOperationLock;
    private readonly IBootstrapTokenStore? _bootstrapTokens;
    private readonly IServiceProvisioner? _provisioner;
    private readonly SemaphoreSlim _scheduleMutationLock = new(1, 1);
    private readonly object _lastDoorStatusLock = new();
    private sealed record DoorKey(Guid Id, string Scheme, string Address, int Port, int Door, string? Certificate)
    {
        public static DoorKey From(DeviceConfiguration device) => new(device.Id, device.Scheme, device.Address,
            device.Port, device.DoorNumber, device.TrustedCertificateSha256);
    }

    private DoorKey? _lastDoorKey;
    private DateTimeOffset _lastDoorObservedAt;
    private DoorStatus? _lastDoorStatus;

    public DsControlRpcService(
        IUserStore userStore,
        AuthenticationService authentication,
        SessionStore sessions,
        DeviceConfigurationService configuration,
        DoorControlService doorControl,
        IDeviceStore deviceStore,
        IDeviceCredentialStore credentialStore,
        IHikvisionGateway gateway,
        EfScheduleStore? scheduleStore = null,
        IScheduleExecutionStore? scheduleExecutionStore = null,
        DevicePlanSyncService? devicePlanSync = null,
        ScheduleValidator? scheduleValidator = null,
        LocalScheduleWakeSignal? scheduleWakeSignal = null,
        EfAuditQueryStore? auditQueryStore = null,
        AuditCsvExporter? auditCsvExporter = null,
        EfAlertQueryStore? alertQueryStore = null,
        IAuditLog? auditLog = null,
        TimeProvider? timeProvider = null,
        DeviceOperationLock? deviceOperationLock = null,
        IBootstrapTokenStore? bootstrapTokens = null,
        IServiceProvisioner? provisioner = null,
        IBackupService? backups = null,
        MaintenanceGate? maintenance = null,
        ILogger<DsControlRpcService>? logger = null)
    {
        _userStore = userStore ?? throw new ArgumentNullException(nameof(userStore));
        _authentication = authentication ?? throw new ArgumentNullException(nameof(authentication));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _doorControl = doorControl ?? throw new ArgumentNullException(nameof(doorControl));
        _deviceStore = deviceStore ?? throw new ArgumentNullException(nameof(deviceStore));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _scheduleStore = scheduleStore;
        _scheduleExecutionStore = scheduleExecutionStore;
        _devicePlanSync = devicePlanSync;
        _scheduleValidator = scheduleValidator;
        _scheduleWakeSignal = scheduleWakeSignal;
        _auditQueryStore = auditQueryStore;
        _auditCsvExporter = auditCsvExporter;
        _alertQueryStore = alertQueryStore;
        _auditLog = auditLog;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _deviceOperationLock = deviceOperationLock ?? new DeviceOperationLock();
        _bootstrapTokens = bootstrapTokens;
        _provisioner = provisioner;
        _logger = logger;
        _backups = backups;
        _maintenance = maintenance ?? new MaintenanceGate();
    }

    public async Task<BootstrapStatus> GetBootstrapStatusAsync(
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        try
        {
            var exists = await _userStore.AdministratorExistsAsync(cancellationToken);
            return new BootstrapStatus(exists, ApiVersion.Current);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.ServiceUnhealthy, RpcSafeErrors.ServiceUnhealthy);
        }
    }

    public async Task<LoginResponse> CreateAdministratorAsync(
        CreateAdministratorRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            return LoginFailure(RpcSafeErrors.InvalidRequest);
        }

        try
        {
            if (await _userStore.AdministratorExistsAsync(cancellationToken))
            {
                return LoginFailure(RpcSafeErrors.AdministratorAlreadyExists);
            }

            // The bootstrap credential is the only proof that the caller can already act as a
            // local administrator. Without it, whichever local user connected first on a freshly
            // installed machine would permanently own the access-control system. It is only
            // honored while provisioning verified its storage is locked down.
            if (_provisioner?.IsBootstrapAvailable != true
                || _bootstrapTokens is null
                || !_bootstrapTokens.Matches(request.BootstrapToken))
            {
                return LoginFailure(RpcSafeErrors.BootstrapTokenRequired);
            }

            var result = await _authentication.BootstrapAdministratorAsync(
                request.Username,
                request.Password,
                cancellationToken);
            if (!result.Succeeded)
            {
                return LoginFailure(MapAuthenticationError(result.Error));
            }

            // One-shot: a consumed credential must not authorize a second administrator later.
            _bootstrapTokens.Delete();
            return CreateSession(result.UserId!.Value);
        }        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return LoginFailure(RpcSafeErrors.ServiceUnhealthy);
        }
    }

    public async Task<LoginResponse> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            return LoginFailure(RpcSafeErrors.InvalidCredentials);
        }

        try
        {
            var result = await _authentication.LoginAsync(
                request.Username,
                request.Password,
                cancellationToken);
            return result.Succeeded
                ? CreateSession(result.UserId!.Value)
                : LoginFailure(MapAuthenticationError(result.Error));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return LoginFailure(RpcSafeErrors.ServiceUnhealthy);
        }
    }

    public Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        cancellationToken.ThrowIfCancellationRequested();
        _ = RequireSession(sessionToken);
        _sessions.Revoke(sessionToken);
        return Task.CompletedTask;
    }

    public async Task<DeviceDto> SaveDeviceAsync(
        SaveDeviceRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        var createOnly = request.Id.GetValueOrDefault() == Guid.Empty;
        var id = createOnly
            ? Guid.NewGuid()
            : request.Id.GetValueOrDefault();
        try
        {
            var result = await _configuration.SaveAsync(
                new DeviceConfigurationInput(
                    id,
                    request.Name,
                    request.Scheme,
                    request.Address,
                    request.Port,
                    request.DoorNumber,
                    request.Username,
                    TimeSpan.FromSeconds(request.TimeoutSeconds),
                    Enabled: true,
                    CreateOnly: createOnly),
                request.Password,
                cancellationToken);
            ThrowIfCredentialRecoveryRequired(result);
            if (!result.Succeeded || result.Device is null)
            {
                throw MapConfigurationError(result.Error);
            }

            return MapDevice(result.Device);
        }
        catch (DeviceCredentialRecoveryCanceledException)
        {
            throw RpcError(
                RpcErrorCodes.CredentialRecoveryRequired,
                RpcSafeErrors.CredentialRecoveryRequired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LocalRpcException)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.ServiceUnhealthy, RpcSafeErrors.ServiceUnhealthy);
        }
    }

    public async Task<CertificateObservationResponse> ObserveCertificateAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        _ = RequireSession(sessionToken);
        try
        {
            var result = await _configuration.ObserveCertificateAsync(deviceId, cancellationToken);
            if (!result.Succeeded || result.FingerprintSha256 is null)
            {
                throw MapConfigurationError(result.Error);
            }

            var device = await _deviceStore.FindByIdAsync(deviceId, cancellationToken)
                ?? throw RpcError(RpcErrorCodes.DeviceNotFound, RpcSafeErrors.DeviceNotFound);
            var decision = CertificateTrustPolicy.Evaluate(
                device.TrustedCertificateSha256,
                result.FingerprintSha256);
            return new CertificateObservationResponse(
                deviceId,
                result.FingerprintSha256,
                MapCertificateDecision(decision));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LocalRpcException)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.GatewayUnavailable, RpcSafeErrors.GatewayUnavailable);
        }
    }

    public async Task<ProbeResponse> TestConnectionAsync(
        string sessionToken, Guid deviceId, CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        return await TestConnectionCoreAsync(sessionToken, deviceId, cancellationToken);
    }

    private async Task<ProbeResponse> TestConnectionCoreAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        _ = RequireSession(sessionToken);
        try
        {
            var result = await _configuration.ProbeAsync(deviceId, cancellationToken);
            if (RequiresCredentialRecovery(result))
            {
                return ProbeFailure(RpcSafeErrors.CredentialRecoveryRequired);
            }

            if (!result.Succeeded || result.Device is null)
            {
                return ProbeFailure(MapConfigurationSafeError(result.Error));
            }

            return new ProbeResponse(
                true,
                result.Device.Identity,
                result.Device.Capabilities,
                result.Device.TrustedCertificateSha256,
                CertificateTrusted: true,
                null);
        }
        catch (DeviceCredentialRecoveryCanceledException)
        {
            return ProbeFailure(RpcSafeErrors.CredentialRecoveryRequired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ProbeFailure(RpcSafeErrors.ServiceUnhealthy);
        }
    }

    public async Task TrustCertificateAsync(
        TrustCertificateRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        try
        {
            var result = await _configuration.TrustObservedCertificateAsync(
                request.DeviceId,
                request.CertificateSha256,
                cancellationToken);
            ThrowIfCredentialRecoveryRequired(result);
            if (!result.Succeeded)
            {
                throw MapConfigurationError(result.Error);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LocalRpcException)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.ServiceUnhealthy, RpcSafeErrors.ServiceUnhealthy);
        }
    }

    public Task<OverviewResponse> GetOverviewAsync(string sessionToken, CancellationToken cancellationToken) =>
        LoadOverviewAsync(sessionToken, renew: true, cancellationToken);

    public Task<OverviewResponse> PollOverviewAsync(string sessionToken, CancellationToken cancellationToken) =>
        LoadOverviewAsync(sessionToken, renew: false, cancellationToken);

    private async Task<OverviewResponse> LoadOverviewAsync(
        string sessionToken, bool renew, CancellationToken cancellationToken)
    {
        using var lease = _maintenance.Enter();
        _ = RequireSession(sessionToken, renew);
        var refreshedAt = _timeProvider.GetUtcNow();
        DeviceConfiguration? device;
        try
        {
            device = await _deviceStore.FindVisibleAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return await CreateOverviewAsync(
                null,
                null,
                "Unavailable",
                refreshedAt,
                cancellationToken);
        }

        if (device is null)
        {
            return await CreateOverviewAsync(
                null,
                null,
                "Unconfigured",
                refreshedAt,
                cancellationToken);
        }

        DeviceDto deviceDto;
        try
        {
            deviceDto = MapDevice(device);
        }
        catch (Exception)
        {
            return await CreateOverviewAsync(
                null,
                null,
                "Unavailable",
                refreshedAt,
                cancellationToken);
        }

        DoorStatus? status = null;
        var networkState = device.TrustedCertificateSha256 is null
            ? "Untrusted"
            : "Offline";
        if (device.TrustedCertificateSha256 is null)
        {
            return await CreateOverviewAsync(
                deviceDto,
                null,
                networkState,
                refreshedAt,
                cancellationToken);
        }

        try
        {
            var password = await _credentialStore.ReadPasswordAsync(
                device.CredentialTarget,
                cancellationToken);
            if (!string.IsNullOrEmpty(password))
            {
                status = await _gateway.GetDoorStatusAsync(
                    device.ToEndpoint(),
                    password,
                    cancellationToken);
                networkState = "Online";
                lock (_lastDoorStatusLock)
                {
                    _lastDoorKey = DoorKey.From(device);
                    _lastDoorObservedAt = refreshedAt;
                    _lastDoorStatus = status;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            lock (_lastDoorStatusLock)
            {
                if (_lastDoorKey == DoorKey.From(device))
                {
                    status = _lastDoorStatus;
                    refreshedAt = _lastDoorObservedAt;
                }
            }
            networkState = "Offline";
        }

        return await CreateOverviewAsync(
            deviceDto,
            status,
            networkState,
            refreshedAt,
            cancellationToken);
    }

    public async Task<DeviceConnectionTestResponse> TestDeviceConnectionAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        var startedAt = _timeProvider.GetTimestamp();
        var result = await TestConnectionCoreAsync(sessionToken, deviceId, cancellationToken);
        var latency = checked((long)Math.Round(
            _timeProvider.GetElapsedTime(startedAt).TotalMilliseconds));
        return new DeviceConnectionTestResponse(
            result.Succeeded,
            result.Succeeded ? "Online" : "Offline",
            latency,
            result.Error);
    }

    public async Task<DeviceInformationResponse> ReadDeviceInformationAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        var result = await TestConnectionCoreAsync(sessionToken, deviceId, cancellationToken);
        if (!result.Succeeded || result.Identity is null || result.Capabilities is null)
        {
            return new DeviceInformationResponse(
                false,
                null,
                null,
                null,
                result.Error ?? RpcSafeErrors.GatewayUnavailable);
        }

        DoorStatus? doorStatus = null;
        try
        {
            var device = await _deviceStore.FindVisibleAsync(cancellationToken);
            if (device is not null && device.Id == deviceId)
            {
                var password = await _credentialStore.ReadPasswordAsync(
                    device.CredentialTarget,
                    cancellationToken);
                if (!string.IsNullOrEmpty(password))
                {
                    doorStatus = await _gateway.GetDoorStatusAsync(
                        device.ToEndpoint(),
                        password,
                        cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            doorStatus = null;
        }

        return new DeviceInformationResponse(
            true,
            result.Identity,
            result.Capabilities,
            doorStatus,
            null);
    }

    private async Task<OverviewResponse> CreateOverviewAsync(
        DeviceDto? device,
        DoorStatus? doorStatus,
        string networkState,
        DateTimeOffset refreshedAt,
        CancellationToken cancellationToken)
    {
        var todayPlan = await LoadTodayPlanAsync(_timeProvider.GetUtcNow(), cancellationToken);
        var recentEvents = await LoadRecentEventsAsync(cancellationToken);
        var alerts = await LoadAlertsAsync(cancellationToken);
        return new OverviewResponse(
            device,
            doorStatus,
            _doorControl.IsHealthy,
            networkState,
            refreshedAt,
            todayPlan,
            recentEvents,
            alerts.Count,
            alerts.OrderByDescending(alert => SeverityRank(alert.Severity))
                .Select(alert => alert.Severity)
                .FirstOrDefault());
    }

    private async Task<IReadOnlyList<TodayPlanItemDto>> LoadTodayPlanAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_scheduleStore is null)
        {
            return [];
        }

        try
        {
            var evaluator = new ScheduleEvaluator();
            var schedules = await _scheduleStore.ListAsync(cancellationToken);
            return schedules
                .Where(record => record.Definition.Enabled || record.ActiveLocalSchedule is not null)
                .Select(record => MapTodayPlan(record, evaluator, now))
                .ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
        }
    }

    private async Task<IReadOnlyList<RecentEventDto>> LoadRecentEventsAsync(
        CancellationToken cancellationToken)
    {
        if (_auditQueryStore is null)
        {
            return [];
        }

        try
        {
            var page = await _auditQueryStore.QueryAsync(
                new AuditQueryOptions(
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    1,
                    5),
                cancellationToken);
            return page.Items.Select(item => new RecentEventDto(
                item.Timestamp,
                item.Operator,
                item.Device,
                item.Source,
                item.Action,
                item.Outcome,
                item.SafeError,
                item.CorrelationId)).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
        }
    }

    private async Task<IReadOnlyList<AlertQueryItem>> LoadAlertsAsync(
        CancellationToken cancellationToken)
    {
        if (_alertQueryStore is null)
        {
            return [];
        }

        try
        {
            return await _alertQueryStore.ListActiveAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
        }
    }

    private static TodayPlanItemDto MapTodayPlan(
        ScheduleRecord record,
        ScheduleEvaluator evaluator,
        DateTimeOffset now)
    {
        if (record.ActiveLocalSchedule is { } active)
            record = record with { Definition = active.Definition, SyncState = ScheduleSyncState.Synced };
        if (record.SyncState != ScheduleSyncState.Synced)
        {
            return new TodayPlanItemDto(
                record.Definition.Id,
                record.Definition.Name,
                record.Definition.Mode.ToString(),
                record.SyncState.ToString(),
                "Inactive",
                null,
                null);
        }

        var current = evaluator.GetDesiredState(record.Definition, now);
        var next = FindNextTransition(record.Definition, evaluator, now, current);
        return new TodayPlanItemDto(
            record.Definition.Id,
            record.Definition.Name,
            record.Definition.Mode.ToString(),
            record.SyncState.ToString(),
            current.ToString(),
            next?.At.ToString("O"),
            next?.State.ToString());
    }

    private static (DateTimeOffset At, DesiredDoorState State)? FindNextTransition(
        ScheduleDefinition schedule,
        ScheduleEvaluator evaluator,
        DateTimeOffset now,
        DesiredDoorState current)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        for (var dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            var date = DateOnly.FromDateTime(localNow.Date).AddDays(dayOffset);
            var segments = EffectiveSegments(schedule, date);
            foreach (var seconds in segments
                         .SelectMany(segment => new[] { segment.Begin.Seconds, segment.End.Seconds })
                         .Distinct()
                         .Order())
            {
                var localDateTime = date.ToDateTime(TimeOnly.MinValue)
                    .AddSeconds(seconds);
                var candidate = new DateTimeOffset(
                    localDateTime,
                    zone.GetUtcOffset(localDateTime));
                if (candidate <= localNow)
                {
                    continue;
                }

                var state = evaluator.GetDesiredState(schedule, candidate);
                if (state != current)
                {
                    return (candidate, state);
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<ScheduleSegment> EffectiveSegments(
        ScheduleDefinition schedule,
        DateOnly date)
    {
        var holiday = schedule.Holidays.FirstOrDefault(item =>
            item.BeginDate <= date && item.EndDate >= date);
        return holiday?.Segments
            ?? schedule.WeeklyRules.FirstOrDefault(rule =>
                rule.Day == date.DayOfWeek)?.Segments
            ?? [];
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "Critical" => 3,
        "Warning" => 2,
        _ => 1,
    };

    public async Task<DoorCommandResponse> ExecuteDoorCommandAsync(
        DoorCommandRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        var correlationId = Guid.NewGuid();
        var controlRequest = new DoorControlRequest(request.DeviceId, request.DoorNumber, session.UserId,
            request.Command, request.ConfirmationGranted, correlationId);
        var executionStarted = false;
        await _scheduleMutationLock.WaitAsync(cancellationToken);
        try
        {
            if (request.Command == DoorCommand.Close)
            {
                var prepared = await PrepareManualCloseAsync(request, session.UserId!.Value, cancellationToken);
                var overrideError = prepared.Error;
                if (overrideError is not null)
                {
                    var rejected = await _doorControl.RecordRejectedAsync(controlRequest, overrideError);
                    return new DoorCommandResponse(CommandOutcome.Failed, null, correlationId,
                        rejected.AuditDisposition == AuditDisposition.Failed ? RpcSafeErrors.AuditUnavailable : overrideError);
                }
                controlRequest = controlRequest with { ValidUntilUtc = prepared.ValidUntilUtc };
            }

            executionStarted = true;
            var result = await _doorControl.ExecuteAsync(controlRequest, cancellationToken);
            var error = result.AuditDisposition == AuditDisposition.Failed
                ? RpcSafeErrors.AuditUnavailable
                : MapDoorSafeError(result.SafeError);
            return new DoorCommandResponse(
                result.Outcome,
                result.Status,
                result.CorrelationId,
                error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!executionStarted)
                await _doorControl.RecordRejectedAsync(controlRequest, RpcSafeErrors.OperationCanceled);
            throw;
        }
        catch (Exception)
        {
            var error = RpcSafeErrors.ServiceUnhealthy;
            if (!executionStarted)
            {
                var rejected = await _doorControl.RecordRejectedAsync(controlRequest, error);
                if (rejected.AuditDisposition == AuditDisposition.Failed) error = RpcSafeErrors.AuditUnavailable;
            }
            return new DoorCommandResponse(
                CommandOutcome.Failed,
                null,
                correlationId,
                error);
        }
        finally
        {
            _scheduleMutationLock.Release();
        }
    }

    private async Task<(string? Error, DateTimeOffset? ValidUntilUtc)> PrepareManualCloseAsync(
        DoorCommandRequest request,
        Guid userId,
        CancellationToken cancellationToken)
    {
        if (_scheduleStore is null) return (null, null);
        var schedules = await _scheduleStore.ListAsync(cancellationToken);
        var devicePlans = schedules.Where(record => record.Definition.DeviceId == request.DeviceId
            && record.Definition.DoorNumber == request.DoorNumber
            && record.Definition.Mode == ExecutionMode.Device).ToArray();
        if (devicePlans.Any(record => record.SyncState is ScheduleSyncState.OutOfSync or ScheduleSyncState.PendingAdoption))
            return (DevicePlanSyncService.RequiresResyncError, null);
        var activePlans = devicePlans.Where(record => record.Definition.Enabled
            && record.SyncState == ScheduleSyncState.Synced).ToArray();
        if (activePlans.Length == 0) return (null, null);
        if (activePlans.Length != 1) return (RpcSafeErrors.ManualCloseOverrideFailed, null);

        var now = _timeProvider.GetUtcNow();
        var validUntil = ManualCloseOverride.GetPeriodEndUtc(activePlans[0].Definition, now);
        var temporary = ManualCloseOverride.Create(activePlans[0].Definition, now);
        if (temporary is null) return (null, validUntil);
        if (!_doorControl.IsHealthy) return (RpcSafeErrors.AuditUnavailable, null);
        var device = await _deviceStore.FindByIdAsync(request.DeviceId, cancellationToken);
        if (device is null || !device.Enabled) return (RpcSafeErrors.DeviceNotFound, null);
        if (device.DoorNumber != request.DoorNumber) return (RpcSafeErrors.InvalidRequest, null);

        var validator = Require(_scheduleValidator);
        if (validator.Validate(temporary.Definition, DeviceScheduleLimits.Hikvision341).Count > 0
            || validator.ValidateConflicts(schedules
                .Where(record => record.Definition.Id != temporary.Definition.Id)
                .Select(record => record.ActiveLocalSchedule?.Definition ?? record.Definition)
                .Append(temporary.Definition)).Count > 0)
            return (RpcSafeErrors.ManualCloseOverrideFailed, null);

        var sync = Require(_devicePlanSync);
        // Persist an unconfirmed intent before device writes so cancellation/restart cannot claim it is synced.
        await _scheduleStore.SaveAsync(temporary.Definition, ScheduleSyncState.OutOfSync,
            cancellationToken, DevicePlanSyncService.RequiresResyncError);
        var result = await sync.SyncAsync(temporary.Definition, adoptionConfirmed: false, cancellationToken,
            requireOwnedAssignment: true);
        var succeeded = result.State == ScheduleSyncState.Synced;
        var error = succeeded ? null : result.SafeError ?? RpcSafeErrors.ManualCloseOverrideFailed;
        await _scheduleStore.UpdateStateAsync(temporary.Definition.Id,
            succeeded ? ScheduleSyncState.Synced : ScheduleSyncState.OutOfSync, error, cancellationToken);
        await AppendMutationAuditAsync(userId, temporary.Definition, "ManualCloseOverride",
            succeeded ? "Succeeded" : "Failed", error, cancellationToken);
        if (!succeeded) return (error, null);
        return temporary.IsActive(_timeProvider.GetUtcNow())
            ? (null, validUntil) : (RpcSafeErrors.ManualCloseOverrideExpired, null);
    }

    public async Task<IReadOnlyList<ScheduleDto>> ListSchedulesAsync(
        string sessionToken,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        _ = RequireSession(sessionToken);
        var store = Require(_scheduleStore);
        var schedules = await store.ListAsync(cancellationToken);
        return schedules.Select(MapSchedule).ToArray();
    }

    public async Task<ScheduleDto?> GetScheduleAsync(
        string sessionToken,
        Guid scheduleId,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        _ = RequireSession(sessionToken);
        var record = await Require(_scheduleStore).GetAsync(scheduleId, cancellationToken);
        return record is null ? null : MapSchedule(record);
    }

    public async Task<ScheduleDto> SaveScheduleAsync(
        SaveScheduleRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        ScheduleDefinition definition;
        try
        {
            definition = MapSchedule(request.Schedule);
        }
        catch (Exception exception) when (exception is
            ArgumentException or FormatException or OverflowException)
        {
            throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
        }

        await _scheduleMutationLock.WaitAsync(cancellationToken);
        try
        {
            try
            {
                var store = Require(_scheduleStore);
                var validator = Require(_scheduleValidator);
                var validation = validator.Validate(
                    definition,
                    DeviceScheduleLimits.Hikvision341);
                var existing = await store.ListAsync(cancellationToken);
                var previous = existing.SingleOrDefault(
                    record => record.Definition.Id == definition.Id);
                var conflicts = validator.ValidateConflicts(
                    existing
                        .Where(record => record.Definition.Id != definition.Id)
                        .Select(record => record.ActiveLocalSchedule?.Definition ?? record.Definition)
                        .Append(definition));
                if (validation.Count > 0 || conflicts.Count > 0 || HasUnconfirmedDeviceAssignment(existing, definition))
                {
                    throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
                }

                if (previous is not null
                    && previous.Definition.Mode == ExecutionMode.Device
                    && previous.SyncState is ScheduleSyncState.Synced
                        or ScheduleSyncState.OutOfSync or ScheduleSyncState.PendingAdoption
                    && (definition.Mode != ExecutionMode.Device
                        || definition.DeviceId != previous.Definition.DeviceId
                        || definition.DoorNumber != previous.Definition.DoorNumber))
                {
                    throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
                }

                if (previous?.ActiveLocalSchedule is { } active
                    && (definition.Mode != ExecutionMode.Local || definition.DeviceId != active.Definition.DeviceId
                        || definition.DoorNumber != active.Definition.DoorNumber))
                    throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);

                var syncState = previous?.SyncState switch
                {
                    ScheduleSyncState.PendingAdoption => ScheduleSyncState.PendingAdoption,
                    ScheduleSyncState.Synced or ScheduleSyncState.OutOfSync
                        when previous.Definition.Mode == ExecutionMode.Device => ScheduleSyncState.OutOfSync,
                    _ => ScheduleSyncState.Draft
                };
                var lastError = syncState switch
                {
                    ScheduleSyncState.PendingAdoption => previous?.LastError,
                    ScheduleSyncState.OutOfSync => DevicePlanSyncService.RequiresResyncError,
                    _ => null
                };

                var saved = await store.SaveAsync(
                    definition,
                    syncState,
                    cancellationToken,
                    lastError);
                _scheduleWakeSignal?.Signal();
                await AppendMutationAuditAsync(
                    session.UserId!.Value,
                    definition,
                    "SaveSchedule",
                    syncState.ToString(),
                    lastError,
                    cancellationToken);
                return MapSchedule(saved);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (LocalRpcException)
            {
                throw;
            }
            catch (Exception)
            {
                throw RpcError(RpcErrorCodes.ServiceUnhealthy, RpcSafeErrors.ServiceUnhealthy);
            }
        }
        finally
        {
            _scheduleMutationLock.Release();
        }
    }

    public async Task<bool> DeleteScheduleAsync(
        string sessionToken,
        Guid scheduleId,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        var session = RequireSession(sessionToken);
        await _scheduleMutationLock.WaitAsync(cancellationToken);
        try
        {
            var store = Require(_scheduleStore);
            var existing = await store.GetAsync(scheduleId, cancellationToken);
            if (existing is null)
            {
                return false;
            }

            await using var localLease = existing.Definition.Mode == ExecutionMode.Local
                ? await _deviceOperationLock.AcquireAsync(existing.Definition.DeviceId, cancellationToken) : null;

            if (existing.Definition.Mode == ExecutionMode.Device
                && existing.SyncState is ScheduleSyncState.Synced
                    or ScheduleSyncState.OutOfSync or ScheduleSyncState.PendingAdoption)
            {
                if (!await store.UpdateStateAsync(scheduleId, ScheduleSyncState.OutOfSync,
                        DevicePlanSyncService.RequiresResyncError, cancellationToken))
                    throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
                var unassigned = await Require(_devicePlanSync).UnassignAsync(
                    existing.Definition,
                    cancellationToken);
                if (!unassigned)
                {
                    await store.UpdateStateAsync(
                        scheduleId,
                        ScheduleSyncState.OutOfSync,
                        DevicePlanSyncService.UnassignFailedError,
                        cancellationToken);
                    return false;
                }
            }

            var deleted = await store.DeleteAsync(scheduleId, cancellationToken);
            if (deleted)
            {
                _scheduleWakeSignal?.Signal();
                await AppendMutationAuditAsync(
                    session.UserId!.Value,
                    existing.Definition,
                    "DeleteSchedule",
                    "Succeeded",
                    null,
                    cancellationToken);
            }

            return deleted;
        }
        finally
        {
            _scheduleMutationLock.Release();
        }
    }

    public async Task<ScheduleDto> SyncScheduleAsync(
        SyncScheduleRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        await _scheduleMutationLock.WaitAsync(cancellationToken);
        try
        {
            var store = Require(_scheduleStore);
            var record = await store.GetAsync(request.ScheduleId, cancellationToken)
                ?? throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
            if (request.ExpectedRevision is { } revision && record.Revision != revision)
                throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
            await using var localLease = record.Definition.Mode == ExecutionMode.Local
                ? await _deviceOperationLock.AcquireAsync(record.Definition.DeviceId, cancellationToken) : null;
            if (record.Definition.Enabled)
            {
                var others = await store.ListAsync(cancellationToken);
                if (HasUnconfirmedDeviceAssignment(others, record.Definition)
                    || Require(_scheduleValidator).ValidateConflicts(others
                    .Where(other => other.Definition.Id != record.Definition.Id)
                    .Select(other => other.ActiveLocalSchedule?.Definition ?? other.Definition)
                    .Append(record.Definition)).Count > 0)
                    throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
            }
            ScheduleSyncState state;
            string? safeError;
            if (record.Definition.Mode == ExecutionMode.Device)
            {
                // Reserve the door durably before any remote write. Cancellation, a crash or
                // a failed final save must leave the assignment unconfirmed, never a free draft.
                if (!await store.UpdateStateAsync(record.Definition.Id, ScheduleSyncState.OutOfSync,
                        DevicePlanSyncService.RequiresResyncError, cancellationToken))
                    throw RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable);
                var result = await Require(_devicePlanSync).SyncAsync(
                    record.Definition,
                    request.AdoptionConfirmed,
                    cancellationToken);
                state = result.State;
                safeError = result.SafeError;
            }
            else
            {
                state = record.Definition.Enabled
                    ? ScheduleSyncState.Synced
                    : ScheduleSyncState.Disabled;
                safeError = null;
            }

            await store.UpdateStateAsync(
                record.Definition.Id,
                state,
                safeError,
                cancellationToken);
            _scheduleWakeSignal?.Signal();
            var updated = await store.GetAsync(record.Definition.Id, cancellationToken)
                ?? throw RpcError(
                    RpcErrorCodes.ServiceUnhealthy,
                    RpcSafeErrors.ServiceUnhealthy);
            if (session.UserId is { } userId)
            {
                await AppendMutationAuditAsync(
                    userId,
                    updated.Definition,
                    "SyncSchedule",
                    state.ToString(),
                    safeError,
                    cancellationToken);
            }
            return MapSchedule(updated);
        }
        finally
        {
            _scheduleMutationLock.Release();
        }
    }

    private static bool HasUnconfirmedDeviceAssignment(IEnumerable<ScheduleRecord> records,
        ScheduleDefinition candidate) => candidate.Enabled && records.Any(record =>
            record.Definition.Id != candidate.Id && record.Definition.Mode == ExecutionMode.Device
            && record.Definition.DeviceId == candidate.DeviceId && record.Definition.DoorNumber == candidate.DoorNumber
            && (record.SyncState is ScheduleSyncState.OutOfSync or ScheduleSyncState.PendingAdoption
                || record.SyncState == ScheduleSyncState.Synced && !record.Definition.Enabled));

    public async Task<bool> RetryOccurrenceAsync(
        RetryOccurrenceRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        if (request.OccurrenceKey.Length != 64
            || request.OccurrenceKey.Any(character => !Uri.IsHexDigit(character)))
        {
            throw RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest);
        }

        var requested = await Require(_scheduleExecutionStore).RequestRetryAsync(
            request.OccurrenceKey,
            cancellationToken);
        if (requested)
        {
            _scheduleWakeSignal?.Signal();
        }

        return requested;
    }

    public async Task<AuditPageDto> QueryAuditAsync(
        AuditQueryRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        _ = RequireAuditSession(request);
        var page = await Require(_auditQueryStore).QueryAsync(
            MapAuditQuery(request),
            cancellationToken);
        return new AuditPageDto(
            page.Items.Select(MapAudit).ToArray(),
            page.PageNumber,
            page.PageSize,
            page.TotalCount);
    }

    public async Task<byte[]> ExportAuditCsvAsync(
        AuditQueryRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        _ = RequireAuditSession(request);
        return await Require(_auditCsvExporter).ExportAsync(
            MapAuditQuery(request),
            cancellationToken);
    }

    public async Task<IReadOnlyList<AlertDto>> ListActiveAlertsAsync(
        string sessionToken,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        _ = RequireSession(sessionToken);
        var alerts = await Require(_alertQueryStore).ListActiveAsync(cancellationToken);
        return alerts.Select(alert => new AlertDto(
            alert.Id,
            alert.Code,
            alert.Severity,
            alert.Message,
            alert.DeviceId,
            alert.ScheduleId,
            alert.FirstSeenAt,
            alert.LastSeenAt,
            alert.AcknowledgedAt)).ToArray();
    }

    public async Task<bool> AcknowledgeAlertAsync(
        AcknowledgeAlertRequest request,
        CancellationToken cancellationToken)
    {
        using var operationLease = _maintenance.Enter();
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        var session = RequireSession(request.SessionToken);
        return await Require(_alertQueryStore).AcknowledgeAsync(
            request.AlertId,
            _timeProvider.GetUtcNow(),
            cancellationToken);
    }

    private SessionValidationResult RequireAuditSession(AuditQueryRequest? request)
    {
        if (request is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        return RequireSession(request.SessionToken);
    }

    private async Task AppendMutationAuditAsync(
        Guid userId,
        ScheduleDefinition schedule,
        string action,
        string outcome,
        string? safeError,
        CancellationToken cancellationToken)
    {
        if (_auditLog is null)
        {
            return;
        }

        try
        {
            await _auditLog.AppendAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow(),
                    userId,
                    schedule.DeviceId,
                    schedule.DoorNumber,
                    DoorControlSources.System,
                    action,
                    outcome,
                    safeError,
                    Guid.NewGuid()),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The mutation is already committed; audit storage failure must not rewrite its result.
        }
    }

    private static ScheduleDefinition MapSchedule(ScheduleDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        if (!Enum.TryParse<ExecutionMode>(dto.ExecutionMode, out var mode))
        {
            throw new ArgumentException("Schedule execution mode is invalid.");
        }

        return new ScheduleDefinition(
            dto.Id == Guid.Empty ? Guid.NewGuid() : dto.Id,
            dto.DeviceId,
            dto.DoorNumber,
            dto.Name,
            mode,
            dto.TimeZoneId,
            dto.Enabled,
            dto.WeeklyRules.Select(rule => new WeeklyRule(
                Enum.Parse<DayOfWeek>(rule.Day),
                rule.Segments.Select(MapSegment))),
            dto.Holidays.Select(holiday => new HolidayException(
                DateOnly.ParseExact(holiday.BeginDate, "yyyy-MM-dd"),
                DateOnly.ParseExact(holiday.EndDate, "yyyy-MM-dd"),
                holiday.Segments.Select(MapSegment),
                holiday.Name)));
    }

    private static ScheduleSegment MapSegment(ScheduleSegmentDto segment) =>
        new(
            LocalTime.Parse(segment.BeginTime),
            LocalTime.Parse(segment.EndTime),
            Enum.Parse<DesiredDoorState>(segment.State));

    private static ScheduleDto MapSchedule(ScheduleRecord record) => new(
        record.Definition.Id,
        record.Definition.DeviceId,
        record.Definition.DoorNumber,
        record.Definition.Name,
        record.Definition.Mode.ToString(),
        record.Definition.TimeZoneId,
        record.Definition.Enabled,
        record.Definition.WeeklyRules.Select(rule => new WeeklyRuleDto(
            rule.Day.ToString(),
            rule.Segments.Select(segment => new ScheduleSegmentDto(
                segment.Begin.ToString(),
                segment.End.ToString(),
                segment.State.ToString())).ToArray())).ToArray(),
        record.Definition.Holidays.Select(holiday => new HolidayExceptionDto(
            holiday.BeginDate.ToString("yyyy-MM-dd"),
            holiday.EndDate.ToString("yyyy-MM-dd"),
            holiday.Segments.Select(segment => new ScheduleSegmentDto(
                segment.Begin.ToString(),
                segment.End.ToString(),
                segment.State.ToString())).ToArray(),
            holiday.Name)).ToArray(),
        record.SyncState.ToString(),
        record.LastError,
        record.Revision);

    private static AuditQueryOptions MapAuditQuery(AuditQueryRequest request) => new(
        request.From,
        request.To,
        request.UserId,
        request.DeviceId,
        NormalizeFilter(request.Source),
        NormalizeFilter(request.Action),
        NormalizeFilter(request.Outcome),
        request.PageNumber,
        request.PageSize);

    private static AuditItemDto MapAudit(AuditQueryItem item) => new(
        item.Id,
        item.Timestamp,
        item.Operator,
        item.Device,
        item.DoorNumber,
        item.Source,
        item.Action,
        item.Outcome,
        item.SafeError,
        item.CorrelationId);

    private static string? NormalizeFilter(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static T Require<T>(T? service) where T : class =>
        service ?? throw RpcError(
            RpcErrorCodes.ServiceUnhealthy,
            RpcSafeErrors.ServiceUnhealthy);

    private SessionValidationResult RequireSession(string? token, bool renew = true)
    {
        var session = _sessions.Validate(token, renew);
        if (!session.Succeeded || session.UserId is null)
        {
            throw RpcError(
                RpcErrorCodes.AuthenticationRequired,
                RpcSafeErrors.AuthenticationRequired);
        }

        return session;
    }

    private LoginResponse CreateSession(Guid userId)
    {
        var session = _sessions.Create(userId);
        return new LoginResponse(true, session.Token, session.ExpiresAt, null);
    }

    private static LoginResponse LoginFailure(string safeError) =>
        new(false, null, null, safeError);

    private static string MapAuthenticationError(AuthenticationError error) => error switch
    {
        AuthenticationError.InvalidCredentials => RpcSafeErrors.InvalidCredentials,
        AuthenticationError.InvalidInput => RpcSafeErrors.InvalidRequest,
        AuthenticationError.AdministratorAlreadyExists =>
            RpcSafeErrors.AdministratorAlreadyExists,
        _ => RpcSafeErrors.ServiceUnhealthy,
    };

    private static DeviceDto MapDevice(DeviceConfiguration device) =>
        new(
            device.Id,
            device.Name,
            device.ToEndpoint().BaseUri.AbsoluteUri,
            device.DoorNumber,
            device.Identity?.Model,
            device.Identity?.FirmwareVersion,
            device.TrustedCertificateSha256,
            device.Enabled,
            device.Username,
            checked((int)device.Timeout.TotalSeconds));

    private static CertificateTrustDecision MapCertificateDecision(
        CertificateDecision decision) => decision switch
        {
            CertificateDecision.Trusted => CertificateTrustDecision.Trusted,
            CertificateDecision.RequiresTrust => CertificateTrustDecision.RequiresTrust,
            CertificateDecision.Changed => CertificateTrustDecision.Changed,
            _ => CertificateTrustDecision.Unknown,
        };

    private static ProbeResponse ProbeFailure(string safeError) =>
        new(false, null, null, null, false, safeError);

    private static void ThrowIfCredentialRecoveryRequired(
        DeviceConfigurationOperationResult result)
    {
        if (RequiresCredentialRecovery(result))
        {
            throw RpcError(
                RpcErrorCodes.CredentialRecoveryRequired,
                RpcSafeErrors.CredentialRecoveryRequired);
        }
    }

    private static bool RequiresCredentialRecovery(DeviceConfigurationOperationResult result) =>
        result.CredentialState is CredentialState.Unknown or CredentialState.CleanupRequired
        || result.Error == DeviceConfigurationError.CredentialConflict;

    private static LocalRpcException MapConfigurationError(
        DeviceConfigurationError error) => error switch
        {
            DeviceConfigurationError.InvalidInput =>
                RpcError(RpcErrorCodes.InvalidRequest, RpcSafeErrors.InvalidRequest),
            DeviceConfigurationError.DeviceNotFound =>
                RpcError(RpcErrorCodes.DeviceNotFound, RpcSafeErrors.DeviceNotFound),
            DeviceConfigurationError.CertificateObservationRequired =>
                RpcError(
                    RpcErrorCodes.CertificateTrustRequired,
                    RpcSafeErrors.CertificateObservationRequired),
            DeviceConfigurationError.CertificateObservationMismatch =>
                RpcError(
                    RpcErrorCodes.CertificateTrustRequired,
                    RpcSafeErrors.CertificateObservationMismatch),
            DeviceConfigurationError.CertificateNotTrusted =>
                RpcError(
                    RpcErrorCodes.CertificateTrustRequired,
                    RpcSafeErrors.CertificateNotTrusted),
            DeviceConfigurationError.GatewayUnavailable =>
                RpcError(RpcErrorCodes.GatewayUnavailable, RpcSafeErrors.GatewayUnavailable),
            DeviceConfigurationError.CredentialUnavailable =>
                RpcError(
                    RpcErrorCodes.CredentialUnavailable,
                    RpcSafeErrors.CredentialUnavailable),
            DeviceConfigurationError.StorageUnavailable =>
                RpcError(RpcErrorCodes.StorageUnavailable, RpcSafeErrors.StorageUnavailable),
            DeviceConfigurationError.CredentialConflict =>
                RpcError(
                    RpcErrorCodes.CredentialRecoveryRequired,
                    RpcSafeErrors.CredentialRecoveryRequired),
            DeviceConfigurationError.DeviceConflict =>
                RpcError(RpcErrorCodes.DeviceConflict, RpcSafeErrors.DeviceConflict),
            _ => RpcError(RpcErrorCodes.ServiceUnhealthy, RpcSafeErrors.ServiceUnhealthy),
        };

    private static string MapConfigurationSafeError(DeviceConfigurationError error) => error switch
    {
        DeviceConfigurationError.InvalidInput => RpcSafeErrors.InvalidRequest,
        DeviceConfigurationError.DeviceNotFound => RpcSafeErrors.DeviceNotFound,
        DeviceConfigurationError.CertificateObservationRequired =>
            RpcSafeErrors.CertificateObservationRequired,
        DeviceConfigurationError.CertificateObservationMismatch =>
            RpcSafeErrors.CertificateObservationMismatch,
        DeviceConfigurationError.CertificateNotTrusted => RpcSafeErrors.CertificateNotTrusted,
        DeviceConfigurationError.CredentialUnavailable => RpcSafeErrors.CredentialUnavailable,
        DeviceConfigurationError.GatewayUnavailable => RpcSafeErrors.GatewayUnavailable,
        DeviceConfigurationError.StorageUnavailable => RpcSafeErrors.StorageUnavailable,
        DeviceConfigurationError.CredentialConflict =>
            RpcSafeErrors.CredentialRecoveryRequired,
        DeviceConfigurationError.DeviceConflict => RpcSafeErrors.DeviceConflict,
        _ => RpcSafeErrors.ServiceUnhealthy,
    };

    private static string? MapDoorSafeError(string? safeError)
    {
        if (safeError is null)
        {
            return null;
        }

        var category = safeError.Split(';', 2, StringSplitOptions.TrimEntries)[0];
        return category switch
        {
            DoorControlSafeErrors.ConfirmationRequired => RpcSafeErrors.ConfirmationRequired,
            DoorControlSafeErrors.InvalidRequest => RpcSafeErrors.InvalidRequest,
            DoorControlSafeErrors.DeviceNotFound => RpcSafeErrors.DeviceNotFound,
            DoorControlSafeErrors.CredentialUnavailable => RpcSafeErrors.CredentialUnavailable,
            DoorControlSafeErrors.DeviceRejected => RpcSafeErrors.DeviceRejected,
            DoorControlSafeErrors.AcceptedUnconfirmed => RpcSafeErrors.AcceptedUnconfirmed,
            DoorControlSafeErrors.GatewayUnavailable => RpcSafeErrors.GatewayUnavailable,
            DoorControlSafeErrors.OperationCanceled => RpcSafeErrors.OperationCanceled,
            DoorControlSafeErrors.AuditUnavailable => RpcSafeErrors.AuditUnavailable,
            DoorControlSafeErrors.CommandExpired => RpcSafeErrors.ManualCloseOverrideExpired,
            _ => RpcSafeErrors.ServiceUnhealthy,
        };
    }

    private static LocalRpcException RpcError(int code, string message) =>
        new(message) { ErrorCode = code };
}
