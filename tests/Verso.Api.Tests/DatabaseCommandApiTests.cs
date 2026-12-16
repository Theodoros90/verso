using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// Shared database commands (ADR 0052): administrators keep them, Run command steps of any workflow use them through the read-only query service, a published
/// version keeps the command it was published with, and republishing brings the current one. The database is a fake; the real runners have their own tests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DatabaseCommandApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Route = "/api/v1/database-commands";
    private const string ParameterMarker = "PO-CMDMARK-5512";
    private const string Select = "SELECT name, status FROM customers WHERE ref = @ref";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeDatabaseQuery _query = new() { Rows = [FakeDatabaseQuery.Row(("name", "Maria"), ("status", "active"))] };
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static string UniqueKey() => "cmd-" + Guid.NewGuid().ToString("N")[..10];

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private async Task<string> ConnectionAsync(bool procedures = false, string provider = "SqlServer")
    {
        var key = UniqueKey();
        using var response = await _client.PostAsJsonAsync("/api/v1/database-connections", new
        {
            key, provider, name = "Core", server = "db.example", database = "core", userName = "reader", encrypt = true, trustServerCertificate = false,
            timeoutSeconds = 15, allowProcedures = procedures,
        });
        await ReadAsync(response, HttpStatusCode.Created);
        return key;
    }

    private static JsonObject Query(string connection, string text = Select) =>
        new() { ["name"] = "Customer by reference", ["description"] = "", ["connection"] = connection, ["kind"] = "query", ["text"] = text, ["maxRows"] = 3, ["timeoutSeconds"] = 20 };

    private async Task<JsonElement> CreateAsync(JsonObject body, HttpStatusCode expected = HttpStatusCode.Created)
    {
        using var response = await _client.PostAsJsonAsync(Route, body);
        return await ReadAsync(response, expected);
    }

    private async Task<(string Key, JsonObject Body)> CreateQueryAsync()
    {
        var body = Query(await ConnectionAsync());
        body["key"] = UniqueKey();
        await CreateAsync(body);
        return ((string)body["key"]!, body);
    }

    private async Task<JsonElement> UpdateAsync(string key, JsonObject body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await _client.PutAsJsonAsync($"{Route}/{key}", body);
        return await ReadAsync(response, expected);
    }

    private async Task<JsonElement> PostAsync(string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await _client.PostAsync(new Uri($"{Route}/{path}", UriKind.Relative), null);
        return await ReadAsync(response, expected);
    }

    private async Task<JsonElement> GetAsync(string key) =>
        (await _client.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);

    private static JsonObject Step(string command, string parameters = "ref = invoice.poNumber") =>
        new() { ["command"] = command, ["parameters"] = parameters, ["resultName"] = "db" };

    private static JsonNode Data(bool withReference = true)
    {
        var data = ExecutionTestKit.Sample.DeepClone();
        data["invoice"]!.AsObject().Remove("poNumber");
        if (withReference)
        {
            data["invoice"]!["poNumber"] = ParameterMarker;
        }

        return data;
    }

    private async Task<JsonElement> RunAsync(string workflow, JsonNode? data = null)
    {
        var id = await Kit.SubmitNewAsync(workflow, data ?? Data());
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, query: _query);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement CommandStep(JsonElement execution) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "cmd");

    [Fact]
    public async Task Create_takes_the_parameters_from_the_query_and_every_role_reads_it()
    {
        var (key, _) = await CreateQueryAsync();

        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var read = (await viewer.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);

        Assert.Equal(["ref"], read.GetProperty("parameters").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(1, read.GetProperty("revision").GetInt32());
        Assert.True(read.GetProperty("isActive").GetBoolean());
        Assert.Equal(0, read.GetProperty("workflows").GetInt32());
    }

    [Theory]
    [InlineData("UPDATE customers SET status = 'x' WHERE id = @id")]
    [InlineData("SELECT 1; DELETE FROM customers")]
    [InlineData("")]
    public async Task Create_refuses_anything_but_one_select(string sql)
    {
        var body = Query(await ConnectionAsync(), sql);
        body["key"] = UniqueKey();
        var problem = await CreateAsync(body, HttpStatusCode.BadRequest);
        Assert.True(problem.GetProperty("errors").TryGetProperty("text", out _), problem.GetRawText());
    }

    [Fact]
    public async Task Create_refuses_a_procedure_where_procedures_are_off_or_unsupported_and_a_system_procedure()
    {
        JsonObject Procedure(string connection, string name = "dbo.GetCustomer") => new()
        {
            ["key"] = UniqueKey(), ["name"] = "Customer", ["connection"] = connection, ["kind"] = "procedure", ["text"] = name, ["parameters"] = new JsonArray("@ref"),
        };

        var off = await CreateAsync(Procedure(await ConnectionAsync()), HttpStatusCode.BadRequest);
        Assert.Contains("switched off", off.GetProperty("errors").GetProperty("connection")[0].GetString(), StringComparison.Ordinal);
        var unsupported = await CreateAsync(Procedure(await ConnectionAsync(provider: "PostgreSql")), HttpStatusCode.BadRequest);
        Assert.True(unsupported.GetProperty("errors").TryGetProperty("connection", out _));
        var connection = await ConnectionAsync(procedures: true);
        var system = await CreateAsync(Procedure(connection, "sp_executesql"), HttpStatusCode.BadRequest);
        Assert.True(system.GetProperty("errors").TryGetProperty("text", out _));

        var created = await CreateAsync(Procedure(connection));
        Assert.Equal(["ref"], created.GetProperty("parameters").EnumerateArray().Select(p => p.GetString()));
    }

    [Fact]
    public async Task Create_refuses_a_taken_key_and_a_missing_connection()
    {
        var (_, body) = await CreateQueryAsync();
        Assert.Equal("database_command.key_taken", (await CreateAsync(body, HttpStatusCode.Conflict)).GetProperty("code").GetString());

        var unknown = Query("no-such-connection");
        unknown["key"] = "Bad Key";
        var errors = (await CreateAsync(unknown, HttpStatusCode.BadRequest)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("connection", out _));
        Assert.True(errors.TryGetProperty("key", out _));
    }

    [Fact]
    public async Task Update_names_the_revision_it_replaces_and_is_audited_with_both_texts()
    {
        var (key, body) = await CreateQueryAsync();
        body["text"] = "SELECT name FROM customers WHERE ref = @ref";
        body["revision"] = 1;
        Assert.Equal(2, (await UpdateAsync(key, body)).GetProperty("revision").GetInt32());

        // A second save from the form that was opened on revision 1 is refused, and saving the same content again is no new revision.
        Assert.Equal("database_command.changed", (await UpdateAsync(key, body, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        body["revision"] = 2;
        Assert.Equal(2, (await UpdateAsync(key, body)).GetProperty("revision").GetInt32());

        var details = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityType == "DatabaseCommand" && a.EntityId == key && a.Action == "DatabaseCommandChanged").Select(a => a.Details).SingleAsync());
        Assert.Contains("SELECT name, status", details, StringComparison.Ordinal);
        Assert.Contains("SELECT name FROM", details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_reads_through_the_query_service_and_records_no_value_and_no_sql()
    {
        var (key, body) = await CreateQueryAsync();
        var done = await RunAsync(await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key)));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_query.Requests);
        Assert.False(request.Procedure);
        Assert.Equal((string)body["connection"]!, request.ConnectionKey);
        Assert.Equal(Select, request.Sql);
        Assert.Equal(ParameterMarker, request.Parameters["ref"]);
        Assert.Equal(3, request.MaxRows);
        Assert.Equal(TimeSpan.FromSeconds(20), request.Timeout);

        var step = CommandStep(done);
        Assert.Equal("found", step.GetProperty("outputPort").GetString());
        Assert.Equal(key, step.GetProperty("result").GetProperty("command").GetString());
        Assert.Equal(1, step.GetProperty("result").GetProperty("revision").GetInt32());
        Assert.DoesNotContain(ParameterMarker, step.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Maria", step.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", step.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_procedure_command_is_called_by_name()
    {
        var key = UniqueKey();
        await CreateAsync(new JsonObject
        {
            ["key"] = key, ["name"] = "Customer", ["connection"] = await ConnectionAsync(procedures: true), ["kind"] = "procedure", ["text"] = "dbo.GetCustomer", ["parameters"] = new JsonArray("ref"),
        });

        var done = await RunAsync(await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key)));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_query.Requests);
        Assert.True(request.Procedure);
        Assert.Equal("dbo.GetCustomer", request.Sql);
        Assert.Equal("procedure", CommandStep(done).GetProperty("result").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_missing_value_rejects_the_run_without_calling_the_database()
    {
        var (key, _) = await CreateQueryAsync();
        var done = await RunAsync(await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key)), Data(withReference: false));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.command_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal(0, _query.CallCount);
    }

    [Fact]
    public async Task A_run_resumed_after_an_approval_runs_the_command_again()
    {
        var (key, _) = await CreateQueryAsync();
        var workflow = await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key), approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var id = await Kit.SubmitNewAsync(workflow, Data());
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, query: _query);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        var before = _query.CallCount;

        _query.Rows = [];
        using var approver = fixture.Factory.CreateClientAs("dev.operator");
        using var decided = await approver.PostAsJsonAsync($"/api/v1/executions/{id}/approvals/approve", new { decision = "approved", comment = "ok" });
        Assert.True(decided.IsSuccessStatusCode, await decided.Content.ReadAsStringAsync());
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, query: _query);

        Assert.Equal(before + 1, _query.CallCount);
        Assert.Equal("command.restore", (await Kit.GetExecutionAsync(id)).GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task A_published_version_keeps_its_command_until_republished()
    {
        var (key, body) = await CreateQueryAsync();
        var workflow = await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key));
        Assert.Equal(1, (await GetAsync(key)).GetProperty("workflows").GetInt32());

        // A new name is a new revision but changes nothing for the workflow.
        body["name"] = "Customer";
        body["revision"] = 1;
        Assert.Equal(0, (await UpdateAsync(key, body)).GetProperty("outdated").GetInt32());

        body["text"] = "SELECT name FROM customers WHERE ref = @ref";
        body["revision"] = 2;
        Assert.Equal(1, (await UpdateAsync(key, body)).GetProperty("outdated").GetInt32());
        await RunAsync(workflow);
        Assert.Equal(Select, _query.Requests[^1].Sql);

        var republished = Assert.Single((await PostAsync($"{key}/republish")).GetProperty("workflows").EnumerateArray());
        Assert.Equal(2, republished.GetProperty("versionNumber").GetInt32());
        await RunAsync(workflow);
        Assert.Equal("SELECT name FROM customers WHERE ref = @ref", _query.Requests[^1].Sql);
        Assert.Equal(0, (await GetAsync(key)).GetProperty("outdated").GetInt32());

        var versions = await Kit.WithDbAsync(db => db.WorkflowVersions.Where(v => db.Workflows.Any(w => w.Id == v.WorkflowId && w.Key == workflow)).OrderBy(v => v.VersionNumber)
            .Select(v => new { v.Definition, v.ContentHash }).ToListAsync());
        Assert.Equal(versions[0], versions[1]);
    }

    [Fact]
    public async Task Republish_skips_a_workflow_that_does_not_give_a_new_parameter()
    {
        var (key, body) = await CreateQueryAsync();
        var workflow = await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key));
        body["text"] = "SELECT name FROM customers WHERE ref = @ref AND branch = @branch";
        body["revision"] = 1;
        await UpdateAsync(key, body);

        var result = await PostAsync($"{key}/republish");

        Assert.Empty(result.GetProperty("workflows").EnumerateArray());
        Assert.Equal(workflow, Assert.Single(result.GetProperty("skipped").EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal("Succeeded", (await RunAsync(workflow)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_deactivated_command_cannot_be_published_but_published_versions_keep_running()
    {
        var (key, _) = await CreateQueryAsync();
        var workflow = await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key));
        Assert.False((await PostAsync($"{key}/deactivate")).GetProperty("isActive").GetBoolean());

        Assert.Equal("Succeeded", (await RunAsync(workflow)).GetProperty("status").GetString());
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key)));
        Assert.Contains("command.inactive", refused.Message, StringComparison.Ordinal);
        Assert.Equal("database_command.inactive", (await PostAsync($"{key}/republish", HttpStatusCode.Conflict)).GetProperty("code").GetString());

        Assert.True((await PostAsync($"{key}/activate")).GetProperty("isActive").GetBoolean());
        await PostAsync("no-such-command/activate", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_test_run_uses_the_current_command()
    {
        var (key, body) = await CreateQueryAsync();
        var workflow = await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key));
        body["text"] = "SELECT status FROM customers WHERE ref = @ref";
        body["revision"] = 1;
        await UpdateAsync(key, body);

        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflow).Select(w => w.Id).SingleAsync());
        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["data"] = Data() });
        var id = (await ReadAsync(start, HttpStatusCode.Accepted)).GetProperty("executionId").GetGuid();
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, query: _query);

        Assert.Equal("SELECT status FROM customers WHERE ref = @ref", Assert.Single(_query.Requests).Sql);
        Assert.Equal(2, CommandStep(await Kit.GetExecutionAsync(id)).GetProperty("result").GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task Publishing_records_the_command_in_the_audit_without_the_data_path()
    {
        var (key, _) = await CreateQueryAsync();
        var workflow = await Kit.PublishInvoiceWorkflowAsync(commandConfig: Step(key));
        var details = await Kit.WithDbAsync(async db =>
        {
            var id = (await db.Workflows.Where(w => w.Key == workflow).Select(w => w.Id).SingleAsync()).ToString();
            return await db.AuditEntries.Where(a => a.EntityId == id && a.Action == "WorkflowPublished").Select(a => a.Details).SingleAsync();
        });

        var command = Assert.Single(JsonDocument.Parse(details!).RootElement.GetProperty("databaseCommands").EnumerateArray());
        Assert.Equal(key, command.GetProperty("key").GetString());
        Assert.Equal(Select, command.GetProperty("text").GetString());
        Assert.DoesNotContain("poNumber", details, StringComparison.Ordinal);
    }
}
