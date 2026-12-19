using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScriptLibraryFiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Files",
                schema: "workflows",
                table: "ScriptLibrary",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "[]");

            // ADR 0054: the single text of ADR 0051 becomes one file, "Shared functions" (the name ScriptLibraryFreezer.LegacyFileName gives versions
            // frozen before), with the same revision, so no workflow becomes outdated. The Script column is kept as it was (nothing dropped).
            migrationBuilder.Sql("""
                UPDATE [workflows].[ScriptLibrary]
                SET [Files] = (SELECT N'Shared functions' AS [name], [Script] AS [script] FOR JSON PATH)
                WHERE LEN([Script]) > 0;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Files",
                schema: "workflows",
                table: "ScriptLibrary");
        }
    }
}
