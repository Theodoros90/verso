using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ADR 0057: the only way a workflow is ever deleted. The API login keeps its DENY DELETE on the workflows schema and gets
    /// EXECUTE on this procedure alone (tools/db/least-privilege.sql); ownership chaining lets the procedure delete. It checks and
    /// deletes in one transaction: a deactivated workflow with no execution (test runs included) and no input record. Result:
    /// 0 deleted, 1 not found, 2 still active, 3 has runs, 4 has input records.
    /// </summary>
    public partial class DeleteNeverRunWorkflows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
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
                    DELETE FROM [ingestion].[DatabaseWatches] WHERE [WorkflowId] = @WorkflowId;
                    DELETE FROM [ingestion].[ScheduleWatches] WHERE [WorkflowId] = @WorkflowId;
                    DELETE FROM [workflows].[WorkflowVersions] WHERE [WorkflowId] = @WorkflowId;
                    DELETE FROM [workflows].[Workflows]        WHERE [Id] = @WorkflowId;

                    SET @Result = 0;
                    COMMIT TRANSACTION;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS [workflows].[DeleteNeverRunWorkflow];");
        }
    }
}
