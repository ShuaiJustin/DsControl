using DsControl.Contracts;
using DsControl.Desktop.Services;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;
using System.Diagnostics;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class ShellViewModelTests
{
    [Fact]
    public async Task Alert_plan_lookup_cannot_navigate_back_after_leaving_the_page()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ScheduleDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var schedule = new ScheduleDto(Guid.NewGuid(), RecordingRpc.TrustedDevice().Id, 1,
            "计划", "Device", "China Standard Time", true, [], [], "Draft", null, 1);
        var rpc = new RecordingRpc
        {
            GetScheduleHandler = (_, _, _) => { started.TrySetResult(); return response.Task; },
            AlertListResponse = [new AlertDto(Guid.NewGuid(), "LOCAL_SCHEDULE_FAILED", "Error",
                "计划执行失败", schedule.DeviceId, schedule.Id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)],
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        await vm.ShowAlertsCommand.ExecuteAsync(null);
        var alerts = vm.CurrentViewModel.Should().BeOfType<AlertCenterViewModel>().Subject;

        var open = alerts.OpenCommand.ExecuteAsync(alerts.Alerts.Single());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        try
        {
            vm.ShowDeviceConfigurationCommand.Execute(null);
            response.TrySetResult(schedule);
            await open;
            vm.CurrentPage.Should().Be(ShellPage.DeviceConfiguration);
            alerts.ErrorMessage.Should().BeEmpty();
        }
        finally
        {
            response.TrySetResult(null);
            await open;
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("lookup-failed")]
    [InlineData("lookup-timeout")]
    [InlineData("list-failed")]
    [InlineData("different-device")]
    public async Task Unavailable_alert_plan_stays_on_alert_page_and_can_be_retried(string failure)
    {
        var schedule = new ScheduleDto(Guid.NewGuid(), RecordingRpc.TrustedDevice().Id, 1,
            "计划", "Device", "China Standard Time", true, [], [], "Draft", null, 1);
        var shouldFail = true;
        var rpc = new RecordingRpc
        {
            GetScheduleHandler = (_, _, _) => shouldFail ? failure switch
            {
                "missing" => Task.FromResult<ScheduleDto?>(null),
                "lookup-failed" => Task.FromException<ScheduleDto?>(new InvalidOperationException("private detail")),
                "lookup-timeout" => Task.FromException<ScheduleDto?>(new OperationCanceledException("private detail")),
                "different-device" => Task.FromResult<ScheduleDto?>(schedule with { DeviceId = Guid.NewGuid() }),
                _ => Task.FromResult<ScheduleDto?>(schedule),
            } : Task.FromResult<ScheduleDto?>(schedule),
            ScheduleListHandler = (_, _) => shouldFail && failure == "list-failed"
                ? Task.FromException<IReadOnlyList<ScheduleDto>>(new InvalidOperationException("private detail"))
                : Task.FromResult<IReadOnlyList<ScheduleDto>>([schedule]),
            AlertListResponse = [new AlertDto(Guid.NewGuid(), "LOCAL_SCHEDULE_FAILED", "Error",
                "计划执行失败", schedule.DeviceId, schedule.Id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)],
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        await vm.ShowAlertsCommand.ExecuteAsync(null);
        var alerts = vm.CurrentViewModel.Should().BeOfType<AlertCenterViewModel>().Subject;

        await alerts.OpenCommand.ExecuteAsync(alerts.Alerts.Single());

        vm.CurrentPage.Should().Be(ShellPage.Alerts);
        alerts.ErrorMessage.Should().NotBeEmpty().And.NotContain("private detail");
        shouldFail = false;
        await alerts.OpenCommand.ExecuteAsync(alerts.Alerts.Single());
        vm.CurrentPage.Should().Be(ShellPage.Schedules);
        vm.CurrentViewModel.Should().BeOfType<ScheduleListViewModel>()
            .Which.Editor.Should().NotBeNull();
        alerts.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Expired_history_request_returns_to_login_and_clears_navigation()
    {
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = (_, _) => throw new StreamJsonRpc.RemoteInvocationException("expired", 1001, new object()),
        };
        await using var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        await vm.ShowOperationHistoryCommand.ExecuteAsync(null);

        rpc.AuditQueryRequests.Should().ContainSingle();
        vm.CurrentViewModel.Should().BeOfType<LoginViewModel>();
        vm.CurrentPage.Should().Be(ShellPage.Login);
        vm.Session.IsAuthenticated.Should().BeFalse();
        vm.ShowOverviewCommand.CanExecute(null).Should().BeFalse();
        vm.ActiveAlertCount.Should().Be(0);
    }

    [Fact]
    public async Task Inactivity_expires_session_even_when_not_on_overview()
    {
        var rpc = new RecordingRpc();
        await using var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        await vm.ShowDeviceConfigurationCommand.ExecuteAsync(null);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Session.Expired += (_, _) => expired.TrySetResult();

        vm.Session.Set("short-lived-session", DateTimeOffset.UtcNow.AddMilliseconds(50));
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        vm.CurrentPage.Should().Be(ShellPage.Login);
        vm.Session.IsAuthenticated.Should().BeFalse();
        vm.Session.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task Device_change_prevents_using_previous_door_state_after_refresh_failure()
    {
        var rpc = new RecordingRpc();
        await using var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        await vm.ShowDeviceConfigurationCommand.ExecuteAsync(null);
        var editor = vm.CurrentViewModel.Should().BeOfType<DeviceConfigurationViewModel>().Subject;
        editor.Address = "second.test";
        rpc.SaveDeviceResponse = RecordingRpc.TrustedDevice() with { BaseUri = "https://second.test" };
        (await editor.SaveAsync(string.Empty)).Should().BeTrue();
        rpc.OverviewHandler = (_, _) => throw new InvalidOperationException("refresh failed");

        await vm.ShowOverviewCommand.ExecuteAsync(null);

        var overview = vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>().Subject;
        overview.Device.Should().Be(rpc.SaveDeviceResponse);
        overview.DoorStatus.Should().BeNull();
        overview.OpenCommand.CanExecute(null).Should().BeFalse();
        overview.LastRefreshAt.Should().BeNull();
    }

    [Fact]
    public async Task Initial_overview_failure_preserves_login_and_can_be_retried()
    {
        var fail = true;
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) => fail
                ? Task.FromException<OverviewResponse>(new InvalidOperationException("unavailable"))
                : Task.FromResult(RecordingRpc.OnlineOverview()),
        };
        var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";

        (await login.SubmitAsync("login-password")).Should().BeTrue();

        vm.Session.IsAuthenticated.Should().BeTrue();
        var overview = vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>().Subject;
        overview.RefreshErrorMessage.Should().NotBeEmpty();
        overview.AlertSummaryText.Should().Contain("待刷新");
        overview.IsUnconfigured.Should().BeFalse();
        vm.ShowDeviceConfigurationCommand.CanExecute(null).Should().BeTrue();
        fail = false;
        await overview.RefreshCommand.ExecuteAsync(null);
        overview.RefreshErrorMessage.Should().BeEmpty();
        overview.Device.Should().NotBeNull();
        vm.DeviceStatusText.Should().Be("设备在线");
    }

    [Fact]
    public async Task Startup_failure_routes_service_unavailable_and_retry_reconnects()
    {
        var rpc = new RecordingRpc();
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueFailure(new TimeoutException("pipe unavailable"));
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(factory, new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        vm.ConnectionState.Should().Be(ServiceConnectionState.Unavailable);
        vm.CurrentPage.Should().Be(ShellPage.ServiceUnavailable);
        vm.ErrorMessage.Should().NotContain("pipe unavailable");
        vm.RetryCommand.CanExecute(null).Should().BeTrue();

        await vm.RetryCommand.ExecuteAsync(null);

        factory.ConnectCount.Should().Be(2);
        vm.ConnectionState.Should().Be(ServiceConnectionState.Connected);
        vm.CurrentPage.Should().Be(ShellPage.Login);
    }

    [Fact]
    public async Task First_bootstrap_authentication_opens_actionable_overview_without_device()
    {
        var rpc = new RecordingRpc
        {
            BootstrapStatus = new BootstrapStatus(false, ApiVersion.Current),
        };
        rpc.EnqueueOverview(new OverviewResponse(null, null, true));
        var factory = ConnectedFactory(rpc);
        var vm = new ShellViewModel(factory, new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.IsCreateAdministrator.Should().BeTrue();
        login.Username = "administrator";

        await login.SubmitAsync("bootstrap-password");

        vm.Session.IsAuthenticated.Should().BeTrue();
        vm.CurrentPage.Should().Be(ShellPage.Overview);
        var overview = vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>().Subject;
        overview.IsUnconfigured.Should().BeTrue();

        overview.ConfigureDeviceCommand.Execute(null);

        vm.CurrentPage.Should().Be(ShellPage.DeviceConfiguration);
        vm.CurrentViewModel.Should().BeOfType<DeviceConfigurationViewModel>();
    }

    [Fact]
    public async Task Normal_login_routes_to_overview_and_logout_clears_session()
    {
        var rpc = new RecordingRpc();
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(factory, new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        vm.CurrentPage.Should().Be(ShellPage.Overview);
        vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>();
        vm.Session.IsAuthenticated.Should().BeTrue();

        await vm.LogoutCommand.ExecuteAsync(null);

        rpc.LogoutTokens.Should().ContainSingle();
        vm.Session.IsAuthenticated.Should().BeFalse();
        vm.Session.ToString().Should().NotContain("test-session-token");
        vm.CurrentPage.Should().Be(ShellPage.Login);

        await vm.DisposeAsync();
        connection.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task Overview_navigation_restores_cached_page_before_refresh_completes()
    {
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<OverviewResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, cancellationToken) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    return Task.FromResult(RecordingRpc.OnlineOverview());
                }

                refreshStarted.TrySetResult();
                return releaseRefresh.Task.WaitAsync(cancellationToken);
            },
        };
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        var cachedOverview = vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>().Subject;
        vm.ShowDeviceConfigurationCommand.Execute(null);

        var navigation = vm.ShowOverviewCommand.ExecuteAsync(null);
        await refreshStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        try
        {
            vm.CurrentPage.Should().Be(ShellPage.Overview);
            vm.CurrentViewModel.Should().BeSameAs(cachedOverview);
            cachedOverview.IsBusy.Should().BeTrue();
        }
        finally
        {
            releaseRefresh.TrySetResult(RecordingRpc.OnlineOverview());
            await navigation;
        }
    }

    [Fact]
    public async Task Overview_refresh_updates_the_device_used_by_schedule_navigation()
    {
        var calls = 0;
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) => Task.FromResult(
                Interlocked.Increment(ref calls) == 1
                    ? RecordingRpc.OnlineOverview()
                    : new OverviewResponse(null, null, true)),
        };
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        vm.ShowDeviceConfigurationCommand.Execute(null);

        await vm.ShowOverviewCommand.ExecuteAsync(null);
        await vm.ShowSchedulesCommand.ExecuteAsync(null);

        vm.CurrentPage.Should().Be(ShellPage.Schedules);
        vm.CurrentViewModel.Should().BeOfType<ScheduleSetupViewModel>();
    }

    [Fact]
    public async Task Authenticated_operator_can_navigate_to_schedules()
    {
        var rpc = new RecordingRpc();
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        await vm.ShowSchedulesCommand.ExecuteAsync(null);

        vm.CurrentPage.Should().Be(ShellPage.Schedules);
        vm.CurrentViewModel.Should().BeOfType<ScheduleListViewModel>();
        vm.IsSchedulesSelected.Should().BeTrue();
    }

    [Fact]
    public async Task Navigating_away_from_a_dirty_editor_keeps_the_page_when_discard_is_declined()
    {
        var rpc = new RecordingRpc();
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var confirmations = new RecordingConfirmationService(false);
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            confirmations);
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        await vm.ShowSchedulesCommand.ExecuteAsync(null);
        var list = vm.CurrentViewModel.Should().BeOfType<ScheduleListViewModel>().Subject;
        list.NewCommand.Execute(null);
        list.Editor!.Name = "未保存的编辑";

        await vm.ShowOverviewCommand.ExecuteAsync(null);

        vm.CurrentPage.Should().Be(ShellPage.Schedules);
        vm.CurrentViewModel.Should().BeSameAs(list);
        list.Editor.Should().NotBeNull();
        confirmations.DiscardRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task Navigating_away_from_a_clean_editor_proceeds_without_asking()
    {
        var rpc = new RecordingRpc();
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var confirmations = new RecordingConfirmationService(false);
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            confirmations);
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        await vm.ShowSchedulesCommand.ExecuteAsync(null);

        await vm.ShowOverviewCommand.ExecuteAsync(null);

        vm.CurrentPage.Should().Be(ShellPage.Overview);
        confirmations.DiscardRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Schedule_navigation_shows_target_page_before_slow_load_completes()
    {
        var loadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            ScheduleListHandler = async (_, cancellationToken) =>
            {
                loadStarted.TrySetResult();
                await releaseLoad.Task.WaitAsync(cancellationToken);
                return [];
            },
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        var navigation = vm.ShowSchedulesCommand.ExecuteAsync(null);
        await loadStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        try
        {
            vm.CurrentPage.Should().Be(ShellPage.Schedules);
            vm.CurrentViewModel.Should().BeOfType<ScheduleListViewModel>()
                .Which.IsBusy.Should().BeTrue();
            vm.IsSchedulesSelected.Should().BeTrue();
        }
        finally
        {
            releaseLoad.TrySetResult();
            await navigation;
        }
    }

    [Fact]
    public async Task New_navigation_cancels_the_previous_page_load()
    {
        var loadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observedToken = CancellationToken.None;
        var rpc = new RecordingRpc
        {
            ScheduleListHandler = async (_, cancellationToken) =>
            {
                observedToken = cancellationToken;
                loadStarted.TrySetResult();
                await releaseLoad.Task.WaitAsync(cancellationToken);
                return [];
            },
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        var scheduleNavigation = vm.ShowSchedulesCommand.ExecuteAsync(null);
        await loadStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);
        var schedulePage = vm.CurrentViewModel
            .Should().BeOfType<ScheduleListViewModel>().Subject;
        observedToken.CanBeCanceled.Should().BeTrue();

        try
        {
            await vm.ShowAlertsCommand.ExecuteAsync(null);
            vm.CurrentPage.Should().Be(ShellPage.Alerts);
            observedToken.IsCancellationRequested.Should().BeTrue();
            await scheduleNavigation.WaitAsync(
                TimeSpan.FromMilliseconds(500),
                TestContext.Current.CancellationToken);
            schedulePage.ErrorMessage.Should().BeEmpty();
        }
        finally
        {
            releaseLoad.TrySetResult();
            await scheduleNavigation;
        }
    }

    [Fact]
    public async Task Runtime_service_disconnect_cancels_navigation_and_shows_retry_page()
    {
        var loadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observedToken = CancellationToken.None;
        var rpc = new RecordingRpc
        {
            ScheduleListHandler = async (_, cancellationToken) =>
            {
                observedToken = cancellationToken;
                loadStarted.TrySetResult();
                await releaseLoad.Task.WaitAsync(cancellationToken);
                return [];
            },
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(
            factory,
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        var becameUnavailable = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ShellViewModel.CurrentPage)
                && vm.CurrentPage == ShellPage.ServiceUnavailable)
            {
                becameUnavailable.TrySetResult();
            }
        };

        var navigation = vm.ShowSchedulesCommand.ExecuteAsync(null);
        await loadStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        try
        {
            connection.Disconnect();
            await becameUnavailable.Task.WaitAsync(
                TimeSpan.FromMilliseconds(500),
                TestContext.Current.CancellationToken);

            vm.ConnectionState.Should().Be(ServiceConnectionState.Unavailable);
            vm.CurrentPage.Should().Be(ShellPage.ServiceUnavailable);
            vm.Session.IsAuthenticated.Should().BeFalse();
            observedToken.IsCancellationRequested.Should().BeTrue();
            await navigation.WaitAsync(
                TimeSpan.FromMilliseconds(500),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseLoad.TrySetResult();
            await navigation;
        }
    }

    [Fact]
    public async Task Runtime_disconnect_during_logout_keeps_the_retry_page_visible()
    {
        var logoutStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLogout = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            LogoutHandler = async (_, _) =>
            {
                logoutStarted.TrySetResult();
                await releaseLogout.Task;
                throw new InvalidOperationException("connection closed");
            },
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(
            factory,
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        var becameUnavailable = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ShellViewModel.CurrentPage)
                && vm.CurrentPage == ShellPage.ServiceUnavailable)
            {
                becameUnavailable.TrySetResult();
            }
        };

        var logout = vm.LogoutCommand.ExecuteAsync(null);
        await logoutStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        connection.Disconnect();
        await becameUnavailable.Task.WaitAsync(
            TimeSpan.FromMilliseconds(500),
            TestContext.Current.CancellationToken);
        releaseLogout.TrySetResult();
        await logout;

        vm.ConnectionState.Should().Be(ServiceConnectionState.Unavailable);
        vm.CurrentPage.Should().Be(ShellPage.ServiceUnavailable);
        vm.CurrentViewModel.Should().BeNull();
        vm.RetryCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Manual_overview_refresh_cannot_restore_shell_state_after_logout()
    {
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<OverviewResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var rpc = new RecordingRpc
        {
            OverviewHandler = (_, _) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    return Task.FromResult(RecordingRpc.OnlineOverview());
                }

                refreshStarted.TrySetResult();
                return releaseRefresh.Task;
            },
        };
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        var overview = vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>().Subject;

        var refresh = overview.RefreshCommand.ExecuteAsync(null);
        await refreshStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        try
        {
            await vm.LogoutCommand.ExecuteAsync(null);
            vm.CurrentPage.Should().Be(ShellPage.Login);
            vm.DeviceStatusText.Should().Be("未配置设备");

            releaseRefresh.TrySetResult(RecordingRpc.OnlineOverview());
            await refresh;

            vm.CurrentPage.Should().Be(ShellPage.Login);
            vm.DeviceStatusText.Should().Be("未配置设备");
            vm.ActiveAlertCount.Should().Be(0);
            vm.ScheduleStatusText.Should().Be("计划状态待刷新");
        }
        finally
        {
            releaseRefresh.TrySetResult(RecordingRpc.OnlineOverview());
            await refresh;
        }
    }

    [Fact]
    public async Task Schedules_without_a_device_stays_selected_and_offers_device_configuration()
    {
        var rpc = new RecordingRpc();
        rpc.EnqueueOverview(new OverviewResponse(null, null, true));
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        await vm.ShowSchedulesCommand.ExecuteAsync(null);

        vm.CurrentPage.Should().Be(ShellPage.Schedules);
        vm.IsSchedulesSelected.Should().BeTrue();
        var setup = vm.CurrentViewModel.Should().BeOfType<ScheduleSetupViewModel>().Subject;

        setup.ConfigureDeviceCommand.Execute(null);

        vm.CurrentPage.Should().Be(ShellPage.DeviceConfiguration);
        vm.CurrentViewModel.Should().BeOfType<DeviceConfigurationViewModel>();
    }

    [Fact]
    public async Task Authenticated_operator_can_open_history_and_alert_center()
    {
        var rpc = new RecordingRpc
        {
            AlertListResponse =
            [
                new AlertDto(
                    Guid.Parse("50000000-0000-0000-0000-000000000001"),
                    "SCHEDULER_UNHEALTHY",
                    "Critical",
                    "调度服务异常",
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    null),
            ],
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview() with
        {
            ActiveAlertCount = 1,
            HighestAlertSeverity = "Critical",
        });
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true),
            fileSave: new RecordingFileSaveService());

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        vm.ActiveAlertCount.Should().Be(1);
        await vm.ShowOperationHistoryCommand.ExecuteAsync(null);
        vm.CurrentPage.Should().Be(ShellPage.OperationHistory);
        vm.CurrentViewModel.Should().BeOfType<OperationHistoryViewModel>();

        await vm.ShowAlertsCommand.ExecuteAsync(null);
        vm.CurrentPage.Should().Be(ShellPage.Alerts);
        vm.CurrentViewModel.Should().BeOfType<AlertCenterViewModel>();
        vm.IsAlertsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task History_navigation_shows_target_page_before_slow_load_completes()
    {
        var loadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource<AuditPageDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = async (_, cancellationToken) =>
            {
                loadStarted.TrySetResult();
                return await releaseLoad.Task.WaitAsync(cancellationToken);
            },
        };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        var vm = new ShellViewModel(
            ConnectedFactory(rpc),
            new RecordingConfirmationService(true),
            fileSave: new RecordingFileSaveService());
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = vm.CurrentViewModel.Should().BeOfType<LoginViewModel>().Subject;
        login.Username = "operator";
        await login.SubmitAsync("login-password");

        var navigation = vm.ShowOperationHistoryCommand.ExecuteAsync(null);
        await loadStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        try
        {
            vm.CurrentPage.Should().Be(ShellPage.OperationHistory);
            vm.CurrentViewModel.Should().BeOfType<OperationHistoryViewModel>();
            vm.IsOperationHistorySelected.Should().BeTrue();
        }
        finally
        {
            releaseLoad.TrySetResult(new AuditPageDto([], 1, 100, 0));
            await navigation;
        }
    }

    [Fact]
    public async Task Exit_during_connection_disposes_late_client_and_stays_disconnected()
    {
        var rpc = new RecordingRpc();
        var connection = new RecordingRpcConnection(rpc);
        var connected = new TaskCompletionSource<IRpcConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueAttempt(_ => connected.Task);
        var vm = new ShellViewModel(factory, new RecordingConfirmationService(true));

        var initialize = vm.InitializeAsync(TestContext.Current.CancellationToken);
        await vm.DisposeAsync();
        connected.SetResult(connection);
        await initialize.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        connection.IsDisposed.Should().BeTrue();
        vm.ConnectionState.Should().Be(ServiceConnectionState.Disconnected);
    }

    [Fact]
    public async Task Startup_deadline_covers_blocking_bootstrap_and_disposes_connection()
    {
        var rpc = new RecordingRpc
        {
            BootstrapHandler = async cancellationToken =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken);
                return new BootstrapStatus(true, ApiVersion.Current);
            },
        };
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(
            factory,
            new RecordingConfirmationService(true),
            startupTimeout: TimeSpan.FromMilliseconds(80));
        var stopwatch = Stopwatch.StartNew();

        await vm.InitializeAsync(CancellationToken.None).WaitAsync(
            TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
        vm.ConnectionState.Should().Be(ServiceConnectionState.Unavailable);
        vm.CurrentPage.Should().Be(ShellPage.ServiceUnavailable);
        connection.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task Legacy_service_does_not_offer_unsupported_polling_or_backup_commands()
    {
        var rpc = new RecordingRpc { BootstrapStatus = new BootstrapStatus(true, 1) };
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(factory, new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        connection.IsDisposed.Should().BeTrue();
        vm.ConnectionState.Should().Be(ServiceConnectionState.Unavailable);
        vm.ErrorMessage.Should().Contain("版本不兼容");
        vm.ShowShellChrome.Should().BeFalse();
    }

    [Fact]
    public async Task Bootstrap_failure_disposes_connection_before_showing_unavailable()
    {
        var rpc = new RecordingRpc
        {
            BootstrapHandler = _ =>
                throw new InvalidOperationException("raw bootstrap failure"),
        };
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(factory, new RecordingConfirmationService(true));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        connection.IsDisposed.Should().BeTrue();
        vm.ConnectionState.Should().Be(ServiceConnectionState.Unavailable);
        vm.ErrorMessage.Should().NotContain("raw bootstrap failure");
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated_and_disposes_connection()
    {
        var rpc = new RecordingRpc
        {
            BootstrapHandler = async cancellationToken =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken);
                return new BootstrapStatus(true, ApiVersion.Current);
            },
        };
        var connection = new RecordingRpcConnection(rpc);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(connection);
        var vm = new ShellViewModel(
            factory,
            new RecordingConfirmationService(true),
            startupTimeout: TimeSpan.FromSeconds(2));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(80));

        var action = () => vm.InitializeAsync(cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
        connection.IsDisposed.Should().BeTrue();
        vm.ConnectionState.Should().Be(ServiceConnectionState.Disconnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Installation_never_discards_a_device_form(bool configured)
    {
        var rpc = new RecordingRpc();
        rpc.EnqueueOverview(configured ? RecordingRpc.OnlineOverview() : new OverviewResponse(null, null, true));
        await using var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = (LoginViewModel)vm.CurrentViewModel!;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        (await vm.ConfirmUpdateAsync()).Should().BeTrue();
        await vm.ShowDeviceConfigurationCommand.ExecuteAsync(null);
        var device = vm.CurrentViewModel.Should().BeOfType<DeviceConfigurationViewModel>().Subject;
        device.Address = "pending.example";
        (await vm.ConfirmUpdateAsync()).Should().BeFalse();
        device.Address.Should().Be("pending.example");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Navigation_rechecks_missing_snapshot_before_opening_setup(bool schedules)
    {
        var rpc = new RecordingRpc { OverviewHandler = (_, _) => throw new System.IO.IOException("offline") };
        await using var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = (LoginViewModel)vm.CurrentViewModel!;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        var navigate = schedules ? vm.ShowSchedulesCommand : vm.ShowDeviceConfigurationCommand;
        await navigate.ExecuteAsync(null);
        vm.CurrentPage.Should().Be(ShellPage.Overview);
        var overview = vm.CurrentViewModel.Should().BeOfType<OverviewViewModel>().Subject;
        overview.DeviceNameText.Should().Be("设备信息待刷新");
        overview.ServiceHealthText.Should().Be("状态待刷新");
        rpc.OverviewHandler = (_, _) => Task.FromResult(RecordingRpc.OnlineOverview());
        await navigate.ExecuteAsync(null);
        vm.CurrentPage.Should().Be(schedules ? ShellPage.Schedules : ShellPage.DeviceConfiguration);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_cancellation_prevents_portable_start_but_timeout_can_retry(bool cancel)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueAttempt(_ =>
        {
            if (cancel) caller.Cancel();
            throw new OperationCanceledException();
        });
        var portable = new PortableSpy();
        await using var vm = new ShellViewModel(factory, new RecordingConfirmationService(true), portableService: portable);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.InitializeAsync(caller.Token));
        else
            await vm.InitializeAsync(caller.Token);
        portable.Called.Should().Be(!cancel);
    }

    [Fact]
    public async Task Update_waits_for_a_door_command_even_after_switching_pages()
    {
        var pending = new TaskCompletionSource<DoorCommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc { ExecuteHandler = (_, _) => pending.Task };
        rpc.EnqueueOverview(RecordingRpc.OnlineOverview());
        await using var vm = new ShellViewModel(ConnectedFactory(rpc), new RecordingConfirmationService(true));
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var login = (LoginViewModel)vm.CurrentViewModel!;
        login.Username = "operator";
        await login.SubmitAsync("login-password");
        var overview = (OverviewViewModel)vm.CurrentViewModel!;
        var command = overview.OpenCommand.ExecuteAsync(null);
        try
        {
            command.IsCompleted.Should().BeFalse();
            await vm.ShowOperationHistoryCommand.ExecuteAsync(null);
            vm.CurrentViewModel.Should().BeOfType<OperationHistoryViewModel>();
            (await vm.ConfirmUpdateAsync()).Should().BeFalse();
        }
        finally
        {
            pending.TrySetException(new TimeoutException());
            await command;
        }
        (await vm.ConfirmUpdateAsync()).Should().BeTrue();
    }

    private sealed class PortableSpy : IPortableServiceBootstrap
    {
        public bool Called { get; private set; }
        public bool TryStart(out string? detail)
        {
            Called = true;
            detail = null;
            return false;
        }
    }

    private static RecordingRpcConnectionFactory ConnectedFactory(RecordingRpc rpc)
    {
        var factory = new RecordingRpcConnectionFactory();
        factory.EnqueueConnection(new RecordingRpcConnection(rpc));
        return factory;
    }
}
