using DsControl.Contracts;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class AlertCenterViewModelTests
{
    [Fact]
    public async Task Acknowledging_alert_preserves_active_row_and_marks_acknowledgement()
    {
        var alert = ActiveAlert();
        var rpc = new RecordingRpc
        {
            AlertListResponse = [alert],
            AcknowledgeAlertResponse = true,
        };
        var counts = new List<int>();
        var session = new SessionContext();
        session.Set("alert-session", DateTimeOffset.UtcNow.AddMinutes(10));
        var vm = new AlertCenterViewModel(rpc, session, counts.Add);

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var item = vm.Alerts.Should().ContainSingle().Subject;
        await vm.AcknowledgeCommand.ExecuteAsync(item);

        rpc.AcknowledgeAlertRequests.Should().ContainSingle().Which.Should().Be(alert.Id);
        vm.Alerts.Should().ContainSingle()
            .Which.AcknowledgedAt.Should().NotBeNull();
        item.SeverityText.Should().Be(alert.Severity);
        counts.Should().Equal(1, 1);
    }

    [Fact]
    public async Task Canceled_load_ignores_a_response_from_an_rpc_that_does_not_cancel()
    {
        var response = new TaskCompletionSource<IReadOnlyList<AlertDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            AlertListHandler = (_, _) => response.Task,
        };
        var counts = new List<int>();
        var session = new SessionContext();
        session.Set("alert-session", DateTimeOffset.UtcNow.AddMinutes(10));
        var vm = new AlertCenterViewModel(rpc, session, counts.Add);
        using var cancellation = new CancellationTokenSource();

        var load = vm.InitializeAsync(cancellation.Token);
        cancellation.Cancel();
        response.SetResult([ActiveAlert()]);

        var act = () => load;
        await act.Should().ThrowAsync<OperationCanceledException>();
        vm.Alerts.Should().BeEmpty();
        counts.Should().BeEmpty();
        vm.ErrorMessage.Should().BeEmpty();
        vm.IsBusy.Should().BeFalse();
    }

    private static AlertDto ActiveAlert() => new(
        Guid.Parse("50000000-0000-0000-0000-000000000001"),
        "LOCAL_SCHEDULE_FAILED",
        "Error",
        "计划执行失败",
        RecordingRpc.TrustedDevice().Id,
        Guid.Parse("30000000-0000-0000-0000-000000000001"),
        DateTimeOffset.Parse("2026-07-16T08:00:00+08:00"),
        DateTimeOffset.Parse("2026-07-16T09:00:00+08:00"),
        null);
}
