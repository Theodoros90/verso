using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AiConnectionPrompts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowPrompts",
                schema: "connections",
                table: "AiConnections",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // ADR 0089: off for every cloud connection, also those that already allow workflows; on for the bank's own servers, as on a new connection.
            migrationBuilder.Sql("UPDATE [connections].[AiConnections] SET [AllowPrompts] = 1 WHERE [Provider] IN (N'self-hosted', N'ollama', N'vllm', N'custom-rest');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowPrompts",
                schema: "connections",
                table: "AiConnections");
        }
    }
}
