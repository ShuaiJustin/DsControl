using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DsControl.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DevicePlanSnapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DoorNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    CapturedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", maxLength: 1048576, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevicePlanSnapshots", x => x.Id);
                    table.CheckConstraint("CK_DevicePlanSnapshots_DoorNumber", "DoorNumber >= 1");
                    table.CheckConstraint("CK_DevicePlanSnapshots_Revision", "Revision >= 1");
                    table.ForeignKey(
                        name: "FK_DevicePlanSnapshots_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Schedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DoorNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    TimeZoneId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    SyncState = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Schedules", x => x.Id);
                    table.CheckConstraint("CK_Schedules_DoorNumber", "DoorNumber >= 1");
                    table.CheckConstraint("CK_Schedules_Revision", "Revision >= 1");
                    table.ForeignKey(
                        name: "FK_Schedules_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Alerts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Code = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Severity = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Message = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ScheduleId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Active = table.Column<bool>(type: "INTEGER", nullable: false),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Alerts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Alerts_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Alerts_Schedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "Schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "HolidayExceptions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ScheduleId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BeginDate = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    EndDate = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HolidayExceptions", x => x.Id);
                    table.CheckConstraint("CK_HolidayExceptions_DateRange", "BeginDate <= EndDate");
                    table.ForeignKey(
                        name: "FK_HolidayExceptions_Schedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "Schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ScheduleOccurrences",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ScheduleId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OccurrenceKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DueAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    DesiredState = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleOccurrences", x => x.Id);
                    table.CheckConstraint("CK_ScheduleOccurrences_Attempts", "Attempts >= 0");
                    table.CheckConstraint("CK_ScheduleOccurrences_OccurrenceKey", "length(OccurrenceKey) = 64");
                    table.ForeignKey(
                        name: "FK_ScheduleOccurrences_Schedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "Schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WeeklyRules",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ScheduleId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DayOfWeek = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WeeklyRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WeeklyRules_Schedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "Schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ScheduleSegments",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    WeeklyRuleId = table.Column<long>(type: "INTEGER", nullable: true),
                    HolidayExceptionId = table.Column<long>(type: "INTEGER", nullable: true),
                    BeginSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    EndSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    DesiredState = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleSegments", x => x.Id);
                    table.CheckConstraint("CK_ScheduleSegments_OneOwner", "(WeeklyRuleId IS NOT NULL AND HolidayExceptionId IS NULL) OR (WeeklyRuleId IS NULL AND HolidayExceptionId IS NOT NULL)");
                    table.CheckConstraint("CK_ScheduleSegments_SortOrder", "SortOrder >= 0");
                    table.CheckConstraint("CK_ScheduleSegments_TimeRange", "BeginSeconds >= 0 AND EndSeconds <= 86400 AND BeginSeconds < EndSeconds");
                    table.ForeignKey(
                        name: "FK_ScheduleSegments_HolidayExceptions_HolidayExceptionId",
                        column: x => x.HolidayExceptionId,
                        principalTable: "HolidayExceptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ScheduleSegments_WeeklyRules_WeeklyRuleId",
                        column: x => x.WeeklyRuleId,
                        principalTable: "WeeklyRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_Active_LastSeenAt",
                table: "Alerts",
                columns: new[] { "Active", "LastSeenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_DeviceId",
                table: "Alerts",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_ScheduleId",
                table: "Alerts",
                column: "ScheduleId");

            migrationBuilder.CreateIndex(
                name: "UX_Alerts_ActiveIdentity",
                table: "Alerts",
                columns: new[] { "Code", "DeviceId", "ScheduleId" },
                unique: true,
                filter: "\"Active\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_DevicePlanSnapshots_DeviceId_DoorNumber_CapturedAt",
                table: "DevicePlanSnapshots",
                columns: new[] { "DeviceId", "DoorNumber", "CapturedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_HolidayExceptions_ScheduleId_BeginDate_EndDate",
                table: "HolidayExceptions",
                columns: new[] { "ScheduleId", "BeginDate", "EndDate" });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleOccurrences_OccurrenceKey",
                table: "ScheduleOccurrences",
                column: "OccurrenceKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleOccurrences_ScheduleId_DueAt",
                table: "ScheduleOccurrences",
                columns: new[] { "ScheduleId", "DueAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_DeviceId_DoorNumber",
                table: "Schedules",
                columns: new[] { "DeviceId", "DoorNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleSegments_HolidayExceptionId_SortOrder",
                table: "ScheduleSegments",
                columns: new[] { "HolidayExceptionId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleSegments_WeeklyRuleId_SortOrder",
                table: "ScheduleSegments",
                columns: new[] { "WeeklyRuleId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_WeeklyRules_ScheduleId_DayOfWeek",
                table: "WeeklyRules",
                columns: new[] { "ScheduleId", "DayOfWeek" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Alerts");

            migrationBuilder.DropTable(
                name: "DevicePlanSnapshots");

            migrationBuilder.DropTable(
                name: "ScheduleOccurrences");

            migrationBuilder.DropTable(
                name: "ScheduleSegments");

            migrationBuilder.DropTable(
                name: "HolidayExceptions");

            migrationBuilder.DropTable(
                name: "WeeklyRules");

            migrationBuilder.DropTable(
                name: "Schedules");
        }
    }
}
