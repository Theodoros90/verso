using System.Globalization;
using System.Text;
using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.Application.Connections;

/// <summary>
/// One model call of the Extract fields step (ADR 0027). <see cref="DocumentText"/> is the document's text (already limited); it is never logged or stored.
/// The connection fixes the host; the step posts to its base address + <see cref="ExtractFieldsStep.ChatPath"/>.
/// </summary>
public sealed record AiExtractRequest(string ConnectionKey, string Model, IReadOnlyList<ExtractField> Fields, string DocumentText, TimeSpan Timeout)
{
    /// <summary>The document text is customer data: never printed.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Fields = {Fields?.Count ?? 0}, DocumentText = [{DocumentText?.Length ?? 0} characters redacted], Timeout = {Timeout}");
        return true;
    }
}

/// <summary>One model call of the Classify document step (ADR 0028): same rules as <see cref="AiExtractRequest"/>, the answer is a category.</summary>
public sealed record AiClassifyRequest(string ConnectionKey, string Model, IReadOnlyList<DocumentCategory> Categories, string DocumentText, TimeSpan Timeout)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Categories = {Categories?.Count ?? 0}, DocumentText = [{DocumentText?.Length ?? 0} characters redacted], Timeout = {Timeout}");
        return true;
    }
}

/// <summary>One model call of the Draft text step (ADR 0030): the author's instructions and the facts read from the run data; the answer is a draft.</summary>
public sealed record AiDraftRequest(string ConnectionKey, string Model, string Instructions, IReadOnlyList<DraftFact> Facts, int MaxWords, TimeSpan Timeout)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Facts = [{Facts?.Count ?? 0} redacted], MaxWords = {MaxWords}, Timeout = {Timeout}");
        return true;
    }
}

/// <summary>
/// The outcome of a model call. <see cref="Answer"/> is the model's JSON object (not yet checked by Verso): callers check it and never log it.
/// <see cref="Message"/> is Verso's own wording for <see cref="Code"/>, never the server's text, the address or a secret.
/// </summary>
public sealed record AiExtractResult(string? Code, string? Message, bool Retryable, JsonElement? Answer, long DurationMs)
{
    public bool Ok => Code is null;

    public static AiExtractResult Success(JsonElement answer, long durationMs) => new(null, null, false, answer, durationMs);

    public static AiExtractResult Failure(string code, bool retryable, long durationMs = 0) => new(code, AiExtractMessages.For(code), retryable, null, durationMs);

    /// <summary>The answer is document data: ToString shows only its kind.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Code = {Code}, Retryable = {Retryable}, Answer = {(Answer is { } a ? $"[{a.ValueKind} redacted]" : "null")}, DurationMs = {DurationMs}");
        return true;
    }
}

/// <summary>
/// The text of the run's document, or why there is none. A <c>extract.*</c> problem is a data fault (the step leaves by 'failed'); an <c>ocr.*</c> problem
/// is technical (OCR is not set up, ran out of time or failed: the run fails, ADR 0068). <see cref="Ocr"/> is set when any page was read through OCR.
/// </summary>
public sealed record DocumentText(string? Text, int Pages, int Characters, bool Truncated, string? Problem)
{
    /// <summary>What OCR did, when the text (or part of it) comes from OCR (ADR 0068); null for a digital document.</summary>
    public OcrSummary? Ocr { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Text = [{Text?.Length ?? 0} characters redacted], Pages = {Pages}, Characters = {Characters}, Truncated = {Truncated}, Problem = {Problem}, Ocr = {Ocr}");
        return true;
    }
}

/// <summary>
/// What OCR did for one document (ADR 0068); counts and numbers only, never text. <paramref name="Pages"/> were read, <paramref name="Skipped"/> lists the
/// pages that could not be (page number and <c>ocr_page_unsupported</c> / <c>ocr_image_too_large</c>), <paramref name="LeftOut"/> pages were beyond
/// <see cref="Rendering.OcrOptions.MaxPages"/>. <paramref name="MeanConfidence"/> is over the pages read, <paramref name="LowestConfidence"/> the lowest page;
/// <paramref name="LowConfidence"/> is true when that page is under <see cref="Rendering.OcrOptions.MinConfidence"/>.
/// </summary>
public sealed record OcrSummary(int Pages, IReadOnlyList<OcrSkippedPage> Skipped, int LeftOut, double MeanConfidence, double LowestConfidence, bool LowConfidence, string Languages, long DurationMs);

/// <summary>A page OCR could not read (ADR 0068): its 1-based number and why.</summary>
public sealed record OcrSkippedPage(int Page, string Code);

/// <summary>Worker side of the AI steps (Extract fields, ADR 0027; Classify document, ADR 0028): reads the document's text and asks the model (Worker only).</summary>
public interface IAiExtract
{
    /// <summary>
    /// The text of a staged file by its canonical extension (.pdf, .txt, .csv, .xml, .json, .png, .jpg, .tif). Scanned PDF pages and images are read through OCR
    /// when the Worker has it (ADR 0068); anything else is unsupported.
    /// </summary>
    Task<DocumentText> ReadTextAsync(byte[] content, string extension, CancellationToken ct);

    Task<AiExtractResult> RunAsync(AiExtractRequest request, CancellationToken ct);

    /// <summary>Asks the model for one category; the result's answer is the model's JSON object (read with <see cref="ClassifyDocumentStep.Read"/>).</summary>
    Task<AiExtractResult> ClassifyAsync(AiClassifyRequest request, CancellationToken ct);

    /// <summary>Asks the model for a draft; the result's answer is the model's JSON object (read with <see cref="DraftTextStep.Read"/>).</summary>
    Task<AiExtractResult> DraftAsync(AiDraftRequest request, CancellationToken ct);
}

/// <summary>Posts one JSON body with <c>HttpClient</c> (Infrastructure, Worker only) through the guards of every API call: https only, no redirects, no blocked addresses.</summary>
public interface IAiChatSender
{
    /// <summary>A 2xx JSON answer is a success with its body; HTTP 404 is a success without one; everything else a failure code of ADR 0021.</summary>
    Task<ApiFetchResult> PostAsync(ApiConnectionSettings settings, string path, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct);
}

public static class AiExtractMessages
{
    public static string For(string code) => code switch
    {
        "ai.endpoint_not_found" => "The model server has no chat endpoint at the connection's address (HTTP 404). Its base address should be the server's OpenAI-compatible root, usually ending in /v1.",
        "ai.bad_answer" => "The model did not answer with the JSON object the step asked for. Check that the model server supports JSON-schema answers, or try another model.",
        "ai.answer_truncated" => "The model's answer was cut off before it was complete. Ask for fewer fields.",
        "api.client_error" => "The model server rejected the request (an HTTP 4xx answer). Check the model name.",
        "api.response_too_large" => "The model server's answer is larger than the step allows.",
        "api.not_json" => "The model server answered with something that is not JSON.",
        _ => ApiFetchMessages.For(code),
    };
}
