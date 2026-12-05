using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DedupKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DedupKeys",
                schema: "ingestion",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyPath = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    KeyHash = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    BatchExecutionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NodeId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Iteration = table.Column<int>(type: "int", nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DedupKeys", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DedupKeys_Execution",
                schema: "ingestion",
                table: "DedupKeys",
                column: "ExecutionId");

            migrationBuilder.CreateIndex(
                name: "IX_DedupKeys_Expires",
                schema: "ingestion",
                table: "DedupKeys",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "UX_DedupKeys_Key",
                schema: "ingestion",
                table: "DedupKeys",
                columns: new[] { "WorkflowId", "KeyPath", "KeyHash", "BatchExecutionId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DedupKeys",
                schema: "ingestion");
        }
    }
}
