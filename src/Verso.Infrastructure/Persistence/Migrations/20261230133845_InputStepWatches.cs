using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ADR 0095: a workflow may have several inputs of one kind, so each poll state belongs to one input step and the same file may be uploaded once per
    /// File upload step. The rows that exist get the step they were for: until now a workflow had at most one of each kind.
    /// </summary>
    public partial class InputStepWatches : Migration
    {
        private static readonly (string Table, string NodeType)[] Watches =
        [
            ("SftpWatches", "sftp-folder"), ("FtpsWatches", "ftps-folder"), ("MailboxWatches", "email-inbox"), ("DatabaseWatches", "database-query"), ("ScheduleWatches", "scheduled-trigger"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropIndex(
                name: "UX_Uploads_ZipEntries",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropPrimaryKey(
                name: "PK_SftpWatches",
                schema: "ingestion",
                table: "SftpWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_ScheduleWatches",
                schema: "ingestion",
                table: "ScheduleWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_MailboxWatches",
                schema: "ingestion",
                table: "MailboxWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_FtpsWatches",
                schema: "ingestion",
                table: "FtpsWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_FolderWatches",
                schema: "ingestion",
                table: "FolderWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_DatabaseWatches",
                schema: "ingestion",
                table: "DatabaseWatches");

            migrationBuilder.AddColumn<string>(
                name: "StartNodeId",
                schema: "ingestion",
                table: "Uploads",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                schema: "ingestion",
                table: "SftpWatches",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                schema: "ingestion",
                table: "ScheduleWatches",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                schema: "ingestion",
                table: "MailboxWatches",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                schema: "ingestion",
                table: "FtpsWatches",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                schema: "ingestion",
                table: "DatabaseWatches",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            // The step of that type in the workflow's latest published version. A row that finds none keeps '' and is never read again.
            foreach (var (table, nodeType) in Watches)
            {
                migrationBuilder.Sql($"""
                    EXEC(N'UPDATE w SET [NodeId] = n.[Id]
                    FROM [ingestion].[{table}] w
                    CROSS APPLY (SELECT TOP 1 v.[Definition] FROM [workflows].[WorkflowVersions] v
                        WHERE v.[WorkflowId] = w.[WorkflowId] AND v.[Status] = ''Published'' ORDER BY v.[VersionNumber] DESC) d
                    CROSS APPLY (SELECT TOP 1 j.[Id] FROM OPENJSON(d.[Definition], ''$.nodes'')
                        WITH ([Id] nvarchar(64) ''$.id'', [Type] nvarchar(64) ''$.type'') j WHERE j.[Type] = ''{nodeType}'' AND j.[Id] IS NOT NULL) n;')
                    """);
            }

            // An upload's step is the input step its run started at.
            migrationBuilder.Sql("""
                EXEC(N'UPDATE u SET [StartNodeId] = s.[NodeId]
                FROM [ingestion].[Uploads] u
                JOIN [executions].[ExecutionSteps] s ON s.[ExecutionId] = u.[ExecutionId] AND s.[NodeType] = ''file-upload''
                WHERE u.[Kind] IN (''Run'', ''ZipEntry'');')
                """);

            migrationBuilder.AddPrimaryKey(
                name: "PK_SftpWatches",
                schema: "ingestion",
                table: "SftpWatches",
                columns: new[] { "WorkflowId", "NodeId" });

            migrationBuilder.AddPrimaryKey(
                name: "PK_ScheduleWatches",
                schema: "ingestion",
                table: "ScheduleWatches",
                columns: new[] { "WorkflowId", "NodeId" });

            migrationBuilder.AddPrimaryKey(
                name: "PK_MailboxWatches",
                schema: "ingestion",
                table: "MailboxWatches",
                columns: new[] { "WorkflowId", "NodeId" });

            migrationBuilder.AddPrimaryKey(
                name: "PK_FtpsWatches",
                schema: "ingestion",
                table: "FtpsWatches",
                columns: new[] { "WorkflowId", "NodeId" });

            migrationBuilder.AddPrimaryKey(
                name: "PK_FolderWatches",
                schema: "ingestion",
                table: "FolderWatches",
                columns: new[] { "WorkflowId", "NodeId" });

            migrationBuilder.AddPrimaryKey(
                name: "PK_DatabaseWatches",
                schema: "ingestion",
                table: "DatabaseWatches",
                columns: new[] { "WorkflowId", "NodeId" });

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "StartNodeId", "Sha256" },
                unique: true,
                filter: "[Kind] = 'Run'");

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_ZipEntries",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "StartNodeId", "ZipSha256", "ZipNumber" },
                unique: true,
                filter: "[Kind] = 'ZipEntry'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropIndex(
                name: "UX_Uploads_ZipEntries",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropPrimaryKey(
                name: "PK_SftpWatches",
                schema: "ingestion",
                table: "SftpWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_ScheduleWatches",
                schema: "ingestion",
                table: "ScheduleWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_MailboxWatches",
                schema: "ingestion",
                table: "MailboxWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_FtpsWatches",
                schema: "ingestion",
                table: "FtpsWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_FolderWatches",
                schema: "ingestion",
                table: "FolderWatches");

            migrationBuilder.DropPrimaryKey(
                name: "PK_DatabaseWatches",
                schema: "ingestion",
                table: "DatabaseWatches");

            // One row per workflow again: the extra rows hold only poll state, which the Worker builds anew. (Two uploads of one file to two steps are
            // records, not state: they make this migration stop at the unique index instead of being removed.)
            foreach (var table in Watches.Select(w => w.Table).Append("FolderWatches"))
            {
                migrationBuilder.Sql($"""
                    EXEC(N'WITH r AS (SELECT ROW_NUMBER() OVER (PARTITION BY [WorkflowId] ORDER BY [NodeId] DESC) AS n FROM [ingestion].[{table}]) DELETE FROM r WHERE n > 1;')
                    """);
            }

            migrationBuilder.DropColumn(
                name: "StartNodeId",
                schema: "ingestion",
                table: "Uploads");

            migrationBuilder.DropColumn(
                name: "NodeId",
                schema: "ingestion",
                table: "SftpWatches");

            migrationBuilder.DropColumn(
                name: "NodeId",
                schema: "ingestion",
                table: "ScheduleWatches");

            migrationBuilder.DropColumn(
                name: "NodeId",
                schema: "ingestion",
                table: "MailboxWatches");

            migrationBuilder.DropColumn(
                name: "NodeId",
                schema: "ingestion",
                table: "FtpsWatches");

            migrationBuilder.DropColumn(
                name: "NodeId",
                schema: "ingestion",
                table: "DatabaseWatches");

            migrationBuilder.AddPrimaryKey(
                name: "PK_SftpWatches",
                schema: "ingestion",
                table: "SftpWatches",
                column: "WorkflowId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_ScheduleWatches",
                schema: "ingestion",
                table: "ScheduleWatches",
                column: "WorkflowId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_MailboxWatches",
                schema: "ingestion",
                table: "MailboxWatches",
                column: "WorkflowId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_FtpsWatches",
                schema: "ingestion",
                table: "FtpsWatches",
                column: "WorkflowId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_FolderWatches",
                schema: "ingestion",
                table: "FolderWatches",
                column: "WorkflowId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_DatabaseWatches",
                schema: "ingestion",
                table: "DatabaseWatches",
                column: "WorkflowId");

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_WorkflowHash",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "Sha256" },
                unique: true,
                filter: "[Kind] = 'Run'");

            migrationBuilder.CreateIndex(
                name: "UX_Uploads_ZipEntries",
                schema: "ingestion",
                table: "Uploads",
                columns: new[] { "WorkflowId", "ZipSha256", "ZipNumber" },
                unique: true,
                filter: "[Kind] = 'ZipEntry'");
        }
    }
}
