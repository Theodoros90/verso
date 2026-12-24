using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ZipInput : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ZipNumber",
                schema: "ingestion",
                table: "Uploads",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ZipSha256",
                schema: "ingestion",
                table: "Uploads",
                type: "char(64)",
                unicode: false,
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_ZipEntries",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "ZipSha256", "ZipNumber" },
                unique: true,
                filter: "[Kind] = 'ZipEntry'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Uploads_ZipEntries",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "ZipNumber",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "ZipSha256",
                schema: "ingestion",
                table: "Uploads");
        }
    }
}
