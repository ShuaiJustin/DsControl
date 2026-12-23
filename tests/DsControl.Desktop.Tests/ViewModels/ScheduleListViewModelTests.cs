using DsControl.Contracts;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class ScheduleListViewModelTests
{
    [Fact]
    public async Task Initialize_loads_schedules_for_the_authenticated_session()
    {
        var schedule = ExistingSchedule();
        var rpc = new RecordingRpc
        {
            ScheduleListResponse = [schedule],
        };
        var session = AuthenticatedSession();
        var vm = new ScheduleListViewModel(
            rpc,
            new RecordingConfirmationService(true),
            session,
            RecordingRpc.TrustedDevice());

        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        vm.Schedules.Should().ContainSingle().Which.Schedule.Should().Be(schedule);
        vm.Schedules.Single().SyncStateText.Should().Be("草稿");
        vm.Schedules.Single().ExecutionModeText.Should().Be("设备执行");
        rpc.ListScheduleTokens.Should().ContainSingle().Which.Should().Be("schedule-session");
    }

    [Fact]
    public async Task Canceled_load_ignores_a_response_from_an_rpc_that_does_not_cancel()
    {
        var response = new TaskCompletionSource<IReadOnlyList<ScheduleDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            ScheduleListHandler = (_, _) => response.Task,
        };
        var vm = new ScheduleListViewModel(
            rpc,
            new RecordingConfirmationService(true),
            AuthenticatedSession(),
            RecordingRpc.TrustedDevice());
        using var cancellation = new CancellationTokenSource();

        var load = vm.InitializeAsync(cancellation.Token);
        cancellation.Cancel();
        response.SetResult([ExistingSchedule()]);

        var act = () => load;
        await act.Should().ThrowAsync<OperationCanceledException>();
        vm.Schedules.Should().BeEmpty();
        vm.ErrorMessage.Should().BeEmpty();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void New_schedule_opens_a_complete_weekly_editor_for_the_current_door()
    {
        var session = AuthenticatedSession();
        var device = RecordingRpc.TrustedDevice();
        var vm = new ScheduleListViewModel(
            new RecordingRpc(),
            new RecordingConfirmationService(true),
            session,
            device);

        vm.NewCommand.Execute(null);

        vm.Editor.Should().NotBeNull();
        vm.Editor!.DeviceId.Should().Be(device.Id);
        vm.Editor.DoorNumber.Should().Be(device.DoorNumber);
        vm.Editor.WeeklyRules.Should().HaveCount(7);
        vm.IsEditing.Should().BeTrue();
    }

    [Fact]
    public async Task Confirmed_delete_removes_schedule_and_calls_the_service()
    {
        var schedule = ExistingSchedule();
        var rpc = new RecordingRpc
        {
            ScheduleListResponse = [schedule],
            DeleteScheduleResponse = true,
        };
        var confirmations = new RecordingConfirmationService(true);
        var vm = new ScheduleListViewModel(
            rpc,
            confirmations,
            AuthenticatedSession(),
            RecordingRpc.TrustedDevice());
        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        await vm.DeleteCommand.ExecuteAsync(vm.Schedules.Single());

        confirmations.ScheduleDeleteRequests.Should().ContainSingle().Which.Should().Be(schedule);
        rpc.DeleteScheduleRequests.Should().ContainSingle().Which.Should().Be(schedule.Id);
        vm.Schedules.Should().BeEmpty();
    }

    [Fact]
    public async Task Saving_new_schedule_adds_it_to_the_list_without_manual_refresh()
    {
        var rpc = new RecordingRpc();
        var session = AuthenticatedSession();
        var device = RecordingRpc.TrustedDevice();
        var vm = new ScheduleListViewModel(
            rpc,
            new RecordingConfirmationService(true),
            session,
            device);

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.Schedules.Should().BeEmpty();

        vm.NewCommand.Execute(null);
        vm.Editor.Should().NotBeNull();
        vm.Editor!.Name = "刚添加的计划";
        var monday = vm.Editor.WeeklyRules.Single(rule => rule.Day == "Monday");
        monday.Segments.Add(new ScheduleSegmentEditorViewModel(
            new ScheduleSegmentDto("08:00:00", "18:10:00", "RemainOpen"),
            () => { }));

        await vm.Editor.SaveCommand.ExecuteAsync(null);

        vm.Schedules.Should().ContainSingle();
        vm.Schedules.Single().Name.Should().Be("刚添加的计划");
        vm.Schedules.Single().SyncState.Should().Be("Draft");
        rpc.SaveScheduleRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task Closing_an_editor_with_unsaved_changes_keeps_it_open_when_discard_is_declined()
    {
        var confirmations = new RecordingConfirmationService(false);
        var vm = new ScheduleListViewModel(
            new RecordingRpc(),
            confirmations,
            AuthenticatedSession(),
            RecordingRpc.TrustedDevice());
        vm.NewCommand.Execute(null);
        vm.Editor!.Name = "尚未保存的调整";

        await vm.CloseEditorCommand.ExecuteAsync(null);

        vm.Editor.Should().NotBeNull();
        confirmations.DiscardRequests.Should().ContainSingle().Which.Should().Be("尚未保存的调整");
    }

    [Fact]
    public async Task Closing_an_editor_without_changes_does_not_ask_to_discard()
    {
        var confirmations = new RecordingConfirmationService(true);
        var vm = new ScheduleListViewModel(
            new RecordingRpc(),
            confirmations,
            AuthenticatedSession(),
            RecordingRpc.TrustedDevice());
        vm.NewCommand.Execute(null);

        await vm.CloseEditorCommand.ExecuteAsync(null);

        vm.Editor.Should().BeNull();
        confirmations.DiscardRequests.Should().BeEmpty();
    }

    private static SessionContext AuthenticatedSession()
    {
        var session = new SessionContext();
        session.Set("schedule-session", DateTimeOffset.UtcNow.AddMinutes(10));
        return session;
    }

    private static ScheduleDto ExistingSchedule() => new(
        Guid.Parse("30000000-0000-0000-0000-000000000001"),
        RecordingRpc.TrustedDevice().Id,
        RecordingRpc.TrustedDevice().DoorNumber,
        "工作日常开",
        "Device",
        "China Standard Time",
        true,
        [new WeeklyRuleDto(
            "Monday",
            [new ScheduleSegmentDto("08:30:00", "18:00:00", "RemainOpen")])],
        [],
        "Draft",
        null,
        1);
}
