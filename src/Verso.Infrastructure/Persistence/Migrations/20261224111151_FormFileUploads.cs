using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FormFileUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                schema: "ingestion",
                table: "Uploads",
                type: "varchar(16)",
                unicode: false,
                maxLength: 16,
                nullable: false,
                defaultValue: "Run");

            migrationBuilder.AddColumn<int>(
                name: "Position",
                schema: "ingestion",
                table: "Uploads",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FormRequests",
                schema: "ingestion",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkflowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    TokenHash = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    Carried = table.Column<string>(type: "nvarchar(max)", maxLength: 4096, nullable: false),
                    SourceExecutionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SourceNodeId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SourceIteration = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FormRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Uploads_FormFiles",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "ExecutionId", "Position" },
                filter: "[Kind] = 'FormFile'");

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "Sha256" },
                unique: true,
                filter: "[Kind] = 'Run'");

            migrationBuilder.CreateIndex(
                name: "IX_FormRequests_Open",
                schema: "ingestion",
                table: "FormRequests",
                column: "ExpiresAt",
                filter: "[Status] = 'Open'");

            migrationBuilder.CreateIndex(
                name: "IX_FormRequests_Used",
                schema: "ingestion",
                table: "FormRequests",
                columns: new[] { "WorkflowId", "UsedAt" },
                filter: "[UsedAt] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_FormRequests_Source",
                schema: "ingestion",
                table: "FormRequests",
                columns: new[] { "SourceExecutionId", "SourceNodeId", "SourceIteration" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_FormRequests_TokenHash",
                schema: "ingestion",
                table: "FormRequests",
                column: "TokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FormRequests",
                schema: "ingestion");

            migrationBuilder.DropIndex(
                name: "IX_Uploads_FormFiles",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "Position",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "Sha256" },
                unique: true);
        }
    }
}
