using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Domain.Connections;
using Verso.Infrastructure.Connections;
using Verso.Infrastructure.Security;
using Verso.Rendering;

namespace Verso.Api.Tests;

/// <summary>
/// The Extract fields service and its HTTP sender (ADR 0027): one POST of a chat-completions request to the API connection's base + /chat/completions, the
/// connection's authentication, the answer's message content read as the JSON object, Verso's own codes for every failure, the connection checks before the
/// secret is decrypted, and the document text read from staged files. All HTTP is faked with a message handler: no test touches the network.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class AiExtractServiceTests(MigratedDatabaseFixture fixture)
{
    private const string Host = "ai.model-host.example";
    private const string BaseUrl = $"https://{Host}/v1";
    private const string Secret = "model-s3cret-marker";
    private static readonly AesGcmSecretProtector Protector = new(AesGcmSecretProtector.GenerateKey());
    private static readonly IReadOnlyList<ExtractField> Fields = [new("invoiceNumber", "text", true), new("total", "number", false)];

    private sealed class StubPdf(PdfText result) : IPdfTextReader
    {
        public PdfText Read(byte[] pdf, int maxPages) => result;
    }

    private static string Completion(string content, string finish = "stop") =>
        JsonSerializer.Serialize(new { id = "chatcmpl-1", choices = new[] { new { index = 0, finish_reason = finish, message = new { role = "assistant", content } } } });

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private async Task<string> CreateConnectionAsync(string authType = "Bearer", string? secret = Secret, bool active = true)
    {
        var key = $"model-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var connection = ApiConnection.Create(key, "Model " + key, BaseUrl, "/models", authType, "", "", "", 30, "tests", now);
        if (secret is not null)
        {
            connection.SetSecret(Protector.Protect(secret, ApiConnectionContexts.For(key)), "tests", now);
        }

        if (!active)
        {
            connection.Deactivate("tests", now);
        }

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.ApiConnections.Add(connection);
        await db.SaveChangesAsync(CancellationToken.None);
        return key;
    }

    private static AiExtractService Service(IServiceScope scope, HttpMessageHandler handler, ApiConnectionOptions? options = null, IPdfTextReader? pdf = null) =>
        new(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new HttpAiChatSender(() => handler), pdf ?? new StubPdf(new PdfText("pdf text", 1, null)), options ?? new ApiConnectionOptions());

    private async Task<(AiExtractResult Result, ApiFetchTests.FakeHandler Handler)> RunAsync(
        string key, Func<HttpResponseMessage> respond, ApiConnectionOptions? options = null, string text = "Invoice number: INV-1001. Total 12.50")
    {
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(respond()));
        using var scope = fixture.Factory.Services.CreateScope();
        var result = await Service(scope, handler, options).RunAsync(new AiExtractRequest(key, "qwen2.5:7b-instruct", Fields, text, TimeSpan.FromSeconds(20)), CancellationToken.None);
        return (result, handler);
    }

    [Fact]
    public async Task Posts_one_chat_completion_with_the_schema_and_returns_the_answer_object()
    {
        var key = await CreateConnectionAsync();

        var (result, handler) = await RunAsync(key, () => Json(Completion("""{ "invoiceNumber": "INV-1001", "total": 12.5 }""")));

        Assert.True(result.Ok, result.Code);
        Assert.Equal("INV-1001", result.Answer!.Value.GetProperty("invoiceNumber").GetString());
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/chat/completions", Assert.Single(handler.Uris));
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal(Secret, request.Headers.Authorization.Parameter);

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = body.RootElement;
        Assert.Equal("qwen2.5:7b-instruct", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetInt32());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.TryGetProperty("tools", out _)); // the model can call nothing
        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(["system", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.DoesNotContain("INV-1001", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal); // the document never goes in the instructions
        Assert.Contains("<document>\nInvoice number: INV-1001. Total 12.50\n</document>", messages[1].GetProperty("content").GetString(), StringComparison.Ordinal);
        var schema = root.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["invoiceNumber", "total"], schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["number", "null"], schema.GetProperty("properties").GetProperty("total").GetProperty("type").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Classify_posts_an_enum_schema_of_the_categories_through_the_same_connection()
    {
        var key = await CreateConnectionAsync();
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(Json(Completion("""{ "category": "statement" }"""))));
        using var scope = fixture.Factory.Services.CreateScope();
        var categories = ClassifyDocumentStep.ParseCategories("invoice: a supplier invoice\nstatement").Items;

        var result = await Service(scope, handler).ClassifyAsync(new AiClassifyRequest(key, "qwen2.5:1.5b", categories, "Account statement, November", TimeSpan.FromSeconds(20)), CancellationToken.None);

        Assert.True(result.Ok, result.Code);
        Assert.Equal("statement", ClassifyDocumentStep.Read(categories, result.Answer!.Value));
        Assert.Equal($"{BaseUrl}/chat/completions", Assert.Single(handler.Uris));
        Assert.Equal(Secret, Assert.Single(handler.Requests).Headers.Authorization!.Parameter);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var schema = body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
        Assert.Equal(["invoice", "statement", "unsure"], schema.GetProperty("properties").GetProperty("category").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));

        var one = await Service(scope, handler).ClassifyAsync(new AiClassifyRequest(key, "m", categories.Take(1).ToList(), "x", TimeSpan.FromSeconds(5)), CancellationToken.None);
        Assert.Equal("api.bad_request", one.Code); // fewer than two categories: nothing sent
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Draft_posts_the_instructions_and_facts_through_the_same_connection()
    {
        var key = await CreateConnectionAsync();
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(Json(Completion("""{ "text": "Dear customer, your invoice is attached." }"""))));
        using var scope = fixture.Factory.Services.CreateScope();
        var facts = new[] { new DraftFact("customer", "Kestrel Logistics Ltd") };

        var result = await Service(scope, handler).DraftAsync(new AiDraftRequest(key, "qwen2.5:1.5b", "A short cover note.", facts, 60, TimeSpan.FromSeconds(20)), CancellationToken.None);

        Assert.True(result.Ok, result.Code);
        Assert.Equal("Dear customer, your invoice is attached.", DraftTextStep.Read(result.Answer!.Value, 60).Text);
        Assert.Equal($"{BaseUrl}/chat/completions", Assert.Single(handler.Uris));
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Contains("<facts>\ncustomer: Kestrel Logistics Ltd\n</facts>", body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString(), StringComparison.Ordinal);

        var noInstructions = await Service(scope, handler).DraftAsync(new AiDraftRequest(key, "m", "  ", facts, 60, TimeSpan.FromSeconds(5)), CancellationToken.None);
        Assert.Equal("api.bad_request", noInstructions.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_code_fenced_answer_is_read_and_prose_or_a_cut_answer_is_refused()
    {
        var key = await CreateConnectionAsync();

        var (fenced, _) = await RunAsync(key, () => Json(Completion("```json\n{ \"invoiceNumber\": \"INV-1001\" }\n```")));
        Assert.True(fenced.Ok, fenced.Code);

        var (prose, _) = await RunAsync(key, () => Json(Completion("The invoice number is INV-1001.")));
        Assert.Equal("ai.bad_answer", prose.Code);
        Assert.False(prose.Retryable);

        var (cut, _) = await RunAsync(key, () => Json(Completion("{ \"invoiceNumber\": \"INV", finish: "length")));
        Assert.Equal("ai.answer_truncated", cut.Code);

        var (noChoices, _) = await RunAsync(key, () => Json("""{ "choices": [] }"""));
        Assert.Equal("ai.bad_answer", noChoices.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "ai.endpoint_not_found", false)]
    [InlineData(HttpStatusCode.InternalServerError, "api.server_error", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "api.rate_limited", true)]
    [InlineData(HttpStatusCode.Unauthorized, "api.unauthorized", false)]
    [InlineData(HttpStatusCode.BadRequest, "api.client_error", false)]
    public async Task Http_failures_get_verso_codes_and_retry_rules(HttpStatusCode status, string code, bool retryable)
    {
        var key = await CreateConnectionAsync();

        var (result, _) = await RunAsync(key, () => Json("{ \"error\": \"server text " + Secret + "\" }", status));

        Assert.Equal(code, result.Code);
        Assert.Equal(retryable, result.Retryable);
        Assert.DoesNotContain("server text", result.Message, StringComparison.Ordinal); // Verso's words, never the server's
    }

    [Fact]
    public async Task An_inactive_connection_or_a_host_not_allowed_sends_nothing()
    {
        var inactive = await CreateConnectionAsync(active: false);
        var (unavailable, handler1) = await RunAsync(inactive, () => Json(Completion("{}")));
        Assert.Equal("api.connection_unavailable", unavailable.Code);
        Assert.Empty(handler1.Requests);

        var key = await CreateConnectionAsync();
        var (notAllowed, handler2) = await RunAsync(key, () => Json(Completion("{}")), new ApiConnectionOptions { AllowedHosts = ["other.example"] });
        Assert.Equal("api.host_not_allowed", notAllowed.Code);
        Assert.Empty(handler2.Requests);
    }

    [Fact]
    public async Task A_bad_model_name_or_an_oversized_text_is_a_bad_request_before_anything_is_sent()
    {
        var key = await CreateConnectionAsync();
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(Json(Completion("{}"))));
        using var scope = fixture.Factory.Services.CreateScope();
        var service = Service(scope, handler);

        var badModel = await service.RunAsync(new AiExtractRequest(key, "model name with spaces", Fields, "text", TimeSpan.FromSeconds(5)), CancellationToken.None);
        var tooLong = await service.RunAsync(new AiExtractRequest(key, "m", Fields, new string('a', ExtractFieldsStep.MaxDocumentChars + 1), TimeSpan.FromSeconds(5)), CancellationToken.None);

        Assert.Equal("api.bad_request", badModel.Code);
        Assert.Equal("api.bad_request", tooLong.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void ReadText_reads_text_files_strictly_and_reports_why_others_have_no_text()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));

        var service = Service(scope, handler);
        var bom = service.ReadText([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Total 12.50")], ".txt");
        Assert.Equal("Total 12.50", bom.Text);
        Assert.Null(bom.Problem);
        Assert.Equal("extract.unreadable", service.ReadText([0xC3, 0x28], ".csv").Problem); // invalid UTF-8
        Assert.Equal("extract.unsupported_type", service.ReadText([0x89, 0x50, 0x4E, 0x47], ".png").Problem);
        Assert.Equal("extract.no_text", service.ReadText(Encoding.UTF8.GetBytes("   \n "), ".txt").Problem);

        var longText = service.ReadText(Encoding.UTF8.GetBytes(new string('x', ExtractFieldsStep.MaxDocumentChars + 10)), ".txt");
        Assert.True(longText.Truncated);
        Assert.Equal(ExtractFieldsStep.MaxDocumentChars, longText.Text!.Length);
        Assert.Equal(ExtractFieldsStep.MaxDocumentChars + 10, longText.Characters);

        Assert.Equal("extract.no_text", Service(scope, handler, pdf: new StubPdf(new PdfText(null, 2, PdfText.NoText))).ReadText([1], ".pdf").Problem);
        Assert.Equal("extract.unreadable", Service(scope, handler, pdf: new StubPdf(new PdfText(null, 0, PdfText.Unreadable))).ReadText([1], ".pdf").Problem);
        var pdf = Service(scope, handler, pdf: new StubPdf(new PdfText("Page one", 3, null))).ReadText([1], ".pdf");
        Assert.Equal(("Page one", 3), (pdf.Text, pdf.Pages));
    }

    [Fact]
    public void ReadText_puts_a_pdfs_form_field_values_before_its_page_text_so_the_check_accepts_them()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));
        var read = new PdfText("Account opening form", 1, null)
        {
            FormFields = [new PdfFormField("customerName", "Maria Georgiou"), new PdfFormField("agreesToTerms", "Yes")],
        };

        var document = Service(scope, handler, pdf: new StubPdf(read)).ReadText([1], ".pdf");

        Assert.Null(document.Problem);
        Assert.Equal("Form fields:\ncustomerName: Maria Georgiou\nagreesToTerms: Yes\n\nAccount opening form", document.Text);

        // Verso's own check (ADR 0027) reads the same text the model got: a value typed into the form counts as in the document.
        using var answer = JsonDocument.Parse("""{ "name": "Maria Georgiou" }""");
        var (values, issues) = ExtractFieldsStep.Check([new ExtractField("name", ExtractFieldsStep.Text, true)], answer.RootElement, document.Text!);
        Assert.Empty(issues);
        Assert.Equal("Maria Georgiou", values["name"]!.GetValue<string>());

        // Form fields only (no page text): the block alone.
        var formOnly = Service(scope, handler, pdf: new StubPdf(new PdfText(null, 1, null) { FormFields = [new PdfFormField("total", "1250.50")] })).ReadText([1], ".pdf");
        Assert.Equal("Form fields:\ntotal: 1250.50", formOnly.Text);
    }

    [Fact]
    public async Task With_a_dev_model_the_request_goes_to_the_local_server_without_any_connection()
    {
        var (model, _) = AiExtractDevModel.Create("http://localhost:11434/v1", isDevelopment: true);
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(Json(Completion("""{ "invoiceNumber": "INV-1001" }"""))));
        using var scope = fixture.Factory.Services.CreateScope();
        var service = new AiExtractService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new LocalDevChatSender(() => handler),
            new StubPdf(new PdfText("x", 1, null)), new ApiConnectionOptions(), model);

        // The connection key names nothing: in dev mode it is not looked up.
        var result = await service.RunAsync(new AiExtractRequest("no-such-connection", "qwen2.5:3b", Fields, "Invoice INV-1001", TimeSpan.FromSeconds(20)), CancellationToken.None);

        Assert.True(result.Ok, result.Code);
        Assert.Equal("http://localhost:11434/v1/chat/completions", Assert.Single(handler.Uris));
        Assert.Null(Assert.Single(handler.Requests).Headers.Authorization);
    }

    [Theory]
    [InlineData("http://ai.bank.internal/v1")]
    [InlineData("http://192.168.10.1:11434/v1")]
    [InlineData("http://user:pw@localhost:11434/v1")]
    public async Task The_local_dev_sender_never_sends_off_this_machine(string baseUrl)
    {
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(Json(Completion("{}"))));
        var settings = new ApiConnectionSettings(baseUrl, "", "None", "", "", "", "", TimeSpan.FromSeconds(5));

        var result = await new LocalDevChatSender(() => handler).PostAsync(settings, ExtractFieldsStep.ChatPath, "{}", 1024, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("api.bad_request", result.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void The_dev_model_is_registered_only_in_development_and_refused_elsewhere()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AiExtract:DevModelUrl"] = "http://localhost:11434/v1" }).Build();

        var dev = new ServiceCollection();
        dev.AddSingleton<IAiChatSender>(new HttpAiChatSender());
        Assert.Equal("http://localhost:11434/v1", Verso.Infrastructure.DependencyInjection.AddVersoAiExtractDevModel(dev, configuration, isDevelopment: true)?.TrimEnd('/'));
        using (var provider = dev.BuildServiceProvider())
        {
            Assert.IsType<LocalDevChatSender>(provider.GetRequiredService<IAiChatSender>()); // the last registration wins
            Assert.NotNull(provider.GetService<AiExtractDevModel>());
        }

        var production = new ServiceCollection();
        var ex = Assert.Throws<InvalidOperationException>(() => { Verso.Infrastructure.DependencyInjection.AddVersoAiExtractDevModel(production, configuration, isDevelopment: false); });
        Assert.Contains("Development", ex.Message, StringComparison.Ordinal);

        var off = new ServiceCollection();
        Assert.Null(Verso.Infrastructure.DependencyInjection.AddVersoAiExtractDevModel(off, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), isDevelopment: true));
        Assert.Empty(off);
    }

    [Fact]
    public async Task The_api_host_cannot_resolve_the_extract_service_or_its_sender()
    {
        await Task.CompletedTask;
        using var scope = fixture.Factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IAiExtract>());
        Assert.Null(scope.ServiceProvider.GetService<IAiChatSender>());
        Assert.Null(scope.ServiceProvider.GetService<IPdfTextReader>());
    }

    [Fact]
    public void Records_never_print_the_text_or_the_answer()
    {
        var request = new AiExtractRequest("k", "m", Fields, "SECRET-TEXT-LINE", TimeSpan.FromSeconds(5));
        using var answer = JsonDocument.Parse("""{ "invoiceNumber": "SECRET-VALUE" }""");
        var result = AiExtractResult.Success(answer.RootElement.Clone(), 1);

        Assert.DoesNotContain("SECRET", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", new DocumentText("SECRET-TEXT", 1, 11, false, null).ToString(), StringComparison.Ordinal);
    }
}
