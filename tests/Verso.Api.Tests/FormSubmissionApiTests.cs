using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Verso.Api.Tests;

/// <summary>
/// The Form submission step (ADR 0043): the workflow list carries the form of active workflows that start with one, and a run checks the submitted
/// data against the form (Rejected data.form_invalid when it doesn't answer it), never echoing a value.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class FormSubmissionApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Field(string label, string path, string type, bool required, string options = "") =>
        new() { ["label"] = label, ["path"] = path, ["type"] = type, ["options"] = options, ["required"] = required };

    private Task<string> PublishFormAsync() => Kit.PublishInvoiceWorkflowAsync(trigger: new JsonObject
    {
        ["id"] = "trigger", ["type"] = "form-submission", ["title"] = "Form submission", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["name"] = "Invoice request",
            ["access"] = "staff",
            ["fields"] = new JsonArray(
                Field("Invoice number", "invoice.number", "text", required: true),
                Field("Invoice date", "invoice.date", "date", required: true),
                Field("Gross", "totals.gross", "number", required: true),
                Field("Currency", "invoice.currency", "choice", required: true, options: "EUR, USD"),
                Field("Urgent", "urgent", "yes-no", required: false)),
        },
    });

    private async Task<Dictionary<string, JsonElement>> FormsAsync(bool inactive)
    {
        var forms = new Dictionary<string, JsonElement>();
        for (var page = 1; ; page++)
        {
            using var response = await _client.GetAsync(new Uri($"/api/v1/workflows?page={page}&pageSize=100{(inactive ? "&inactive=true" : "")}", UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await ExecutionTestKit.ReadAsync(response);
            foreach (var item in body.GetProperty("items").EnumerateArray())
            {
                forms[item.GetProperty("key").GetString()!] = item.GetProperty("forms").Clone();
            }

            if (page * 100 >= body.GetProperty("total").GetInt32())
            {
                return forms;
            }
        }
    }

    [Fact]
    public async Task The_list_carries_the_form_of_an_active_form_workflow_and_nothing_for_the_others()
    {
        var form = await PublishFormAsync();
        var api = await Kit.PublishInvoiceWorkflowAsync();
        var deactivated = await PublishFormAsync();
        var deactivatedId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == deactivated).Select(w => w.Id).SingleAsync());
        using (var off = await _client.PostAsync(new Uri($"/api/v1/workflows/{deactivatedId}/deactivate", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        }

        var forms = await FormsAsync(inactive: false);
        var inactiveForms = await FormsAsync(inactive: true);

        var offered = Assert.Single(forms[form].EnumerateArray());
        Assert.Equal("Invoice request", offered.GetProperty("name").GetString());
        Assert.Equal("trigger", offered.GetProperty("start").GetString());
        var fields = offered.GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal(["invoice.number", "invoice.date", "totals.gross", "invoice.currency", "urgent"], fields.Select(f => f.GetProperty("path").GetString()));
        Assert.Equal(["EUR", "USD"], fields[3].GetProperty("options").EnumerateArray().Select(o => o.GetString()));
        Assert.True(fields[0].GetProperty("required").GetBoolean());
        Assert.Equal("yes-no", fields[4].GetProperty("type").GetString());
        Assert.Empty(forms[api].EnumerateArray());
        Assert.Empty(inactiveForms[deactivated].EnumerateArray()); // a deactivated workflow takes no runs
    }

    [Fact]
    public async Task Data_that_answers_the_form_runs_on()
    {
        var key = await PublishFormAsync();
        var data = ExecutionTestKit.Sample;
        data["urgent"] = true;

        var id = await Kit.SubmitNewAsync(key, data);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var first = done.GetProperty("steps")[0];
        Assert.Equal("out", first.GetProperty("outputPort").GetString());
        Assert.Equal(5, first.GetProperty("result").GetProperty("fields").GetInt32());
    }

    [Fact]
    public async Task Data_that_does_not_answer_the_form_is_rejected_naming_the_fields_never_the_values()
    {
        var key = await PublishFormAsync();
        var data = ExecutionTestKit.Sample;
        data["invoice"]!.AsObject().Remove("number");
        data["invoice"]!["currency"] = "GBP-SECRET";
        data["totals"]!["gross"] = "lots";

        var id = await Kit.SubmitNewAsync(key, data);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.form_invalid", done.GetProperty("failureCode").GetString());
        var first = done.GetProperty("steps")[0];
        Assert.Equal("failed", first.GetProperty("outputPort").GetString());
        var issues = first.GetProperty("result").GetProperty("issues").EnumerateArray().ToList();
        Assert.Equal(
            [("form.answer_missing", "invoice.number"), ("form.answer_invalid", "totals.gross"), ("form.answer_invalid", "invoice.currency")],
            issues.Select(i => (i.GetProperty("code").GetString(), i.GetProperty("field").GetString())));
        Assert.DoesNotContain("GBP-SECRET", first.GetProperty("result").GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("lots", first.GetProperty("result").GetRawText(), StringComparison.Ordinal);
    }
}
