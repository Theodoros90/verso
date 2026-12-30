using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Verso.Api.Tests;

/// <summary>The workflow list tells the Run button which workflows start with a Manual trigger and what to ask (no other workflow, nothing inactive).</summary>
[Collection(ApiTestGroup.Name)]
public sealed class ManualRunApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private Task<string> PublishManualAsync() => Kit.PublishInvoiceWorkflowAsync(trigger: new JsonObject
    {
        ["id"] = "trigger", ["type"] = "manual-trigger", ["title"] = "Manual trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject { ["ask"] = "Invoice number", ["field"] = "invoice.reference" },
    });

    private async Task<Dictionary<string, JsonElement>> ManualRunsAsync(bool inactive)
    {
        var runs = new Dictionary<string, JsonElement>();
        for (var page = 1; ; page++)
        {
            using var response = await _client.GetAsync(new Uri($"/api/v1/workflows?page={page}&pageSize=100{(inactive ? "&inactive=true" : "")}", UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await ExecutionTestKit.ReadAsync(response);
            foreach (var item in body.GetProperty("items").EnumerateArray())
            {
                runs[item.GetProperty("key").GetString()!] = item.GetProperty("manualRuns").Clone();
            }

            if (page * 100 >= body.GetProperty("total").GetInt32())
            {
                return runs;
            }
        }
    }

    [Fact]
    public async Task The_list_says_what_a_manual_workflow_asks_for_and_nothing_for_the_others()
    {
        var manual = await PublishManualAsync();
        var api = await Kit.PublishInvoiceWorkflowAsync();
        var deactivated = await PublishManualAsync();
        var deactivatedId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == deactivated).Select(w => w.Id).SingleAsync());
        using (var off = await _client.PostAsync(new Uri($"/api/v1/workflows/{deactivatedId}/deactivate", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        }

        var runs = await ManualRunsAsync(inactive: false);
        var inactiveRuns = await ManualRunsAsync(inactive: true);

        var run = Assert.Single(runs[manual].EnumerateArray());
        Assert.Equal("Invoice number", run.GetProperty("ask").GetString());
        Assert.Equal("invoice.reference", run.GetProperty("field").GetString());
        Assert.Equal("trigger", run.GetProperty("start").GetString());
        Assert.Empty(runs[api].EnumerateArray());
        Assert.Empty(inactiveRuns[deactivated].EnumerateArray()); // a deactivated workflow can't be run
    }
}
