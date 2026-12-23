using DsControl.Core.Devices;

namespace DsControl.Infrastructure.Isapi.Plans;

public interface IHikvisionPlanApiGateway
{
    Task<HikvisionWeekPlanCapabilities> GetWeekPlanCapabilitiesAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken);

    Task<DoorStatusWeekPlanCfg> GetWeekPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        int planNo,
        CancellationToken cancellationToken);

    Task PutWeekPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusWeekPlanCfg value,
        CancellationToken cancellationToken);

    Task<DoorStatusHolidayPlanCfg> GetHolidayPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        int planNo,
        CancellationToken cancellationToken);

    Task PutHolidayPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusHolidayPlanCfg value,
        CancellationToken cancellationToken);

    Task<DoorStatusHolidayGroupCfg> GetHolidayGroupAsync(
        DeviceEndpoint endpoint,
        string password,
        int groupNo,
        CancellationToken cancellationToken);

    Task PutHolidayGroupAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusHolidayGroupCfg value,
        CancellationToken cancellationToken);

    Task<DoorStatusPlanTemplate> GetPlanTemplateAsync(
        DeviceEndpoint endpoint,
        string password,
        int templateNo,
        CancellationToken cancellationToken);

    Task PutPlanTemplateAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusPlanTemplate value,
        CancellationToken cancellationToken);

    Task<DoorStatusPlan> GetDoorPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        int doorNo,
        CancellationToken cancellationToken);

    Task PutDoorPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusPlan value,
        CancellationToken cancellationToken);
}
