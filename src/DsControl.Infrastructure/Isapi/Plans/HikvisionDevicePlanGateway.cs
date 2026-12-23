using System.Net;
using System.Collections.Concurrent;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.Core.Security;

namespace DsControl.Infrastructure.Isapi.Plans;

public sealed class HikvisionDevicePlanGateway(
    IDeviceStore deviceStore,
    IDeviceCredentialStore credentialStore,
    IHikvisionPlanApiGateway api,
    HikvisionPlanMapper mapper) : IDevicePlanGateway
{
    private readonly ConcurrentDictionary<Guid, HikvisionWeekPlanCapabilities> _capabilities =
        new();

    public async Task<DevicePlanInventory> InspectAsync(
        Guid deviceId,
        int doorNumber,
        CancellationToken cancellationToken)
    {
        var context = await ResolveAsync(deviceId, cancellationToken);
        var capabilities = await api.GetWeekPlanCapabilitiesAsync(
            context.Endpoint,
            context.Password,
            cancellationToken);
        _capabilities[deviceId] = capabilities;
        var doorPlan = await api.GetDoorPlanAsync(
            context.Endpoint,
            context.Password,
            doorNumber,
            cancellationToken);
        var slots = new List<DevicePlanSlot>();
        for (var planNo = capabilities.MinimumPlanNumber;
             planNo <= capabilities.MaximumPlanNumber;
             planNo++)
        {
            var week = await api.GetWeekPlanAsync(
                context.Endpoint,
                context.Password,
                planNo,
                cancellationToken);
            var template = await api.GetPlanTemplateAsync(
                context.Endpoint,
                context.Password,
                planNo,
                cancellationToken);
            var resources = new List<DevicePlanResource>
            {
                Resource(DevicePlanResourceKind.WeekPlan, planNo,
                    HikvisionPlanJson.SerializeWeekPlan(HikvisionPlanNormalizer.Normalize(week)))
            };
            if (template.HolidayGroupNo >= 1)
            {
                var group = await api.GetHolidayGroupAsync(
                    context.Endpoint,
                    context.Password,
                    template.HolidayGroupNo,
                    cancellationToken);
                foreach (var holidayPlanNo in group.HolidayPlanNumbers.Order())
                {
                    var holiday = await api.GetHolidayPlanAsync(
                        context.Endpoint,
                        context.Password,
                        holidayPlanNo,
                        cancellationToken);
                    resources.Add(Resource(
                        DevicePlanResourceKind.HolidayPlan,
                        holidayPlanNo,
                        HikvisionPlanJson.SerializeHolidayPlan(
                            HikvisionPlanNormalizer.Normalize(holiday))));
                }

                resources.Add(Resource(
                    DevicePlanResourceKind.HolidayGroup,
                    group.GroupNo,
                    HikvisionPlanJson.SerializeHolidayGroup(
                        HikvisionPlanNormalizer.Normalize(group))));
            }

            resources.Add(Resource(
                DevicePlanResourceKind.Template,
                template.TemplateNo,
                HikvisionPlanJson.SerializePlanTemplate(template)));
            resources.Add(Resource(
                DevicePlanResourceKind.DoorAssignment,
                doorPlan.DoorNo,
                HikvisionPlanJson.SerializeDoorPlan(doorPlan)));
            slots.Add(new DevicePlanSlot(
                planNo,
                template.Name ?? string.Empty,
                resources
                    .OrderBy(resource => resource.Kind)
                    .ThenBy(resource => resource.Number)
                    .ToArray(),
                HasConfiguredResources: doorPlan.PlanTemplateNo == planNo
                    || template.WeekPlanNo != 0 || template.HolidayGroupNo != 0
                    || week.WeekPlanCfg.Any(item => item.Enable),
                WeekPlanNo: template.WeekPlanNo));
        }

        return new DevicePlanInventory(
            new DeviceScheduleLimits(
                capabilities.MaximumSegmentsPerDay,
                capabilities.MinimumPlanNumber,
                capabilities.MaximumPlanNumber),
            slots,
            doorPlan.Enable ? doorPlan.PlanTemplateNo : 0);
    }

    public Task<IReadOnlyList<DevicePlanResource>> CreateDesiredResourcesAsync(
        ScheduleDefinition schedule,
        int planNumber,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capabilities = _capabilities.GetValueOrDefault(
            schedule.DeviceId,
            HikvisionWeekPlanCapabilities.VerifiedDsK1T341);
        var week = mapper.MapWeekPlan(schedule, planNumber, capabilities);
        var holidays = mapper.MapHolidayPlans(schedule, firstPlanNo: 1);
        var holidayGroupNo = holidays.Count == 0 ? 0 : planNumber;
        var template = new DoorStatusPlanTemplate(
            planNumber,
            CreateOwnedName(schedule),
            planNumber,
            holidayGroupNo);
        var doorPlan = new DoorStatusPlan(
            schedule.DoorNumber,
            schedule.Enabled,
            schedule.Enabled ? planNumber : 0);
        var resources = new List<DevicePlanResource>
        {
            Resource(
                DevicePlanResourceKind.WeekPlan,
                planNumber,
                HikvisionPlanJson.SerializeWeekPlan(week))
        };
        resources.AddRange(holidays.Select(holiday => Resource(
            DevicePlanResourceKind.HolidayPlan,
            holiday.PlanNo,
            HikvisionPlanJson.SerializeHolidayPlan(holiday))));
        if (holidays.Count > 0)
        {
            var group = new DoorStatusHolidayGroupCfg(
                holidayGroupNo,
                true,
                CreateOwnedName(schedule),
                holidays.Select(plan => plan.PlanNo).ToArray());
            resources.Add(Resource(
                DevicePlanResourceKind.HolidayGroup,
                group.GroupNo,
                HikvisionPlanJson.SerializeHolidayGroup(group)));
        }

        resources.Add(Resource(
            DevicePlanResourceKind.Template,
            template.TemplateNo,
            HikvisionPlanJson.SerializePlanTemplate(template)));
        resources.Add(Resource(
            DevicePlanResourceKind.DoorAssignment,
            doorPlan.DoorNo,
            HikvisionPlanJson.SerializeDoorPlan(doorPlan)));
        return Task.FromResult<IReadOnlyList<DevicePlanResource>>(resources);
    }

    public async Task<(DevicePlanResource? Snapshot, bool RequiresAdoption)> InspectUnreferencedAsync(
        Guid deviceId,
        DevicePlanResource target,
        CancellationToken cancellationToken)
    {
        // An unreferenced number can contain another owner's data. The controller exposes
        // disabled slots too, so a failed GET (including 404) cannot establish absence.
        var previous = await ReadAsync(deviceId, target, cancellationToken);
        if (previous.Kind == DevicePlanResourceKind.HolidayPlan)
        {
            var holiday = HikvisionPlanJson.DeserializeHolidayPlan(previous.CanonicalPayload);
            if (holiday.PlanNo != target.Number)
                throw new InvalidDataException("Unexpected holiday plan number.");
            return (previous, holiday.Enable || holiday.HolidayPlanCfg.Any(slot => slot.Enable));
        }
        if (previous.Kind == DevicePlanResourceKind.HolidayGroup)
        {
            var group = HikvisionPlanJson.DeserializeHolidayGroup(previous.CanonicalPayload);
            if (group.GroupNo != target.Number)
                throw new InvalidDataException("Unexpected holiday group number.");
            return (previous, group.Enable || group.HolidayPlanNumbers.Count > 0
                || !string.IsNullOrWhiteSpace(group.Name));
        }
        throw new InvalidDataException("Required device plan snapshot is incomplete.");
    }

    public async Task WriteAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken)
    {
        var context = await ResolveAsync(deviceId, cancellationToken);
        try
        {
            await WriteCoreAsync(context, resource, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw GatewayException(resource, exception);
        }
    }

    public async Task<DevicePlanResource> ReadAsync(
        Guid deviceId,
        DevicePlanResource expected,
        CancellationToken cancellationToken)
    {
        var context = await ResolveAsync(deviceId, cancellationToken);
        try
        {
            var payload = expected.Kind switch
            {
                DevicePlanResourceKind.WeekPlan => HikvisionPlanJson.SerializeWeekPlan(
                    await api.GetWeekPlanAsync(
                        context.Endpoint, context.Password, expected.Number, cancellationToken)),
                DevicePlanResourceKind.HolidayPlan => HikvisionPlanJson.SerializeHolidayPlan(
                    await api.GetHolidayPlanAsync(
                        context.Endpoint, context.Password, expected.Number, cancellationToken)),
                DevicePlanResourceKind.HolidayGroup => HikvisionPlanJson.SerializeHolidayGroup(
                    await api.GetHolidayGroupAsync(
                        context.Endpoint, context.Password, expected.Number, cancellationToken)),
                DevicePlanResourceKind.Template => HikvisionPlanJson.SerializePlanTemplate(
                    await api.GetPlanTemplateAsync(
                        context.Endpoint, context.Password, expected.Number, cancellationToken)),
                DevicePlanResourceKind.DoorAssignment => HikvisionPlanJson.SerializeDoorPlan(
                    await api.GetDoorPlanAsync(
                        context.Endpoint, context.Password, expected.Number, cancellationToken)),
                _ => throw new ArgumentOutOfRangeException(nameof(expected))
            };
            return expected with { CanonicalPayload = payload };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw GatewayException(expected, exception);
        }
    }

    public Task RestoreAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken) =>
        WriteAsync(deviceId, resource, cancellationToken);

    public async Task ClearAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken)
    {
        var context = await ResolveAsync(deviceId, cancellationToken);
        try
        {
            switch (resource.Kind)
            {
                case DevicePlanResourceKind.WeekPlan:
                    await api.PutWeekPlanAsync(
                        context.Endpoint,
                        context.Password,
                        new DoorStatusWeekPlanCfg(
                            resource.Number,
                            Enum.GetValues<DayOfWeek>()
                                .SelectMany(day => Enumerable.Range(1, 8)
                                    .Select(id => WeekPlanCfg.Disabled(day.ToString(), id)))
                                .ToArray()),
                        cancellationToken);
                    break;
                case DevicePlanResourceKind.HolidayPlan:
                    await api.PutHolidayPlanAsync(
                        context.Endpoint,
                        context.Password,
                        new DoorStatusHolidayPlanCfg(
                            resource.Number,
                            false,
                            "1970-01-01",
                            "1970-01-01",
                            Enumerable.Range(1, 8)
                                .Select(HolidayPlanCfg.Disabled)
                                .ToArray()),
                        cancellationToken);
                    break;
                case DevicePlanResourceKind.HolidayGroup:
                    await api.PutHolidayGroupAsync(
                        context.Endpoint,
                        context.Password,
                        new DoorStatusHolidayGroupCfg(
                            resource.Number,
                            false,
                            null,
                            []),
                        cancellationToken);
                    break;
                case DevicePlanResourceKind.Template:
                    await api.PutPlanTemplateAsync(
                        context.Endpoint,
                        context.Password,
                        new DoorStatusPlanTemplate(resource.Number, null, 0, 0),
                        cancellationToken);
                    break;
                case DevicePlanResourceKind.DoorAssignment:
                    await api.PutDoorPlanAsync(
                        context.Endpoint,
                        context.Password,
                        new DoorStatusPlan(resource.Number, false, 0),
                        cancellationToken);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(resource));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw GatewayException(resource, exception);
        }
    }

    public async Task<bool> UnassignOwnedAsync(
        ScheduleDefinition schedule,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var context = await ResolveAsync(schedule.DeviceId, cancellationToken);
        var current = await api.GetDoorPlanAsync(
            context.Endpoint,
            context.Password,
            schedule.DoorNumber,
            cancellationToken);
        if (current.PlanTemplateNo == 0)
        {
            return true;
        }

        var template = await api.GetPlanTemplateAsync(
            context.Endpoint,
            context.Password,
            current.PlanTemplateNo,
            cancellationToken);
        if (!DevicePlanOwnership.IsOwnedBy(schedule.Id, template.Name))
        {
            return false;
        }

        await api.PutDoorPlanAsync(
            context.Endpoint,
            context.Password,
            new DoorStatusPlan(schedule.DoorNumber, false, 0),
            cancellationToken);
        var readback = await api.GetDoorPlanAsync(
            context.Endpoint,
            context.Password,
            schedule.DoorNumber,
            cancellationToken);
        return readback.DoorNo == schedule.DoorNumber
            && !readback.Enable
            && readback.PlanTemplateNo == 0;
    }

    private async Task WriteCoreAsync(
        DeviceContext context,
        DevicePlanResource resource,
        CancellationToken cancellationToken)
    {
        switch (resource.Kind)
        {
            case DevicePlanResourceKind.WeekPlan:
                await api.PutWeekPlanAsync(
                    context.Endpoint,
                    context.Password,
                    HikvisionPlanJson.DeserializeWeekPlan(resource.CanonicalPayload),
                    cancellationToken);
                break;
            case DevicePlanResourceKind.HolidayPlan:
                await api.PutHolidayPlanAsync(
                    context.Endpoint,
                    context.Password,
                    HikvisionPlanJson.DeserializeHolidayPlan(resource.CanonicalPayload),
                    cancellationToken);
                break;
            case DevicePlanResourceKind.HolidayGroup:
                await api.PutHolidayGroupAsync(
                    context.Endpoint,
                    context.Password,
                    HikvisionPlanJson.DeserializeHolidayGroup(resource.CanonicalPayload),
                    cancellationToken);
                break;
            case DevicePlanResourceKind.Template:
                await api.PutPlanTemplateAsync(
                    context.Endpoint,
                    context.Password,
                    HikvisionPlanJson.DeserializePlanTemplate(resource.CanonicalPayload),
                    cancellationToken);
                break;
            case DevicePlanResourceKind.DoorAssignment:
                var doorPlan = HikvisionPlanJson.DeserializeDoorPlan(
                    resource.CanonicalPayload);
                await api.PutDoorPlanAsync(
                    context.Endpoint,
                    context.Password,
                    doorPlan with { DoorNo = resource.Number },
                    cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(resource));
        }
    }

    private async Task<DeviceContext> ResolveAsync(
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        var device = await deviceStore.FindByIdAsync(deviceId, cancellationToken)
            ?? throw new InvalidOperationException("Device configuration is unavailable.");
        if (!device.Enabled)
        {
            throw new InvalidOperationException("Device configuration is unavailable.");
        }

        var password = await credentialStore.ReadPasswordAsync(
            device.CredentialTarget,
            cancellationToken);
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Device credential is unavailable.");
        }

        return new DeviceContext(device.ToEndpoint(), password);
    }

    private static DevicePlanResource Resource(
        DevicePlanResourceKind kind,
        int number,
        string payload) => new(kind, number, payload);

    private static DevicePlanGatewayException GatewayException(
        DevicePlanResource resource,
        Exception exception)
    {
        if (exception is not HikvisionPlanRequestException requestException)
        {
            return new DevicePlanGatewayException(
                DevicePlanGatewayFailureReason.Unavailable,
                resource.Kind,
                resource.Number,
                null,
                null,
                exception);
        }

        var reason = requestException.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                DevicePlanGatewayFailureReason.PermissionDenied,
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict
                or HttpStatusCode.UnprocessableEntity =>
                DevicePlanGatewayFailureReason.Rejected,
            _ => DevicePlanGatewayFailureReason.Unavailable
        };
        var deviceCode = requestException.DeviceSubStatusCode
            ?? requestException.DeviceStatusString
            ?? requestException.DeviceStatusCode;
        return new DevicePlanGatewayException(
            reason,
            resource.Kind,
            resource.Number,
            requestException.StatusCode is null
                ? null
                : (int)requestException.StatusCode.Value,
            deviceCode,
            requestException);
    }

    private static string CreateOwnedName(ScheduleDefinition schedule) =>
        DevicePlanOwnership.CreateName(schedule.Id, schedule.Name, 32);

    private sealed record DeviceContext(DeviceEndpoint Endpoint, string Password);
}
