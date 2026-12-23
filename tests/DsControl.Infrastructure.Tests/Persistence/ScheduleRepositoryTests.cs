using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class ScheduleRepositoryTests
{
    [Fact]
    public async Task Latest_migration_creates_all_scheduling_tables()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(cancellationToken);
        var options = new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new DsControlDbContext(options);

        await db.Database.MigrateAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var names = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        names.Should().Contain(
            "Alerts",
            "DevicePlanSnapshots",
            "HolidayExceptions",
            "ScheduleOccurrences",
            "ScheduleSegments",
            "Schedules",
            "WeeklyRules");
    }

    [Fact]
    public async Task Round_trip_preserves_weekly_and_holiday_segments()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var expected = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1));

        await repository.SaveAsync(
            expected,
            ScheduleSyncState.Draft,
            cancellationToken);

        var restored = await repository.GetAsync(expected.Id, cancellationToken);
        restored.Should().NotBeNull();
        restored!.Definition.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        restored.SyncState.Should().Be(ScheduleSyncState.Draft);
        restored.Revision.Should().Be(1);
        restored.LastError.Should().BeNull();
    }

    [Fact]
    public async Task Saving_existing_schedule_replaces_children_and_increments_revision()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var initial = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1));
        await repository.SaveAsync(initial, ScheduleSyncState.Draft, cancellationToken);
        var replacement = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "09:00:00",
                "17:00:00",
                DesiredDoorState.RemainOpen)) with
        {
            Id = initial.Id,
            Name = "replacement"
        };

        await repository.SaveAsync(
            replacement,
            ScheduleSyncState.OutOfSync,
            cancellationToken,
            "READBACK_MISMATCH");

        var restored = await repository.GetAsync(initial.Id, cancellationToken);
        restored.Should().NotBeNull();
        restored!.Definition.Should().BeEquivalentTo(
            replacement,
            options => options.WithStrictOrdering());
        restored.Revision.Should().Be(2);
        restored.SyncState.Should().Be(ScheduleSyncState.OutOfSync);
        restored.LastError.Should().Be("READBACK_MISMATCH");
        (await scope.Db.WeeklyRules.CountAsync(cancellationToken)).Should().Be(1);
        (await scope.Db.HolidayExceptions.CountAsync(cancellationToken)).Should().Be(0);
        (await scope.Db.ScheduleSegments.CountAsync(cancellationToken)).Should().Be(1);
    }

    [Fact]
    public async Task Occurrence_key_is_unique()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(schedule, ScheduleSyncState.Draft, cancellationToken);
        var occurrenceKey = new string('A', 64);
        scope.Db.ScheduleOccurrences.AddRange(
            CreateOccurrence(schedule.Id, occurrenceKey),
            CreateOccurrence(schedule.Id, occurrenceKey));

        var act = () => scope.Db.SaveChangesAsync(cancellationToken);

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Holiday_dates_are_stored_as_iso_text()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var schedule = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1));
        await repository.SaveAsync(schedule, ScheduleSyncState.Draft, cancellationToken);
        await using var command = scope.Connection.CreateCommand();
        command.CommandText = "SELECT BeginDate || '|' || EndDate FROM HolidayExceptions";

        var value = (string?)await command.ExecuteScalarAsync(cancellationToken);

        value.Should().Be("2026-10-01|2026-10-01");
    }

    [Fact]
    public async Task Holiday_name_round_trips_through_repository_and_database()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var source = ScheduleFixtures.WeekdaysOpenWithClosedHoliday(
            new DateOnly(2026, 10, 1));
        var originalHoliday = source.Holidays.Should().ContainSingle().Subject;
        var schedule = source with
        {
            Holidays =
            [
                new HolidayException(
                    originalHoliday.BeginDate,
                    originalHoliday.EndDate,
                    originalHoliday.Segments,
                    "国庆节")
            ]
        };

        await repository.SaveAsync(schedule, ScheduleSyncState.Draft, cancellationToken);
        var restored = await repository.GetAsync(schedule.Id, cancellationToken);
        await using var command = scope.Connection.CreateCommand();
        command.CommandText = "SELECT Name FROM HolidayExceptions";

        restored.Should().NotBeNull();
        restored!.Definition.Holidays.Should().ContainSingle()
            .Which.Name.Should().Be("国庆节");
        (await command.ExecuteScalarAsync(cancellationToken)).Should().Be("国庆节");
    }

    private static ScheduleOccurrenceEntity CreateOccurrence(
        Guid scheduleId,
        string occurrenceKey) =>
        new()
        {
            Id = Guid.NewGuid(),
            ScheduleId = scheduleId,
            OccurrenceKey = occurrenceKey,
            DueAt = DateTimeOffset.UtcNow,
            DesiredState = DesiredDoorState.RemainOpen,
            Attempts = 0,
            Outcome = "Pending"
        };
}
