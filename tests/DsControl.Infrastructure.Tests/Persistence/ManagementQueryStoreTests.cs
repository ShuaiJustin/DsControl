using System.Text;
using DsControl.Core.Auditing;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class ManagementQueryStoreTests
{
    [Fact]
    public async Task Schedule_store_supports_list_state_update_and_delete()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var store = new EfScheduleStore(scope.ContextFactory);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();

        var saved = await store.SaveAsync(
            schedule,
            ScheduleSyncState.Draft,
            cancellationToken);
        await store.UpdateStateAsync(
            schedule.Id,
            ScheduleSyncState.Synced,
            null,
            cancellationToken);

        (await store.ListAsync(cancellationToken)).Should().ContainSingle();
        (await store.GetAsync(schedule.Id, cancellationToken))!
            .SyncState.Should().Be(ScheduleSyncState.Synced);
        saved.Revision.Should().Be(1);
        (await store.DeleteAsync(schedule.Id, cancellationToken)).Should().BeTrue();
        (await store.ListAsync(cancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Audit_query_pages_and_csv_uses_bom_chinese_headers_and_rfc4180_escaping()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var audit = new EfAuditLog(scope.ContextFactory);
        var now = new DateTimeOffset(2026, 7, 16, 4, 0, 0, TimeSpan.Zero);
        await audit.AppendAsync(new AuditLogEntry(
            now,
            null,
            ScheduleFixtures.DeviceId,
            1,
            "local-schedule",
            "AlwaysOpen,\"quoted\"",
            "Failed",
            "LINE1\nLINE2",
            Guid.NewGuid()), cancellationToken);
        var store = new EfAuditQueryStore(scope.ContextFactory);
        var query = new AuditQueryOptions(
            now.AddMinutes(-1),
            now.AddMinutes(1),
            null,
            ScheduleFixtures.DeviceId,
            "local-schedule",
            null,
            "Failed",
            1,
            100);

        var page = await store.QueryAsync(query, cancellationToken);
        var bytes = await new AuditCsvExporter(store).ExportAsync(query, cancellationToken);

        page.Items.Should().ContainSingle();
        page.TotalCount.Should().Be(1);
        bytes.Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
        var csv = Encoding.UTF8.GetString(bytes[3..]);
        csv.Should().StartWith("时间,操作者,设备,门,来源,动作,结果,失败原因,关联标识\r\n");
        csv.Should().Contain("\"AlwaysOpen,\"\"quoted\"\"\"");
        csv.Should().Contain("\"LINE1\nLINE2\"");
    }

    [Fact]
    public async Task Audit_csv_neutralizes_spreadsheet_formula_prefixes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var audit = new EfAuditLog(scope.ContextFactory);
        var now = new DateTimeOffset(2026, 7, 16, 4, 0, 0, TimeSpan.Zero);
        await audit.AppendAsync(new AuditLogEntry(
            now,
            null,
            ScheduleFixtures.DeviceId,
            1,
            "local-schedule",
            "AlwaysOpen",
            "Failed",
            "=cmd|' /C calc'!A0",
            Guid.NewGuid()), cancellationToken);
        var store = new EfAuditQueryStore(scope.ContextFactory);
        var query = new AuditQueryOptions(
            now.AddMinutes(-1),
            now.AddMinutes(1),
            null,
            ScheduleFixtures.DeviceId,
            "local-schedule",
            null,
            "Failed",
            1,
            100);

        var bytes = await new AuditCsvExporter(store).ExportAsync(query, cancellationToken);

        var csv = Encoding.UTF8.GetString(bytes[3..]);
        csv.Should().Contain("'=cmd|' /C calc'!A0");
    }

    [Fact]
    public async Task Alert_store_lists_active_and_acknowledges_without_resolving()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var scheduleStore = new EfScheduleStore(scope.ContextFactory);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        await scheduleStore.SaveAsync(schedule, ScheduleSyncState.Draft, cancellationToken);
        var alerts = new EfScheduleAlertStore(scope.ContextFactory);
        var now = new DateTimeOffset(2026, 7, 16, 4, 0, 0, TimeSpan.Zero);
        await alerts.ActivateAsync(
            LocalScheduleRunner.FailureAlertCode,
            schedule.Id,
            schedule.DeviceId,
            "DEVICE_OFFLINE",
            now,
            cancellationToken);
        var store = new EfAlertQueryStore(scope.ContextFactory);

        var active = await store.ListActiveAsync(cancellationToken);
        (await store.AcknowledgeAsync(active.Single().Id, now.AddMinutes(1), cancellationToken))
            .Should().BeTrue();

        var entity = await scope.Db.Alerts.AsNoTracking().SingleAsync(cancellationToken);
        entity.Active.Should().BeTrue();
        entity.AcknowledgedAt.Should().Be(now.AddMinutes(1));
    }
}
