using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class S3Connections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "S3Connections",
                schema: "connections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_CI_AS"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    AccessKeyId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Region = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Buckets = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    TimeoutSeconds = table.Column<int>(type: "int", nullable: false),
                    AllowReading = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    SecretProtected = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3Connections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "S3ConnectionTests",
                schema: "connections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Message = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    BucketResults = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RequestedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3ConnectionTests", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "S3Items",
                schema: "ingestion",
                columns: table => new
                {
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NodeId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ItemKey = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    Version = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3Items", x => new { x.WorkflowId, x.NodeId, x.ItemKey });
                });

            migrationBuilder.CreateTable(
                name: "S3Watches",
                schema: "ingestion",
                columns: table => new
                {
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NodeId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    WorkflowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ConnectionKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SourceKey = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: true),
                    LastPollAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LockedUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    NotBefore = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    FailingSince = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastStarted = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3Watches", x => new { x.WorkflowId, x.NodeId });
                });

            migrationBuilder.CreateIndex(
                name: "UX_S3Connections_Key",
                schema: "connections",
                table: "S3Connections",
                column: "Key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_S3ConnectionTests_RequestedAt",
                schema: "connections",
                table: "S3ConnectionTests",
                column: "RequestedAt");

            migrationBuilder.Sql(DeleteProcedure(withS3: true));
        }

        /// <summary>ADR 0057's delete procedure, now also removing an Amazon S3 input's poll state and remembered files (ADR 0099).</summary>
        private static string DeleteProcedure(bool withS3) => $"""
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
                DELETE FROM [ingestion].[ErpWatches]      WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[SharePointItems]   WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[SharePointWatches] WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[AzureBlobItems]   WHERE [WorkflowId] = @WorkflowId;
                DELETE FROM [ingestion].[AzureBlobWatches] WHERE [WorkflowId] = @WorkflowId;
            {(withS3 ? "    DELETE FROM [ingestion].[S3Items]   WHERE [WorkflowId] = @WorkflowId;\n    DELETE FROM [ingestion].[S3Watches] WHERE [WorkflowId] = @WorkflowId;\n" : "")}    DELETE FROM [ingestion].[DatabaseWatches] WHERE [WorkflowId] = @WorkflowId;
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
            migrationBuilder.Sql(DeleteProcedure(withS3: false));

            migrationBuilder.DropTable(
                name: "S3Connections",
                schema: "connections");

            migrationBuilder.DropTable(
                name: "S3ConnectionTests",
                schema: "connections");

            migrationBuilder.DropTable(
                name: "S3Items",
                schema: "ingestion");

            migrationBuilder.DropTable(
                name: "S3Watches",
                schema: "ingestion");
        }
    }
}
