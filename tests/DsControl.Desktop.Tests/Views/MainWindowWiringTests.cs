using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Core.Devices;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using DsControl.Desktop.Views;
using FluentAssertions;

namespace DsControl.Desktop.Tests.Views;

public sealed class MainWindowWiringTests
{
    [Fact]
    public async Task Shell_and_operational_view_templates_render_with_real_view_models()
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Application? app = null;
            try
            {
                app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };

                var unavailableFactory = new RecordingRpcConnectionFactory();
                unavailableFactory.EnqueueFailure(new TimeoutException("raw pipe failure"));
                var unavailable = new ShellViewModel(
                    unavailableFactory,
                    new RecordingConfirmationService(true));
                unavailable.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                using var unavailableWindow = new TestWindowScope(new MainWindow(unavailable));
                app.MainWindow = unavailableWindow.Window;
                unavailableWindow.ShowAndRender();
                AssertApplicationVersionHeader(unavailableWindow, "service-unavailable");
                var text = Descendants<TextBlock>(unavailableWindow.Window)
                    .Select(block => block.Text)
                    .ToArray();
                var retry = Descendants<Button>(unavailableWindow.Window)
                    .Single(button => Equals(button.Content, "重试连接"));

                text.Should().Contain(unavailable.ErrorMessage);
                retry.Command.Should().BeSameAs(unavailable.RetryCommand);
                retry.DataContext.Should().BeSameAs(unavailable);

                var rpc = new RecordingRpc();
                var connectedFactory = new RecordingRpcConnectionFactory();
                connectedFactory.EnqueueConnection(new RecordingRpcConnection(rpc));
                var connected = new ShellViewModel(
                    connectedFactory,
                    new RecordingConfirmationService(true));
                connected.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                using var shellWindow = new TestWindowScope(new MainWindow(connected));
                shellWindow.ShowAndRender();
                AssertApplicationVersionHeader(shellWindow, "login");
                using (var offline = new System.Net.Http.HttpClient(new Services.UpdateTests.Handler(_ =>
                           new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound))))
                {
                    var updates = new UpdateWindow(new Updates.UpdateFeed(offline), connected.ConfirmUpdateAsync);
                    using var updateWindow = new TestWindowScope(updates);
                    updateWindow.ShowAndRender();
                    var retryUpdate = (Button)updates.FindName("Action");
                    retryUpdate.Content.Should().Be("重新检查");
                    retryUpdate.IsVisible.Should().BeTrue();
                    ((CheckBox)updates.FindName("BackupConfirmed")).IsVisible.Should().BeFalse();
                    updates.Install.Should().BeNull();
                }
                var backupButton = (Button)shellWindow.Window.FindName("BackupButton");
                backupButton.IsVisible.Should().BeFalse();
                shellWindow.Window.WindowStyle.Should().Be(WindowStyle.None);
                shellWindow.Window.Icon.Should().NotBeNull();
                var chrome = WindowChrome.GetWindowChrome(shellWindow.Window);
                chrome.Should().NotBeNull();
                chrome!.ResizeBorderThickness.Left.Should().BeGreaterThan(0);
                var windowControls = Descendants<Button>(shellWindow.Window)
                    .Where(button => button.Name is "MinimizeButton"
                        or "MaximizeButton"
                        or "CloseButton")
                    .Should().HaveCount(3).And.Subject;
                foreach (var button in windowControls)
                {
                    AutomationProperties.GetName(button).Should().Be((string)button.ToolTip);
                    button.FocusVisualStyle.Should().NotBeNull();
                }
                var navigationProgress = Descendants<ProgressBar>(shellWindow.Window)
                    .Should().ContainSingle(progress => progress.Name == "NavigationProgressBar")
                    .Which;
                navigationProgress.IsIndeterminate.Should().BeTrue();
                AutomationProperties.GetName(navigationProgress)
                    .Should().Be("页面正在加载");
                AutomationProperties.GetLiveSetting(navigationProgress)
                    .Should().Be(AutomationLiveSetting.Polite);
                var login = Descendants<LoginView>(shellWindow.Window)
                    .Should().ContainSingle().Which;
                var loginViewModel = login.DataContext.Should().BeOfType<LoginViewModel>().Subject;
                rpc.EnqueueOverview(new OverviewResponse(null, null, true));
                loginViewModel.Username = "operator";
                loginViewModel.SubmitAsync("login-password").GetAwaiter().GetResult();
                connected.ShowSchedulesCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                shellWindow.Render();
                connected.CurrentPage.Should().Be(ShellPage.Schedules);
                AssertApplicationVersionHeader(shellWindow, "authenticated");
                backupButton.IsVisible.Should().BeTrue();
                Descendants<FrameworkElement>(shellWindow.Window)
                    .Should().ContainSingle(element => element.Name == "ScheduleSetupPanel");
                var schedulesNavigation = Descendants<Button>(shellWindow.Window)
                    .Single(button => ReferenceEquals(button.Command, connected.ShowSchedulesCommand));
                schedulesNavigation.Background.Should().BeSameAs(app.FindResource("AccentRedBrush"));
                schedulesNavigation.FocusVisualStyle.Should().NotBeNull();
                shellWindow.Window.Activate();
                schedulesNavigation.Focus().Should().BeTrue();
                shellWindow.Render();
                schedulesNavigation.IsKeyboardFocused.Should().BeTrue();
                CaptureIfRequested(shellWindow.Window, "unconfigured-schedules-shell");

                var backupSession = new SessionContext();
                backupSession.Set("test-window-session", DateTimeOffset.UtcNow.AddMinutes(30));
                var dialog = new BackupWindow(rpc, backupSession, "test-window-session");
                using (var backup = new TestWindowScope(dialog))
                {
                    backup.ShowAndRender();
                    void ClickButton(string name) => ((Button)dialog.FindName(name))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    ClickButton("CreateButton");
                    var copies = (ListView)dialog.FindName("Copies");
                    copies.Items.Count.Should().Be(1);
                    copies.SelectedIndex = 0;
                    ((TextBox)dialog.FindName("Username")).Text = "operator";
                    var password = (PasswordBox)dialog.FindName("Password");
                    password.Password = "test-password";
                    ClickButton("RestoreButton");
                    rpc.Restores.Should().Be(0);
                    ((TextBox)dialog.FindName("Confirmation")).Text = "恢复";
                    ClickButton("RestoreButton");
                    backup.Render();
                    rpc.Restores.Should().Be(1);
                    password.Password.Should().BeEmpty();
                    dialog.Restored.Should().BeTrue();
                    dialog.IsVisible.Should().BeFalse();
                    backupSession.IsAuthenticated.Should().BeFalse();
                }

                var session = new SessionContext();
                session.Set("test-session-token", DateTimeOffset.UtcNow.AddMinutes(30));
                var configuration = new DeviceConfigurationViewModel(
                    rpc,
                    session,
                    RecordingRpc.TrustedDevice(),
                    _ => Task.CompletedTask);
                using (var window = new TestWindowScope(CreateViewModelWindow(configuration)))
                {
                    window.ShowAndRender();
                    var view = Descendants<DeviceConfigurationView>(window.Window)
                        .Should().ContainSingle().Which;
                    view.DataContext.Should().BeSameAs(configuration);
                    view.FindName("DeviceFormGrid").Should().BeOfType<Grid>()
                        .Which.ActualWidth.Should().BeGreaterThan(800);
                    view.FindName("DeviceActionPanel").Should().BeOfType<WrapPanel>();
                    var trustButton = view.FindName("TrustCertificateButton")
                        .Should().BeOfType<Button>().Subject;
                    trustButton.IsEnabled.Should().BeFalse();
                    trustButton.Opacity.Should().Be(1);
                    CaptureIfRequested(window.Window, "device-configuration");
                }

                var overview = new OverviewViewModel(
                    rpc,
                    new RecordingConfirmationService(true),
                    session,
                    static () => { });
                overview.Apply(new OverviewResponse(
                    null,
                    null,
                    true,
                    "Unconfigured",
                    DateTimeOffset.UtcNow,
                    [],
                    [new RecentEventDto(
                        DateTimeOffset.Parse("2026-07-18T09:13:42+08:00"),
                        "系统",
                        "门禁",
                        "device-schedule",
                        "SyncSchedule",
                        "OutOfSync",
                        "DEVICE_PLAN_ROLLBACK_FAILED",
                        Guid.Parse("60000000-0000-0000-0000-000000000003"))],
                    0,
                    null));
                using (var window = new TestWindowScope(CreateViewModelWindow(overview)))
                {
                    window.ShowAndRender();
                    var view = Descendants<OverviewView>(window.Window)
                        .Should().ContainSingle().Which;
                    view.DataContext.Should().BeSameAs(overview);
                    view.FindName("UnconfiguredOverviewPanel")
                        .Should().BeOfType<Border>()
                        .Which.Visibility.Should().Be(Visibility.Visible);
                    view.FindName("ConfigureDeviceButton")
                        .Should().BeOfType<Button>()
                        .Which.Command.Should().BeSameAs(overview.ConfigureDeviceCommand);
                    var refreshButton = view.FindName("OverviewRefreshButton")
                        .Should().BeOfType<Button>().Subject;
                    refreshButton.Width.Should().Be(38);
                    refreshButton.Height.Should().Be(38);
                    refreshButton.ToolTip.Should().Be("刷新概览");
                    refreshButton.Content.GetType().Name.Should().Be("PackIconLucide");
                    var refreshError = view.FindName("OverviewRefreshError")
                        .Should().BeOfType<TextBlock>().Subject;
                    refreshError.GetBindingExpression(TextBlock.TextProperty)
                        ?.ParentBinding.Path.Path.Should()
                        .Be(nameof(OverviewViewModel.RefreshErrorMessage));
                    AutomationProperties.GetLiveSetting(refreshError)
                        .Should().Be(AutomationLiveSetting.Assertive);
                    var configureButton = view.FindName("ConfigureDeviceButton")
                        .Should().BeOfType<Button>().Subject;
                    configureButton.Height.Should().Be(38);
                    configureButton.MinWidth.Should().BeGreaterThanOrEqualTo(118);
                    configureButton.HorizontalAlignment.Should().Be(HorizontalAlignment.Left);
                    var networkState = Descendants<TextBlock>(view)
                        .Single(block => block.GetBindingExpression(TextBlock.TextProperty)
                            ?.ParentBinding.Path.Path
                            == nameof(OverviewViewModel.NetworkStateText));
                    networkState.Foreground.Should().BeSameAs(app.FindResource("TextMutedBrush"));
                    CaptureIfRequested(window.Window, "unconfigured-overview");
                    var recentEventsHeader = view.FindName("RecentEventsHeader")
                        .Should().BeOfType<Grid>().Subject;
                    var recentEventTexts = Descendants<TextBlock>(view).ToArray();
                    recentEventTexts.Select(block => block.Text).Should().Contain(
                        "设备计划",
                        "同步计划",
                        "同步异常",
                        "设备计划回滚失败");
                    var recentEventError = recentEventTexts
                        .Single(block => block.Text == "设备计划回滚失败");
                    recentEventError.ToolTip.Should().Be(
                        $"原始错误：DEVICE_PLAN_ROLLBACK_FAILED{Environment.NewLine}" +
                        "关联编号：60000000-0000-0000-0000-000000000003");
                    Descendants<ScrollViewer>(view).First().ScrollToEnd();
                    window.Render();
                    CaptureIfRequested(window.Window, "overview-recent-events-1080x640");
                    var deviceHealth = Descendants<TextBlock>(view)
                        .Single(block => block.GetBindingExpression(TextBlock.TextProperty)
                            ?.ParentBinding.Path.Path
                            == nameof(OverviewViewModel.DeviceHealthText));

                    deviceHealth.Foreground.Should().BeSameAs(app.FindResource("TextMutedBrush"));

                    overview.Apply(RecordingRpc.OnlineOverview());
                    window.Render();
                    recentEventsHeader.Visibility.Should().Be(Visibility.Collapsed);
                    deviceHealth.Foreground.Should().BeSameAs(app.FindResource("SuccessGreenBrush"));

                    var normallyClosed = Descendants<Button>(view)
                        .Single(button => AutomationProperties.GetName(button) == "设为常闭");
                    normallyClosed.Command.Should().BeSameAs(overview.CloseCommand,
                        "normally closed must restore credential access, not force lock-down");
                    ((IAsyncRelayCommand)normallyClosed.Command).ExecuteAsync(null).GetAwaiter().GetResult();
                    rpc.Commands.Last().Command.Should().Be(DoorCommand.Close);
                    rpc.Commands.Last().ConfirmationGranted.Should().BeFalse();
                    var forceClosed = Descendants<Button>(view)
                        .Single(button => AutomationProperties.GetName(button) == "锁闭禁行");
                    forceClosed.Command.Should().BeSameAs(overview.AlwaysClosedCommand);
                    ((IAsyncRelayCommand)forceClosed.Command).ExecuteAsync(null).GetAwaiter().GetResult();
                    rpc.Commands.Last().Command.Should().Be(DoorCommand.AlwaysClosed);
                    rpc.Commands.Last().ConfirmationGranted.Should().BeTrue();
                    foreach (var (width, height) in new[] { (1080, 640), (1280, 720), (1920, 1080) })
                    {
                        window.Window.Width = width;
                        window.Window.Height = height;
                        view.FindName("ManualControlPanel").Should().BeOfType<Border>().Which.BringIntoView();
                        window.Render();
                        foreach (var button in new[] { normallyClosed, forceClosed })
                        {
                            var label = Descendants<TextBlock>(button).Single();
                            var formatted = new FormattedText(label.Text, System.Globalization.CultureInfo.InvariantCulture,
                                label.FlowDirection, new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
                                label.FontSize, label.Foreground, VisualTreeHelper.GetDpi(label).PixelsPerDip);
                            formatted.Width.Should().BeLessThanOrEqualTo(label.ActualWidth + 0.5);
                            var labelOrigin = label.TranslatePoint(new Point(), button);
                            (labelOrigin.X + formatted.Width).Should().BeLessThanOrEqualTo(button.ActualWidth);
                        }
                        CaptureIfRequested(window.Window, $"overview-normally-closed-{width}x{height}");
                    }
                    window.Window.Width = 1080;
                    window.Window.Height = 640;

                    overview.Apply(new OverviewResponse(
                        RecordingRpc.TrustedDevice() with { CertificateSha256 = null },
                        null,
                        true));
                    window.Render();
                    deviceHealth.Foreground.Should().BeSameAs(app.FindResource("WarningBrush"));

                    overview.Apply(new OverviewResponse(
                        RecordingRpc.TrustedDevice(),
                        null,
                        true));
                    window.Render();
                    deviceHealth.Foreground.Should().BeSameAs(app.FindResource("AccentRedBrush"));
                }

                var scheduleSetup = new ScheduleSetupViewModel(static () => { });
                using (var window = new TestWindowScope(CreateViewModelWindow(scheduleSetup)))
                {
                    window.ShowAndRender();
                    Descendants<FrameworkElement>(window.Window)
                        .Should().ContainSingle(element => element.Name == "ScheduleSetupPanel");
                    var configureButton = Descendants<Button>(window.Window)
                        .Should().ContainSingle(button => button.Name == "ScheduleSetupConfigureButton")
                        .Which;
                    configureButton.Command.Should().BeSameAs(scheduleSetup.ConfigureDeviceCommand);
                    configureButton.MinWidth.Should().BeGreaterThanOrEqualTo(118);
                    CaptureIfRequested(window.Window, "schedule-setup");
                }

                var scheduleEditor = new ScheduleEditorViewModel(
                    rpc,
                    session,
                    new RecordingConfirmationService(true),
                    new ScheduleDto(
                        Guid.Parse("10000000-0000-0000-0000-000000000001"),
                        RecordingRpc.TrustedDevice().Id,
                        1,
                        "工作日开放",
                        "Device",
                        "China Standard Time",
                        true,
                        [
                            new WeeklyRuleDto(
                                "Monday",
                                [new ScheduleSegmentDto("08:30:00", "18:00:00", "RemainOpen")])
                        ],
                        [
                            new HolidayExceptionDto(
                                "2026-01-01",
                                "2026-01-03",
                                [new ScheduleSegmentDto("09:00:00", "12:00:00", "RemainClosed")],
                                "元旦特别安排")
                        ],
                        "Draft",
                        null,
                        1));
                using (var window = new TestWindowScope(CreateViewModelWindow(scheduleEditor)))
                {
                    window.ShowAndRender();
                    var view = Descendants<ScheduleEditorView>(window.Window)
                        .Should().ContainSingle().Which;
                    var syncScheduleButton = view.FindName("SyncScheduleButton").Should().BeOfType<Button>().Subject;
                    syncScheduleButton.IsEnabled.Should().BeTrue();
                    scheduleEditor.WeeklyRules[0].Segments[0].State = "Normal";
                    window.Render();
                    syncScheduleButton.IsEnabled.Should().BeFalse();
                    scheduleEditor.SyncStateText.Should().Be("未保存");
                    Descendants<TextBlock>(view).Select(block => block.Text)
                        .Should().Contain("特殊日期");
                    Descendants<DatePicker>(view)
                        .Select(AutomationProperties.GetName)
                        .Should().BeEquivalentTo(
                            "特殊日期开始日期",
                            "特殊日期结束日期");
                    var importButton = Descendants<Button>(view)
                        .Should().ContainSingle(button => button.Name == "ImportChinaHolidaysButton")
                        .Which;
                    importButton.Command.Should().BeSameAs(scheduleEditor.ImportChinaHolidaysCommand);
                    Descendants<TextBlock>(view).Select(block => block.Text)
                        .Should().Contain(scheduleEditor.HolidayCalendarCoverageText)
                        .And.Contain(scheduleEditor.HolidayCalendarSourceText);
                    AutomationProperties.GetName(importButton)
                        .Should().Be("导入中国法定节假日和调休工作日");
                    var toolbar = Descendants<FrameworkElement>(view)
                        .Should().ContainSingle(element => element.Name == "SpecialDateToolbar")
                        .Which;
                    toolbar.ActualWidth.Should().BeLessThanOrEqualTo(view.ActualWidth);
                    AssertToolbarButton(
                        importButton,
                        142,
                        "导入中国法定节假日和调休工作日");
                    AssertToolbarButton(
                        view.FindName("AddSpecialDateButton").Should().BeOfType<Button>().Subject,
                        126,
                        "添加特殊日期");
                    var saveScheduleButton = view.FindName("SaveScheduleButton")
                        .Should().BeOfType<Button>().Subject;
                    AssertToolbarButton(saveScheduleButton, 112, "保存计划草稿");
                    AssertToolbarButton(
                        view.FindName("SyncScheduleButton").Should().BeOfType<Button>().Subject,
                        132,
                        "同步计划并生效");
                    Descendants<ComboBox>(view)
                        .Where(combo => combo.GetBindingExpression(ComboBox.SelectedValueProperty)
                            is { } expression
                            && expression.ParentBinding.Path.Path
                            == nameof(HolidayExceptionViewModel.Behavior))
                        .Should().ContainSingle();
                    var customSegmentsPanel = Descendants<FrameworkElement>(view)
                        .Should().ContainSingle(element => element.Name == "CustomSegmentsPanel")
                        .Which;
                    customSegmentsPanel.Visibility.Should().Be(Visibility.Visible);
                    customSegmentsPanel.BringIntoView();
                    window.Render();
                    CaptureIfRequested(window.Window, "schedule-editor-special-dates");
                    AssertStateLabelsFit(view);
                    saveScheduleButton.BringIntoView();
                    window.Render();
                    CaptureIfRequested(window.Window, "schedule-editor-actions-1080x640");
                    window.Window.Width = 1280;
                    window.Window.Height = 720;
                    customSegmentsPanel.BringIntoView();
                    window.Render();
                    CaptureIfRequested(window.Window, "schedule-editor-special-dates-1280x720");
                    AssertStateLabelsFit(view);
                    saveScheduleButton.BringIntoView();
                    window.Render();
                    CaptureIfRequested(window.Window, "schedule-editor-actions-1280x720");
                    AssertIconButtonsAccessible(
                        view,
                        "添加时间段",
                        "删除时间段",
                        "删除特殊日期");

                    scheduleEditor.AddHolidayCommand.Execute(null);
                    window.Render();
                    var newHoliday = scheduleEditor.Holidays.Last();
                    var behaviorCombo = Descendants<ComboBox>(view).Single(combo =>
                        ReferenceEquals(combo.DataContext, newHoliday)
                        && AutomationProperties.GetName(combo) == "特殊日期生效方式");
                    behaviorCombo.SelectedValue.Should().Be("NormalAllDay");
                    behaviorCombo.SelectedItem.Should().BeOfType<SelectionOption>()
                        .Which.Label.Should().Be("全天常闭");
                    foreach (var (width, height) in new[] { (1080, 640), (1280, 720), (1920, 1080) })
                    {
                        window.Window.Width = width;
                        window.Window.Height = height;
                        behaviorCombo.BringIntoView();
                        window.Render();
                        var label = Descendants<TextBlock>(behaviorCombo)
                            .Should().ContainSingle(block => block.Text == "全天常闭").Which;
                        var formatted = new FormattedText(label.Text, System.Globalization.CultureInfo.InvariantCulture,
                            label.FlowDirection, new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
                            label.FontSize, label.Foreground, VisualTreeHelper.GetDpi(label).PixelsPerDip);
                        formatted.Width.Should().BeLessThanOrEqualTo(label.ActualWidth + 0.5);
                        CaptureIfRequested(window.Window, $"holiday-normally-closed-{width}x{height}");
                    }
                    behaviorCombo.SelectedValue = "ClosedAllDay";
                    window.Render();
                    newHoliday.Segments.Should().ContainSingle().Which.State.Should().Be("RemainClosed");
                    behaviorCombo.SelectedValue = "NormalAllDay";
                    window.Render();
                    newHoliday.Segments.Should().ContainSingle().Which.State.Should().Be("Normal");
                }

                rpc.ScheduleListResponse =
                [
                    new ScheduleDto(
                        Guid.Parse("30000000-0000-0000-0000-000000000001"),
                        RecordingRpc.TrustedDevice().Id,
                        1,
                        "工作日开放",
                        "Device",
                        "China Standard Time",
                        true,
                        [],
                        [],
                        "Draft",
                        null,
                        1),
                ];
                var schedules = new ScheduleListViewModel(
                    rpc,
                    new RecordingConfirmationService(true),
                    session,
                    RecordingRpc.TrustedDevice());
                schedules.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                using (var window = new TestWindowScope(CreateViewModelWindow(schedules)))
                {
                    window.ShowAndRender();
                    var view = Descendants<ScheduleListView>(window.Window)
                        .Should().ContainSingle().Which;
                    AssertToolbarButton(
                        view.FindName("ScheduleRefreshButton").Should().BeOfType<Button>().Subject,
                        88,
                        "刷新定时计划");
                    AssertToolbarButton(
                        view.FindName("ScheduleNewButton").Should().BeOfType<Button>().Subject,
                        112,
                        "新建计划");
                    AssertIconButtonsAccessible(view, "编辑计划", "删除计划");
                    schedules.Schedules.Clear();
                    window.Render();
                    view.FindName("ScheduleEmptyState")
                        .Should().BeOfType<TextBlock>()
                        .Which.Visibility.Should().Be(Visibility.Visible);
                    view.FindName("ScheduleLoadingState")
                        .Should().BeOfType<TextBlock>()
                        .Which.Visibility.Should().Be(Visibility.Collapsed);
                    CaptureIfRequested(window.Window, "schedule-list-empty");
                }

                var history = new OperationHistoryViewModel(
                    rpc,
                    session,
                    new RecordingFileSaveService());
                using (var window = new TestWindowScope(CreateViewModelWindow(history)))
                {
                    window.Window.Width = 1000;
                    window.ShowAndRender();
                    var view = Descendants<OperationHistoryView>(window.Window)
                        .Should().ContainSingle().Which;
                    view.DataContext.Should().BeSameAs(history);
                    AssertToolbarButton(
                        view.FindName("HistoryExportButton").Should().BeOfType<Button>().Subject,
                        112,
                        "导出操作记录 CSV");
                    view.FindName("AuditFilterPanel").Should().BeOfType<WrapPanel>();
                    var exportButton = (Button)view.FindName("HistoryExportButton");
                    exportButton.IsEnabled.Should().BeFalse();
                    history.SourceFilter = "manual";
                    window.Render();
                    Descendants<TextBlock>(view).Select(block => block.Text)
                        .Should().Contain(history.FilterHintText);
                    view.FindName("HistoryEmptyState")
                        .Should().BeOfType<TextBlock>()
                        .Which.Visibility.Should().Be(Visibility.Visible);
                    view.FindName("HistoryLoadingState")
                        .Should().BeOfType<TextBlock>()
                        .Which.Visibility.Should().Be(Visibility.Collapsed);
                    AssertIconButtonsAccessible(view, "上一页", "下一页");
                    CaptureIfRequested(window.Window, "operation-history-empty-min-width");
                }

                rpc.AlertListResponse =
                [
                    new AlertDto(
                        Guid.Parse("50000000-0000-0000-0000-000000000001"),
                        "LOCAL_SCHEDULE_FAILED",
                        "Error",
                        "计划执行失败",
                        RecordingRpc.TrustedDevice().Id,
                        Guid.Parse("30000000-0000-0000-0000-000000000001"),
                        DateTimeOffset.UtcNow.AddMinutes(-2),
                        DateTimeOffset.UtcNow,
                        null),
                ];
                var alerts = new AlertCenterViewModel(rpc, session);
                alerts.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                using (var window = new TestWindowScope(CreateViewModelWindow(alerts)))
                {
                    window.ShowAndRender();
                    var view = Descendants<AlertCenterView>(window.Window)
                        .Should().ContainSingle().Which;
                    view.DataContext.Should().BeSameAs(alerts);
                    AssertIconButtonsAccessible(view, "打开关联计划", "确认告警");
                }

                var emptyAlerts = new AlertCenterViewModel(new RecordingRpc(), session);
                using (var window = new TestWindowScope(CreateViewModelWindow(emptyAlerts)))
                {
                    window.ShowAndRender();
                    var view = Descendants<AlertCenterView>(window.Window)
                        .Should().ContainSingle().Which;
                    view.FindName("AlertEmptyState")
                        .Should().BeOfType<TextBlock>()
                        .Which.Visibility.Should().Be(Visibility.Visible);
                    view.FindName("AlertLoadingState")
                        .Should().BeOfType<TextBlock>()
                        .Which.Visibility.Should().Be(Visibility.Collapsed);
                    CaptureIfRequested(window.Window, "alert-center-empty");
                }

                connected.DisposeAsync().AsTask().GetAwaiter().GetResult();
                unavailable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                app?.Shutdown();
                completion.TrySetResult();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        await completion.Task.WaitAsync(
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);
        thread.Join(TimeSpan.FromSeconds(2)).Should().BeTrue();
        failure.Should().BeNull();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in Descendants<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static Window CreateViewModelWindow(object viewModel) => new()
    {
        Width = 1080,
        Height = 640,
        Content = new ContentControl { Content = viewModel },
        WindowStyle = WindowStyle.None,
        ShowInTaskbar = false,
    };

    private static void CaptureIfRequested(FrameworkElement element, string name)
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("DSCONTROL_CAPTURE_UI"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap(
            checked((int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX)),
            checked((int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY)),
            96 * dpi.DpiScaleX,
            96 * dpi.DpiScaleY,
            PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory = Path.Combine(Path.GetTempPath(), "DsControl-ui-snapshots");
        Directory.CreateDirectory(directory);
        using var stream = File.Create(Path.Combine(directory, $"{name}.png"));
        encoder.Save(stream);
    }

    private static void AssertApplicationVersionHeader(TestWindowScope scope, string page)
    {
        var expected = $"v{typeof(ShellViewModel).Assembly.GetName().Version!.ToString(3)}";
        foreach (var (width, height) in new[] { (1080, 640), (1280, 720), (1920, 1080) })
        {
            scope.Window.Width = width;
            scope.Window.Height = height;
            scope.Render();
            var version = Descendants<TextBlock>(scope.Window)
                .Should().ContainSingle(block => block.Name == "ApplicationVersionLabel").Which;
            var update = (Button)scope.Window.FindName("UpdateButton");
            update.IsVisible.Should().BeTrue();
            update.IsEnabled.Should().BeTrue();
            AutomationProperties.GetName(update).Should().Be("检查更新");
            update.TranslatePoint(new Point(), scope.Window).X.Should().BeGreaterThan(
                version.TranslatePoint(new Point(), scope.Window).X + version.ActualWidth);
            version.IsVisible.Should().BeTrue();
            version.Text.Should().Be(expected);
            var binding = System.Windows.Data.BindingOperations.GetBinding(version, TextBlock.TextProperty);
            binding.Should().NotBeNull();
            binding!.Path.Path.Should().Be("ApplicationVersionText");
            AutomationProperties.GetName(version).Should().Be($"客户端版本 {expected}");

            var title = Descendants<TextBlock>(scope.Window)
                .Single(block => block.Text == "门禁控制中心");
            var controls = Descendants<Button>(scope.Window)
                .Where(button => button.IsVisible && (button.Name == "MinimizeButton"
                    || System.Windows.Data.BindingOperations.GetBinding(button, Button.CommandProperty)
                        ?.Path.Path == nameof(ShellViewModel.LogoutCommand)));
            var start = version.TranslatePoint(new Point(), scope.Window);
            start.X.Should().BeGreaterThanOrEqualTo(
                title.TranslatePoint(new Point(), scope.Window).X + title.ActualWidth);
            foreach (var control in controls)
            {
                (start.X + version.ActualWidth).Should()
                    .BeLessThanOrEqualTo(control.TranslatePoint(new Point(), scope.Window).X);
            }
            var formatted = new FormattedText(version.Text, System.Globalization.CultureInfo.InvariantCulture,
                version.FlowDirection, new Typeface(version.FontFamily, version.FontStyle, version.FontWeight, version.FontStretch),
                version.FontSize, version.Foreground, VisualTreeHelper.GetDpi(version).PixelsPerDip);
            formatted.Width.Should().BeLessThanOrEqualTo(version.ActualWidth + 0.5);
            CaptureIfRequested(scope.Window, $"version-{page}-{width}x{height}");
        }
    }

    private static void AssertIconButtonsAccessible(
        DependencyObject root,
        params string[] toolTips)
    {
        var expected = toolTips.ToHashSet(StringComparer.Ordinal);
        var buttons = Descendants<Button>(root)
            .Where(button => button.ToolTip is string toolTip && expected.Contains(toolTip))
            .ToArray();
        buttons.Select(button => (string)button.ToolTip)
            .Should().Contain(toolTips);
        foreach (var button in buttons)
        {
            AutomationProperties.GetName(button).Should().Be((string)button.ToolTip);
            button.FocusVisualStyle.Should().NotBeNull();
        }
    }

    private static void AssertToolbarButton(
        Button button,
        double minimumWidth,
        string accessibleName)
    {
        button.Height.Should().Be(38);
        button.MinWidth.Should().BeGreaterThanOrEqualTo(minimumWidth);
        AutomationProperties.GetName(button).Should().Be(accessibleName);
        var content = button.Content.Should().BeOfType<StackPanel>().Subject;
        content.VerticalAlignment.Should().Be(VerticalAlignment.Center);
        content.Children.OfType<FrameworkElement>()
            .Should().OnlyContain(element => element.VerticalAlignment == VerticalAlignment.Center);
    }

    private static void AssertStateLabelsFit(FrameworkElement view)
    {
        foreach (var label in new[] { "常闭（刷脸通行）", "锁闭（禁止通行）" })
        {
            var text = Descendants<TextBlock>(view).Should().ContainSingle(block => block.Text == label).Which;
            var formatted = new FormattedText(text.Text, System.Globalization.CultureInfo.InvariantCulture,
                text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                text.FontSize, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip);
            formatted.Width.Should().BeLessThanOrEqualTo(text.ActualWidth + 0.5, "selected state must not be clipped");
        }
    }

    private sealed class TestWindowScope(Window window) : IDisposable
    {
        public Window Window { get; } = window;

        public void ShowAndRender()
        {
            Window.Show();
            Render();
        }

        public void Render()
        {
            Window.Dispatcher.Invoke(
                static () => { },
                DispatcherPriority.ApplicationIdle);
            Window.UpdateLayout();
        }

        public void Dispose() => Window.Close();
    }

    private sealed class TestApp : Application
    {
        public TestApp()
        {
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(
                    "/DsControl.Desktop;component/Theme/Colors.xaml",
                    UriKind.Relative)
            });
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(
                    "/DsControl.Desktop;component/Theme/Controls.xaml",
                    UriKind.Relative)
            });
            Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
            AddTemplate<LoginViewModel, LoginView>();
            AddTemplate<OverviewViewModel, OverviewView>();
            AddTemplate<DeviceConfigurationViewModel, DeviceConfigurationView>();
            AddTemplate<ScheduleSetupViewModel, ScheduleSetupView>();
            AddTemplate<ScheduleListViewModel, ScheduleListView>();
            AddTemplate<ScheduleEditorViewModel, ScheduleEditorView>();
            AddTemplate<OperationHistoryViewModel, OperationHistoryView>();
            AddTemplate<AlertCenterViewModel, AlertCenterView>();
        }

        private void AddTemplate<TViewModel, TView>()
            where TView : FrameworkElement
        {
            const string presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var template = (DataTemplate)XamlReader.Parse(
                $"<DataTemplate xmlns=\"{presentation}\" "
                + "xmlns:views=\"clr-namespace:DsControl.Desktop.Views;assembly=DsControl.Desktop\">"
                + $"<views:{typeof(TView).Name}/></DataTemplate>");
            Resources[new DataTemplateKey(typeof(TViewModel))] = template;
        }
    }
}
