using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Verso.Application.Forms;
using Verso.Domain.Ingestion;

namespace Verso.Api.Tests;

/// <summary>
/// Form files on staff forms (ADR 0070) and customer forms through personal one-use links (ADR 0071): the form-files endpoint stages a file the
/// form's run takes, a Create form link step makes a link, and the public endpoints show the form and start one run per link.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class CustomerFormApiTests(MigratedDatabaseFixture fixture) : IDisposable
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

    private static JsonObject Position(int x, int y) => new() { ["x"] = x, ["y"] = y };

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << >> endobj\ntrailer << >>\n%%EOF\n");

    /// <summary>Form (access, fields) â†’ an If / else on <paramref name="checkField"/> being filled in.</summary>
    private static JsonObject FormDefinition(string access, JsonArray fields, string checkField = "name") => new()
    {
        ["nodes"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "form", ["type"] = "form-submission", ["title"] = "Form", ["position"] = Position(0, 80),
                ["config"] = new JsonObject { ["name"] = "Details", ["access"] = access, ["fields"] = fields },
            },
            new JsonObject
            {
                ["id"] = "end", ["type"] = "if-else", ["title"] = "Answered?", ["position"] = Position(260, 80),
                ["config"] = JsonNode.Parse($$"""{ "conditions": [ { "join": "and", "field": "{{checkField}}", "op": "is-not-empty", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
            }),
        ["edges"] = new JsonArray(JsonNode.Parse("""{ "id": "e1", "source": "form", "sourcePort": "out", "target": "end", "targetPort": "in" }""")),
    };

    private static JsonArray CustomerFields() => new(
        JsonNode.Parse("""{ "label": "Name", "path": "name", "type": "text", "required": true }"""),
        JsonNode.Parse("""{ "label": "Contact by", "path": "contact", "type": "choice", "options": "Email, Phone", "required": true }"""));

    // ----- ADR 0070: form files -----

    private async Task<HttpResponseMessage> UploadFormFileAsync(string key, string field, byte[] content, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        return await _client.PostAsync(new Uri($"/api/v1/workflows/{key}/form-files?field={field}", UriKind.Relative), form);
    }

    [Fact]
    public async Task A_form_file_is_staged_first_and_taken_into_the_run_its_form_sent()
    {
        var key = await Kit.PublishDefinitionAsync(FormDefinition("staff", new JsonArray(
            JsonNode.Parse("""{ "label": "Name", "path": "name", "type": "text", "required": true }"""),
            JsonNode.Parse("""{ "label": "ID scan", "path": "idScan", "type": "file", "required": true, "accept": "PDF", "maxSize": "1mb" }"""))));

        using var uploaded = await UploadFormFileAsync(key, "idScan", Pdf, "passport.pdf");
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var file = await ExecutionTestKit.ReadAsync(uploaded);
        Assert.Equal("passport.pdf", file.GetProperty("fileName").GetString());

        var id = await Kit.SubmitNewAsync(key, new JsonObject { ["name"] = "Ann", ["idScan"] = JsonNode.Parse(file.GetRawText()) });
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, done.GetProperty("steps")[0].GetProperty("result").GetProperty("files").GetInt32());
        var row = await Kit.WithDbAsync(db => db.Uploads.SingleAsync(u => u.Id == file.GetProperty("id").GetGuid()));
        Assert.Equal((UploadKind.FormFile, UploadStatus.Taken, id, 1), (row.Kind, row.Status, row.ExecutionId!.Value, row.Position!.Value));
        Assert.Null(row.Content);
    }

    [Fact]
    public async Task A_form_file_of_a_type_the_field_does_not_take_is_refused_and_a_field_that_is_not_a_file_has_no_endpoint()
    {
        var key = await Kit.PublishDefinitionAsync(FormDefinition("staff", new JsonArray(
            JsonNode.Parse("""{ "label": "Name", "path": "name", "type": "text" }"""),
            JsonNode.Parse("""{ "label": "ID scan", "path": "idScan", "type": "file", "accept": "PDF" }"""))));

        using var wrongType = await UploadFormFileAsync(key, "idScan", Encoding.ASCII.GetBytes("hello"), "note.txt");
        using var notAFile = await UploadFormFileAsync(key, "name", Pdf, "a.pdf");

        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, notAFile.StatusCode);
    }

    [Fact]
    public async Task A_file_answer_that_names_no_form_file_of_this_workflow_takes_failed()
    {
        var key = await Kit.PublishDefinitionAsync(FormDefinition("staff", new JsonArray(
            JsonNode.Parse("""{ "label": "Name", "path": "name", "type": "text" }"""),
            JsonNode.Parse("""{ "label": "ID scan", "path": "idScan", "type": "file" }"""))));

        var id = await Kit.SubmitNewAsync(key, new JsonObject { ["name"] = "Ann", ["idScan"] = new JsonObject { ["id"] = Guid.NewGuid().ToString() } });
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.form_invalid", done.GetProperty("failureCode").GetString());
    }

    // ----- ADR 0071: customer forms -----

    private WebApplicationFactory<Program> Public(bool enabled = true) => fixture.Factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("PublicForms:Enabled", enabled ? "true" : "false");
        b.UseSetting("PublicForms:ProofOfWorkBits", "8");
        b.UseSetting("PublicForms:PerAddressPerMinute", "600");
    });

    private FormLinkSettings LinkSettings() => new(
        fixture.Factory.Services.GetRequiredService<IFormLinkKeys>(),
        Options.Create(new PublicFormOptions { BaseUrl = "https://forms.bank.example" }));

    /// <summary>A workflow whose Create form link step makes a link to <paramref name="targetKey"/>'s customer form; returns the link's token.</summary>
    private async Task<(string Token, Guid SourceRun)> CreateLinkAsync(string targetKey)
    {
        var source = await Kit.PublishDefinitionAsync(new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "API", ["position"] = Position(0, 80), ["config"] = new JsonObject { ["path"] = "/hooks/ask", ["auth"] = "none" } },
                new JsonObject
                {
                    ["id"] = "link", ["type"] = "request-form", ["title"] = "Ask the customer", ["position"] = Position(260, 80),
                    ["config"] = new JsonObject { ["workflow"] = targetKey, ["expiresDays"] = 7, ["carry"] = "customerId = customer.id", ["resultName"] = "formLink" },
                },
                new JsonObject
                {
                    ["id"] = "end", ["type"] = "if-else", ["title"] = "Made?", ["position"] = Position(520, 80),
                    ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "formLink.url", "op": "is-not-empty", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
                }),
            ["edges"] = new JsonArray(
                JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "link", "targetPort": "in" }"""),
                JsonNode.Parse("""{ "id": "e2", "source": "link", "sourcePort": "created", "target": "end", "targetPort": "in" }""")),
        });
        var run = await Kit.SubmitNewAsync(source, JsonNode.Parse("""{ "customer": { "id": "C-0042" } }""")!);
        await Kit.RunEngineAsync(run, _printer, _store, _jobs, formLinks: LinkSettings());
        var done = await Kit.GetExecutionAsync(run);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());

        var requestId = done.GetProperty("steps")[1].GetProperty("result").GetProperty("requestId").GetGuid();
        return (fixture.Factory.Services.GetRequiredService<IFormLinkKeys>().Token(requestId), run);
    }

    private static string Solve(string challenge, int bits)
    {
        for (var i = 0; ; i++)
        {
            var nonce = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (FormLinks.Solves(challenge, nonce, bits))
            {
                return nonce;
            }
        }
    }

    private static async Task<HttpResponseMessage> SendAnswersAsync(HttpClient client, string token, JsonObject answers, string? challenge = null, string? website = null)
    {
        if (challenge is null)
        {
            using var form = await client.GetAsync(new Uri($"/api/v1/public/forms/{token}", UriKind.Relative));
            challenge = (await ExecutionTestKit.ReadAsync(form)).GetProperty("challenge").GetString()!;
        }

        return await client.PostAsJsonAsync(new Uri($"/api/v1/public/forms/{token}", UriKind.Relative),
            new { answers, challenge, nonce = Solve(challenge, 8), website });
    }

    [Fact]
    public async Task A_customer_opens_the_link_without_signing_in_answers_once_and_the_run_gets_the_carried_values()
    {
        var target = await Kit.PublishDefinitionAsync(FormDefinition("portal-customers", CustomerFields()));
        var (token, _) = await CreateLinkAsync(target);
        using var factory = Public();
        using var anonymous = factory.CreateClientAs(null);

        using var form = await anonymous.GetAsync(new Uri($"/api/v1/public/forms/{token}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);
        Assert.Equal("no-store", form.Headers.CacheControl!.ToString());
        var body = await ExecutionTestKit.ReadAsync(form);
        Assert.Equal("Details", body.GetProperty("name").GetString());
        Assert.DoesNotContain("C-0042", body.GetRawText(), StringComparison.Ordinal); // carried values are never shown

        using var sent = await SendAnswersAsync(anonymous, token, new JsonObject { ["name"] = "Ann", ["contact"] = "Email" }, body.GetProperty("challenge").GetString());
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        var link = await Kit.WithDbAsync(db => db.FormRequests.SingleAsync(r => r.TokenHash == FormLinks.Hash(token)));
        Assert.Equal(FormRequestStatus.Used, link.Status);
        Assert.Equal("{}", link.Carried);
        var run = await Kit.WithDbAsync(db => db.Executions.SingleAsync(e => e.Id == link.ExecutionId));
        Assert.Equal(PublicFormUser.ActorId, run.SubmittedBy);
        using var input = JsonDocument.Parse(run.InputPayload);
        Assert.Equal("C-0042", input.RootElement.GetProperty("formRequest").GetProperty("customerId").GetString());
        Assert.Equal("Ann", input.RootElement.GetProperty("name").GetString());

        using var again = await anonymous.GetAsync(new Uri($"/api/v1/public/forms/{token}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode); // one use
    }

    [Fact]
    public async Task Answers_that_do_not_answer_the_form_are_refused_and_the_link_stays_usable()
    {
        var target = await Kit.PublishDefinitionAsync(FormDefinition("portal-customers", CustomerFields()));
        var (token, _) = await CreateLinkAsync(target);
        using var factory = Public();
        using var anonymous = factory.CreateClientAs(null);

        using var sent = await SendAnswersAsync(anonymous, token, new JsonObject { ["name"] = "Ann", ["contact"] = "Fax-SECRET" });

        Assert.Equal(HttpStatusCode.BadRequest, sent.StatusCode);
        var problem = await sent.Content.ReadAsStringAsync();
        Assert.Contains("answers.contact", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("Fax-SECRET", problem, StringComparison.Ordinal);
        Assert.Equal(FormRequestStatus.Open, await Kit.WithDbAsync(db => db.FormRequests.Where(r => r.TokenHash == FormLinks.Hash(token)).Select(r => r.Status).SingleAsync()));
    }

    [Fact]
    public async Task An_unsolved_challenge_is_refused_and_a_filled_honeypot_does_nothing()
    {
        var target = await Kit.PublishDefinitionAsync(FormDefinition("portal-customers", CustomerFields()));
        var (token, _) = await CreateLinkAsync(target);
        using var factory = Public();
        using var anonymous = factory.CreateClientAs(null);
        var answers = new JsonObject { ["name"] = "Ann", ["contact"] = "Email" };

        using var forged = await anonymous.PostAsJsonAsync(new Uri($"/api/v1/public/forms/{token}", UriKind.Relative),
            new { answers, challenge = "1.00.forged", nonce = "1" });
        using var bot = await SendAnswersAsync(anonymous, token, answers, website: "https://spam.example");

        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Contains("form.challenge_failed", await forged.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Accepted, bot.StatusCode);
        Assert.Equal(FormRequestStatus.Open, await Kit.WithDbAsync(db => db.FormRequests.Where(r => r.TokenHash == FormLinks.Hash(token)).Select(r => r.Status).SingleAsync()));
    }

    [Fact]
    public async Task Every_unusable_link_answers_the_same_404_and_nothing_answers_while_switched_off()
    {
        var target = await Kit.PublishDefinitionAsync(FormDefinition("portal-customers", CustomerFields()));
        var (token, _) = await CreateLinkAsync(target);
        using var on = Public();
        using var off = Public(enabled: false);
        using var anonymous = on.CreateClientAs(null);
        using var offClient = off.CreateClientAs(null);
        var unknown = FormLinks.Base64Url(RandomNumberGenerator.GetBytes(32));

        using var notFound = await anonymous.GetAsync(new Uri($"/api/v1/public/forms/{unknown}", UriKind.Relative));
        using var malformed = await anonymous.GetAsync(new Uri("/api/v1/public/forms/abc", UriKind.Relative));
        using var switchedOff = await offClient.GetAsync(new Uri($"/api/v1/public/forms/{token}", UriKind.Relative));

        foreach (var response in new[] { notFound, malformed, switchedOff })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("form.link_invalid", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_link_to_a_staff_form_fails_the_run_that_asks_for_it()
    {
        var staffForm = await Kit.PublishDefinitionAsync(FormDefinition("staff", CustomerFields()));
        var source = await Kit.PublishDefinitionAsync(new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "API", ["position"] = Position(0, 80), ["config"] = new JsonObject { ["path"] = "/hooks/ask", ["auth"] = "none" } },
                new JsonObject
                {
                    ["id"] = "link", ["type"] = "request-form", ["title"] = "Ask", ["position"] = Position(260, 80),
                    ["config"] = new JsonObject { ["workflow"] = staffForm, ["resultName"] = "formLink" },
                },
                new JsonObject
                {
                    ["id"] = "end", ["type"] = "if-else", ["title"] = "Made?", ["position"] = Position(520, 80),
                    ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "formLink.url", "op": "is-not-empty", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
                }),
            ["edges"] = new JsonArray(
                JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "link", "targetPort": "in" }"""),
                JsonNode.Parse("""{ "id": "e2", "source": "link", "sourcePort": "created", "target": "end", "targetPort": "in" }""")),
        });

        var run = await Kit.SubmitNewAsync(source, new JsonObject());
        await Kit.RunEngineAsync(run, _printer, _store, _jobs, formLinks: LinkSettings());

        var done = await Kit.GetExecutionAsync(run);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("form_link.target_invalid", done.GetProperty("failureCode").GetString());
    }
}
