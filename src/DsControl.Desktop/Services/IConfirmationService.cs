using DsControl.Contracts;
using DsControl.Core.Devices;

namespace DsControl.Desktop.Services;

public interface IConfirmationService
{
    Task<bool> ConfirmDoorStateChangeAsync(
        DeviceDto device,
        DoorCommand command,
        CancellationToken cancellationToken);

    Task<bool> ConfirmScheduleSyncAsync(
        ScheduleDto schedule,
        bool adoptionRequired,
        CancellationToken cancellationToken,
        string? deviceName = null);

    Task<bool> ConfirmLocalScheduleActivationAsync(
        ScheduleDto schedule,
        CancellationToken cancellationToken);

    Task<bool> ConfirmScheduleDeleteAsync(
        ScheduleDto schedule,
        CancellationToken cancellationToken);

    Task<bool> ConfirmDiscardScheduleChangesAsync(
        string scheduleName,
        CancellationToken cancellationToken);
}
