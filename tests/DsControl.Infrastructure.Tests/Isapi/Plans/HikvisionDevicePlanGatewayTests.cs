using System.Net;
using System.Text;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Isapi.Plans;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Isapi.Plans;

public sealed class HikvisionDevicePlanGatewayTests
{
    private const string TestPassword = "test-device-password";

    [Fact]
    public async Task Disabled_legacy_assignment_cannot_confirm_enable_or_reactivate_during_restore()
    {
        var ct = TestContext.Current.CancellationToken;
        var api = new StubPlanApiGateway();
        var gateway = CreateGateway(api);
        var device = Device();
        var disabled = HikvisionPlanJson.DeserializeDoorPlan(
            """{"DoorStatusPlan":{"doorNo":1,"enable":false,"planTemplateNo":1}}""");
        await api.PutDoorPlanAsync(device.ToEndpoint(), TestPassword, disabled, ct);
        var inventory = await gateway.InspectAsync(device.Id, 1, ct);
        var snapshot = inventory.Slots.Single().SnapshotResources.Single(
            resource => resource.Kind == DevicePlanResourceKind.DoorAssignment);
        var expected = (await gateway.CreateDesiredResourcesAsync(
            ScheduleFixtures.WeekdaysOpen0830To1800(mode: ExecutionMode.Device), 1, ct))
            .Single(resource => resource.Kind == DevicePlanResourceKind.DoorAssignment);

        var actual = await gateway.ReadAsync(device.Id, expected, ct);
        actual.Should().NotBe(expected);
        actual.Should().Be(snapshot);
        await gateway.WriteAsync(device.Id, expected, ct);
        api.DoorPlan.Enable.Should().BeTrue();
        await gateway.RestoreAsync(device.Id, snapshot, ct);
        api.DoorPlan.Enable.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Unreferenced_holiday_is_checked_before_writes_and_restored_after_readback_failure(
        bool confirmed, bool readFails)
    {
        var api = new StubPlanApiGateway { ReferencedHoliday = 3, FailUnreferencedRead = readFails };
        var schedule = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(new DateOnly(2026, 10, 1))
            with { Mode = ExecutionMode.Device };
        api.TemplateName = DevicePlanOwnership.CreateName(schedule.Id, schedule.Name, 32);
        var snapshots = new RecordingDevicePlanSnapshotStore([]);
        var service = new DevicePlanSyncService(CreateGateway(api), snapshots, new AuditLogDouble(),
            new InMemoryScheduleAlertStore(), new DeviceOperationLock(),
            new DsControl.TestSupport.Time.FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero)));

        var result = await service.SyncAsync(schedule, confirmed, TestContext.Current.CancellationToken);

        if (!confirmed || readFails)
        {
            result.State.Should().Be(readFails ? ScheduleSyncState.OutOfSync : ScheduleSyncState.PendingAdoption);
            api.WeekWrites.Should().Be(0);
            api.HolidayWrites.Should().BeEmpty();
            snapshots.Snapshots.Should().BeEmpty();
            return;
        }

        result.SafeError.Should().Be(DevicePlanSyncService.ReadbackMismatchError);
        snapshots.Snapshots.Should().ContainSingle();
        var writes = api.HolidayWrites.Where(item => item.PlanNo == 1).ToArray();
        writes.Select(item => item.BeginDate).Should().Equal("2026-10-01", "2026-01-01");
        writes.Last().Enable.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Removing_shared_holidays_without_adoption_rights_never_writes_them_even_when_readback_fails(
        bool confirmed, bool temporary)
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(mode: ExecutionMode.Device);
        var api = new StubPlanApiGateway
        {
            TemplateName = DevicePlanOwnership.CreateName(schedule.Id, schedule.Name, 32),
            ExternalTemplateWeek = 2,
            ReferencedGroup = 1,
            ReferencedHoliday = 1
        };
        var snapshots = new RecordingDevicePlanSnapshotStore([]);
        var service = new DevicePlanSyncService(CreateGateway(api), snapshots, new AuditLogDouble(),
            new InMemoryScheduleAlertStore(), new DeviceOperationLock(),
            new DsControl.TestSupport.Time.FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero)));

        var result = await service.SyncAsync(schedule, confirmed, TestContext.Current.CancellationToken, temporary);

        result.SafeError.Should().Be(DevicePlanSyncService.ReadbackMismatchError);
        snapshots.Snapshots.Should().ContainSingle().Which.Resources.Select(item => item.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan, DevicePlanResourceKind.HolidayPlan,
            DevicePlanResourceKind.HolidayGroup, DevicePlanResourceKind.Template, DevicePlanResourceKind.DoorAssignment);
        api.WeekWrites.Should().Be(2);
        api.DoorPlanWrites.Should().HaveCount(2);
        api.HolidayWrites.Should().BeEmpty();
        api.HolidayGroupWrites.Should().Be(0);
    }

    private static HikvisionDevicePlanGateway CreateGateway(StubPlanApiGateway api)
    {
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        return new HikvisionDevicePlanGateway(devices, credentials, api, new HikvisionPlanMapper());
    }

    [Theory]
    [InlineData(1, false, false, ScheduleSyncState.PendingAdoption)]
    [InlineData(1, false, true, ScheduleSyncState.OutOfSync)]
    [InlineData(1, true, true, ScheduleSyncState.OutOfSync)]
    [InlineData(1, true, false, ScheduleSyncState.OutOfSync)]
    [InlineData(2, false, false, ScheduleSyncState.OutOfSync)]
    public async Task External_template_week_reference_controls_adoption_before_any_write(
        int otherWeek, bool confirmed, bool temporary, ScheduleSyncState expectedState)
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(mode: ExecutionMode.Device);
        var api = new StubPlanApiGateway
        {
            TemplateName = DevicePlanOwnership.CreateName(schedule.Id, schedule.Name, 32),
            ReferencedGroup = 0,
            ExternalTemplateWeek = otherWeek
        };
        var snapshots = new RecordingDevicePlanSnapshotStore([]);
        var service = new DevicePlanSyncService(CreateGateway(api), snapshots, new AuditLogDouble(),
            new InMemoryScheduleAlertStore(), new DeviceOperationLock(),
            new DsControl.TestSupport.Time.FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero)));

        var result = await service.SyncAsync(schedule, confirmed, TestContext.Current.CancellationToken, temporary);

        result.PlanNumber.Should().Be(1);
        result.State.Should().Be(expectedState);
        if (otherWeek == 1 && (temporary || !confirmed))
        {
            if (temporary) result.SafeError.Should().Be(DevicePlanSyncService.AssignmentChangedError);
            api.WeekWrites.Should().Be(0);
            api.DoorPlanWrites.Should().BeEmpty();
            snapshots.Snapshots.Should().BeEmpty();
            return;
        }
        // This stub always returns the original week on readback. Authorized writes must roll back.
        result.SafeError.Should().Be(DevicePlanSyncService.ReadbackMismatchError);
        api.WeekWrites.Should().Be(2);
        snapshots.Snapshots.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Different_group_number_requires_its_own_snapshot_and_never_allows_implicit_takeover(
        bool confirmed, bool manualClose)
    {
        var schedule = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(new DateOnly(2026, 10, 1))
            with { Mode = ExecutionMode.Device };
        var api = new StubPlanApiGateway
        {
            TemplateName = DevicePlanOwnership.CreateName(schedule.Id, schedule.Name, 32),
            ReferencedGroup = 3
        };
        var snapshots = new RecordingDevicePlanSnapshotStore([]);
        var service = new DevicePlanSyncService(CreateGateway(api), snapshots, new AuditLogDouble(),
            new InMemoryScheduleAlertStore(), new DeviceOperationLock(),
            new DsControl.TestSupport.Time.FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero)));

        var result = await service.SyncAsync(schedule, confirmed, TestContext.Current.CancellationToken, manualClose);

        if (!confirmed || manualClose)
        {
            result.State.Should().Be(manualClose ? ScheduleSyncState.OutOfSync : ScheduleSyncState.PendingAdoption);
            api.WeekWrites.Should().Be(0);
            snapshots.Snapshots.Should().BeEmpty();
            return;
        }
        result.SafeError.Should().Be(DevicePlanSyncService.ReadbackMismatchError);
        snapshots.Snapshots.Should().ContainSingle().Which.Resources
            .Where(item => item.Kind == DevicePlanResourceKind.HolidayGroup)
            .Select(item => item.Number).Should().Equal(1, 3);
    }

    [Fact]
    public async Task Disabled_assignment_serializes_template_zero_not_an_enabled_binding()
    {
        var credentials = new DeviceCredentialStoreDouble();
        var gateway = new HikvisionDevicePlanGateway(new DeviceStoreDouble(), credentials,
            new StubPlanApiGateway(), new HikvisionPlanMapper());
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(mode: ExecutionMode.Device) with { Enabled = false };

        var resources = await gateway.CreateDesiredResourcesAsync(schedule, 1, TestContext.Current.CancellationToken);
        var binding = resources.Single(resource => resource.Kind == DevicePlanResourceKind.DoorAssignment);

        binding.CanonicalPayload.Should().Be("{\"DoorStatusPlan\":{\"templateNo\":0}}");
        var restored = HikvisionPlanJson.DeserializeDoorPlan(binding.CanonicalPayload);
        restored.Enable.Should().BeFalse();
        restored.PlanTemplateNo.Should().Be(0);
        credentials.ReadCount.Should().Be(0);
    }

    [Fact]
    public async Task Inspect_reads_complete_slot_snapshot_and_desired_resources_are_dependency_ordered()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        var api = new StubPlanApiGateway();
        var gateway = new HikvisionDevicePlanGateway(
            devices,
            credentials,
            api,
            new HikvisionPlanMapper());

        var inventory = await gateway.InspectAsync(device.Id, 1, cancellationToken);
        var schedule = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1)) with
        {
            Mode = ExecutionMode.Device
        };
        var desired = await gateway.CreateDesiredResourcesAsync(
            schedule,
            1,
            cancellationToken);

        inventory.Limits.Should().Be(DeviceScheduleLimits.Hikvision341);
        inventory.AssignedPlanNumber.Should().Be(1);
        inventory.Slots.Should().ContainSingle();
        inventory.Slots[0].TemplateName.Should().Be("Existing device plan");
        inventory.Slots[0].SnapshotResources.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.HolidayPlan,
            DevicePlanResourceKind.HolidayGroup,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.DoorAssignment);
        desired.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.HolidayPlan,
            DevicePlanResourceKind.HolidayGroup,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.DoorAssignment);
        var desiredTemplate = HikvisionPlanJson.DeserializePlanTemplate(
            desired.Single(resource => resource.Kind == DevicePlanResourceKind.Template)
                .CanonicalPayload);
        Encoding.UTF8.GetByteCount(desiredTemplate.Name!)
            .Should().BeLessThanOrEqualTo(32);
        DevicePlanOwnership.IsOwnedBy(schedule.Id, desiredTemplate.Name).Should().BeTrue();
        credentials.ReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Desired_resources_without_holidays_do_not_write_an_empty_holiday_group()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        var gateway = new HikvisionDevicePlanGateway(
            devices,
            credentials,
            new StubPlanApiGateway(),
            new HikvisionPlanMapper());

        var desired = await gateway.CreateDesiredResourcesAsync(
            ScheduleFixtures.WeekdaysOpen0830To1800(mode: ExecutionMode.Device),
            1,
            cancellationToken);

        desired.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.DoorAssignment);
        var template = HikvisionPlanJson.DeserializePlanTemplate(
            desired.Single(resource => resource.Kind == DevicePlanResourceKind.Template)
                .CanonicalPayload);
        template.HolidayGroupNo.Should().Be(0);
    }

    [Fact]
    public async Task Write_preserves_rejected_resource_and_safe_device_code()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        var api = new StubPlanApiGateway
        {
            HolidayPlanWriteException = new HikvisionPlanRequestException(
                HttpStatusCode.BadRequest,
                "4",
                "badJsonContent",
                "Invalid Operation")
        };
        var gateway = new HikvisionDevicePlanGateway(
            devices,
            credentials,
            api,
            new HikvisionPlanMapper());
        var resource = new DevicePlanResource(
            DevicePlanResourceKind.HolidayPlan,
            2,
            HikvisionPlanJson.SerializeHolidayPlan(new DoorStatusHolidayPlanCfg(
                2,
                true,
                "2026-10-01",
                "2026-10-01",
                [HolidayPlanCfg.Disabled(1)])));

        var act = () => gateway.WriteAsync(device.Id, resource, cancellationToken);

        var exception = await act.Should().ThrowExactlyAsync<DevicePlanGatewayException>();
        exception.Which.Reason.Should().Be(DevicePlanGatewayFailureReason.Rejected);
        exception.Which.ResourceKind.Should().Be(DevicePlanResourceKind.HolidayPlan);
        exception.Which.ResourceNumber.Should().Be(2);
        exception.Which.HttpStatus.Should().Be(400);
        exception.Which.DeviceCode.Should().Be("badJsonContent");
    }

    [Fact]
    public async Task Read_preserves_rejected_resource_and_safe_device_code()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        var api = new StubPlanApiGateway
        {
            HolidayPlanReadException = new HikvisionPlanRequestException(
                HttpStatusCode.Forbidden,
                "4",
                "noPermission",
                "Forbidden")
        };
        var gateway = new HikvisionDevicePlanGateway(
            devices,
            credentials,
            api,
            new HikvisionPlanMapper());
        var expected = new DevicePlanResource(
            DevicePlanResourceKind.HolidayPlan,
            2,
            HikvisionPlanJson.SerializeHolidayPlan(new DoorStatusHolidayPlanCfg(
                2,
                true,
                "2026-10-01",
                "2026-10-01",
                [HolidayPlanCfg.Disabled(1)])));

        var act = () => gateway.ReadAsync(device.Id, expected, cancellationToken);

        var exception = await act.Should().ThrowExactlyAsync<DevicePlanGatewayException>();
        exception.Which.Reason.Should().Be(DevicePlanGatewayFailureReason.PermissionDenied);
        exception.Which.ResourceKind.Should().Be(DevicePlanResourceKind.HolidayPlan);
        exception.Which.ResourceNumber.Should().Be(2);
        exception.Which.HttpStatus.Should().Be(403);
        exception.Which.DeviceCode.Should().Be("noPermission");
    }

    [Fact]
    public async Task Unassign_owned_plan_writes_template_zero_and_requires_matching_readback()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(
            mode: ExecutionMode.Device);
        var api = new StubPlanApiGateway
        {
            TemplateName = DevicePlanOwnership.CreateName(
                schedule.Id,
                schedule.Name,
                64)
        };
        var gateway = new HikvisionDevicePlanGateway(
            devices,
            credentials,
            api,
            new HikvisionPlanMapper());

        var result = await gateway.UnassignOwnedAsync(schedule, cancellationToken);

        result.Should().BeTrue();
        api.DoorPlanWrites.Should().ContainSingle().Which.Should().Be(
            new DoorStatusPlan(1, false, 0));
        api.DoorPlan.Should().Be(new DoorStatusPlan(1, false, 0));
    }

    [Fact]
    public async Task Unassign_refuses_to_modify_a_plan_owned_by_another_schedule()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var devices = new DeviceStoreDouble();
        var credentials = new DeviceCredentialStoreDouble();
        var device = Device();
        devices.Seed(device);
        credentials.Seed(device.CredentialTarget, TestPassword);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(
            mode: ExecutionMode.Device);
        var api = new StubPlanApiGateway
        {
            TemplateName = DevicePlanOwnership.CreateName(
                Guid.NewGuid(),
                "Another schedule",
                64)
        };
        var gateway = new HikvisionDevicePlanGateway(
            devices,
            credentials,
            api,
            new HikvisionPlanMapper());

        var result = await gateway.UnassignOwnedAsync(schedule, cancellationToken);

        result.Should().BeFalse();
        api.DoorPlanWrites.Should().BeEmpty();
        api.DoorPlan.PlanTemplateNo.Should().Be(1);
    }

    private static DeviceConfiguration Device() => new(
        ScheduleFixtures.DeviceId,
        "Test controller",
        "https",
        "controller.test",
        443,
        "device-user",
        "DsControl.Tests/device",
        1,
        TimeSpan.FromSeconds(3),
        new string('A', 64),
        null,
        null,
        true,
        null);

    private sealed class StubPlanApiGateway : IHikvisionPlanApiGateway
    {
        public string TemplateName { get; set; } = "Existing device plan";

        public DoorStatusPlan DoorPlan { get; private set; } = new(1, true, 1);

        public List<DoorStatusPlan> DoorPlanWrites { get; } = [];

        public int ReferencedHoliday { get; init; } = 1;
        public int ReferencedGroup { get; init; } = 1;
        public int? ExternalTemplateWeek { get; init; }
        public bool FailUnreferencedRead { get; init; }
        public int WeekWrites { get; private set; }
        public int HolidayGroupWrites { get; private set; }
        public List<DoorStatusHolidayPlanCfg> HolidayWrites { get; } = [];

        public Exception? HolidayPlanWriteException { get; init; }

        public Exception? HolidayPlanReadException { get; init; }

        public Task<HikvisionWeekPlanCapabilities> GetWeekPlanCapabilitiesAsync(
            DeviceEndpoint endpoint,
            string password,
            CancellationToken cancellationToken) =>
            Task.FromResult(ExternalTemplateWeek.HasValue
                ? new HikvisionWeekPlanCapabilities(1, 2, 8, HikvisionWeekPlanCapabilities.VerifiedDsK1T341.SupportedStatuses)
                : HikvisionWeekPlanCapabilities.VerifiedDsK1T341);

        public Task<DoorStatusWeekPlanCfg> GetWeekPlanAsync(
            DeviceEndpoint endpoint,
            string password,
            int planNo,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DoorStatusWeekPlanCfg(
                planNo,
                [WeekPlanCfg.Disabled("Monday", 1)]));

        public Task PutWeekPlanAsync(
            DeviceEndpoint endpoint,
            string password,
            DoorStatusWeekPlanCfg value,
            CancellationToken cancellationToken)
        {
            WeekWrites++;
            return Task.CompletedTask;
        }

        public Task<DoorStatusHolidayPlanCfg> GetHolidayPlanAsync(
            DeviceEndpoint endpoint,
            string password,
            int planNo,
            CancellationToken cancellationToken)
        {
            if (FailUnreferencedRead && planNo != ReferencedHoliday)
                throw new TimeoutException();
            return HolidayPlanReadException is null
                ? Task.FromResult(new DoorStatusHolidayPlanCfg(
                    planNo,
                    true,
                    "2026-01-01",
                    "2026-01-01",
                    [HolidayPlanCfg.Disabled(1)]))
                : Task.FromException<DoorStatusHolidayPlanCfg>(HolidayPlanReadException);
        }

        public Task PutHolidayPlanAsync(
            DeviceEndpoint endpoint,
            string password,
            DoorStatusHolidayPlanCfg value,
            CancellationToken cancellationToken)
        {
            HolidayWrites.Add(value);
            return HolidayPlanWriteException is null
                ? Task.CompletedTask
                : Task.FromException(HolidayPlanWriteException);
        }

        public Task<DoorStatusHolidayGroupCfg> GetHolidayGroupAsync(
            DeviceEndpoint endpoint,
            string password,
            int groupNo,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DoorStatusHolidayGroupCfg(
                groupNo,
                true,
                "Existing holidays",
                [ReferencedHoliday]));

        public Task PutHolidayGroupAsync(
            DeviceEndpoint endpoint,
            string password,
            DoorStatusHolidayGroupCfg value,
            CancellationToken cancellationToken)
        {
            HolidayGroupWrites++;
            return Task.CompletedTask;
        }

        public Task<DoorStatusPlanTemplate> GetPlanTemplateAsync(
            DeviceEndpoint endpoint,
            string password,
            int templateNo,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DoorStatusPlanTemplate(
                templateNo,
                templateNo == 2 ? "Other controller plan" : TemplateName,
                templateNo == 2 ? ExternalTemplateWeek ?? 2 : 1,
                ReferencedGroup));

        public Task PutPlanTemplateAsync(
            DeviceEndpoint endpoint,
            string password,
            DoorStatusPlanTemplate value,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<DoorStatusPlan> GetDoorPlanAsync(
            DeviceEndpoint endpoint,
            string password,
            int doorNo,
            CancellationToken cancellationToken) =>
            Task.FromResult(DoorPlan);

        public Task PutDoorPlanAsync(
            DeviceEndpoint endpoint,
            string password,
            DoorStatusPlan value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DoorPlanWrites.Add(value);
            DoorPlan = value;
            return Task.CompletedTask;
        }
    }
}
