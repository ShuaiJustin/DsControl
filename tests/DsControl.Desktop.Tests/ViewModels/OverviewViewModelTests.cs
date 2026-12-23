using DsControl.Contracts;
using DsControl.Core.Devices;
using DsControl.Desktop.ViewModels;
using DsControl.Desktop.Tests.Support;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class OverviewViewModelTests
{
    [Fact]
    public async Task Manual_refresh_cannot_release_control_lock_while_command_is_pending()
    {
        var pending = new TaskCompletionSource<DoorCommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc { ExecuteHandler = (_, _) => pending.Task };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        var executing = vm.OpenCommand.ExecuteAsync(null);
        vm.RefreshCommand.CanExecute(null).Should().BeFalse();
        await vm.RefreshAsync();
        vm.IsBusy.Should().BeTrue();
        vm.CloseCommand.CanExecute(null).Should().BeFalse();
        await vm.CloseCommand.ExecuteAsync(null);
        rpc.Commands.Should().ContainSingle();
        rpc.OverviewCallCount.Should().Be(0);

        pending.SetResult(new DoorCommandResponse(CommandOutcome.Succeeded, RecordingRpc.OnlineStatus(), Guid.NewGuid(), null));
        await executing;
        rpc.OverviewCallCount.Should().Be(1);
        vm.RefreshCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Late_silent_refresh_cannot_overwrite_post_command_snapshot()
    {
        var stale = new TaskCompletionSource<OverviewResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc { OverviewHandler = (_, _) => stale.Task };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));
        var background = vm.SilentRefreshAsync(TestContext.Current.CancellationToken);
        var current = RecordingRpc.OnlineOverview() with { ActiveAlertCount = 4 };
        rpc.OverviewHandler = (_, _) => Task.FromResult(current);

        await vm.OpenCommand.ExecuteAsync(null);
        stale.SetResult(RecordingRpc.OnlineOverview() with { ActiveAlertCount = 1, NetworkState = "Offline" });
        await background;

        vm.ActiveAlertCount.Should().Be(4);
        vm.NetworkState.Should().Be("Online");
        vm.RefreshErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public void Offline_snapshot_marks_cached_door_state_and_preserves_its_time()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        var previous = DateTimeOffset.UtcNow.AddMinutes(-20);
        vm.Apply(RecordingRpc.OnlineOverview() with { NetworkState = "Offline", RefreshedAt = previous });
        vm.RefreshErrorMessage.Should().Contain("上次成功");
        vm.LastRefreshAt.Should().Be(previous);
        vm.OpenCommand.CanExecute(null).Should().BeFalse();

        vm.Apply(RecordingRpc.OnlineOverview() with { NetworkState = "Offline", DoorStatus = null });
        vm.RefreshErrorMessage.Should().Contain("不可用");
    }

    [Fact]
    public async Task Authentication_error_from_an_old_request_does_not_expire_new_login()
    {
        var pending = new TaskCompletionSource<OverviewResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc { OverviewHandler = (_, _) => pending.Task };
        var session = new SessionContext();
        session.Set("old-session", DateTimeOffset.UtcNow.AddMinutes(1));
        var vm = new OverviewViewModel(rpc, new RecordingConfirmationService(true), session);
        var request = vm.SilentRefreshAsync(TestContext.Current.CancellationToken);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        session.Set("new-session", deadline);

        pending.SetException(new StreamJsonRpc.RemoteInvocationException("expired", 1001, new object()));
        await request;

        session.IsAuthenticated.Should().BeTrue();
        session.ExpiresAt.Should().Be(deadline);
        session.Clear();
    }

    [Fact]
    public async Task Automatic_refresh_does_not_extend_the_session_but_manual_refresh_does()
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(1);
        var session = new SessionContext();
        session.Set("test-session-token", deadline);
        var rpc = new RecordingRpc();
        var vm = new OverviewViewModel(rpc, new RecordingConfirmationService(true), session);

        await vm.SilentRefreshAsync(TestContext.Current.CancellationToken);
        rpc.PollOverviewCallCount.Should().Be(1);
        session.ExpiresAt.Should().Be(deadline);
        await vm.RefreshAsync();
        rpc.PollOverviewCallCount.Should().Be(1);
        session.ExpiresAt.Should().BeAfter(deadline);
        session.Clear();
    }

    [Fact]
    public void Unconfigured_overview_exposes_configuration_action()
    {
        var configureCalls = 0;
        var vm = new OverviewViewModel(
            new RecordingRpc(),
            new RecordingConfirmationService(true),
            new SessionContext(),
            () => configureCalls++);

        vm.Apply(new OverviewResponse(null, null, true));

        vm.IsConfigured.Should().BeFalse();
        vm.IsUnconfigured.Should().BeTrue();
        vm.ConfigureDeviceCommand.CanExecute(null).Should().BeTrue();

        vm.ConfigureDeviceCommand.Execute(null);

        configureCalls.Should().Be(1);
    }

    [Fact]
    public void Apply_maps_complete_overview_snapshot()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        var refreshedAt = DateTimeOffset.Parse("2026-07-16T10:00:00+08:00");
        var scheduleId = Guid.Parse("30000000-0000-0000-0000-000000000001");
        var response = new OverviewResponse(
            RecordingRpc.TrustedDevice(),
            RecordingRpc.OnlineStatus(),
            true,
            "Online",
            refreshedAt,
            [new TodayPlanItemDto(
                scheduleId,
                "工作日开放",
                "Device",
                "Synced",
                "RemainOpen",
                "2026-07-16T18:00:00+08:00",
                "RemainClosed")],
            [new RecentEventDto(
                refreshedAt.AddMinutes(-1),
                "admin",
                "一号门",
                "manual",
                "Open",
                "Succeeded",
                null,
                Guid.Parse("60000000-0000-0000-0000-000000000001"))],
            1,
            "Critical");

        vm.Apply(response);

        vm.NetworkState.Should().Be("Online");
        vm.LastRefreshAt.Should().Be(refreshedAt);
        vm.TodayPlan.Should().ContainSingle().Which.ScheduleId.Should().Be(scheduleId);
        vm.RecentEvents.Should().ContainSingle().Which.Action.Should().Be("Open");
        vm.ActiveAlertCount.Should().Be(1);
        vm.HasCriticalAlerts.Should().BeTrue();
    }

    [Fact]
    public void Apply_localizes_recent_event_codes_and_preserves_raw_values()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        var response = RecordingRpc.OnlineOverview() with
        {
            RecentEvents =
            [
                new RecentEventDto(
                    DateTimeOffset.Parse("2026-07-18T09:13:42+08:00"),
                    "系统",
                    "门禁",
                    "device-schedule",
                    "SyncSchedule",
                    "OutOfSync",
                    "DEVICE_PLAN_ROLLBACK_FAILED",
                    Guid.Parse("60000000-0000-0000-0000-000000000002")),
            ],
        };

        vm.Apply(response);

        var item = vm.RecentEvents.Should().ContainSingle().Subject;
        item.SourceText.Should().Be("设备计划");
        item.ActionText.Should().Be("同步计划");
        item.OutcomeText.Should().Be("同步异常");
        item.ErrorText.Should().Be("设备计划回滚失败");
        item.SourceCode.Should().Be("device-schedule");
        item.ActionCode.Should().Be("SyncSchedule");
        item.OutcomeCode.Should().Be("OutOfSync");
        item.ErrorCode.Should().Be("DEVICE_PLAN_ROLLBACK_FAILED");
        item.ErrorToolTipText.Should().Be(
            $"原始错误：DEVICE_PLAN_ROLLBACK_FAILED{Environment.NewLine}" +
            "关联编号：60000000-0000-0000-0000-000000000002");
    }

    [Theory]
    [InlineData(
        "DEVICE_PLAN_WRITE_FORBIDDEN; resource=WeekPlan; status=403; deviceCode=noPermission",
        "设备账号无计划写入权限")]
    [InlineData(
        "DEVICE_PLAN_WRITE_REJECTED; resource=HolidayPlan; status=400; deviceCode=badJsonContent",
        "设备拒绝计划数据")]
    public void Recent_event_localizes_device_plan_write_failures(
        string safeError,
        string expected)
    {
        var item = new OverviewRecentEventItem(new RecentEventDto(
            DateTimeOffset.UtcNow,
            "系统",
            "门禁",
            "device-schedule",
            "SyncSchedule",
            "OutOfSync",
            safeError,
            Guid.NewGuid()));

        item.ErrorText.Should().Be(expected);
        item.ErrorToolTipText.Should().Contain(safeError);
    }

    [Fact]
    public void Recent_event_localization_falls_back_to_unknown_raw_codes()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        var response = RecordingRpc.OnlineOverview() with
        {
            RecentEvents =
            [
                new RecentEventDto(
                    DateTimeOffset.UtcNow,
                    "operator",
                    "door",
                    "custom-source",
                    "CustomAction",
                    "CustomOutcome",
                    "CUSTOM_ERROR",
                    Guid.NewGuid()),
            ],
        };

        vm.Apply(response);

        var item = vm.RecentEvents.Should().ContainSingle().Subject;
        item.SourceText.Should().Be("custom-source");
        item.ActionText.Should().Be("CustomAction");
        item.OutcomeText.Should().Be("CustomOutcome");
        item.ErrorText.Should().Be("CUSTOM_ERROR");
    }

    [Fact]
    public async Task Later_refresh_wins_when_an_older_request_completes_last()
    {
        var first = new TaskCompletionSource<OverviewResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<OverviewResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) => Interlocked.Increment(ref calls) == 1
                ? first.Task
                : second.Task,
        };
        var session = new SessionContext();
        session.Set("overview-session", DateTimeOffset.UtcNow.AddMinutes(10));
        var vm = new OverviewViewModel(
            rpc,
            new RecordingConfirmationService(true),
            session);
        var old = new OverviewResponse(
            RecordingRpc.TrustedDevice(),
            null,
            true,
            "Offline",
            DateTimeOffset.Parse("2026-07-16T09:00:00+08:00"),
            [], [], 0, null);
        var current = RecordingRpc.OnlineOverview() with
        {
            RefreshedAt = DateTimeOffset.Parse("2026-07-16T10:00:00+08:00"),
        };

        var staleRefresh = vm.RefreshAsync();
        var currentRefresh = vm.RefreshAsync();
        second.SetResult(current);
        await currentRefresh;
        first.SetResult(old);
        await staleRefresh;

        vm.NetworkState.Should().Be("Online");
        vm.LastRefreshAt.Should().Be(current.RefreshedAt);
    }

    [Fact]
    public async Task Refresh_command_is_disabled_while_a_refresh_is_running()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<OverviewResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            },
        };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        var refresh = vm.RefreshCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        try
        {
            vm.RefreshCommand.CanExecute(null).Should().BeFalse();
        }
        finally
        {
            release.TrySetResult(RecordingRpc.OnlineOverview());
            await refresh;
        }
    }

    [Fact]
    public async Task Canceled_refresh_ignores_a_response_from_an_rpc_that_does_not_cancel()
    {
        var response = new TaskCompletionSource<OverviewResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) => response.Task,
        };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));
        var originalDevice = vm.Device;
        var originalNetworkState = vm.NetworkState;
        var originalRefreshAt = vm.LastRefreshAt;
        using var cancellation = new CancellationTokenSource();

        var refresh = vm.RefreshWithCancellationAsync(cancellation.Token);
        cancellation.Cancel();
        response.SetResult(new OverviewResponse(null, null, true));

        var act = () => refresh;
        await act.Should().ThrowAsync<OperationCanceledException>();
        vm.Device.Should().Be(originalDevice);
        vm.NetworkState.Should().Be(originalNetworkState);
        vm.LastRefreshAt.Should().Be(originalRefreshAt);
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Canceled_refresh_does_not_map_a_late_rpc_failure_to_offline()
    {
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            OverviewHandler = async (_, _) =>
            {
                await release.Task;
                throw new InvalidOperationException("late rpc failure");
            },
        };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));
        var originalNetworkState = vm.NetworkState;
        var originalRefreshAt = vm.LastRefreshAt;
        using var cancellation = new CancellationTokenSource();

        var refresh = vm.RefreshWithCancellationAsync(cancellation.Token);
        cancellation.Cancel();
        release.SetResult();

        var act = () => refresh;
        await act.Should().ThrowAsync<OperationCanceledException>();
        vm.NetworkState.Should().Be(originalNetworkState);
        vm.LastRefreshAt.Should().Be(originalRefreshAt);
        vm.ServiceHealthy.Should().BeTrue();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_failure_preserves_the_last_snapshot_and_reports_an_error()
    {
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) =>
                throw new InvalidOperationException("raw refresh failure"),
        };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));
        var originalDevice = vm.Device;
        var originalDoorStatus = vm.DoorStatus;
        var originalRefreshAt = vm.LastRefreshAt;

        await vm.RefreshAsync();

        vm.Device.Should().Be(originalDevice);
        vm.DoorStatus.Should().Be(originalDoorStatus);
        vm.ServiceHealthy.Should().BeTrue();
        vm.NetworkState.Should().Be("Online");
        vm.LastRefreshAt.Should().Be(originalRefreshAt);
        vm.RefreshErrorMessage.Should().Be("刷新失败；已保留上次成功状态。");
    }

    [Fact]
    public async Task Open_and_close_execute_without_confirmation()
    {
        var rpc = new RecordingRpc();
        var confirmation = new RecordingConfirmationService(false);
        var vm = CreateOnline(rpc, confirmation);

        await vm.OpenCommand.ExecuteAsync(null);
        await vm.CloseCommand.ExecuteAsync(null);

        rpc.Commands.Should().HaveCount(2);
        rpc.Commands.Should().OnlyContain(request => !request.ConfirmationGranted);
        confirmation.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DoorCommand.AlwaysOpen)]
    [InlineData(DoorCommand.AlwaysClosed)]
    public async Task Persistent_state_command_declined_sends_no_rpc(DoorCommand command)
    {
        var rpc = new RecordingRpc();
        var confirmation = new RecordingConfirmationService(false);
        var vm = CreateOnline(rpc, confirmation);

        await ExecuteAsync(vm, command);

        rpc.Commands.Should().BeEmpty();
        confirmation.Requests.Should().ContainSingle();
        confirmation.Requests[0].Device.Should().Be(RecordingRpc.TrustedDevice());
        confirmation.Requests[0].Command.Should().Be(command);
    }

    [Theory]
    [InlineData(DoorCommand.AlwaysOpen)]
    [InlineData(DoorCommand.AlwaysClosed)]
    public async Task Persistent_state_command_confirmed_sets_exact_target(DoorCommand command)
    {
        var rpc = new RecordingRpc();
        var confirmation = new RecordingConfirmationService(true);
        var vm = CreateOnline(rpc, confirmation);

        await ExecuteAsync(vm, command);

        rpc.Commands.Should().ContainSingle().Which.Should().Be(new DoorCommandRequest(
            "test-session-token",
            RecordingRpc.TrustedDevice().Id,
            RecordingRpc.TrustedDevice().DoorNumber,
            command,
            ConfirmationGranted: true));
    }

    [Theory]
    [MemberData(nameof(DisabledOverviewStates))]
    public void Unsafe_state_disables_every_command(OverviewResponse response, bool authenticated)
    {
        var rpc = new RecordingRpc();
        var session = new SessionContext();
        if (authenticated)
        {
            session.Set("test-session-token", DateTimeOffset.UtcNow.AddMinutes(30));
        }

        var vm = new OverviewViewModel(
            rpc,
            new RecordingConfirmationService(true),
            session);
        vm.Apply(response);

        vm.OpenCommand.CanExecute(null).Should().BeFalse();
        vm.CloseCommand.CanExecute(null).Should().BeFalse();
        vm.AlwaysOpenCommand.CanExecute(null).Should().BeFalse();
        vm.AlwaysClosedCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Command_in_progress_cannot_double_execute_and_refreshes_after_completion()
    {
        var rpc = new RecordingRpc();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<DoorCommandResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        rpc.ExecuteHandler = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            return await release.Task.WaitAsync(cancellationToken);
        };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        var executing = vm.OpenCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        vm.OpenCommand.CanExecute(null).Should().BeFalse();
        vm.CloseCommand.CanExecute(null).Should().BeFalse();
        vm.OpenCommand.Execute(null);
        rpc.Commands.Should().ContainSingle();

        release.SetResult(new DoorCommandResponse(
            CommandOutcome.Succeeded,
            RecordingRpc.OnlineStatus(),
            Guid.Parse("30000000-0000-0000-0000-000000000001"),
            null));
        await executing.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        rpc.OverviewCallCount.Should().Be(1);
        vm.IsBusy.Should().BeFalse();
    }

    [Theory]
    [InlineData(CommandOutcome.Succeeded, "操作成功", CommandResultState.Success)]
    [InlineData(CommandOutcome.AcceptedUnconfirmed, "已受理，但未确认", CommandResultState.Warning)]
    [InlineData(CommandOutcome.Failed, "操作失败", CommandResultState.Error)]
    public async Task Command_outcome_maps_to_safe_distinct_state(
        CommandOutcome outcome,
        string expectedText,
        CommandResultState expectedState)
    {
        var rpc = new RecordingRpc();
        var correlationId = Guid.Parse("40000000-0000-0000-0000-000000000001");
        rpc.ExecuteHandler = (_, _) => Task.FromResult(new DoorCommandResponse(
            outcome,
            null,
            correlationId,
            "SAFE_ERROR"));
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        await vm.OpenCommand.ExecuteAsync(null);

        vm.CommandResultText.Should().Contain(expectedText);
        vm.CommandResultText.Should().Contain(correlationId.ToString("D"));
        vm.CommandResultText.Should().NotContain("test-session-token");
        vm.CommandResultState.Should().Be(expectedState);
        if (outcome == CommandOutcome.Failed)
        {
            vm.CommandResultText.Should().Contain("SAFE_ERROR");
        }
    }

    [Theory]
    [InlineData(CommandOutcome.Succeeded, CommandResultState.Success, "操作成功")]
    [InlineData(
        CommandOutcome.AcceptedUnconfirmed,
        CommandResultState.Warning,
        "已受理，但未确认")]
    public async Task Refresh_failure_preserves_completed_command_outcome(
        CommandOutcome outcome,
        CommandResultState expectedState,
        string expectedText)
    {
        var rpc = new RecordingRpc();
        var correlationId = Guid.Parse("50000000-0000-0000-0000-000000000001");
        rpc.ExecuteHandler = (_, _) => Task.FromResult(new DoorCommandResponse(
            outcome,
            null,
            correlationId,
            null));
        rpc.OverviewHandler = (_, _) =>
            throw new InvalidOperationException("raw refresh failure");
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        await vm.OpenCommand.ExecuteAsync(null);

        vm.CommandResultState.Should().Be(expectedState);
        vm.CommandResultText.Should().Contain(expectedText);
        vm.CommandResultText.Should().Contain(correlationId.ToString("D"));
        vm.CommandResultText.Should().NotContain("raw refresh failure");
        vm.Device.Should().Be(RecordingRpc.TrustedDevice());
        vm.DoorStatus.Should().Be(RecordingRpc.OnlineStatus());
        vm.NetworkState.Should().Be("Online");
        vm.ServiceHealthy.Should().BeTrue();
        vm.RefreshErrorMessage.Should().Be("刷新失败；已保留上次成功状态。");
        vm.OpenCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Failed_command_shows_mapped_safe_error_detail()
    {
        var rpc = new RecordingRpc();
        var correlationId = Guid.Parse("41000000-0000-0000-0000-000000000001");
        rpc.ExecuteHandler = (_, _) => Task.FromResult(new DoorCommandResponse(
            CommandOutcome.Failed,
            null,
            correlationId,
            "device-rejected"));
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        await vm.OpenCommand.ExecuteAsync(null);

        vm.CommandResultState.Should().Be(CommandResultState.Error);
        vm.CommandResultText.Should().Contain("操作失败");
        vm.CommandResultText.Should().Contain("设备拒绝执行命令");
        vm.CommandResultText.Should().Contain(correlationId.ToString("D"));
        vm.CommandResultText.Should().NotContain("device-rejected");
    }

    [Fact]
    public async Task Command_rpc_failure_maps_to_error()
    {
        var rpc = new RecordingRpc
        {
            ExecuteHandler = (_, _) =>
                throw new InvalidOperationException("raw command failure"),
        };
        var vm = CreateOnline(rpc, new RecordingConfirmationService(true));

        await vm.OpenCommand.ExecuteAsync(null);

        vm.CommandResultState.Should().Be(CommandResultState.Error);
        vm.CommandResultText.Should().Contain("操作失败");
        vm.CommandResultText.Should().NotContain("raw command failure");
        rpc.OverviewCallCount.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(DeviceHealthStates))]
    public void Device_health_maps_to_semantic_state(
        OverviewResponse response,
        DeviceHealthState expectedState)
    {
        var vm = new OverviewViewModel(
            new RecordingRpc(),
            new RecordingConfirmationService(true),
            new SessionContext());

        vm.Apply(response);

        vm.DeviceHealthState.Should().Be(expectedState);
    }

    [Fact]
    public void Device_health_state_notifies_when_device_or_door_status_changes()
    {
        var vm = new OverviewViewModel(
            new RecordingRpc(),
            new RecordingConfirmationService(true),
            new SessionContext());
        var notifications = new List<string?>();
        vm.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        vm.Apply(new OverviewResponse(
            RecordingRpc.TrustedDevice() with { CertificateSha256 = null },
            null,
            true));

        notifications.Should().Contain(nameof(OverviewViewModel.DeviceHealthState));

        notifications.Clear();
        vm.Apply(RecordingRpc.OnlineOverview());

        notifications.Should().Contain(nameof(OverviewViewModel.DeviceHealthState));

        notifications.Clear();
        vm.Apply(new OverviewResponse(RecordingRpc.TrustedDevice(), null, true));

        notifications.Should().Contain(nameof(OverviewViewModel.DeviceHealthState));
    }

    [Fact]
    public void Untrusted_certificate_has_priority_over_missing_status()
    {
        var vm = CreateOnline(
            new RecordingRpc(),
            new RecordingConfirmationService(true));

        vm.Apply(new OverviewResponse(
            RecordingRpc.TrustedDevice() with { CertificateSha256 = null },
            null,
            true));

        vm.DeviceHealthText.Should().Be("证书未信任");
    }

    [Fact]
    public void Trusted_device_without_status_is_offline()
    {
        var vm = CreateOnline(
            new RecordingRpc(),
            new RecordingConfirmationService(true));

        vm.Apply(new OverviewResponse(RecordingRpc.TrustedDevice(), null, true));

        vm.DeviceHealthText.Should().Be("设备离线");
    }

    public static TheoryData<OverviewResponse, bool> DisabledOverviewStates => new()
    {
        { new OverviewResponse(null, null, true), true },
        { new OverviewResponse(RecordingRpc.TrustedDevice(), null, true), true },
        { new OverviewResponse(
            RecordingRpc.TrustedDevice() with { CertificateSha256 = null },
            RecordingRpc.OnlineStatus(),
            true), true },
        { new OverviewResponse(
            RecordingRpc.TrustedDevice(),
            RecordingRpc.OnlineStatus(),
            false), true },
        { RecordingRpc.OnlineOverview(), false },
    };

    public static TheoryData<OverviewResponse, DeviceHealthState> DeviceHealthStates => new()
    {
        {
            new OverviewResponse(null, null, true),
            DeviceHealthState.Unconfigured
        },
        {
            RecordingRpc.OnlineOverview(),
            DeviceHealthState.Online
        },
        {
            new OverviewResponse(RecordingRpc.TrustedDevice(), null, true),
            DeviceHealthState.Offline
        },
        {
            new OverviewResponse(
                RecordingRpc.TrustedDevice() with { CertificateSha256 = null },
                null,
                true),
            DeviceHealthState.CertificateUntrusted
        },
    };


    [Fact]
    public void RemainClosed_mode_explains_card_and_face_access_impact()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        var closed = new DoorStatus(
            DoorMode.RemainClosed,
            LockState.Locked,
            MagneticState.Closed,
            DateTimeOffset.Parse("2026-07-21T12:00:00+08:00"),
            true,
            null);
        vm.Apply(RecordingRpc.OnlineOverview() with { DoorStatus = closed });

        vm.DoorModeText.Should().Be("锁闭（禁止通行）");
        vm.ControlHintText.Should().Contain("普通刷卡/刷脸无法通行");
        var plan = new OverviewTodayPlanItem(new TodayPlanItemDto(
            Guid.NewGuid(), "禁行计划", "Device", "Synced", "RemainClosed", null, "Normal"));
        plan.CurrentStateText.Should().Be("锁闭（禁止通行）");
        plan.NextStateText.Should().Be("常闭（授权通行）");
        var operation = new OverviewRecentEventItem(new RecentEventDto(
            DateTimeOffset.UtcNow, "operator", "door", "manual", "AlwaysClosed", "Succeeded", null, Guid.NewGuid()));
        operation.ActionText.Should().Be("锁闭禁行");
    }

    [Fact]
    public void Normal_mode_is_displayed_as_normally_closed_with_credential_access()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        vm.Apply(RecordingRpc.OnlineOverview() with
        {
            DoorStatus = RecordingRpc.OnlineStatus() with { Mode = DoorMode.Normal },
        });

        vm.DoorModeText.Should().Be("常闭（授权通行）");
    }

    [Fact]
    public void Unknown_mode_does_not_claim_normally_closed_credential_access()
    {
        var vm = CreateOnline(new RecordingRpc(), new RecordingConfirmationService(true));
        vm.Apply(RecordingRpc.OnlineOverview() with
        {
            DoorStatus = RecordingRpc.OnlineStatus() with { Mode = DoorMode.Unknown },
        });

        vm.DoorModeText.Should().Be("未知");
        vm.ControlHintText.Should().Be("当前门模式未知，请刷新状态。");
    }

    [Fact]
    public void Unconfigured_overview_explains_why_manual_control_is_unavailable()
    {
        var vm = new OverviewViewModel(
            new RecordingRpc(),
            new RecordingConfirmationService(true),
            new SessionContext(),
            () => { });
        vm.Apply(new OverviewResponse(null, null, true));

        vm.ControlHintText.Should().Be("配置设备后可执行手动控制。");
        vm.AlertSummaryText.Should().Be("无活动告警");
    }

    [Fact]
    public void Recent_event_localization_uses_shared_display_texts()
    {
        var item = new OverviewRecentEventItem(new RecentEventDto(
            DateTimeOffset.UtcNow,
            "admin",
            "door",
            "manual",
            "Open",
            "Succeeded",
            null,
            Guid.NewGuid()));

        item.SourceText.Should().Be("手动控制");
        item.ActionText.Should().Be("开门");
        item.OutcomeText.Should().Be("成功");
    }

    private static OverviewViewModel CreateOnline(
        RecordingRpc rpc,
        RecordingConfirmationService confirmation)
    {
        var session = new SessionContext();
        session.Set("test-session-token", DateTimeOffset.UtcNow.AddMinutes(30));
        var vm = new OverviewViewModel(rpc, confirmation, session);
        vm.Apply(RecordingRpc.OnlineOverview());
        return vm;
    }

    private static Task ExecuteAsync(OverviewViewModel vm, DoorCommand command) => command switch
    {
        DoorCommand.AlwaysOpen => vm.AlwaysOpenCommand.ExecuteAsync(null),
        DoorCommand.AlwaysClosed => vm.AlwaysClosedCommand.ExecuteAsync(null),
        _ => throw new ArgumentOutOfRangeException(nameof(command)),
    };
}
