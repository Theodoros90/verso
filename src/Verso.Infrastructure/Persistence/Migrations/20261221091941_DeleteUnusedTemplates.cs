using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Verso.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ADR 0058: the only way a template is ever deleted, on the pattern of ADR 0057. The API login keeps its DENY DELETE on the templates
    /// tables and gets EXECUTE on this procedure alone (tools/db/least-privilege.sql); ownership chaining lets it delete. It deletes a template
    /// that no workflow version (draft or published) names and that no run or document used, in one locked transaction, together with its
    /// PDF previews (transient rows that refer to its versions). Result: 0 deleted, 1 not found, 2 a workflow names it, 3 a run or document used it.
    /// </summary>
    public partial class DeleteUnusedTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE OR ALTER PROCEDURE [templates].[DeleteUnusedTemplate]
                    @TemplateId uniqueidentifier,
                    @Result int OUTPUT
                AS
                BEGIN
                    SET NOCOUNT ON;
                    SET XACT_ABORT ON;
                    BEGIN TRANSACTION;

                    IF NOT EXISTS (SELECT 1 FROM [templates].[Templates] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = @TemplateId)
                    BEGIN SET @Result = 1; COMMIT TRANSACTION; RETURN; END;

                    -- Workflow definitions name a template by its id (node config "templateId"); drafts and published versions both count.
                    DECLARE @Needle nvarchar(40) = N'%' + CONVERT(nvarchar(36), @TemplateId) + N'%';
                    IF EXISTS (SELECT 1 FROM [workflows].[WorkflowVersions] WHERE [Definition] LIKE @Needle)
                    BEGIN SET @Result = 2; COMMIT TRANSACTION; RETURN; END;

                    -- A run pinned one of its versions (ResolvedTemplateVersions) or a test run's copy of a definition names it, or a document came from one.
                    IF EXISTS (SELECT 1 FROM [documents].[Documents] d JOIN [templates].[TemplateVersions] v ON v.[Id] = d.[TemplateVersionId] WHERE v.[TemplateId] = @TemplateId)
                    OR EXISTS (SELECT 1 FROM [executions].[Executions] WHERE [TestDefinition] LIKE @Needle)
                    OR EXISTS (SELECT 1 FROM [executions].[Executions] e JOIN [templates].[TemplateVersions] v ON v.[TemplateId] = @TemplateId
                               WHERE e.[ResolvedTemplateVersions] LIKE N'%' + CONVERT(nvarchar(36), v.[Id]) + N'%')
                    BEGIN SET @Result = 3; COMMIT TRANSACTION; RETURN; END;

                    DELETE FROM [templates].[PdfPreviews]     WHERE [TemplateId] = @TemplateId;
                    DELETE FROM [templates].[TemplateVersions] WHERE [TemplateId] = @TemplateId;
                    DELETE FROM [templates].[Templates]        WHERE [Id] = @TemplateId;

                    SET @Result = 0;
                    COMMIT TRANSACTION;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS [templates].[DeleteUnusedTemplate];");
        }
    }
}
