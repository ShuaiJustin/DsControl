using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DsControl.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHolidayExceptionName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "HolidayExceptions",
                type: "TEXT",
                maxLength: 128,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Name",
                table: "HolidayExceptions");
        }
    }
}
