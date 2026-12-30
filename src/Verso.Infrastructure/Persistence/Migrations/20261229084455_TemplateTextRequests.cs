using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TemplateTextRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowTemplateText",
                schema: "connections",
                table: "AiConnections",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // ADR 0093: off for every cloud connection, whose approval didn't cover it; on for the bank's own servers, as on a new connection.
            migrationBuilder.Sql("UPDATE [connections].[AiConnections] SET [AllowTemplateText] = 1 WHERE [Provider] IN (N'self-hosted', N'ollama', N'vllm', N'custom-rest');");

            migrationBuilder.CreateTable(
                name: "TextRequests",
                schema: "templates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TemplateId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<bool>(type: "bit", nullable: false),
                    ConnectionKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Language = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    Tone = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Length = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Fields = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Message = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Answer = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DurationMs = table.Column<int>(type: "int", nullable: true),
                    RequestedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TextRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TextRequests_RequestedAt",
                schema: "templates",
                table: "TextRequests",
                column: "RequestedAt");

            migrationBuilder.CreateIndex(
                name: "IX_TextRequests_RequestedBy_Status",
                schema: "templates",
                table: "TextRequests",
                columns: new[] { "RequestedBy", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TextRequests",
                schema: "templates");

            migrationBuilder.DropColumn(
                name: "AllowTemplateText",
                schema: "connections",
                table: "AiConnections");
        }
    }
}
