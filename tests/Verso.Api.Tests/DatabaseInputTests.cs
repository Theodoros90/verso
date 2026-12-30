using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Connections;
using Verso.Application.Ingestion;
using Verso.Domain.Executions;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Database query input (ADR 0025): the Worker's scheduled poll against a fake query service, the runs it starts (one per new row), the rows it
/// skips, failures and the schedule. Synthetic rows only; no database is queried. Each test uses its own connection key, so the fake's requests
/// for that key belong to the test's own workflow (the shared test database holds other tests' workflows too).
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DatabaseInputTests : IDisposable
{
    private readonly MigratedDatabaseFixture _fixture;
    private readonly HttpClient _client;
    private readonly ExecutionTestKit _kit;
    private readonly RecordingExecutionJobs _jobs = new();

    public DatabaseInputTests(MigratedDatabaseFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Factory.CreateClient();
        _kit = new ExecutionTestKit(fixture.Factory, _client);
    }

    public void Dispose() => _client.Dispose();

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    private static string UniqueConnection() => $"db-{Guid.NewGuid():N}"[..20];

    private static JsonObject Trigger(string connection, string cron = "* * * * *", string sql = "SELECT id, name FROM customers WHERE status = 'NEW'", string keyColumn = "id") => new()
    {
        ["id"] = "trigger", ["type"] = "database-query", ["title"] = "Database query", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["connection"] = connection, ["sql"] = sql, ["keyColumn"] = keyColumn, ["cron"] = cron, ["tz"] = "UTC", ["maxRows"] = 50, ["timeoutSeconds"] = 20,
        },
    };

    private async Task<DatabasePassResult> PollAsync(FakeDatabaseQuery query, TimeSpan? offset = null)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var polling = new DatabasePolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), query, new DatabaseInputOptions(), _jobs, new ShiftedClock(offset ?? TimeSpan.Zero), NullLoggerFactory.Instance);
        return await polling.RunOnceAsync(CancellationToken.None);
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        _kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<List<string>> AuditAsync(string action, string workflowKey) =>
        _kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(workflowKey)).Select(a => a.Details ?? "").ToListAsync());

    private static int Calls(FakeDatabaseQuery query, string connection) => query.Requests.Count(r => r.ConnectionKey == connection);

    [Fact]
    public async Task A_due_poll_starts_one_run_per_row_with_the_row_as_data_and_no_values_in_audit()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var query = new FakeDatabaseQuery
        {
            Rows = [FakeDatabaseQuery.Row(("id", 1001), ("name", "Synthetic Customer A")), FakeDatabaseQuery.Row(("id", 1002), ("name", "Synthetic Customer B"))],
        };

        await PollAsync(query);                          // first sight: schedules the first poll, queries nothing
        Assert.Equal(0, Calls(query, connection));
        await PollAsync(query, TimeSpan.FromMinutes(2)); // due

        var request = Assert.Single(query.Requests, r => r.ConnectionKey == connection);
        Assert.Equal("SELECT id, name FROM customers WHERE status = 'NEW'", request.Sql);
        Assert.Empty(request.Parameters);
        Assert.Equal(50, request.MaxRows);
        Assert.Equal(TimeSpan.FromSeconds(20), request.Timeout);

        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(DatabaseInputUser.ActorId, r.SubmittedBy));
        Assert.Equal(
            new[] { DatabaseInputKeys.RunKey(connection, "id", "1001"), DatabaseInputKeys.RunKey(connection, "id", "1002") }.Order(),
            runs.Select(r => r.IdempotencyKey).Order());
        var first = runs.Single(r => r.IdempotencyKey == DatabaseInputKeys.RunKey(connection, "id", "1001"));
        using var input = JsonDocument.Parse(first.InputPayload);
        Assert.Equal(1001, input.RootElement.GetProperty("row").GetProperty("id").GetInt32());
        Assert.Equal("Synthetic Customer A", input.RootElement.GetProperty("row").GetProperty("name").GetString());

        var received = Assert.Single(await AuditAsync(DatabasePolling.Actions.DatabaseRowsReceived, workflowKey));
        Assert.Contains("\"runs\":2", received, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic Customer", received, StringComparison.Ordinal);
        Assert.DoesNotContain("1001", received, StringComparison.Ordinal);
        Assert.Equal(2, _jobs.Enqueued.Count(id => runs.Any(r => r.Id == id))); // queued like any submitted run
    }

    [Fact]
    public async Task A_row_whose_key_already_started_a_run_never_starts_another()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("id", "C-1"), ("name", "First"))] };

        await PollAsync(query);
        await PollAsync(query, TimeSpan.FromMinutes(2));
        // The next poll returns the same row (its values changed meanwhile), a new one, and the new one twice.
        query.Rows = [FakeDatabaseQuery.Row(("id", "C-1"), ("name", "First, renamed")), FakeDatabaseQuery.Row(("id", "C-2"), ("name", "Second")), FakeDatabaseQuery.Row(("id", "C-2"), ("name", "Second"))];
        await PollAsync(query, TimeSpan.FromMinutes(4));

        Assert.Equal(2, Calls(query, connection));
        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.Equal(DatabaseInputKeys.RunKey(connection, "id", "C-2"), runs[1].IdempotencyKey);
        Assert.Contains("\"First\"", runs[0].InputPayload, StringComparison.Ordinal); // the first run keeps the values it started with
    }

    /// <summary>ADR 0095: two queries of one workflow poll on their own; the same key value in both is a row of each.</summary>
    [Fact]
    public async Task Two_database_inputs_each_start_a_run_for_the_same_key_and_never_again()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishWithInputsAsync(
            ExecutionTestKit.As(Trigger(connection, sql: "SELECT id, name FROM customers"), "customers"),
            ExecutionTestKit.As(Trigger(connection, sql: "SELECT id, name FROM suppliers"), "suppliers"));
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("id", 5), ("name", "Synthetic"))] };

        await PollAsync(query);
        await PollAsync(query, TimeSpan.FromMinutes(2));
        await PollAsync(query, TimeSpan.FromMinutes(4)); // the same rows again: nothing new for either step

        Assert.Equal(4, Calls(query, connection));
        var starts = await _kit.StartsAsync(workflowKey, "database-query");
        Assert.Equal(["customers", "suppliers"], starts.Select(s => s.NodeId));
        var plain = DatabaseInputKeys.RunKey(connection, "id", "5");
        Assert.Contains(starts, s => s.Key == plain);
        Assert.All(starts, s => Assert.StartsWith(plain, s.Key, StringComparison.Ordinal));
        Assert.Equal(2, starts.Select(s => s.Key).Distinct().Count());
    }

    [Fact]
    public async Task Rows_without_a_usable_key_are_skipped_and_audited_by_count_and_reason_only()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var query = new FakeDatabaseQuery
        {
            Columns = ["id", "name"],
            Rows = [FakeDatabaseQuery.Row(("id", null), ("name", "No key")), FakeDatabaseQuery.Row(("id", 1.5d), ("name", "Float key")), FakeDatabaseQuery.Row(("id", 7), ("name", "Good"))],
        };

        await PollAsync(query);
        var result = await PollAsync(query, TimeSpan.FromMinutes(2));

        Assert.True(result.Skipped >= 2);
        Assert.Single(await RunsAsync(workflowKey));
        var skipped = Assert.Single(await AuditAsync(DatabasePolling.Actions.DatabaseRowsSkipped, workflowKey));
        Assert.Contains("\"rows\":2", skipped, StringComparison.Ordinal);
        Assert.Contains("row.key_unusable", skipped, StringComparison.Ordinal);
        Assert.DoesNotContain("No key", skipped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_poll_that_is_not_due_queries_nothing()
    {
        var connection = UniqueConnection();
        await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, cron: "0 0 1 1 *")); // once a year
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("id", 1))] };

        await PollAsync(query);
        await PollAsync(query, TimeSpan.FromMinutes(2));

        Assert.Equal(0, Calls(query, connection));
    }

    [Fact]
    public async Task A_time_missed_while_no_Worker_ran_is_skipped_not_caught_up()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("id", 1))] };

        await PollAsync(query);
        await PollAsync(query, TimeSpan.FromMinutes(30)); // the due time is long past: rescheduled, not run
        Assert.Equal(0, Calls(query, connection));
        Assert.Empty(await RunsAsync(workflowKey));

        await PollAsync(query, TimeSpan.FromMinutes(32)); // the next scheduled time runs as usual
        Assert.Equal(1, Calls(query, connection));
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task A_failing_query_fails_the_poll_and_is_audited_once_per_outage()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var query = new FakeDatabaseQuery { Failure = DatabaseQueryResult.Failure("db.unreachable", true), Rows = [FakeDatabaseQuery.Row(("id", 1))] };

        await PollAsync(query);
        await PollAsync(query, TimeSpan.FromMinutes(2));
        await PollAsync(query, TimeSpan.FromMinutes(4));

        Assert.Equal(2, Calls(query, connection));
        Assert.Empty(await RunsAsync(workflowKey));
        var watch = await _kit.WithDbAsync(db => db.DatabaseWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));
        Assert.Equal("db.unreachable", watch.LastCode);
        Assert.NotNull(watch.FailingSince);
        Assert.Single(await AuditAsync(DatabasePolling.Actions.DatabasePollFailed, workflowKey));

        // It recovers on its own: the outage ends at the next successful poll.
        query.Failure = null;
        await PollAsync(query, TimeSpan.FromMinutes(6));
        Assert.Single(await RunsAsync(workflowKey));
        watch = await _kit.WithDbAsync(db => db.DatabaseWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));
        Assert.Null(watch.LastCode);
        Assert.Null(watch.FailingSince);
    }

    [Fact]
    public async Task A_key_column_the_query_does_not_return_fails_the_poll()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, keyColumn: "customer_id"));
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("id", 1))] };

        await PollAsync(query);
        await PollAsync(query, TimeSpan.FromMinutes(2));

        Assert.Empty(await RunsAsync(workflowKey));
        var watch = await _kit.WithDbAsync(db => db.DatabaseWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));
        Assert.Equal("dbinput.key_column_missing", watch.LastCode);
    }

    [Fact]
    public async Task A_deactivated_workflow_is_not_polled()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("id", 1))] };
        await PollAsync(query);
        var workflowId = await _kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());
        using (var deactivate = await _client.PostAsync(new Uri($"/api/v1/workflows/{workflowId}/deactivate", UriKind.Relative), null))
        {
            Assert.True(deactivate.IsSuccessStatusCode, $"deactivate: {deactivate.StatusCode}");
        }

        await PollAsync(query, TimeSpan.FromMinutes(2));

        Assert.Equal(0, Calls(query, connection));
        Assert.Empty(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task Publishing_audits_what_the_Worker_will_read_and_when()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, cron: "*/15 7-18 * * 1-5"));

        var published = Assert.Single(await _kit.WithDbAsync(db => db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == "WorkflowPublished" && a.Details!.Contains(connection)).Select(a => a.Details!).ToListAsync()));
        using var details = JsonDocument.Parse(published);
        var poll = Assert.Single(details.RootElement.GetProperty("databasePolls").EnumerateArray());
        Assert.Equal(connection, poll.GetProperty("connection").GetString());
        Assert.Equal("SELECT id, name FROM customers WHERE status = 'NEW'", poll.GetProperty("sql").GetString());
        Assert.Equal("id", poll.GetProperty("keyColumn").GetString());
        Assert.Equal("*/15 7-18 * * 1-5", poll.GetProperty("cron").GetString());
        Assert.Equal("UTC", poll.GetProperty("tz").GetString());
        Assert.NotNull(workflowKey);
    }
}
