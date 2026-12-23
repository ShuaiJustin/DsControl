using DsControl.Contracts;
using DsControl.Core.Devices;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.Tests.Support;

internal sealed class RecordingConfirmationService(bool result) : IConfirmationService
{
    private readonly List<(DeviceDto Device, DoorCommand Command)> _requests = [];
    private readonly List<(ScheduleDto Schedule, bool AdoptionRequired)> _scheduleSyncRequests = [];
    private readonly List<ScheduleDto> _scheduleDeleteRequests = [];
    private readonly List<string> _discardRequests = [];

    public IReadOnlyList<(DeviceDto Device, DoorCommand Command)> Requests => _requests;

    public IReadOnlyList<(ScheduleDto Schedule, bool AdoptionRequired)> ScheduleSyncRequests =>
        _scheduleSyncRequests;

    public IReadOnlyList<ScheduleDto> ScheduleDeleteRequests => _scheduleDeleteRequests;

    public IReadOnlyList<string> DiscardRequests => _discardRequests;

    public Task<bool> ConfirmDoorStateChangeAsync(
        DeviceDto device,
        DoorCommand command,
        CancellationToken cancellationToken)
    {
        _requests.Add((device, command));
        return Task.FromResult(result);
    }

    public Task<bool> ConfirmScheduleSyncAsync(
        ScheduleDto schedule,
        bool adoptionRequired,
        CancellationToken cancellationToken,
        string? deviceName = null)
    {
        _scheduleSyncRequests.Add((schedule, adoptionRequired));
        return Task.FromResult(result);
    }

    public Task<bool> ConfirmLocalScheduleActivationAsync(
        ScheduleDto schedule,
        CancellationToken cancellationToken) => Task.FromResult(result);

    public Task<bool> ConfirmScheduleDeleteAsync(
        ScheduleDto schedule,
        CancellationToken cancellationToken)
    {
        _scheduleDeleteRequests.Add(schedule);
        return Task.FromResult(result);
    }

    public Task<bool> ConfirmDiscardScheduleChangesAsync(
        string scheduleName,
        CancellationToken cancellationToken)
    {
        _discardRequests.Add(scheduleName);
        return Task.FromResult(result);
    }
}
