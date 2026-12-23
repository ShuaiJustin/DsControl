using DsControl.Contracts;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class OperationHistoryViewModelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Boundary_date_is_queried_or_rejected_if_utc_conversion_would_overflow(bool upper)
    {
        var rpc = new RecordingRpc();
        var vm = CreateViewModel(rpc, new RecordingFileSaveService());
        var date = upper ? DateTime.MaxValue : DateTime.MinValue;
        vm.FromDate = upper ? null : date;
        vm.ToDate = upper ? date : null;

        await vm.RefreshAsync(TestContext.Current.CancellationToken);

        var offset = TimeZoneInfo.Local.GetUtcOffset(date);
        if (upper ? offset < TimeSpan.Zero : offset > TimeSpan.Zero)
        {
            vm.ErrorMessage.Should().Contain("日期范围无效");
            rpc.AuditQueryRequests.Should().BeEmpty();
            return;
        }

        var request = rpc.AuditQueryRequests.Single();
        (upper ? request.To : request.From).Should().Be(new DateTimeOffset(date, offset));
    }

    [Fact]
    public async Task Draft_filters_do_not_change_displayed_paging_or_export_until_query_succeeds()
    {
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = (request, _) => Task.FromResult(
                Page(request.Source ?? "manual") with { PageNumber = request.PageNumber, TotalCount = 300 }),
        };
        var vm = CreateViewModel(rpc, new RecordingFileSaveService());
        vm.SourceFilter = "manual";
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        await vm.NextPageCommand.ExecuteAsync(null);
        vm.SourceFilter = "local-schedule";

        vm.PageNumber.Should().Be(2);
        await vm.ExportCommand.ExecuteAsync(null);
        rpc.AuditExportRequests.Last().Source.Should().Be("manual");
        await vm.NextPageCommand.ExecuteAsync(null);
        rpc.AuditQueryRequests.Last().Source.Should().Be("manual");
        vm.PageNumber.Should().Be(3);

        rpc.AuditQueryHandler = (_, _) => throw new InvalidOperationException("query failed");
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.PageNumber.Should().Be(3);
        await vm.ExportCommand.ExecuteAsync(null);
        rpc.AuditExportRequests.Last().Source.Should().Be("manual");

        rpc.AuditQueryHandler = (request, _) => Task.FromResult(Page(request.Source!));
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.PageNumber.Should().Be(1);
        vm.Rows.Single().Action.Should().Be("local-schedule");
        await vm.ExportCommand.ExecuteAsync(null);
        rpc.AuditExportRequests.Last().Source.Should().Be("local-schedule");
    }

    [Fact]
    public async Task Changing_filter_resets_page_and_ignores_stale_response()
    {
        var first = new TaskCompletionSource<AuditPageDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<AuditPageDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = (request, _) => request.Source == "local-schedule"
                ? second.Task
                : first.Task,
        };
        var vm = CreateViewModel(rpc, new RecordingFileSaveService());
        vm.PageNumber = 3;

        var staleQuery = vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.SourceFilter = "local-schedule";
        var currentQuery = vm.RefreshAsync(TestContext.Current.CancellationToken);
        second.SetResult(Page("newest"));
        await currentQuery;
        first.SetResult(Page("stale"));
        await staleQuery;

        vm.PageNumber.Should().Be(1);
        vm.Rows.Select(row => row.Action).Should().Equal("newest");
    }

    [Fact]
    public async Task Canceled_query_ignores_a_response_from_an_rpc_that_does_not_cancel()
    {
        var response = new TaskCompletionSource<AuditPageDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = (_, _) => response.Task,
        };
        var vm = CreateViewModel(rpc, new RecordingFileSaveService());
        using var cancellation = new CancellationTokenSource();

        var query = vm.RefreshAsync(cancellation.Token);
        cancellation.Cancel();
        response.SetResult(Page("stale"));

        var act = () => query;
        await act.Should().ThrowAsync<OperationCanceledException>();
        vm.Rows.Should().BeEmpty();
        vm.ErrorMessage.Should().BeEmpty();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Export_writes_exact_service_bytes_without_recomputing_csv()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, 0x41];
        var rpc = new RecordingRpc { AuditExportResponse = bytes };
        var saver = new RecordingFileSaveService();
        var vm = CreateViewModel(rpc, saver);

        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        await vm.ExportCommand.ExecuteAsync(null);

        saver.Writes.Should().ContainSingle()
            .Which.Bytes.Should().Equal(bytes);
        rpc.AuditExportRequests.Should().ContainSingle();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void Audit_row_formats_timestamp_in_local_time()
    {
        var utc = new DateTimeOffset(2026, 7, 16, 4, 30, 0, TimeSpan.Zero);
        var row = new AuditHistoryRow(new AuditItemDto(
            1,
            utc,
            "admin",
            "门禁1",
            1,
            "manual",
            "Open",
            "Succeeded",
            null,
            Guid.NewGuid()));

        row.TimestampText.Should().Be(utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
    }

    [Fact]
    public async Task Changing_filter_immediately_invalidates_in_flight_rows()
    {
        var response = new TaskCompletionSource<AuditPageDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = (_, _) => response.Task,
        };
        var vm = CreateViewModel(rpc, new RecordingFileSaveService());

        var query = vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.ActionFilter = "close";
        response.SetResult(Page("stale-open"));
        await query;

        vm.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Stale_query_failure_does_not_replace_current_state_or_escape()
    {
        var first = new TaskCompletionSource<AuditPageDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc
        {
            AuditQueryHandler = (request, _) => request.Source is null
                ? first.Task
                : Task.FromResult(Page("current")),
        };
        var vm = CreateViewModel(rpc, new RecordingFileSaveService());

        var staleQuery = vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.SourceFilter = "local-schedule";
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        first.SetException(new InvalidOperationException("stale failure"));
        var action = () => staleQuery;

        await action.Should().NotThrowAsync();
        vm.Rows.Select(row => row.Action).Should().Equal("current");
        vm.ErrorMessage.Should().BeEmpty();
    }

    private static OperationHistoryViewModel CreateViewModel(
        RecordingRpc rpc,
        RecordingFileSaveService saver)
    {
        var session = new SessionContext();
        session.Set("audit-session", DateTimeOffset.UtcNow.AddMinutes(10));
        return new OperationHistoryViewModel(rpc, session, saver);
    }


    [Fact]
    public void Audit_history_row_localizes_source_action_and_outcome()
    {
        var row = new AuditHistoryRow(new AuditItemDto(
            1,
            DateTimeOffset.UtcNow,
            "admin",
            "door",
            1,
            "manual",
            "Open",
            "Succeeded",
            null,
            Guid.NewGuid()));

        row.SourceText.Should().Be("手动控制");
        row.ActionText.Should().Be("开门");
        row.OutcomeText.Should().Be("成功");
    }

    private static AuditPageDto Page(string action) => new(
        [new AuditItemDto(
            1,
            DateTimeOffset.Parse("2026-07-16T09:00:00+08:00"),
            "admin",
            "一号门",
            1,
            "local-schedule",
            action,
            "Succeeded",
            null,
            Guid.Parse("40000000-0000-0000-0000-000000000001"))],
        1,
        100,
        1);
}
