using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DsControl.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnforceSingleEnabledDevice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE "Devices"
                SET "Enabled" = 0
                WHERE "Enabled" = 1
                  AND "Id" <> (
                      SELECT "Id"
                      FROM "Devices"
                      WHERE "Enabled" = 1
                      ORDER BY
                          ("LastConnectedAt" IS NULL) ASC,
                          julianday("LastConnectedAt") DESC,
                          "Id" ASC
                      LIMIT 1
                  );
                """);

            migrationBuilder.CreateIndex(
                name: "UX_Devices_SingleEnabled",
                table: "Devices",
                column: "Enabled",
                unique: true,
                filter: "\"Enabled\" = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Devices_SingleEnabled",
                table: "Devices");
        }
    }
}
