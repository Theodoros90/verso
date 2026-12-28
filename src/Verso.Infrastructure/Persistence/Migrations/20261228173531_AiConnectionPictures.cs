using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AiConnectionPictures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowPictures",
                schema: "connections",
                table: "AiConnections",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // ADR 0090: off for every cloud connection, whose approval covered text only; on for the bank's own servers, as on a new connection.
            migrationBuilder.Sql("UPDATE [connections].[AiConnections] SET [AllowPictures] = 1 WHERE [Provider] IN (N'self-hosted', N'ollama', N'vllm', N'custom-rest');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowPictures",
                schema: "connections",
                table: "AiConnections");
        }
    }
}
