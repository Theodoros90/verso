using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ADR 0096: the ERP connector's poll state, the reading switch and certificate id of API connections, and room for a private key as their secret
    /// (the column only gets wider).
    /// </summary>
    public partial class ErpConnector : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "SecretProtected",
                schema: "connections",
                table: "ApiConnections",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(4000)",
                oldMaxLength: 4000,
                oldNullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AllowReading",
                schema: "connections",
                table: "ApiConnections",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CertificateId",
                schema: "connections",
                table: "ApiConnections",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "ErpWatches",
                schema: "ingestion",
                columns: table => new
                {
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NodeId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    WorkflowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ConnectionKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Schedule = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    NextDueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastPollAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LockedUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    FailingSince = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastStarted = table.Column<int>(type: "int", nullable: false),
                    LastTruncated = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ErpWatches", x => new { x.WorkflowId, x.NodeId });
                });

            migrationBuilder.Sql(DeleteProcedure(withErp: true));
        }

        /// <summary>ADR 0057's delete procedure, now also removing the ERP connector's poll state (ADR 0096).</summary>
        private static string DeleteProcedure(bool withErp) => $"""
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
                DELETE FROM [ingestion].[FtpsWatches]     WHERE [WorkflowId] = @WorkflowId;
            {(withErp ? "    DELETE FROM [ingestion].[ErpWatches]      WHERE [WorkflowId] = @WorkflowId;\n" : "")}    DELETE FROM [ingestion].[DatabaseWatches] WHERE [WorkflowId] = @WorkflowId;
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
            migrationBuilder.Sql(DeleteProcedure(withErp: false));

            migrationBuilder.DropTable(
                name: "ErpWatches",
                schema: "ingestion");

            migrationBuilder.DropColumn(
                name: "AllowReading",
                schema: "connections",
                table: "ApiConnections");

            migrationBuilder.DropColumn(
                name: "CertificateId",
                schema: "connections",
                table: "ApiConnections");

            migrationBuilder.AlterColumn<string>(
                name: "SecretProtected",
                schema: "connections",
                table: "ApiConnections",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);
        }
    }
}
