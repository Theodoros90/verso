using System.Text;
using System.Text.Json;
using Verso.Application.Connections;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// Stands in for the model server behind an Extract fields step (ADR 0027): reads text files as UTF-8 and "PDFs" through <see cref="PdfText"/> (a test sets it),
/// answers with the JSON object it is given (or a failure, a set number of times, or throws), and records every request. Never connects to anything.
/// </summary>
internal sealed class FakeAiExtract : IAiExtract
{
    private readonly List<AiExtractRequest> _requests = [];
    private int _failed;

    /// <summary>The model's answer to every successful call.</summary>
    public AiExtractResult Result { get; set; } = Answer("""{ "invoiceNumber": "INV-1001" }""");

    public AiExtractResult? Failure { get; set; }

    public int FailTimes { get; set; } = int.MaxValue;

    public Exception? Throw { get; set; }

    /// <summary>What a .pdf reads as. Null: the PDF has no text (a scan).</summary>
    public string? PdfText { get; set; } = "Invoice INV-1001";

    public IReadOnlyList<AiExtractRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public int CallCount => Requests.Count;

    public static AiExtractResult Answer(string json)
    {
        using var document = JsonDocument.Parse(json);
        return AiExtractResult.Success(document.RootElement.Clone(), 12);
    }

    /// <summary>What OCR did for a .pdf, .png, .jpg or .tif (ADR 0068); null: a digital document (images then read as <see cref="PdfText"/> too).</summary>
    public OcrSummary? Ocr { get; set; }

    /// <summary>A problem every read returns instead of text, such as ocr.not_configured (ADR 0068).</summary>
    public string? ReadProblem { get; set; }

    /// <summary>Runs before every read, such as a test stopping the Worker while OCR reads the document (ADR 0068).</summary>
    public Action? OnRead { get; set; }

    public Task<DocumentText> ReadTextAsync(byte[] content, string extension, CancellationToken ct)
    {
        OnRead?.Invoke();
        if (ReadProblem is not null)
        {
            return Task.FromResult(new DocumentText(null, 1, 0, false, ReadProblem));
        }

        switch (extension)
        {
            case ".pdf" or ".png" or ".jpg" or ".tif" when extension == ".pdf" || Ocr is not null:
                return Task.FromResult(PdfText is null
                    ? new DocumentText(null, 1, 0, false, "extract.no_text")
                    : Limited(PdfText, 1) with { Ocr = Ocr });
            case ".txt" or ".csv" or ".xml" or ".json":
                return Task.FromResult(Limited(Encoding.UTF8.GetString(content), 0) with { Ocr = Ocr }); // with Ocr set: as if the text came from a scan
            default:
                return Task.FromResult(new DocumentText(null, 0, 0, false, "extract.unsupported_type"));
        }

        static DocumentText Limited(string text, int pages)
        {
            var (limited, truncated) = ExtractFieldsStep.Limit(text);
            return new DocumentText(limited, pages, text.Length, truncated, null);
        }
    }

    /// <summary>The pictures <see cref="ReadWithPicturesAsync"/> gives (ADR 0090); empty: a document without scanned pages, read as text.</summary>
    public IReadOnlyList<byte[]> Pictures { get; set; } = [];

    /// <summary>Scanned pages past the picture limit.</summary>
    public int PicturesLeftOut { get; set; }

    /// <summary>What Verso read from the pictures itself, for the check only.</summary>
    public string OwnText { get; set; } = "";

    public async Task<DocumentText> ReadWithPicturesAsync(byte[] content, string extension, CancellationToken ct) => Pictures.Count == 0
        ? await ReadTextAsync(content, extension, ct)
        : new DocumentText("", 1, 0, false, null) { Ocr = Ocr, Pictures = Pictures, PicturesLeftOut = PicturesLeftOut, OwnText = OwnText };

    /// <summary>Every Classify document request, in order (ADR 0028).</summary>
    public List<AiClassifyRequest> ClassifyRequests { get; } = [];

    /// <summary>The model's answer to every Classify document call; failures use <see cref="Failure"/> / <see cref="FailTimes"/> like extraction.</summary>
    public AiExtractResult ClassifyResult { get; set; } = Answer("""{ "category": "invoice" }""");

    public Task<AiExtractResult> ClassifyAsync(AiClassifyRequest request, CancellationToken ct)
    {
        lock (_requests)
        {
            ClassifyRequests.Add(request);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(ClassifyResult);
    }

    /// <summary>Every Draft text request, in order (ADR 0030).</summary>
    public List<AiDraftRequest> DraftRequests { get; } = [];

    /// <summary>The model's answer to every Draft text call; failures use <see cref="Failure"/> / <see cref="FailTimes"/>.</summary>
    public AiExtractResult DraftResult { get; set; } = Answer("""{ "text": "Dear customer, your invoice is attached." }""");

    public Task<AiExtractResult> DraftAsync(AiDraftRequest request, CancellationToken ct)
    {
        lock (_requests)
        {
            DraftRequests.Add(request);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(DraftResult);
    }

    /// <summary>Every Run AI prompt request, in order (ADR 0089).</summary>
    public List<AiPromptRequest> PromptRequests { get; } = [];

    /// <summary>The model's answer to every Run AI prompt call; failures use <see cref="Failure"/> / <see cref="FailTimes"/>.</summary>
    public AiExtractResult PromptResult { get; set; } = Answer("""{ "urgency": "low" }""");

    public Task<AiExtractResult> PromptAsync(AiPromptRequest request, CancellationToken ct)
    {
        lock (_requests)
        {
            PromptRequests.Add(request);
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(PromptResult);
    }

    /// <summary>Every Check data with AI request, in order (ADR 0091).</summary>
    public List<AiCheckRequest> CheckRequests { get; } = [];

    /// <summary>The model's answer to every Check data with AI call; failures use <see cref="Failure"/> / <see cref="FailTimes"/>.</summary>
    public AiExtractResult CheckResult { get; set; } = Answer("""{ "findings": [] }""");

    public Task<AiExtractResult> CheckAsync(AiCheckRequest request, CancellationToken ct)
    {
        lock (_requests)
        {
            CheckRequests.Add(request);
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(CheckResult);
    }

    /// <summary>Every Redact data request, in order (ADR 0094).</summary>
    public List<AiRedactRequest> RedactRequests { get; } = [];

    /// <summary>The model's answer to every Redact data call; failures use <see cref="Failure"/> / <see cref="FailTimes"/>.</summary>
    public AiExtractResult RedactResult { get; set; } = Answer("""{ "findings": [] }""");

    public Task<AiExtractResult> RedactAsync(AiRedactRequest request, CancellationToken ct)
    {
        lock (_requests)
        {
            RedactRequests.Add(request);
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(RedactResult);
    }

    public Task<AiExtractResult> RunAsync(AiExtractRequest request, CancellationToken ct)
    {
        lock (_requests)
        {
            _requests.Add(request);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(Result);
    }
}
