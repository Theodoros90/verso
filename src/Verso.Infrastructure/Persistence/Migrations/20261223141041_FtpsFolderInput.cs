using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FtpsFolderInput : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FtpsConnections",
                schema: "connections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_CI_AS"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Host = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    Port = table.Column<int>(type: "int", nullable: false),
                    UserName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Encryption = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CertificateThumbprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    TimeoutSeconds = table.Column<int>(type: "int", nullable: false),
                    AllowReading = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    PasswordProtected = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FtpsConnections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "FtpsConnectionTests",
                schema: "connections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Message = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    PresentedThumbprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CertificateTrusted = table.Column<bool>(type: "bit", nullable: true),
                    EntryCount = table.Column<int>(type: "int", nullable: true),
                    RequestedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FtpsConnectionTests", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "FtpsWatches",
                schema: "ingestion",
                columns: table => new
                {
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkflowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ConnectionKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    LastPollAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LockedUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    FailingSince = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastStarted = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FtpsWatches", x => x.WorkflowId);
                });

            migrationBuilder.CreateIndex(
                name: "UX_FtpsConnections_Key",
                schema: "connections",
                table: "FtpsConnections",
                column: "Key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FtpsConnectionTests_RequestedAt",
                schema: "connections",
                table: "FtpsConnectionTests",
                column: "RequestedAt");

            // ADR 0057's procedure also removes the FTPS folder input's watch row of a deleted workflow.
            migrationBuilder.Sql(DeleteProcedure(withFtps: true));
        }

        /// <summary>The procedure of ADR 0057 (migration DeleteNeverRunWorkflows), with or without the FtpsWatches line.</summary>
        private static string DeleteProcedure(bool withFtps) => $"""
            CREATE OR ALTER PROCEDURE [workflows].[DeleteNeverRunWorkflow]
                @WorkflowId uniqueidentifier,
                @Result int OUTPUT
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;

                DECLARE @IsActive bit;
                SELECT @IsActive = [IsActive] FROM [workflows].[Workflows] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = @WorkflowId;
                IF @IsActive IS NULL BEGIN SET @Result = 1; COMMIT TRANSACTION; RETURN; END;
                IF @IsActive = 1 BEGIN SET @Result = 2; COMMIT TRANSACTION; RETURN; END;

                IF EXISTS (SELECT 1 FROM [executions].[Executions] WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                BEGIN SET @Result = 3; COMMIT TRANSACTION; RETURN; END;

                IF EXISTS (SELECT 1 FROM [ingestion].[FolderFiles]       WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                OR EXISTS (SELECT 1 FROM [ingestion].[Uploads]           WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                OR EXISTS (SELECT 1 FROM [ingestion].[MailAttachments]   WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                OR EXISTS (SELECT 1 FROM [ingestion].[DedupKeys]         WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                OR EXISTS (SELECT 1 FROM [ingestion].[EventWaits]        WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                OR EXISTS (SELECT 1 FROM [ingestion].[SignatureRequests] WITH (UPDLOCK, HOLDLOCK) WHERE [WorkflowId] = @WorkflowId)
                BEGIN SET @Result = 4; COMMIT TRANSACTION; RETURN; END;

                -- Input watcher rows are bookkeeping of the Worker's pollers, not history: they go with the workflow.
                DELETE FROM [ingestion].[FolderWatches]   WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[MailboxWatches]  WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[SftpWatches]     WHERE [WorkflowId] = @WorkflowId;
            {(withFtps ? "    DELETE FROM [ingestion].[FtpsWatches]     WHERE [WorkflowId] = @WorkflowId;\n" : "")}    DELETE FROM [ingestion].[DatabaseWatches] WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[ScheduleWatches] WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [workflows].[WorkflowVersions] WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [workflows].[Workflows]        WHERE [Id] = @WorkflowId;

                SET @Result = 0;
                COMMIT TRANSACTION;
            END
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DeleteProcedure(withFtps: false));

            migrationBuilder.DropTable(
                name: "FtpsConnections",
                schema: "connections");

            migrationBuilder.DropTable(
                name: "FtpsConnectionTests",
                schema: "connections");

            migrationBuilder.DropTable(
                name: "FtpsWatches",
                schema: "ingestion");
        }
    }
}
