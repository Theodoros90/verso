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
    /// <summary>The scanned pages as PNG pictures, for a step that also reads handwriting (ADR 0090); empty otherwise. Customer data like the text.</summary>
    public IReadOnlyList<byte[]> Pictures { get; init; } = [];

    /// <summary>The run and step that ask, for the connection's permissions and the audit (ADR 0087).</summary>
    public AiUse? Use { get; init; }

    /// <summary>The document text is customer data: never printed.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Fields = {Fields?.Count ?? 0}, DocumentText = [{DocumentText?.Length ?? 0} characters redacted], Pictures = [{Pictures?.Count ?? 0} redacted], Timeout = {Timeout}");
        return true;
    }
}

/// <summary>One model call of the Classify document step (ADR 0028): same rules as <see cref="AiExtractRequest"/>, the answer is a category.</summary>
public sealed record AiClassifyRequest(string ConnectionKey, string Model, IReadOnlyList<DocumentCategory> Categories, string DocumentText, TimeSpan Timeout)
{
    /// <summary>The run and step that ask, for the connection's permissions and the audit (ADR 0087).</summary>
    public AiUse? Use { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Categories = {Categories?.Count ?? 0}, DocumentText = [{DocumentText?.Length ?? 0} characters redacted], Timeout = {Timeout}");
        return true;
    }
}

/// <summary>One model call of the Draft text step (ADR 0030): the author's instructions and the facts read from the run data; the answer is a draft.</summary>
public sealed record AiDraftRequest(string ConnectionKey, string Model, string Instructions, IReadOnlyList<DraftFact> Facts, int MaxWords, TimeSpan Timeout)
{
    /// <summary>The run and step that ask, for the connection's permissions and the audit (ADR 0087).</summary>
    public AiUse? Use { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Facts = [{Facts?.Count ?? 0} redacted], MaxWords = {MaxWords}, Timeout = {Timeout}");
        return true;
    }
}

/// <summary>
/// One model call of the Run AI prompt step (ADR 0089): the author's prompt, the declared answer fields, the values the prompt names and maybe the document's
/// text. The values and the text are customer data: never printed.
/// </summary>
public sealed record AiPromptRequest(string ConnectionKey, string Model, string Prompt, IReadOnlyList<ExtractField> Fields, IReadOnlyList<PromptValue> Values, string? DocumentText, TimeSpan Timeout)
{
    /// <summary>The run and step that ask, for the connection's permissions and the audit (ADR 0087).</summary>
    public AiUse? Use { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Fields = {Fields?.Count ?? 0}, Values = [{Values?.Count ?? 0} redacted], DocumentText = [{DocumentText?.Length ?? 0} characters redacted], Timeout = {Timeout}");
        return true;
    }
}

/// <summary>
/// One model call of Check data with AI (ADR 0091): the author's notes, the kinds of problem to look for, the data at the chosen paths and what Verso's own
/// rules already found. The data is customer data: never printed.
/// </summary>
public sealed record AiCheckRequest(string ConnectionKey, string Model, string Instructions, IReadOnlyList<string> Kinds, IReadOnlyList<PromptValue> Values, IReadOnlyList<DataFinding> Found, TimeSpan Timeout)
{
    /// <summary>The run and step that ask, for the connection's permissions and the audit (ADR 0087).</summary>
    public AiUse? Use { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Kinds = {Kinds?.Count ?? 0}, Values = [{Values?.Count ?? 0} redacted], Found = {Found?.Count ?? 0}, Timeout = {Timeout}");
        return true;
    }
}

/// <summary>One model call of Redact data (ADR 0094): the author's notes and the values, with what the rules found already masked. The rest is customer data: never printed.</summary>
public sealed record AiRedactRequest(string ConnectionKey, string Model, string Instructions, IReadOnlyList<PromptValue> Values, TimeSpan Timeout)
{
    /// <summary>The run and step that ask, for the connection's permissions (ADR 0087).</summary>
    public AiUse? Use { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Model = {Model}, Values = [{Values?.Count ?? 0} redacted], Timeout = {Timeout}");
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

    /// <summary>The AI connection's provider (ADR 0087); null for an API connection of the older setup or the Development model.</summary>
    public string? Provider { get; init; }

    /// <summary>Tokens of the request and the answer, when the server reports them.</summary>
    public int? PromptTokens { get; init; }

    public int? AnswerTokens { get; init; }

    /// <summary>The document or text itself was blocked or declined: the step leaves by 'failed' instead of failing the run (ADR 0087).</summary>
    public bool Declined => Code is "ai.content_filtered" or "ai.refused";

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

    /// <summary>The scanned pages as PNG pictures, in page order (ADR 0090); only from <see cref="IAiExtract.ReadWithPicturesAsync"/>.</summary>
    public IReadOnlyList<byte[]> Pictures { get; init; } = [];

    /// <summary>Scanned pages beyond <see cref="ExtractFieldsStep.MaxPictures"/>, which were not sent as pictures.</summary>
    public int PicturesLeftOut { get; init; }

    /// <summary>With pictures: all text Verso read itself (the PDF's own text and OCR), to tell which values only the model read. Never sent.</summary>
    public string? OwnText { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Text = [{Text?.Length ?? 0} characters redacted], Pages = {Pages}, Characters = {Characters}, Truncated = {Truncated}, Problem = {Problem}, Ocr = {Ocr}, Pictures = [{Pictures?.Count ?? 0} redacted], PicturesLeftOut = {PicturesLeftOut}");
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

    /// <summary>
    /// As <see cref="ReadTextAsync"/>, but scanned pages (at most <see cref="ExtractFieldsStep.MaxPictures"/>) also come back as pictures for a vision model,
    /// and <see cref="DocumentText.Text"/> then holds only the text of the other pages, maybe none (ADR 0090). Without scanned pages the result is the same.
    /// </summary>
    Task<DocumentText> ReadWithPicturesAsync(byte[] content, string extension, CancellationToken ct);

    Task<AiExtractResult> RunAsync(AiExtractRequest request, CancellationToken ct);

    /// <summary>Asks the model for one category; the result's answer is the model's JSON object (read with <see cref="ClassifyDocumentStep.Read"/>).</summary>
    Task<AiExtractResult> ClassifyAsync(AiClassifyRequest request, CancellationToken ct);

    /// <summary>Asks the model for a draft; the result's answer is the model's JSON object (read with <see cref="DraftTextStep.Read"/>).</summary>
    Task<AiExtractResult> DraftAsync(AiDraftRequest request, CancellationToken ct);

    /// <summary>Asks the model the author's prompt; the result's answer is the model's JSON object (check it with <see cref="AiPromptStep.Check"/>).</summary>
    Task<AiExtractResult> PromptAsync(AiPromptRequest request, CancellationToken ct);

    /// <summary>Asks the model what looks wrong in the data; the result's answer is the model's JSON object (read with <see cref="AiCheckStep.Read"/>).</summary>
    Task<AiExtractResult> CheckAsync(AiCheckRequest request, CancellationToken ct);

    /// <summary>Asks a model inside the bank for the personal details in the values; the result's answer is the model's JSON object (read with <see cref="RedactDataStep.Read"/>).</summary>
    Task<AiExtractResult> RedactAsync(AiRedactRequest request, CancellationToken ct);
}

/// <summary>Posts one JSON body with <c>HttpClient</c> (Infrastructure, Worker only) through the guards of every API call: https only, no redirects, no blocked addresses.</summary>
public interface IAiChatSender
{
    /// <summary>A 2xx JSON answer is a success with its body; HTTP 404 is a success without one; everything else a failure code of ADR 0021.</summary>
    Task<ApiFetchResult> PostAsync(ApiConnectionSettings settings, string path, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct);
}

/// <summary>The sender with the guards of every API call, also where Development replaces <see cref="IAiChatSender"/> with a local model (ADR 0087).</summary>
public interface IGuardedAiChatSender : IAiChatSender;

public static class AiExtractMessages
{
    public static string For(string code) => code switch
    {
        "ai.endpoint_not_found" => "The model server has no chat endpoint at the connection's address (HTTP 404). The address should be the server's OpenAI-compatible root, usually ending in /v1, or for a custom REST endpoint its whole address.",
        "ai.bad_answer" => "The model did not answer with the JSON object the step asked for. Check that the model server supports JSON-schema answers (and, for a custom REST endpoint, where the answer is in the reply), or try another model.",
        "ai.answer_truncated" => "The model's answer was cut off before it was complete. Ask for fewer fields.",
        "ai.cloud_disabled" => "Sending to cloud AI providers is switched off on the Worker (AiConnections:CloudEnabled).",
        "ai.provider_not_enabled" => "This cloud AI provider is not on the Worker's list of approved providers (AiConnections:CloudProviders).",
        "ai.use_not_allowed" => "This AI connection doesn't allow this use. An administrator chooses the workflows and features that may use it in Configuration, Connections.",
        "redact.cloud_not_allowed" => "Redact data sends text before it is fully masked, so it never uses a cloud AI provider. Choose a model on the bank's own servers.",
        "ai.model_not_allowed" => "This model is not on the AI connection's list of approved models.",
        "ai.pictures_not_supported" => "This model can't be sent pictures. An administrator marks the models that read pictures on the AI connection; a custom REST endpoint and an API connection of the older setup can't send them.",
        "ai.address_not_internal" => "The model server's address is not inside the bank. A self-hosted server needs a private address, or its network in AiConnections:InternalNetworks; a cloud provider needs an AI connection of that provider.",
        "ai.schema_too_large" => $"The step asks for more fields than the model takes, counting each list and its columns (Azure OpenAI: {AiModelClient.MaxSchemaProperties}; Claude and Bedrock models: {AiModelClient.MaxEmptyValues}, unless the connection marks the model as accepting large forms). Ask for fewer.",
        "ai.content_filtered" => "The AI provider's content filter blocked the text or the answer.",
        "ai.refused" => "The model declined to answer.",
        "api.token_failed" => "The sign-in to the AI provider failed (the client id, the key, the secret or the tenant was refused).",
        "api.client_error" => "The model server rejected the request (an HTTP 4xx answer). Check the model name and, for a custom REST endpoint, the request.",
        "api.response_too_large" => "The model server's answer is larger than the step allows.",
        "api.not_json" => "The model server answered with something that is not JSON.",
        _ => ApiFetchMessages.For(code),
    };
}
