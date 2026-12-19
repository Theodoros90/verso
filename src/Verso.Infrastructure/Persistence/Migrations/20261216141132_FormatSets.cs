using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FormatSets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_FormatSettings_Singleton",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.AddColumn<string>(
                name: "FormatKey",
                schema: "workflows",
                table: "Workflows",
                type: "varchar(48)",
                unicode: false,
                maxLength: 48,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FormatKey",
                schema: "templates",
                table: "Templates",
                type: "varchar(48)",
                unicode: false,
                maxLength: 48,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                schema: "templates",
                table: "FormatSettings",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDefault",
                schema: "templates",
                table: "FormatSettings",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Key",
                schema: "templates",
                table: "FormatSettings",
                type: "varchar(48)",
                unicode: false,
                maxLength: 48,
                nullable: false,
                defaultValue: "default");

            migrationBuilder.AddColumn<string>(
                name: "Name",
                schema: "templates",
                table: "FormatSettings",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "Default");

            migrationBuilder.CreateIndex(
                name: "UX_FormatSettings_Default",
                schema: "templates",
                table: "FormatSettings",
                column: "IsDefault",
                unique: true,
                filter: "[IsDefault] = 1");

            migrationBuilder.CreateIndex(
                name: "UX_FormatSettings_Key",
                schema: "templates",
                table: "FormatSettings",
                column: "Key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_FormatSettings_Default",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.DropIndex(
                name: "UX_FormatSettings_Key",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.DropColumn(
                name: "FormatKey",
                schema: "workflows",
                table: "Workflows");

            migrationBuilder.DropColumn(
                name: "FormatKey",
                schema: "templates",
                table: "Templates");

            migrationBuilder.DropColumn(
                name: "IsActive",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.DropColumn(
                name: "IsDefault",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.DropColumn(
                name: "Key",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.DropColumn(
                name: "Name",
                schema: "templates",
                table: "FormatSettings");

            migrationBuilder.AddCheckConstraint(
                name: "CK_FormatSettings_Singleton",
                schema: "templates",
                table: "FormatSettings",
                sql: "[Id] = 1");
        }
    }
}
