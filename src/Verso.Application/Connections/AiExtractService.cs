using System.Text;
using System.Text.Json;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Rendering;

namespace Verso.Application.Connections;

/// <summary>
/// Worker side of the Extract fields step (ADR 0027). <see cref="ReadTextAsync"/> turns a staged file into text (PDF through <see cref="IPdfTextReader"/>, its
/// form field values first (ADR 0066), its scanned pages and PNG / JPEG images through <see cref="IOcrReader"/> (ADR 0068), text files as strict UTF-8).
/// <see cref="RunAsync"/> resolves the API connection exactly as Fetch from API does (active, stored addresses
/// valid, hosts allowed, secret decrypted last), posts one chat-completions request and returns the model's JSON object. Failures are results with a code, never
/// exceptions (except cancellation); nothing here logs the text, the answer or the secret.
/// </summary>
/// <remarks>
/// With <paramref name="devModel"/> (Development only, ADR 0027 addendum 1) the step's connection is not used: the request goes to the developer's local server.
/// Without <paramref name="ocr"/> (the API, tests) scanned pages are not read: a PDF that is only a scan is <c>extract.no_text</c> and an image is
/// <c>ocr.not_configured</c>.
/// </remarks>
public sealed class AiExtractService(IVersoDbContext db, ISecretProtector secrets, IAiChatSender sender, IPdfTextReader pdf, ApiConnectionOptions options, AiExtractDevModel? devModel = null, IOcrReader? ocr = null) : IAiExtract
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
            || !System.Text.RegularExpressions.Regex.IsMatch(request.Model, ExtractFieldsStep.ModelPattern))
        {
            return AiExtractResult.Failure("api.bad_request", retryable: false);
        }

        return await AskAsync(request.ConnectionKey, ExtractFieldsStep.RequestBody(request.Model, request.Fields, request.DocumentText), timeout, ct);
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

        return await AskAsync(request.ConnectionKey, ClassifyDocumentStep.RequestBody(request.Model, request.Categories, request.DocumentText), timeout, ct);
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

        return await AskAsync(request.ConnectionKey, DraftTextStep.RequestBody(request.Model, request.Instructions, request.Facts, request.MaxWords), timeout, ct);
    }

    /// <summary>
    /// What every AI step shares: the connection (or, in Development, the local model server), one chat-completions POST of <paramref name="body"/>, and the
    /// answer's message content read as a JSON object. Failures are codes; the body and the answer are never logged.
    /// </summary>
    private async Task<AiExtractResult> AskAsync(string connectionKey, string body, TimeSpan timeout, CancellationToken ct)
    {
        ApiConnectionSettings settings;
        if (devModel is not null)
        {
            // Development only: the developer's local model server, no authentication, no stored connection or secret involved.
            settings = new ApiConnectionSettings(devModel.BaseUrl.ToString(), "", ApiAuthTypes.None, "", "", "", "", timeout);
        }
        else
        {
            var (connection, problem) = await ApiConnectionResolver.FindAsync(db, options, connectionKey, ct);
            if (connection is null)
            {
                return AiExtractResult.Failure(problem!, retryable: false);
            }

            var (resolved, secretProblem) = ApiConnectionResolver.Settings(connection, secrets, timeout);
            if (resolved is null)
            {
                return AiExtractResult.Failure(secretProblem!, retryable: false);
            }

            settings = resolved;
        }

        ApiFetchResult answered;
        try
        {
            answered = await sender.PostAsync(settings, ExtractFieldsStep.ChatPath, body, ExtractFieldsStep.MaxResponseBytes, timeout, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AiExtractResult.Failure("api.timeout", retryable: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AiExtractResult.Failure("api.unreachable", retryable: true); // a sender should not throw; if it does, say nothing about why
        }

        if (!answered.Ok)
        {
            return AiExtractResult.Failure(answered.Code!, answered.Retryable, answered.DurationMs);
        }

        if (answered.HttpStatus == 404)
        {
            return AiExtractResult.Failure("ai.endpoint_not_found", retryable: false, answered.DurationMs);
        }

        return Interpret(answered.Body, answered.DurationMs);
    }

    /// <summary>
    /// The OpenAI chat-completions answer: <c>choices[0].message.content</c> must hold a JSON object; <c>finish_reason: "length"</c> means it was cut off.
    /// </summary>
    internal static AiExtractResult Interpret(JsonElement? body, long durationMs)
    {
        if (body is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
            || choices[0] is not { ValueKind: JsonValueKind.Object } choice)
        {
            return AiExtractResult.Failure("ai.bad_answer", retryable: false, durationMs);
        }

        if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String && finish.GetString() == "length")
        {
            return AiExtractResult.Failure("ai.answer_truncated", retryable: false, durationMs);
        }

        var content = choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;
        return ExtractFieldsStep.ParseAnswer(content) is { } answer
            ? AiExtractResult.Success(answer, durationMs)
            : AiExtractResult.Failure("ai.bad_answer", retryable: false, durationMs);
    }
}
