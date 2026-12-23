using System.Collections.Concurrent;
using DsControl.Contracts;
using DsControl.Core.Devices;

using DsControl.Core.Backup;

namespace DsControl.Desktop.Tests.Support;

internal sealed class RecordingRpc : IDsControlRpc
{
    private readonly ConcurrentQueue<OverviewResponse> _overviewResponses = new();
    private readonly ConcurrentQueue<DoorCommandRequest> _commands = new();
    private readonly ConcurrentQueue<CreateAdministratorRequest> _createRequests = new();
    private readonly ConcurrentQueue<LoginRequest> _loginRequests = new();
    private readonly ConcurrentQueue<string> _logoutTokens = new();
    private readonly ConcurrentQueue<SaveDeviceRequest> _saveRequests = new();
    private readonly ConcurrentQueue<(string SessionToken, Guid DeviceId)> _observeRequests = new();
    private readonly ConcurrentQueue<TrustCertificateRequest> _trustRequests = new();
    private readonly ConcurrentQueue<(string SessionToken, Guid DeviceId)> _probeRequests = new();
    private readonly ConcurrentQueue<SaveScheduleRequest> _saveScheduleRequests = new();
    private readonly ConcurrentQueue<SyncScheduleRequest> _syncScheduleRequests = new();
    private readonly ConcurrentQueue<string> _listScheduleTokens = new();
    private readonly ConcurrentQueue<Guid> _deleteScheduleRequests = new();
    private readonly ConcurrentQueue<ScheduleDto> _syncScheduleResponses = new();
    private readonly ConcurrentQueue<AuditQueryRequest> _auditQueryRequests = new();
    private readonly ConcurrentQueue<AuditQueryRequest> _auditExportRequests = new();
    private readonly ConcurrentQueue<Guid> _acknowledgeAlertRequests = new();
    private readonly ConcurrentQueue<Guid> _deviceConnectionTestRequests = new();
    private readonly ConcurrentQueue<Guid> _readDeviceInformationRequests = new();

    public BootstrapStatus BootstrapStatus { get; set; } = new(true, ApiVersion.Current);

    public Func<CancellationToken, Task<BootstrapStatus>>? BootstrapHandler { get; set; }

    public LoginResponse LoginResponse { get; set; } = new(
        true,
        "test-session-token",
        DateTimeOffset.UtcNow.AddMinutes(30),
        null);

    public LoginResponse CreateAdministratorResponse { get; set; } = new(
        true,
        "test-session-token",
        DateTimeOffset.UtcNow.AddMinutes(30),
        null);

    public DeviceDto SaveDeviceResponse { get; set; } = TrustedDevice();
    public Func<SaveDeviceRequest, CancellationToken, Task<DeviceDto>>? SaveDeviceHandler { get; set; }

    public CertificateObservationResponse ObservationResponse { get; set; } = new(
        TrustedDevice().Id,
        new string('B', 64),
        CertificateTrustDecision.RequiresTrust);

    public ProbeResponse ProbeResponse { get; set; } = new(
        true,
        new DeviceIdentity("DS-Test", "V1.0", 1),
        new DeviceCapabilities(
            true,
            false,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "open",
                "close",
                "alwaysOpen",
                "alwaysClose",
            }),
        new string('B', 64),
        true,
        null);

    public DeviceConnectionTestResponse DeviceConnectionTestResponse { get; set; } = new(
        true,
        "Online",
        1,
        null);

    public DeviceInformationResponse DeviceInformationResponse { get; set; } = new(
        true,
        new DeviceIdentity("DS-Test", "V1.0", 1),
        new DeviceCapabilities(
            true,
            false,
            new HashSet<string>(StringComparer.Ordinal) { "open", "close" }),
        OnlineStatus(),
        null);

    public ScheduleDto? SaveScheduleResponse { get; set; }

    public ScheduleDto? SyncScheduleResponse { get; set; }

    public IReadOnlyList<ScheduleDto> ScheduleListResponse { get; set; } = [];
    public Func<string, Guid, CancellationToken, Task<ScheduleDto?>>? GetScheduleHandler { get; set; }

    public Func<string, CancellationToken, Task<IReadOnlyList<ScheduleDto>>>?
        ScheduleListHandler { get; set; }

    public bool DeleteScheduleResponse { get; set; }

    public Func<AuditQueryRequest, CancellationToken, Task<AuditPageDto>>? AuditQueryHandler
    { get; set; }

    public byte[] AuditExportResponse { get; set; } = [];

    public IReadOnlyList<AlertDto> AlertListResponse { get; set; } = [];

    public Func<string, CancellationToken, Task<IReadOnlyList<AlertDto>>>?
        AlertListHandler { get; set; }

    public bool AcknowledgeAlertResponse { get; set; }

    public Func<DoorCommandRequest, CancellationToken, Task<DoorCommandResponse>>
        ExecuteHandler
    { get; set; } = static (request, _) => Task.FromResult(
            new DoorCommandResponse(
                CommandOutcome.Succeeded,
                OnlineStatus(),
                Guid.Parse("10000000-0000-0000-0000-000000000001"),
                null));

    public Func<string, CancellationToken, Task<OverviewResponse>>? OverviewHandler
    {
        get;
        set;
    }

    public Func<string, CancellationToken, Task>? LogoutHandler
    {
        get;
        set;
    }

    public IReadOnlyCollection<DoorCommandRequest> Commands => _commands.ToArray();

    public IReadOnlyCollection<CreateAdministratorRequest> CreateRequests =>
        _createRequests.ToArray();

    public IReadOnlyCollection<LoginRequest> LoginRequests => _loginRequests.ToArray();

    public IReadOnlyCollection<string> LogoutTokens => _logoutTokens.ToArray();

    public IReadOnlyCollection<SaveDeviceRequest> SaveRequests => _saveRequests.ToArray();

    public IReadOnlyCollection<(string SessionToken, Guid DeviceId)> ObserveRequests =>
        _observeRequests.ToArray();

    public IReadOnlyCollection<TrustCertificateRequest> TrustRequests =>
        _trustRequests.ToArray();

    public IReadOnlyCollection<(string SessionToken, Guid DeviceId)> ProbeRequests =>
        _probeRequests.ToArray();

    public IReadOnlyCollection<SaveScheduleRequest> SaveScheduleRequests =>
        _saveScheduleRequests.ToArray();

    public IReadOnlyCollection<SyncScheduleRequest> SyncScheduleRequests =>
        _syncScheduleRequests.ToArray();

    public IReadOnlyCollection<string> ListScheduleTokens =>
        _listScheduleTokens.ToArray();

    public IReadOnlyCollection<Guid> DeleteScheduleRequests =>
        _deleteScheduleRequests.ToArray();

    public IReadOnlyCollection<AuditQueryRequest> AuditQueryRequests =>
        _auditQueryRequests.ToArray();

    public IReadOnlyCollection<AuditQueryRequest> AuditExportRequests =>
        _auditExportRequests.ToArray();

    public IReadOnlyCollection<Guid> AcknowledgeAlertRequests =>
        _acknowledgeAlertRequests.ToArray();

    public IReadOnlyCollection<Guid> DeviceConnectionTestRequests =>
        _deviceConnectionTestRequests.ToArray();

    public IReadOnlyCollection<Guid> ReadDeviceInformationRequests =>
        _readDeviceInformationRequests.ToArray();

    public int OverviewCallCount { get; private set; }

    public void EnqueueOverview(OverviewResponse response) =>
        _overviewResponses.Enqueue(response);

    public void EnqueueSyncSchedule(ScheduleDto response) =>
        _syncScheduleResponses.Enqueue(response);

    public Task<BootstrapStatus> GetBootstrapStatusAsync(CancellationToken cancellationToken) =>
        BootstrapHandler?.Invoke(cancellationToken) ?? Task.FromResult(BootstrapStatus);

    public Task<LoginResponse> CreateAdministratorAsync(
        CreateAdministratorRequest request,
        CancellationToken cancellationToken)
    {
        _createRequests.Enqueue(request);
        return Task.FromResult(CreateAdministratorResponse);
    }

    public Task<LoginResponse> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        _loginRequests.Enqueue(request);
        return Task.FromResult(LoginResponse);
    }

    public Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        _logoutTokens.Enqueue(sessionToken);
        return LogoutHandler?.Invoke(sessionToken, cancellationToken) ?? Task.CompletedTask;
    }

    public Task<DeviceDto> SaveDeviceAsync(
        SaveDeviceRequest request,
        CancellationToken cancellationToken)
    {
        _saveRequests.Enqueue(request);
        return SaveDeviceHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(SaveDeviceResponse);
    }

    public Task<CertificateObservationResponse> ObserveCertificateAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        _observeRequests.Enqueue((sessionToken, deviceId));
        return Task.FromResult(ObservationResponse);
    }

    public Task<ProbeResponse> TestConnectionAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        _probeRequests.Enqueue((sessionToken, deviceId));
        return Task.FromResult(ProbeResponse);
    }

    public Task<DeviceConnectionTestResponse> TestDeviceConnectionAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        _deviceConnectionTestRequests.Enqueue(deviceId);
        return Task.FromResult(DeviceConnectionTestResponse);
    }

    public Task<DeviceInformationResponse> ReadDeviceInformationAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        _readDeviceInformationRequests.Enqueue(deviceId);
        return Task.FromResult(DeviceInformationResponse);
    }

    public Task TrustCertificateAsync(
        TrustCertificateRequest request,
        CancellationToken cancellationToken)
    {
        _trustRequests.Enqueue(request);
        return Task.CompletedTask;
    }

    public int PollOverviewCallCount { get; private set; }

    public Task<OverviewResponse> PollOverviewAsync(string sessionToken, CancellationToken cancellationToken)
    {
        PollOverviewCallCount++;
        return GetOverviewAsync(sessionToken, cancellationToken);
    }

    public Task<OverviewResponse> GetOverviewAsync(
        string sessionToken,
        CancellationToken cancellationToken)
    {
        OverviewCallCount++;
        if (OverviewHandler is not null)
        {
            return OverviewHandler(sessionToken, cancellationToken);
        }

        return Task.FromResult(_overviewResponses.TryDequeue(out var response)
            ? response
            : OnlineOverview());
    }

    public Task<DoorCommandResponse> ExecuteDoorCommandAsync(
        DoorCommandRequest request,
        CancellationToken cancellationToken)
    {
        _commands.Enqueue(request);
        return ExecuteHandler(request, cancellationToken);
    }

    public Task<IReadOnlyList<ScheduleDto>> ListSchedulesAsync(
        string sessionToken,
        CancellationToken cancellationToken)
    {
        _listScheduleTokens.Enqueue(sessionToken);
        return ScheduleListHandler?.Invoke(sessionToken, cancellationToken)
            ?? Task.FromResult(ScheduleListResponse);
    }

    public Task<ScheduleDto?> GetScheduleAsync(
        string sessionToken,
        Guid scheduleId,
        CancellationToken cancellationToken) =>
        GetScheduleHandler?.Invoke(sessionToken, scheduleId, cancellationToken)
        ?? Task.FromResult<ScheduleDto?>(null);

    public Task<ScheduleDto> SaveScheduleAsync(
        SaveScheduleRequest request,
        CancellationToken cancellationToken)
    {
        _saveScheduleRequests.Enqueue(request);
        return Task.FromResult(SaveScheduleResponse ?? request.Schedule with
        {
            SyncState = "Draft",
            Revision = Math.Max(1, request.Schedule.Revision)
        });
    }

    public Task<bool> DeleteScheduleAsync(
        string sessionToken,
        Guid scheduleId,
        CancellationToken cancellationToken)
    {
        _deleteScheduleRequests.Enqueue(scheduleId);
        return Task.FromResult(DeleteScheduleResponse);
    }

    public Task<ScheduleDto> SyncScheduleAsync(
        SyncScheduleRequest request,
        CancellationToken cancellationToken)
    {
        _syncScheduleRequests.Enqueue(request);
        if (_syncScheduleResponses.TryDequeue(out var response))
        {
            return Task.FromResult(response);
        }

        return SyncScheduleResponse is null
            ? throw new InvalidOperationException("A sync response was not configured.")
            : Task.FromResult(SyncScheduleResponse);
    }

    public Task<bool> RetryOccurrenceAsync(
        RetryOccurrenceRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    public Task<AuditPageDto> QueryAuditAsync(
        AuditQueryRequest request,
        CancellationToken cancellationToken)
    {
        _auditQueryRequests.Enqueue(request);
        return AuditQueryHandler?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new AuditPageDto([], request.PageNumber, 100, 0));
    }

    public Task<byte[]> ExportAuditCsvAsync(
        AuditQueryRequest request,
        CancellationToken cancellationToken)
    {
        _auditExportRequests.Enqueue(request);
        return Task.FromResult(AuditExportResponse);
    }

    public Task<IReadOnlyList<AlertDto>> ListActiveAlertsAsync(
        string sessionToken,
        CancellationToken cancellationToken) =>
        AlertListHandler?.Invoke(sessionToken, cancellationToken)
            ?? Task.FromResult(AlertListResponse);

    public Task<bool> AcknowledgeAlertAsync(
        AcknowledgeAlertRequest request,
        CancellationToken cancellationToken)
    {
        _acknowledgeAlertRequests.Enqueue(request.AlertId);
        return Task.FromResult(AcknowledgeAlertResponse);
    }

    public static DeviceDto TrustedDevice() => new(
        Guid.Parse("20000000-0000-0000-0000-000000000001"),
        "一号门控制器",
        "https://controller.test/",
        1,
        "DS-Test",
        "V1.0",
        new string('A', 64),
        true,
        "device-user",
        8);

    public static DoorStatus OnlineStatus() => new(
        DoorMode.Normal,
        LockState.Locked,
        MagneticState.Closed,
        DateTimeOffset.Parse("2026-07-15T02:00:00+00:00"),
        true,
        null);

    public static OverviewResponse OnlineOverview() =>
        new(TrustedDevice(), OnlineStatus(), true);
    public IReadOnlyList<BackupInfo> Backups { get; set; } = [];
    public int Restores { get; private set; }

    public Task<IReadOnlyList<BackupInfo>> ListBackupsAsync(string sessionToken, CancellationToken cancellationToken) =>
        Task.FromResult(Backups);

    public Task<BackupInfo> CreateBackupAsync(string sessionToken, CancellationToken cancellationToken)
    {
        var copy = new BackupInfo("manual.db", BackupReason.Manual, DateTimeOffset.UtcNow, 1024);
        Backups = [copy, .. Backups];
        return Task.FromResult(copy);
    }

    public Task RestoreBackupAsync(RestoreBackupRequest request, CancellationToken cancellationToken)
    {
        Restores++;
        return Task.CompletedTask;
    }
}
