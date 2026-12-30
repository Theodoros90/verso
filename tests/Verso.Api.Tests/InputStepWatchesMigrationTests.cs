using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Verso.Domain.Ingestion;
using Verso.Domain.Workflows;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The migration of ADR 0095 on a database that already has poll state: a row kept per workflow gets the id of its input step, so a schedule or a
/// partner's folder goes on where it was. In its own throwaway database.
/// </summary>
public sealed class InputStepWatchesMigrationTests : IAsyncLifetime
{
    private const string Before = "20261229084455_TemplateTextRequests";
    private readonly TestDatabase _database = new("InputSteps");

    public Task InitializeAsync() => _database.MigrateAsync();

    public Task DisposeAsync() => _database.DropAsync();

    private VersoDbContext Db() => new(new DbContextOptionsBuilder<VersoDbContext>().UseSqlServer(_database.ConnectionString).Options);

    [Fact]
    public async Task Existing_poll_state_gets_the_step_it_was_for()
    {
        var now = DateTimeOffset.UtcNow;
        const string definition = """
            { "nodes": [ { "id": "nightly", "type": "scheduled-trigger" }, { "id": "partner", "type": "sftp-folder" }, { "id": "rows", "type": "database-query" },
                         { "id": "mail", "type": "email-inbox" }, { "id": "ftps", "type": "ftps-folder" } ], "edges": [] }
            """;
        var workflow = Workflow.Create("migrated", "Migrated", null, definition, "tests", now);
        workflow.Publish(new string('a', 64), "tests", now);
        var unpublished = Guid.NewGuid();
        await using (var db = Db())
        {
            db.Workflows.Add(workflow);
            db.ScheduleWatches.AddRange(
                ScheduleWatch.Start(workflow.Id, "nightly", "migrated", "0 1 * * * | UTC", now), ScheduleWatch.Start(workflow.Id, "extra", "migrated", "0 2 * * * | UTC", now),
                ScheduleWatch.Start(unpublished, "gone", "unpublished", "0 1 * * * | UTC", now));
            db.SftpWatches.Add(SftpWatch.Start(workflow.Id, "partner", "migrated", "bank"));
            db.FtpsWatches.Add(FtpsWatch.Start(workflow.Id, "ftps", "migrated", "bank"));
            db.MailboxWatches.Add(MailboxWatch.Start(workflow.Id, "mail", "migrated", "bank"));
            db.DatabaseWatches.Add(DatabaseWatch.Start(workflow.Id, "rows", "migrated", "bank", "0 1 * * * | UTC", now));
            await db.SaveChangesAsync();

            await db.GetService<IMigrator>().MigrateAsync(Before); // one row per workflow again, without its step: what an installation has today
            await db.GetService<IMigrator>().MigrateAsync();
        }

        await using var after = Db();
        Assert.Equal("nightly", (await after.ScheduleWatches.SingleAsync(w => w.WorkflowId == workflow.Id)).NodeId);
        Assert.Equal("", (await after.ScheduleWatches.SingleAsync(w => w.WorkflowId == unpublished)).NodeId); // no such step: kept, never read
        Assert.Equal("partner", (await after.SftpWatches.SingleAsync()).NodeId);
        Assert.Equal("ftps", (await after.FtpsWatches.SingleAsync()).NodeId);
        Assert.Equal("mail", (await after.MailboxWatches.SingleAsync()).NodeId);
        Assert.Equal("rows", (await after.DatabaseWatches.SingleAsync()).NodeId);
    }
}
