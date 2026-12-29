using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AiConnectionChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowChecks",
                schema: "connections",
                table: "AiConnections",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // ADR 0091: off for every cloud connection, whose approval didn't cover whole records; on for the bank's own servers, as on a new connection.
            migrationBuilder.Sql("UPDATE [connections].[AiConnections] SET [AllowChecks] = 1 WHERE [Provider] IN (N'self-hosted', N'ollama', N'vllm', N'custom-rest');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowChecks",
                schema: "connections",
                table: "AiConnections");
        }
    }
}
