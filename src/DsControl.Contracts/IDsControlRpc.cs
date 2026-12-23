using DsControl.Core.Backup;
using StreamJsonRpc;
using PolyType;

namespace DsControl.Contracts;

[JsonRpcContract]
[GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
public partial interface IDsControlRpc
{
    Task<BootstrapStatus> GetBootstrapStatusAsync(CancellationToken cancellationToken);

    Task<LoginResponse> CreateAdministratorAsync(
        CreateAdministratorRequest request,
        CancellationToken cancellationToken);

    Task<LoginResponse> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken);

    Task LogoutAsync(string sessionToken, CancellationToken cancellationToken);

    Task<DeviceDto> SaveDeviceAsync(
        SaveDeviceRequest request,
        CancellationToken cancellationToken);

    Task<CertificateObservationResponse> ObserveCertificateAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken);

    Task<ProbeResponse> TestConnectionAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken);

    Task<DeviceConnectionTestResponse> TestDeviceConnectionAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken);

    Task<DeviceInformationResponse> ReadDeviceInformationAsync(
        string sessionToken,
        Guid deviceId,
        CancellationToken cancellationToken);

    Task TrustCertificateAsync(
        TrustCertificateRequest request,
        CancellationToken cancellationToken);

    Task<OverviewResponse> PollOverviewAsync(string sessionToken, CancellationToken cancellationToken);

    Task<IReadOnlyList<BackupInfo>> ListBackupsAsync(string sessionToken, CancellationToken cancellationToken);

    Task<BackupInfo> CreateBackupAsync(string sessionToken, CancellationToken cancellationToken);

    Task RestoreBackupAsync(RestoreBackupRequest request, CancellationToken cancellationToken);

    Task<OverviewResponse> GetOverviewAsync(
        string sessionToken,
        CancellationToken cancellationToken);

    Task<DoorCommandResponse> ExecuteDoorCommandAsync(
        DoorCommandRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ScheduleDto>> ListSchedulesAsync(
        string sessionToken,
        CancellationToken cancellationToken);

    Task<ScheduleDto?> GetScheduleAsync(
        string sessionToken,
        Guid scheduleId,
        CancellationToken cancellationToken);

    Task<ScheduleDto> SaveScheduleAsync(
        SaveScheduleRequest request,
        CancellationToken cancellationToken);

    Task<bool> DeleteScheduleAsync(
        string sessionToken,
        Guid scheduleId,
        CancellationToken cancellationToken);

    Task<ScheduleDto> SyncScheduleAsync(
        SyncScheduleRequest request,
        CancellationToken cancellationToken);

    Task<bool> RetryOccurrenceAsync(
        RetryOccurrenceRequest request,
        CancellationToken cancellationToken);

    Task<AuditPageDto> QueryAuditAsync(
        AuditQueryRequest request,
        CancellationToken cancellationToken);

    Task<byte[]> ExportAuditCsvAsync(
        AuditQueryRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AlertDto>> ListActiveAlertsAsync(
        string sessionToken,
        CancellationToken cancellationToken);

    Task<bool> AcknowledgeAlertAsync(
        AcknowledgeAlertRequest request,
        CancellationToken cancellationToken);
}
