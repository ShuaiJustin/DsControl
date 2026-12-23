using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DsControl.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PersistDeviceCapabilitySnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CommandsJson",
                table: "Devices",
                type: "TEXT",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DeviceSchedules",
                table: "Devices",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IdentityDoorCount",
                table: "Devices",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteDoorControl",
                table: "Devices",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CommandsJson",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "DeviceSchedules",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "IdentityDoorCount",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "RemoteDoorControl",
                table: "Devices");
        }
    }
}
