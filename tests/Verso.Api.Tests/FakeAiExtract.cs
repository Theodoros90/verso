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

    public DocumentText ReadText(byte[] content, string extension)
    {
        switch (extension)
        {
            case ".pdf":
                return PdfText is null
                    ? new DocumentText(null, 1, 0, false, "extract.no_text")
                    : Limited(PdfText, 1);
            case ".txt" or ".csv" or ".xml" or ".json":
                return Limited(Encoding.UTF8.GetString(content), 0);
            default:
                return new DocumentText(null, 0, 0, false, "extract.unsupported_type");
        }

        static DocumentText Limited(string text, int pages)
        {
            var (limited, truncated) = ExtractFieldsStep.Limit(text);
            return new DocumentText(limited, pages, text.Length, truncated, null);
        }
    }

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
