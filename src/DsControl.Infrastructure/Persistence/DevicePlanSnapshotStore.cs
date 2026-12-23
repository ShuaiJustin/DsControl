using System.Text.Json;
using DsControl.Core.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed class EfDevicePlanSnapshotStore(
    IDbContextFactory<DsControlDbContext> contextFactory)
    : IDevicePlanSnapshotStore
{
    public async Task SaveAsync(
        DevicePlanSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var payload = JsonSerializer.Serialize(snapshot);
        if (payload.Length > 1_048_576)
        {
            throw new InvalidDataException("Device plan snapshot exceeds the allowed size.");
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.DevicePlanSnapshots.Add(new DevicePlanSnapshotEntity
        {
            Id = snapshot.Id,
            DeviceId = snapshot.DeviceId,
            DoorNumber = snapshot.DoorNumber,
            CapturedAt = snapshot.CapturedAt.ToUniversalTime(),
            PayloadJson = payload,
            Revision = 1
        });
        await context.SaveChangesAsync(cancellationToken);
    }
}
