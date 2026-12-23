using DsControl.Core.Devices;

namespace DsControl.Core.Scheduling;

public sealed class ScheduledDoorExecutor(DoorControlService doorControlService,
    IScheduleExecutionStore? scheduleStore = null)
    : IScheduledDoorExecutor
{
    public async Task<ScheduleCommandResult> ExecuteAsync(
        Guid scheduleId,
        Guid deviceId,
        int doorNumber,
        DoorCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset? validUntilUtc = null,
        long? expectedRevision = null)
    {
        if (scheduleId == Guid.Empty)
        {
            return new ScheduleCommandResult(false, DoorControlSafeErrors.InvalidRequest);
        }

        var result = await doorControlService.ExecuteAsync(
            new DoorControlRequest(
                deviceId,
                doorNumber,
                null,
                command,
                Confirmed: true,
                Guid.NewGuid(),
                DoorControlSources.LocalSchedule,
                ValidUntilUtc: validUntilUtc),
            cancellationToken,
            expectedRevision is null ? null : async token =>
            {
                var active = scheduleStore is null ? null : await scheduleStore.GetEnabledLocalAsync(scheduleId, token);
                return active is not null && active.Revision == expectedRevision
                    && active.Definition.DeviceId == deviceId && active.Definition.DoorNumber == doorNumber;
            });
        return result.Outcome switch
        {
            CommandOutcome.Succeeded => new ScheduleCommandResult(true, null, true),
            CommandOutcome.AcceptedUnconfirmed => new ScheduleCommandResult(
                true,
                GetSafeErrorCategory(result.SafeError),
                false),
            _ => new ScheduleCommandResult(false, GetSafeErrorCategory(result.SafeError), false),
        };
    }

    private static string GetSafeErrorCategory(string? safeError)
    {
        var separator = safeError?.IndexOf(';') ?? -1;
        var category = separator >= 0
            ? safeError![..separator]
            : safeError;
        return !string.IsNullOrWhiteSpace(category)
            && category.Length <= 128
            && category.All(character =>
                char.IsAsciiLetterOrDigit(character)
                || character is '_' or '-')
            ? category
            : DoorControlSafeErrors.GatewayUnavailable;
    }
}
