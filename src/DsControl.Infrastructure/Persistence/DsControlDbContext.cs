using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed class DsControlDbContext(DbContextOptions<DsControlDbContext> options) : DbContext(options)
{
    public DbSet<ApplicationUserEntity> Users => Set<ApplicationUserEntity>();

    public DbSet<DeviceEntity> Devices => Set<DeviceEntity>();

    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();

    public DbSet<ScheduleEntity> Schedules => Set<ScheduleEntity>();

    public DbSet<WeeklyRuleEntity> WeeklyRules => Set<WeeklyRuleEntity>();

    public DbSet<HolidayExceptionEntity> HolidayExceptions => Set<HolidayExceptionEntity>();

    public DbSet<ScheduleSegmentEntity> ScheduleSegments => Set<ScheduleSegmentEntity>();

    public DbSet<ScheduleOccurrenceEntity> ScheduleOccurrences => Set<ScheduleOccurrenceEntity>();

    public DbSet<DevicePlanSnapshotEntity> DevicePlanSnapshots => Set<DevicePlanSnapshotEntity>();

    public DbSet<AlertEntity> Alerts => Set<AlertEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApplicationUserEntity>(entity =>
        {
            entity.ToTable("Users", table =>
                table.HasCheckConstraint("CK_Users_FailedAttempts", "FailedAttempts >= 0"));
            entity.HasKey(user => user.Id);
            entity.Property(user => user.Username)
                .HasMaxLength(64)
                .UseCollation("NOCASE")
                .IsRequired();
            entity.Property(user => user.PasswordHash).IsRequired();
            entity.Property(user => user.Salt).IsRequired();
            entity.HasIndex(user => user.Username).IsUnique();
        });

        modelBuilder.Entity<DeviceEntity>(entity =>
        {
            entity.ToTable("Devices", table =>
            {
                table.HasCheckConstraint("CK_Devices_Port", "Port >= 1 AND Port <= 65535");
                table.HasCheckConstraint("CK_Devices_DoorNumber", "DoorNumber >= 1");
                table.HasCheckConstraint(
                    "CK_Devices_TimeoutSeconds",
                    "TimeoutSeconds >= 2 AND TimeoutSeconds <= 30");
            });
            entity.HasKey(device => device.Id);
            entity.Property(device => device.Name).HasMaxLength(128).IsRequired();
            entity.Property(device => device.Scheme)
                .HasMaxLength(16)
                .UseCollation("NOCASE")
                .IsRequired();
            entity.Property(device => device.Address)
                .HasMaxLength(255)
                .UseCollation("NOCASE")
                .IsRequired();
            entity.Property(device => device.Username).HasMaxLength(128).IsRequired();
            entity.Property(device => device.CredentialTarget).HasMaxLength(256).IsRequired();
            entity.Property(device => device.Model).HasMaxLength(128);
            entity.Property(device => device.FirmwareVersion).HasMaxLength(128);
            entity.Property(device => device.CommandsJson).HasMaxLength(4096);
            entity.Property(device => device.CertificateSha256).HasMaxLength(64);
            entity.HasIndex(device => new { device.Scheme, device.Address, device.Port }).IsUnique();
            entity.HasIndex(device => device.Enabled)
                .HasDatabaseName("UX_Devices_SingleEnabled")
                .HasFilter("\"Enabled\" = 1")
                .IsUnique();
        });

        modelBuilder.Entity<AuditLogEntity>(entity =>
        {
            entity.ToTable("AuditLogs");
            entity.HasKey(audit => audit.Id);
            entity.Property(audit => audit.Source).HasMaxLength(64).IsRequired();
            entity.Property(audit => audit.Action).HasMaxLength(128).IsRequired();
            entity.Property(audit => audit.Outcome).HasMaxLength(64).IsRequired();
            entity.Property(audit => audit.SafeError).HasMaxLength(512);
            entity.HasIndex(audit => audit.Timestamp);
            entity.HasIndex(audit => audit.CorrelationId);
        });

        ConfigureScheduling(modelBuilder);
    }

    private static void ConfigureScheduling(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ScheduleEntity>(entity =>
        {
            entity.ToTable("Schedules", table =>
            {
                table.HasCheckConstraint("CK_Schedules_DoorNumber", "DoorNumber >= 1");
                table.HasCheckConstraint("CK_Schedules_Revision", "Revision >= 1");
            });
            entity.HasKey(schedule => schedule.Id);
            entity.Property(schedule => schedule.Name).HasMaxLength(128).IsRequired();
            entity.Property(schedule => schedule.Mode).HasConversion<string>().HasMaxLength(16);
            entity.Property(schedule => schedule.TimeZoneId).HasMaxLength(128).IsRequired();
            entity.Property(schedule => schedule.SyncState).HasConversion<string>().HasMaxLength(32);
            entity.Property(schedule => schedule.LastError).HasMaxLength(512);
            entity.HasIndex(schedule => new { schedule.DeviceId, schedule.DoorNumber });
            entity.HasOne(schedule => schedule.Device)
                .WithMany()
                .HasForeignKey(schedule => schedule.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WeeklyRuleEntity>(entity =>
        {
            entity.ToTable("WeeklyRules");
            entity.HasKey(rule => rule.Id);
            entity.Property(rule => rule.DayOfWeek).HasConversion<string>().HasMaxLength(16);
            entity.HasIndex(rule => new { rule.ScheduleId, rule.DayOfWeek }).IsUnique();
            entity.HasOne(rule => rule.Schedule)
                .WithMany(schedule => schedule.WeeklyRules)
                .HasForeignKey(rule => rule.ScheduleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HolidayExceptionEntity>(entity =>
        {
            entity.ToTable("HolidayExceptions", table =>
                table.HasCheckConstraint(
                    "CK_HolidayExceptions_DateRange",
                    "BeginDate <= EndDate"));
            entity.HasKey(holiday => holiday.Id);
            entity.Property(holiday => holiday.Name)
                .HasMaxLength(128)
                .HasDefaultValue(string.Empty);
            entity.Property(holiday => holiday.BeginDate)
                .HasConversion(
                    date => date.ToString("yyyy-MM-dd"),
                    value => DateOnly.ParseExact(value, "yyyy-MM-dd"))
                .HasMaxLength(10);
            entity.Property(holiday => holiday.EndDate)
                .HasConversion(
                    date => date.ToString("yyyy-MM-dd"),
                    value => DateOnly.ParseExact(value, "yyyy-MM-dd"))
                .HasMaxLength(10);
            entity.HasIndex(holiday => new
            {
                holiday.ScheduleId,
                holiday.BeginDate,
                holiday.EndDate
            });
            entity.HasOne(holiday => holiday.Schedule)
                .WithMany(schedule => schedule.HolidayExceptions)
                .HasForeignKey(holiday => holiday.ScheduleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ScheduleSegmentEntity>(entity =>
        {
            entity.ToTable("ScheduleSegments", table =>
            {
                table.HasCheckConstraint(
                    "CK_ScheduleSegments_OneOwner",
                    "(WeeklyRuleId IS NOT NULL AND HolidayExceptionId IS NULL) OR "
                    + "(WeeklyRuleId IS NULL AND HolidayExceptionId IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_ScheduleSegments_TimeRange",
                    "BeginSeconds >= 0 AND EndSeconds <= 86400 AND BeginSeconds < EndSeconds");
                table.HasCheckConstraint("CK_ScheduleSegments_SortOrder", "SortOrder >= 0");
            });
            entity.HasKey(segment => segment.Id);
            entity.Property(segment => segment.DesiredState)
                .HasConversion<string>()
                .HasMaxLength(32);
            entity.HasIndex(segment => new { segment.WeeklyRuleId, segment.SortOrder });
            entity.HasIndex(segment => new { segment.HolidayExceptionId, segment.SortOrder });
            entity.HasOne(segment => segment.WeeklyRule)
                .WithMany(rule => rule.Segments)
                .HasForeignKey(segment => segment.WeeklyRuleId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(segment => segment.HolidayException)
                .WithMany(holiday => holiday.Segments)
                .HasForeignKey(segment => segment.HolidayExceptionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ScheduleOccurrenceEntity>(entity =>
        {
            entity.ToTable("ScheduleOccurrences", table =>
            {
                table.HasCheckConstraint("CK_ScheduleOccurrences_Attempts", "Attempts >= 0");
                table.HasCheckConstraint(
                    "CK_ScheduleOccurrences_OccurrenceKey",
                    "length(OccurrenceKey) = 64");
            });
            entity.HasKey(occurrence => occurrence.Id);
            entity.Property(occurrence => occurrence.OccurrenceKey).HasMaxLength(64).IsRequired();
            entity.Property(occurrence => occurrence.DesiredState)
                .HasConversion<string>()
                .HasMaxLength(32);
            entity.Property(occurrence => occurrence.Outcome).HasMaxLength(32).IsRequired();
            entity.Property(occurrence => occurrence.LastError).HasMaxLength(512);
            entity.HasIndex(occurrence => occurrence.OccurrenceKey).IsUnique();
            entity.HasIndex(occurrence => new { occurrence.ScheduleId, occurrence.DueAt });
            entity.HasOne(occurrence => occurrence.Schedule)
                .WithMany(schedule => schedule.Occurrences)
                .HasForeignKey(occurrence => occurrence.ScheduleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DevicePlanSnapshotEntity>(entity =>
        {
            entity.ToTable("DevicePlanSnapshots", table =>
            {
                table.HasCheckConstraint("CK_DevicePlanSnapshots_DoorNumber", "DoorNumber >= 1");
                table.HasCheckConstraint("CK_DevicePlanSnapshots_Revision", "Revision >= 1");
            });
            entity.HasKey(snapshot => snapshot.Id);
            entity.Property(snapshot => snapshot.PayloadJson).HasMaxLength(1_048_576).IsRequired();
            entity.HasIndex(snapshot => new
            {
                snapshot.DeviceId,
                snapshot.DoorNumber,
                snapshot.CapturedAt
            });
            entity.HasOne(snapshot => snapshot.Device)
                .WithMany()
                .HasForeignKey(snapshot => snapshot.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AlertEntity>(entity =>
        {
            entity.ToTable("Alerts");
            entity.HasKey(alert => alert.Id);
            entity.Property(alert => alert.Code).HasMaxLength(64).IsRequired();
            entity.Property(alert => alert.Severity).HasMaxLength(16).IsRequired();
            entity.Property(alert => alert.Message).HasMaxLength(512).IsRequired();
            entity.HasIndex(alert => new { alert.Active, alert.LastSeenAt });
            entity.HasIndex(alert => new
                {
                    alert.Code,
                    alert.DeviceId,
                    alert.ScheduleId
                })
                .HasDatabaseName("UX_Alerts_ActiveIdentity")
                .HasFilter("\"Active\" = 1")
                .IsUnique();
            entity.HasOne(alert => alert.Device)
                .WithMany()
                .HasForeignKey(alert => alert.DeviceId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(alert => alert.Schedule)
                .WithMany()
                .HasForeignKey(alert => alert.ScheduleId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
