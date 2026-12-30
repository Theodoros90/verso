using System.Text;
using System.Text.Json;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Rendering;

namespace Verso.Application.Connections;

/// <summary>
/// Worker side of the Extract fields step (ADR 0027). <see cref="ReadTextAsync"/> turns a staged file into text (PDF through <see cref="IPdfTextReader"/>, its
/// form field values first (ADR 0066), its scanned pages and PNG / JPEG images through <see cref="IOcrReader"/> (ADR 0068), text files as strict UTF-8).
/// <see cref="RunAsync"/> asks the model through <see cref="AiModelClient"/> (the connection's checks, one chat-completions request) and returns its JSON object. Failures are results with a code, never
/// exceptions (except cancellation); nothing here logs the text, the answer or the secret.
/// </summary>
/// <remarks>
/// With <paramref name="devModel"/> (Development only, ADR 0027 addendum 1) the step's connection is not used: the request goes to the developer's local server.
/// Without <paramref name="ocr"/> (the API, tests) scanned pages are not read: a PDF that is only a scan is <c>extract.no_text</c> and an image is
/// <c>ocr.not_configured</c>.
/// </remarks>
public sealed class AiExtractService(IVersoDbContext db, ISecretProtector secrets, IAiChatSender sender, IPdfTextReader pdf, ApiConnectionOptions options, AiExtractDevModel? devModel = null, IOcrReader? ocr = null,
    AiConnectionOptions? ai = null, TimeProvider? clock = null) : IAiExtract
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public async Task<DocumentText> ReadTextAsync(byte[] content, string extension, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        string text;
        var pages = 0;
        OcrSummary? summary = null;
        switch (extension.ToLowerInvariant())
        {
            case ".pdf":
                var read = pdf.Read(content, ExtractFieldsStep.MaxPdfPages, ocr is null ? 0 : Math.Clamp(ocr.Options.MaxPages, 1, ExtractFieldsStep.MaxPdfPages));
                if (read.Problem is not null || (read.Text is null && read.FormFields.Count == 0 && read.ImagePages.Count == 0))
                {
                    return new DocumentText(null, read.Pages, 0, false, read.Problem == PdfText.NoText || read.Problem is null ? "extract.no_text" : "extract.unreadable");
                }

                if (read.ImagePages.Count > 0)
                {
                    var scanned = await ReadScannedPagesAsync(read, ct);
                    if (scanned.Problem is not null)
                    {
                        return new DocumentText(null, read.Pages, 0, false, scanned.Problem);
                    }

                    read = read with { Text = scanned.Text };
                    summary = scanned.Summary;
                }

                if (read.Text is null && read.FormFields.Count == 0)
                {
                    return new DocumentText(null, read.Pages, 0, false, "extract.no_text") { Ocr = summary };
                }

                text = WithFormFields(read);
                pages = read.Pages;
                break;
            case ".png" or ".jpg":
                var image = await ReadImageAsync(content, ct);
                if (image.Problem is not null)
                {
                    return new DocumentText(null, 1, 0, false, image.Problem);
                }

                text = image.Text ?? "";
                pages = 1;
                summary = image.Summary;
                break;
            case ".tif":
                var (tiff, tiffPages) = await ReadTiffAsync(content, ct);
                if (tiff.Problem is not null)
                {
                    return new DocumentText(null, tiffPages, 0, false, tiff.Problem);
                }

                text = tiff.Text ?? "";
                pages = tiffPages;
                summary = tiff.Summary;
                break;
            case ".txt" or ".csv" or ".xml" or ".json":
                try
                {
                    var bytes = content.AsSpan();
                    if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
                    {
                        bytes = bytes[3..];
                    }

                    text = StrictUtf8.GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    return new DocumentText(null, 0, 0, false, "extract.unreadable");
                }

                break;
            default:
                return new DocumentText(null, 0, 0, false, "extract.unsupported_type");
        }

        if (text.Trim().Length == 0)
        {
            return new DocumentText(null, pages, 0, false, "extract.no_text") { Ocr = summary };
        }

        var (limited, truncated) = ExtractFieldsStep.Limit(text);
        return new DocumentText(limited, pages, text.Length, truncated, null) { Ocr = summary };
    }

    public async Task<DocumentText> ReadWithPicturesAsync(byte[] content, string extension, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var read = new PdfText(null, 1, null);
        List<PdfPageImage> scans;
        var tiff = false;
        switch (extension.ToLowerInvariant())
        {
            case ".pdf":
                read = pdf.ReadWithPictures(content, ExtractFieldsStep.MaxPdfPages, ocr is null ? 0 : ExtractFieldsStep.MaxPictures);
                scans = [.. read.ImagePages];
                break;
            case ".png" or ".jpg":
                scans = [new PdfPageImage(1, content, null)];
                break;
            case ".tif":
                tiff = true;
                var pages = ImageHeader.TiffPages(content)?.Count ?? 0;
                scans = [.. Enumerable.Range(1, Math.Min(pages, ExtractFieldsStep.MaxPictures)).Select(p => new PdfPageImage(p, content, null))];
                read = read with { Pages = pages, ImagePagesLeftOut = pages - scans.Count };
                break;
            default:
                scans = [];
                break;
        }

        if (read.Problem is not null || scans.Count == 0)
        {
            return await ReadTextAsync(content, extension, ct); // a digital document, or one that can't be read: nothing changes
        }

        if (ocr is null)
        {
            return new DocumentText(null, read.Pages, 0, false, "ocr.not_configured");
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(Math.Max(1, ocr.Options.TimeoutSeconds));
        var sent = read.PageTexts.ToArray();
        var recognised = new List<string>();
        var pictures = new List<byte[]>();
        var confidences = new List<double>();
        var skipped = new List<OcrSkippedPage>();
        foreach (var scan in scans)
        {
            if (scan.Image is null)
            {
                skipped.Add(new OcrSkippedPage(scan.Page, scan.Problem ?? PdfPageImage.Unsupported));
                continue;
            }

            if (watch.Elapsed > deadline)
            {
                return new DocumentText(null, read.Pages, 0, false, "ocr.timeout");
            }

            // OCR says which way up the page is, and its text later tells which values only the model read. The model doesn't get that text: a misread could mislead it.
            var index = tiff ? scan.Page - 1 : 0;
            var page = await ocr.ReadAsync(scan.Image, index, ct);
            var picture = page.Problem is null ? await ocr.PictureAsync(scan.Image, index, page.MeanConfidence > 0 ? page.Rotation : 0, ct) : new PagePicture(null, page.Problem);
            if (page.Problem is null && picture.Problem is not null)
            {
                return new DocumentText(null, read.Pages, 0, false, "ocr.failed"); // OCR could decode this page, so the file is fine: a technical failure an operator can retry
            }

            switch (picture.Problem)
            {
                case null:
                    pictures.Add(picture.Png!);
                    confidences.Add(page.MeanConfidence);
                    recognised.Add(LayoutText.Write(page.Words));
                    if (scan.Page <= sent.Length && !scan.HasVisibleText)
                    {
                        recognised.Add(sent[scan.Page - 1]);
                        sent[scan.Page - 1] = "";
                    }

                    break;
                case OcrPage.TooLarge or OcrPage.Unsupported:
                    skipped.Add(new OcrSkippedPage(scan.Page, picture.Problem == OcrPage.TooLarge ? PdfPageImage.TooLarge : PdfPageImage.Unsupported));
                    break;
                default:
                    return new DocumentText(null, read.Pages, 0, false, picture.Problem == OcrPage.NotConfigured ? "ocr.not_configured" : "ocr.failed");
            }
        }

        if (watch.Elapsed > deadline)
        {
            return new DocumentText(null, read.Pages, 0, false, "ocr.timeout");
        }

        var summary = Summary(confidences, skipped, 0, watch.ElapsedMilliseconds);
        var text = WithFormFields(read with { Text = string.Join("\n\n", sent.Where(t => t.Length > 0)) });
        if (pictures.Count == 0 && text.Trim().Length == 0)
        {
            var problem = read.PageTexts.Count > 0 ? "extract.no_text" : skipped[0].Code == PdfPageImage.TooLarge ? "extract.image_too_large" : "extract.image_unreadable";
            return new DocumentText(null, read.Pages, 0, false, problem) { Ocr = summary };
        }

        var (limited, truncated) = ExtractFieldsStep.Limit(text);
        return new DocumentText(limited, read.Pages, text.Length, truncated, null)
        {
            Ocr = summary, Pictures = pictures, PicturesLeftOut = read.ImagePagesLeftOut, OwnText = pictures.Count == 0 ? null : text + "\n" + string.Join('\n', recognised),
        };
    }

    private sealed record OcrText(string? Text, OcrSummary? Summary, string? Problem);

    /// <summary>
    /// A PNG or JPEG image read through OCR as one page (ADR 0068). An image the reader can't decode or that is too large is the data's fault
    /// (<c>extract.image_unreadable</c> / <c>extract.image_too_large</c>); OCR not set up or failing is technical (<c>ocr.*</c>).
    /// </summary>
    private async Task<OcrText> ReadImageAsync(byte[] content, CancellationToken ct)
    {
        if (ocr is null)
        {
            return new OcrText(null, null, "ocr.not_configured");
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var page = await ocr.ReadAsync(content, ct);
        return page.Problem switch
        {
            null => new OcrText(LayoutText.Write(page.Words), Summary([page.MeanConfidence], [], 0, watch.ElapsedMilliseconds), null),
            OcrPage.TooLarge => new OcrText(null, null, "extract.image_too_large"),
            OcrPage.Unsupported => new OcrText(null, null, "extract.image_unreadable"),
            OcrPage.NotConfigured => new OcrText(null, null, "ocr.not_configured"),
            _ => new OcrText(null, null, "ocr.failed"),
        };
    }

    /// <summary>
    /// A TIFF read through OCR page by page (ADR 0068 addendum 1), at most <see cref="OcrOptions.MaxPages"/> pages (the rest counted as left out), within the
    /// document's deadline (checked between pages). A page that is too large or can't be decoded is skipped and reported; when no page could be read the
    /// file is the data's fault, as for a PNG or JPEG (<c>extract.image_too_large</c> / <c>extract.image_unreadable</c>). Also returns the file's page count.
    /// </summary>
    private async Task<(OcrText Read, int Pages)> ReadTiffAsync(byte[] content, CancellationToken ct)
    {
        var sizes = ImageHeader.TiffPages(content);
        if (sizes is null)
        {
            return (new OcrText(null, null, "extract.image_unreadable"), 0);
        }

        if (ocr is null)
        {
            return (new OcrText(null, null, "ocr.not_configured"), sizes.Count);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(Math.Max(1, ocr.Options.TimeoutSeconds));
        var read = Math.Min(sizes.Count, Math.Clamp(ocr.Options.MaxPages, 1, ExtractFieldsStep.MaxPdfPages));
        var texts = new List<string>();
        var confidences = new List<double>();
        var skipped = new List<OcrSkippedPage>();
        for (var i = 0; i < read; i++)
        {
            if (watch.Elapsed > deadline)
            {
                return (new OcrText(null, null, "ocr.timeout"), sizes.Count);
            }

            var page = await ocr.ReadAsync(content, i, ct);
            switch (page.Problem)
            {
                case null:
                    confidences.Add(page.MeanConfidence);
                    texts.Add(LayoutText.Write(page.Words).Trim('\n'));
                    break;
                case OcrPage.TooLarge:
                    skipped.Add(new OcrSkippedPage(i + 1, PdfPageImage.TooLarge));
                    break;
                case OcrPage.Unsupported:
                    skipped.Add(new OcrSkippedPage(i + 1, PdfPageImage.Unsupported));
                    break;
                case OcrPage.NotConfigured:
                    return (new OcrText(null, null, "ocr.not_configured"), sizes.Count);
                default:
                    return (new OcrText(null, null, "ocr.failed"), sizes.Count);
            }
        }

        if (watch.Elapsed > deadline)
        {
            return (new OcrText(null, null, "ocr.timeout"), sizes.Count);
        }

        if (confidences.Count == 0)
        {
            return (new OcrText(null, null, skipped[0].Code == PdfPageImage.TooLarge ? "extract.image_too_large" : "extract.image_unreadable"), sizes.Count);
        }

        var joined = string.Join("\n\n", texts.Where(t => t.Length > 0));
        return (new OcrText(joined.Length == 0 ? null : joined, Summary(confidences, skipped, sizes.Count - read, watch.ElapsedMilliseconds), null), sizes.Count);
    }

    /// <summary>
    /// The page text of a PDF with its scanned pages read through OCR and put back in page order (ADR 0068). A page OCR can't read (unsupported or too large
    /// picture) is skipped and reported; OCR not set up, failing, or past the document's deadline (checked between pages) is technical (<c>ocr.*</c>).
    /// </summary>
    private async Task<OcrText> ReadScannedPagesAsync(PdfText read, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(Math.Max(1, ocr!.Options.TimeoutSeconds));
        var texts = read.PageTexts.ToArray();
        var confidences = new List<double>();
        var skipped = new List<OcrSkippedPage>();
        foreach (var image in read.ImagePages)
        {
            if (image.Problem is not null || image.Image is null)
            {
                skipped.Add(new OcrSkippedPage(image.Page, image.Problem ?? PdfPageImage.Unsupported));
                continue;
            }

            if (watch.Elapsed > deadline)
            {
                return new OcrText(null, null, "ocr.timeout");
            }

            var page = await ocr.ReadAsync(image.Image, ct);
            switch (page.Problem)
            {
                case null:
                    confidences.Add(page.MeanConfidence);
                    if (image.Page - 1 < texts.Length)
                    {
                        texts[image.Page - 1] = LayoutText.Write(page.Words).Trim('\n');
                    }

                    break;
                case OcrPage.TooLarge:
                    skipped.Add(new OcrSkippedPage(image.Page, PdfPageImage.TooLarge));
                    break;
                case OcrPage.Unsupported:
                    skipped.Add(new OcrSkippedPage(image.Page, PdfPageImage.Unsupported));
                    break;
                case OcrPage.NotConfigured:
                    return new OcrText(null, null, "ocr.not_configured");
                default:
                    return new OcrText(null, null, "ocr.failed");
            }
        }

        if (watch.Elapsed > deadline)
        {
            return new OcrText(null, null, "ocr.timeout");
        }

        var joined = string.Join("\n\n", texts.Where(t => t.Length > 0));
        return new OcrText(joined.Length == 0 ? null : joined, Summary(confidences, skipped, read.ImagePagesLeftOut, watch.ElapsedMilliseconds), null);
    }

    private OcrSummary Summary(List<double> confidences, List<OcrSkippedPage> skipped, int leftOut, long durationMs)
    {
        var lowest = confidences.Count == 0 ? 0 : confidences.Min();
        return new OcrSummary(
            confidences.Count, skipped, leftOut, confidences.Count == 0 ? 0 : Math.Round(confidences.Average(), 2), Math.Round(lowest, 2),
            confidences.Count > 0 && lowest < ocr!.Options.MinConfidence, ocr!.Options.Languages, durationMs);
    }

    /// <summary>
    /// The document text of a PDF (ADR 0066): a fillable PDF's form values first, one <c>name: value</c> line each under "Form fields:", then a blank line and
    /// the page text. They go first because they are short and exact, and so survive when a long document is cut at <see cref="ExtractFieldsStep.MaxDocumentChars"/>.
    /// The step's check reads this same text, so a value typed into the form counts as in the document.
    /// </summary>
    internal static string WithFormFields(PdfText read)
    {
        if (read.FormFields.Count == 0)
        {
            return read.Text ?? "";
        }

        var text = new StringBuilder("Form fields:");
        foreach (var field in read.FormFields)
        {
            text.Append('\n').Append(field.Name).Append(": ").Append(field.Value);
        }

        if (!string.IsNullOrEmpty(read.Text))
        {
            text.Append("\n\n").Append(read.Text);
        }

        return text.ToString();
    }

    public async Task<AiExtractResult> RunAsync(AiExtractRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        if (request.Fields.Count is 0 or > ExtractFieldsStep.MaxFields || request.DocumentText.Length > ExtractFieldsStep.MaxDocumentChars
            || request.Pictures.Count > ExtractFieldsStep.MaxPictures || request.Pictures.Any(p => p.Length > PagePicture.MaxBytes)
            || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, request.Model, ExtractFieldsStep.RequestBody(request.Model, request.Fields, request.DocumentText, request.Pictures), request.Use, timeout, ct);
    }

    public async Task<AiExtractResult> ClassifyAsync(AiClassifyRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        if (request.Categories.Count is < ClassifyDocumentStep.MinCategories or > ClassifyDocumentStep.MaxCategories
            || request.DocumentText.Length > ExtractFieldsStep.MaxDocumentChars
            || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, request.Model, ClassifyDocumentStep.RequestBody(request.Model, request.Categories, request.DocumentText), request.Use, timeout, ct);
    }

    public async Task<AiExtractResult> DraftAsync(AiDraftRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        if (request.Facts.Count is 0 or > DraftTextStep.MaxFacts || request.Instructions.Trim().Length is 0 or > DraftTextStep.MaxInstructionsLength
            || request.MaxWords is < DraftTextStep.MinWords or > DraftTextStep.MaxWords
            || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, request.Model, DraftTextStep.RequestBody(request.Model, request.Instructions, request.Facts, request.MaxWords), request.Use, timeout, ct);
    }

    public async Task<AiExtractResult> PromptAsync(AiPromptRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        if (AiPromptStep.ParsePrompt(request.Prompt).Problem is not null || request.Fields.Count is 0 or > ExtractFieldsStep.MaxFields
            || request.Values.Sum(v => v.Json.Length) > AiPromptStep.MaxValueChars || request.DocumentText?.Length > ExtractFieldsStep.MaxDocumentChars
            || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, request.Model, AiPromptStep.RequestBody(request.Model, request.Prompt, request.Fields, request.Values, request.DocumentText), request.Use, timeout, ct);
    }

    public async Task<AiExtractResult> CheckAsync(AiCheckRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        if (request.Values.Count is 0 or > AiCheckStep.MaxPaths || request.Values.Sum(v => v.Json.Length) > AiPromptStep.MaxValueChars || request.Kinds.Count == 0
            || request.Instructions.Length > AiCheckStep.MaxInstructionsLength || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, request.Model, AiCheckStep.RequestBody(request.Model, request.Instructions, request.Kinds, request.Values, request.Found), request.Use, timeout, ct);
    }

    public async Task<AiExtractResult> RedactAsync(AiRedactRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        if (request.Values.Count is 0 or > RedactDataStep.MaxValues || request.Values.Sum(v => v.Json.Length) > AiPromptStep.MaxValueChars
            || request.Instructions.Length > RedactDataStep.MaxInstructionsLength || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, request.Model, RedactDataStep.RequestBody(request.Model, request.Instructions, request.Values), request.Use, timeout, ct);
    }

    private Task<AiExtractResult> AskAsync(string connectionKey, string model, string body, AiUse? use, TimeSpan timeout, CancellationToken ct) =>
        new AiModelClient(db, secrets, sender, options, ai ?? new AiConnectionOptions(), clock ?? TimeProvider.System, devModel)
            .AskAsync(connectionKey, model, body, use, ExtractFieldsStep.MaxResponseBytes, timeout, ct);

    /// <summary>
    /// The OpenAI chat-completions answer: <c>choices[0].message.content</c> must hold a JSON object; <c>finish_reason: "length"</c> means it was cut off.
    /// A provider's content filter and a model that declines are answers of their own (ADR 0087): the same request would normally end the same way.
    /// </summary>
    internal static AiExtractResult Interpret(JsonElement? body, long durationMs)
    {
        if (body is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
            || choices[0] is not { ValueKind: JsonValueKind.Object } choice)
        {
            return AiExtractResult.Failure("ai.bad_answer", retryable: false, durationMs);
        }

        var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        AiExtractResult Failed(string code) => AiExtractResult.Failure(code, retryable: false, durationMs) with { PromptTokens = Tokens(usage, "prompt_tokens"), AnswerTokens = Tokens(usage, "completion_tokens") };

        switch (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String ? finish.GetString() : null)
        {
            case "content_filter":
                return Failed("ai.content_filtered");
            case "length":
                return Failed("ai.answer_truncated");
        }

        if (choice.TryGetProperty("message", out var said) && said.ValueKind == JsonValueKind.Object
            && said.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String && refusal.GetString()!.Length > 0)
        {
            return Failed("ai.refused");
        }

        var content = choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;
        return ExtractFieldsStep.ParseAnswer(content) is { } answer
            ? AiExtractResult.Success(answer, durationMs) with { PromptTokens = Tokens(usage, "prompt_tokens"), AnswerTokens = Tokens(usage, "completion_tokens") }
            : Failed("ai.bad_answer");
    }

    private static int? Tokens(JsonElement usage, string name) =>
        usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var count) ? count : null;
}
