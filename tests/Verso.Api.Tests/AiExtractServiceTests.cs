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
        public int? MaxImagePages { get; private set; }

        public PdfText Read(byte[] pdf, int maxPages) => result;

        public PdfText Read(byte[] pdf, int maxPages, int maxImagePages)
        {
            MaxImagePages = maxImagePages;
            return result;
        }
    }

    /// <summary>Stands in for Tesseract (ADR 0068): every image reads as <see cref="Page"/>, after <see cref="Delay"/>; records the images it was given.</summary>
    private sealed class FakeOcr(OcrPage page, OcrOptions? options = null) : IOcrReader
    {
        public OcrOptions Options { get; } = options ?? new OcrOptions { TessdataPath = "x" };

        public TimeSpan Delay { get; init; }

        public List<byte[]> Images { get; } = [];

        /// <summary>The page asked for with each image (a TIFF's page, from 0; ADR 0068 addendum 1).</summary>
        public List<int> PageNumbers { get; } = [];

        /// <summary>What each page reads as, when the pages differ; otherwise every page reads as the constructor's page.</summary>
        public Func<int, OcrPage>? PerPage { get; init; }

        public async Task<OcrPage> ReadAsync(byte[] image, int pageNumber, CancellationToken ct)
        {
            Images.Add(image);
            PageNumbers.Add(pageNumber);
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            return PerPage?.Invoke(pageNumber) ?? page;
        }

        /// <summary>The turn asked for with each picture (ADR 0090).</summary>
        public List<int> Rotations { get; } = [];

        /// <summary>Why no picture can be made, though the page was read.</summary>
        public string? PictureProblem { get; init; }

        public Task<PagePicture> PictureAsync(byte[] image, int pageNumber, int rotation, CancellationToken ct)
        {
            Rotations.Add(rotation);
            return Task.FromResult(PictureProblem is null ? new PagePicture([(byte)(100 + pageNumber), (byte)Rotations.Count], null) : new PagePicture(null, PictureProblem));
        }
    }

    private static OcrPage Words(double confidence, params string[] lines) =>
        new([.. lines.SelectMany((line, row) => line.Split(' ').Select((word, column) => new LayoutWord(word, column * 100, column * 100 + word.Length * 10, 40 + row * 40, 20)))], confidence, 0, null);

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

    private static AiExtractService Service(IServiceScope scope, HttpMessageHandler handler, ApiConnectionOptions? options = null, IPdfTextReader? pdf = null, IOcrReader? ocr = null) =>
        new(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new HttpAiChatSender(() => handler), pdf ?? new StubPdf(new PdfText("pdf text", 1, null)), options ?? new ApiConnectionOptions(), ocr: ocr);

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
    public async Task ReadText_reads_text_files_strictly_and_reports_why_others_have_no_text()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));

        var service = Service(scope, handler);
        var bom = (await service.ReadTextAsync([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Total 12.50")], ".txt", CancellationToken.None));
        Assert.Equal("Total 12.50", bom.Text);
        Assert.Null(bom.Problem);
        Assert.Equal("extract.unreadable", (await service.ReadTextAsync([0xC3, 0x28], ".csv", CancellationToken.None)).Problem); // invalid UTF-8
        Assert.Equal("ocr.not_configured", (await service.ReadTextAsync([0x89, 0x50, 0x4E, 0x47], ".png", CancellationToken.None)).Problem); // no OCR reader (ADR 0068)
        Assert.Equal("extract.unsupported_type", (await service.ReadTextAsync([1, 2, 3], ".docx", CancellationToken.None)).Problem);
        Assert.Equal("extract.no_text", (await service.ReadTextAsync(Encoding.UTF8.GetBytes("   \n "), ".txt", CancellationToken.None)).Problem);

        var longText = (await service.ReadTextAsync(Encoding.UTF8.GetBytes(new string('x', ExtractFieldsStep.MaxDocumentChars + 10)), ".txt", CancellationToken.None));
        Assert.True(longText.Truncated);
        Assert.Equal(ExtractFieldsStep.MaxDocumentChars, longText.Text!.Length);
        Assert.Equal(ExtractFieldsStep.MaxDocumentChars + 10, longText.Characters);

        Assert.Equal("extract.no_text", (await Service(scope, handler, pdf: new StubPdf(new PdfText(null, 2, PdfText.NoText))).ReadTextAsync([1], ".pdf", CancellationToken.None)).Problem);
        Assert.Equal("extract.unreadable", (await Service(scope, handler, pdf: new StubPdf(new PdfText(null, 0, PdfText.Unreadable))).ReadTextAsync([1], ".pdf", CancellationToken.None)).Problem);
        var pdf = (await Service(scope, handler, pdf: new StubPdf(new PdfText("Page one", 3, null))).ReadTextAsync([1], ".pdf", CancellationToken.None));
        Assert.Equal(("Page one", 3), (pdf.Text, pdf.Pages));
    }

    [Fact]
    public async Task ReadText_puts_a_pdfs_form_field_values_before_its_page_text_so_the_check_accepts_them()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));
        var read = new PdfText("Account opening form", 1, null)
        {
            FormFields = [new PdfFormField("customerName", "Maria Georgiou"), new PdfFormField("agreesToTerms", "Yes")],
        };

        var document = (await Service(scope, handler, pdf: new StubPdf(read)).ReadTextAsync([1], ".pdf", CancellationToken.None));

        Assert.Null(document.Problem);
        Assert.Equal("Form fields:\ncustomerName: Maria Georgiou\nagreesToTerms: Yes\n\nAccount opening form", document.Text);

        // Verso's own check (ADR 0027) reads the same text the model got: a value typed into the form counts as in the document.
        using var answer = JsonDocument.Parse("""{ "name": "Maria Georgiou" }""");
        var (values, issues) = ExtractFieldsStep.Check([new ExtractField("name", ExtractFieldsStep.Text, true)], answer.RootElement, document.Text!);
        Assert.Empty(issues);
        Assert.Equal("Maria Georgiou", values["name"]!.GetValue<string>());

        // Form fields only (no page text): the block alone.
        var formOnly = await Service(scope, handler, pdf: new StubPdf(new PdfText(null, 1, null) { FormFields = [new PdfFormField("total", "1250.50")] })).ReadTextAsync([1], ".pdf", CancellationToken.None);
        Assert.Equal("Form fields:\ntotal: 1250.50", formOnly.Text);
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 10, 0, 0, 0, 10];

    [Fact]
    public async Task A_scanned_pdf_page_is_read_through_ocr_and_put_back_in_page_order()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));
        var read = new PdfText("Cover letter", 4, null)
        {
            PageTexts = ["Cover letter", "", "", "Signature page"],
            ImagePages = [new PdfPageImage(2, Png, null), new PdfPageImage(3, null, PdfPageImage.Unsupported)],
            ImagePagesLeftOut = 1,
        };
        var pdf = new StubPdf(read);
        var ocr = new FakeOcr(Words(0.92, "Invoice INV-2001", "Total 1250.50"));

        var document = await Service(scope, handler, pdf: pdf, ocr: ocr).ReadTextAsync([1], ".pdf", CancellationToken.None);

        Assert.Null(document.Problem);
        Assert.Equal(OcrOptions.DefaultMaxPages, pdf.MaxImagePages);
        Assert.Single(ocr.Images);
        Assert.StartsWith("Cover letter\n\nInvoice", document.Text, StringComparison.Ordinal);
        Assert.Contains("INV-2001", document.Text, StringComparison.Ordinal);
        Assert.EndsWith("1250.50\n\nSignature page", document.Text, StringComparison.Ordinal);
        Assert.NotNull(document.Ocr);
        Assert.Equal(1, document.Ocr!.Pages);
        Assert.Equal([new OcrSkippedPage(3, PdfPageImage.Unsupported)], document.Ocr.Skipped);
        Assert.Equal(1, document.Ocr.LeftOut);
        Assert.Equal(0.92, document.Ocr.MeanConfidence);
        Assert.False(document.Ocr.LowConfidence);
        Assert.Equal("eng", document.Ocr.Languages);
        Assert.DoesNotContain("INV-2001", document.ToString(), StringComparison.Ordinal);

        // Without an OCR reader the PDF reader isn't asked for pictures: a digital PDF reads exactly as before.
        var plain = new StubPdf(new PdfText("Page one", 1, null));
        Assert.Null((await Service(scope, handler, pdf: plain).ReadTextAsync([1], ".pdf", CancellationToken.None)).Ocr);
        Assert.Equal(0, plain.MaxImagePages);
    }

    [Fact]
    public async Task Ocr_reports_low_confidence_set_up_failures_and_the_time_limit()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));
        var scan = new PdfText(null, 2, null) { PageTexts = ["", ""], ImagePages = [new PdfPageImage(1, Png, null), new PdfPageImage(2, Png, null)] };

        var unsure = await Service(scope, handler, pdf: new StubPdf(scan), ocr: new FakeOcr(Words(0.55, "Blurry text"))).ReadTextAsync([1], ".pdf", CancellationToken.None);
        Assert.True(unsure.Ocr!.LowConfidence);
        Assert.Equal(0.55, unsure.Ocr.LowestConfidence);

        Assert.Equal("ocr.not_configured", (await Service(scope, handler, pdf: new StubPdf(scan), ocr: new FakeOcr(OcrPage.Unread(OcrPage.NotConfigured))).ReadTextAsync([1], ".pdf", CancellationToken.None)).Problem);
        Assert.Equal("ocr.failed", (await Service(scope, handler, pdf: new StubPdf(scan), ocr: new FakeOcr(OcrPage.Unread(OcrPage.Failed))).ReadTextAsync([1], ".pdf", CancellationToken.None)).Problem);

        // Every page unreadable: no text at all, the data's fault; the skipped pages are still reported.
        var unreadable = await Service(scope, handler, pdf: new StubPdf(scan), ocr: new FakeOcr(OcrPage.Unread(OcrPage.Unsupported))).ReadTextAsync([1], ".pdf", CancellationToken.None);
        Assert.Equal("extract.no_text", unreadable.Problem);
        Assert.Equal(2, unreadable.Ocr!.Skipped.Count);

        // One deadline per document, checked between pages: the second page is not started after the first used it up.
        var slow = new FakeOcr(Words(0.9, "Page"), new OcrOptions { TessdataPath = "x", TimeoutSeconds = 1 }) { Delay = TimeSpan.FromMilliseconds(1100) };
        Assert.Equal("ocr.timeout", (await Service(scope, handler, pdf: new StubPdf(scan), ocr: slow).ReadTextAsync([1], ".pdf", CancellationToken.None)).Problem);
        Assert.Single(slow.Images);
    }

    [Fact]
    public async Task A_png_or_jpg_is_read_through_ocr_as_one_page_and_a_bad_image_is_the_datas_fault()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));

        var photo = await Service(scope, handler, ocr: new FakeOcr(Words(0.88, "Receipt R-77"))).ReadTextAsync(Png, ".png", CancellationToken.None);
        Assert.Null(photo.Problem);
        Assert.Contains("R-77", photo.Text, StringComparison.Ordinal);
        Assert.Equal((1, 1), (photo.Pages, photo.Ocr!.Pages));

        Assert.Equal("extract.image_too_large", (await Service(scope, handler, ocr: new FakeOcr(OcrPage.Unread(OcrPage.TooLarge))).ReadTextAsync(Png, ".jpg", CancellationToken.None)).Problem);
        Assert.Equal("extract.image_unreadable", (await Service(scope, handler, ocr: new FakeOcr(OcrPage.Unread(OcrPage.Unsupported))).ReadTextAsync(Png, ".png", CancellationToken.None)).Problem);
        Assert.Equal("extract.no_text", (await Service(scope, handler, ocr: new FakeOcr(new OcrPage([], 0, 0, null))).ReadTextAsync(Png, ".png", CancellationToken.None)).Problem);
    }

    [Fact]
    public async Task With_pictures_scanned_pages_come_back_as_pictures_and_only_other_text_is_sent()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));
        var read = new PdfText("x", 5, null)
        {
            PageTexts = ["Cover letter", "Scanner layer", "Printed over a background", "", ""],
            ImagePages = [new PdfPageImage(2, Png, null), new PdfPageImage(3, Png, null) { HasVisibleText = true }, new PdfPageImage(4, null, PdfPageImage.Unsupported)],
            ImagePagesLeftOut = 1,
            FormFields = [new PdfFormField("branch", "Nicosia")],
        };
        var pdf = new StubPdf(read);
        var ocr = new FakeOcr(Words(0.9, "Total 12.50") with { Rotation = 90 });

        var document = await Service(scope, handler, pdf: pdf, ocr: ocr).ReadWithPicturesAsync([1], ".pdf", CancellationToken.None);

        Assert.Null(document.Problem);
        Assert.Equal(ExtractFieldsStep.MaxPictures, pdf.MaxImagePages);
        Assert.Equal((2, 1), (document.Pictures.Count, document.PicturesLeftOut));
        Assert.Equal([90, 90], ocr.Rotations); // turned as OCR found it
        Assert.Contains("branch: Nicosia", document.Text, StringComparison.Ordinal);
        Assert.Contains("Cover letter", document.Text, StringComparison.Ordinal);
        Assert.Contains("Printed over a background", document.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Scanner layer", document.Text, StringComparison.Ordinal); // a misread layer could mislead the model
        Assert.DoesNotContain("12.50", document.Text, StringComparison.Ordinal);
        Assert.Contains("Scanner layer", document.OwnText, StringComparison.Ordinal);
        Assert.Contains("12.50", document.OwnText, StringComparison.Ordinal);
        Assert.Equal([new OcrSkippedPage(4, PdfPageImage.Unsupported)], document.Ocr!.Skipped);
        Assert.DoesNotContain("12.50", document.ToString(), StringComparison.Ordinal);

        // A picture OCR read nothing on is still sent, as it is: its turn is only a guess.
        var blank = new FakeOcr(new OcrPage([], 0, 180, null));
        var handwritten = await Service(scope, handler, ocr: blank).ReadWithPicturesAsync(Png, ".jpg", CancellationToken.None);
        Assert.Null(handwritten.Problem);
        Assert.Equal((1, "", 0), (handwritten.Pictures.Count, handwritten.Text, blank.Rotations.Single()));

        // A TIFF: the first five of seven pages.
        var tiffOcr = new FakeOcr(Words(0.9, "Page"));
        var tiff = await Service(scope, handler, ocr: tiffOcr).ReadWithPicturesAsync(Tiff(7), ".tif", CancellationToken.None);
        Assert.Equal((5, 2, 7), (tiff.Pictures.Count, tiff.PicturesLeftOut, tiff.Pages));
        Assert.Equal([0, 1, 2, 3, 4], tiffOcr.PageNumbers);
    }

    [Fact]
    public async Task With_pictures_a_digital_document_reads_as_before_and_failures_have_the_same_codes()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));
        var digital = await Service(scope, handler, pdf: new StubPdf(new PdfText("Page one", 1, null)), ocr: new FakeOcr(Words(0.9, "x"))).ReadWithPicturesAsync([1], ".pdf", CancellationToken.None);
        Assert.Equal(("Page one", 0, null, null), (digital.Text, digital.Pictures.Count, digital.OwnText, digital.Ocr));
        Assert.Equal("Total 1", (await Service(scope, handler).ReadWithPicturesAsync("Total 1"u8.ToArray(), ".txt", CancellationToken.None)).Text);

        async Task<string?> Problem(byte[] content, string extension, FakeOcr? ocr) =>
            (await Service(scope, handler, ocr: ocr).ReadWithPicturesAsync(content, extension, CancellationToken.None)).Problem;
        Assert.Equal("ocr.not_configured", await Problem(Png, ".png", null));
        Assert.Equal("ocr.not_configured", await Problem(Png, ".png", new FakeOcr(OcrPage.Unread(OcrPage.NotConfigured))));
        Assert.Equal("ocr.failed", await Problem(Png, ".png", new FakeOcr(OcrPage.Unread(OcrPage.Failed))));
        Assert.Equal("ocr.failed", await Problem(Png, ".png", new FakeOcr(Words(0.9, "x")) { PictureProblem = OcrPage.Unsupported })); // the page was read, so the file is fine
        Assert.Equal("extract.image_too_large", await Problem(Png, ".png", new FakeOcr(OcrPage.Unread(OcrPage.TooLarge))));
        Assert.Equal("extract.image_unreadable", await Problem(Png, ".tif", new FakeOcr(Words(0.9, "x"))));
        var slow = new FakeOcr(Words(0.9, "slow"), new OcrOptions { TessdataPath = "x", TimeoutSeconds = 1 }) { Delay = TimeSpan.FromMilliseconds(1100) };
        Assert.Equal("ocr.timeout", await Problem(Tiff(3), ".tif", slow));
        Assert.Single(slow.Images);
    }

    [Fact]
    public async Task An_api_connection_of_the_older_setup_is_never_sent_a_picture()
    {
        var key = await CreateConnectionAsync();
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(Json(Completion("{}"))));
        using var scope = fixture.Factory.Services.CreateScope();
        var request = new AiExtractRequest(key, "m", Fields, "", TimeSpan.FromSeconds(5)) { Pictures = [[1, 2, 3]] };

        Assert.Equal("ai.pictures_not_supported", (await Service(scope, handler).RunAsync(request, CancellationToken.None)).Code);
        Assert.Equal("api.bad_request", (await Service(scope, handler).RunAsync(request with { Pictures = [.. Enumerable.Repeat(new byte[] { 1 }, 6)] }, CancellationToken.None)).Code);
        Assert.Equal("api.bad_request", (await Service(scope, handler).RunAsync(request with { Pictures = [new byte[PagePicture.MaxBytes + 1]] }, CancellationToken.None)).Code);
        Assert.Empty(handler.Requests);
    }

    /// <summary>A little-endian TIFF of <paramref name="pages"/> page directories (100 x 100 each, no picture data): enough for the service to count pages.</summary>
    private static byte[] Tiff(int pages)
    {
        const int Directory = 2 + (2 * 12) + 4;
        var bytes = new byte[8 + (pages * Directory)];
        var span = bytes.AsSpan();
        "II"u8.CopyTo(span);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[2..], 42);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[4..], 8);
        for (var p = 0; p < pages; p++)
        {
            var at = 8 + (p * Directory);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[at..], 2);
            foreach (var (i, tag) in new[] { (0, 256), (1, 257) })
            {
                var entry = at + 2 + (i * 12);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[entry..], (ushort)tag);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[(entry + 2)..], 3);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[(entry + 4)..], 1);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[(entry + 8)..], 100);
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[(at + 2 + 24)..], p < pages - 1 ? (uint)(at + Directory) : 0);
        }

        return bytes;
    }

    [Fact]
    public async Task A_tiff_is_read_page_by_page_within_the_page_limit_and_unreadable_pages_are_skipped()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var handler = new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException("never called"));

        // Three of five pages read (Ocr:MaxPages 3); page 2 can't be decoded and is skipped; the pages come back in order.
        var ocr = new FakeOcr(OcrPage.Unread(OcrPage.Failed), new OcrOptions { TessdataPath = "x", MaxPages = 3 })
        {
            PerPage = p => p == 1 ? OcrPage.Unread(OcrPage.Unsupported) : Words(p == 0 ? 0.91 : 0.72, $"Scan-page-{p + 1}"),
        };
        var read = await Service(scope, handler, ocr: ocr).ReadTextAsync(Tiff(5), ".tif", CancellationToken.None);

        Assert.Null(read.Problem);
        Assert.Equal([0, 1, 2], ocr.PageNumbers);
        Assert.Equal(5, read.Pages);
        Assert.True(read.Text!.IndexOf("Scan-page-1", StringComparison.Ordinal) is >= 0 and var one && one < read.Text.IndexOf("Scan-page-3", StringComparison.Ordinal));
        Assert.DoesNotContain("Scan-page-2", read.Text, StringComparison.Ordinal);
        Assert.Equal(2, read.Ocr!.Pages);
        Assert.Equal([new OcrSkippedPage(2, PdfPageImage.Unsupported)], read.Ocr.Skipped);
        Assert.Equal(2, read.Ocr.LeftOut);
        Assert.Equal((0.82, 0.72, true), (read.Ocr.MeanConfidence, read.Ocr.LowestConfidence, read.Ocr.LowConfidence));

        // No page readable: the file is the data's fault, as for a PNG or JPEG. Not a TIFF at all: unreadable. Set-up and engine failures are technical.
        Assert.Equal("extract.image_too_large", (await Service(scope, handler, ocr: new FakeOcr(OcrPage.Unread(OcrPage.TooLarge))).ReadTextAsync(Tiff(2), ".tif", CancellationToken.None)).Problem);
        Assert.Equal("extract.image_unreadable", (await Service(scope, handler, ocr: new FakeOcr(OcrPage.Unread(OcrPage.Unsupported))).ReadTextAsync(Tiff(1), ".tif", CancellationToken.None)).Problem);
        Assert.Equal("extract.image_unreadable", (await Service(scope, handler, ocr: new FakeOcr(Words(0.9, "x"))).ReadTextAsync(Png, ".tif", CancellationToken.None)).Problem);
        Assert.Equal("ocr.not_configured", (await Service(scope, handler, ocr: new FakeOcr(OcrPage.Unread(OcrPage.NotConfigured))).ReadTextAsync(Tiff(1), ".tif", CancellationToken.None)).Problem);
        Assert.Equal("ocr.failed", (await Service(scope, handler, ocr: new FakeOcr(OcrPage.Unread(OcrPage.Failed))).ReadTextAsync(Tiff(1), ".tif", CancellationToken.None)).Problem);
        Assert.Equal("ocr.not_configured", (await Service(scope, handler).ReadTextAsync(Tiff(1), ".tif", CancellationToken.None)).Problem); // no reader

        // The deadline is checked between pages.
        var slow = new FakeOcr(Words(0.9, "slow page"), new OcrOptions { TessdataPath = "x", TimeoutSeconds = 1 }) { Delay = TimeSpan.FromMilliseconds(1100) };
        Assert.Equal("ocr.timeout", (await Service(scope, handler, ocr: slow).ReadTextAsync(Tiff(3), ".tif", CancellationToken.None)).Problem);
        Assert.Single(slow.PageNumbers);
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
