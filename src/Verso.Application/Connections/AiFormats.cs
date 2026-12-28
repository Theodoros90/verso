using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;

namespace Verso.Application.Connections;

/// <summary>
/// The request and answer formats of the providers that don't take chat completions (ADR 0088, section 4): Anthropic Messages, Gemini generateContent,
/// Bedrock Converse, and a custom REST endpoint's own form (ADR 0087 addendum 1). A request comes in as the chat request <see cref="AiRequestForm.Apply"/> has already adjusted; the prompts and the fields asked for never
/// change. An answer comes out as the same result and codes as a chat answer. Any reason to stop that isn't known counts as a failure.
/// </summary>
public static class AiFormats
{
    /// <summary>The path below the provider's root, and the body.</summary>
    public static (string Path, string Body) Request(string? provider, string address, string project, string model, JsonObject chat, string template = "")
    {
        ArgumentNullException.ThrowIfNull(chat);
        var json = AiRequestForm.Pictures(chat).Count > 0 ? AiRequestForm.PictureJson : null; // without pictures the body stays exactly as before
        return provider switch
        {
            AiProviders.Anthropic => ("/messages", Anthropic(chat, address).ToJsonString(json)),
            AiProviders.GoogleGemini => ($"/projects/{project}/locations/{address}/publishers/google/models/{model}:generateContent", Gemini(chat).ToJsonString(json)),
            AiProviders.AwsBedrock => ($"/model/{Uri.EscapeDataString(model)}/converse", Converse(chat).ToJsonString(json)),
            AiProviders.CustomRest => (new Uri(address).AbsolutePath, Custom(chat, model, template).ToJsonString()),
            _ => (ExtractFieldsStep.ChatPath, chat.ToJsonString(json)),
        };
    }

    public static AiExtractResult Interpret(string? provider, JsonElement? body, long durationMs, string answerPath = "") => provider switch
    {
        AiProviders.Anthropic => FromAnthropic(body, durationMs),
        AiProviders.GoogleGemini => FromGemini(body, durationMs),
        AiProviders.AwsBedrock => FromConverse(body, durationMs),
        AiProviders.CustomRest => FromCustom(body, answerPath, durationMs),
        _ => AiExtractService.Interpret(body, durationMs),
    };

    private static JsonObject Anthropic(JsonObject chat, string address)
    {
        var (system, turns) = Split(chat);
        // No temperature: this version of the API refuses it for every model.
        return new JsonObject
        {
            ["model"] = chat["model"]!.DeepClone(),
            ["max_tokens"] = Limit(chat),
            ["system"] = system,
            ["messages"] = new JsonArray([.. turns.Select(t => (JsonNode)new JsonObject { ["role"] = t.Assistant ? "assistant" : "user", ["content"] = AnthropicContent(t) })]),
            ["output_config"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = Schema(chat).DeepClone() } },
            ["inference_geo"] = address,
        };
    }

    private static JsonNode AnthropicContent(Turn turn) => turn.Pictures.Count == 0 ? JsonValue.Create(turn.Text) : new JsonArray(
        [.. turn.Pictures.Select(p => (JsonNode)new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/png", ["data"] = p } }),
        new JsonObject { ["type"] = "text", ["text"] = turn.Text }]);

    private static JsonObject Gemini(JsonObject chat)
    {
        var (system, turns) = Split(chat);
        var config = new JsonObject { ["maxOutputTokens"] = Limit(chat), ["responseMimeType"] = "application/json", ["responseSchema"] = GeminiSchema(Schema(chat)) };
        if (chat["temperature"] is { } temperature)
        {
            config["temperature"] = temperature.DeepClone();
        }

        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = Text(system) },
            ["contents"] = new JsonArray([.. turns.Select(t => (JsonNode)new JsonObject { ["role"] = t.Assistant ? "model" : "user", ["parts"] = Parts(t, p => new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/png", ["data"] = p } }) })]),
            ["generationConfig"] = config,
        };
    }

    private static JsonObject Converse(JsonObject chat)
    {
        var (system, turns) = Split(chat);
        var inference = new JsonObject { ["maxTokens"] = Limit(chat) };
        if (chat["temperature"] is { } temperature)
        {
            inference["temperature"] = temperature.DeepClone();
        }

        return new JsonObject
        {
            ["system"] = Text(system),
            ["messages"] = new JsonArray([.. turns.Select(t => (JsonNode)new JsonObject { ["role"] = t.Assistant ? "assistant" : "user", ["content"] = Parts(t, p => new JsonObject { ["image"] = new JsonObject { ["format"] = "png", ["source"] = new JsonObject { ["bytes"] = p } } }) })]),
            ["inferenceConfig"] = inference,
            ["outputConfig"] = new JsonObject
            {
                ["textFormat"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["structure"] = new JsonObject
                    {
                        ["jsonSchema"] = new JsonObject { ["name"] = chat["response_format"]!["json_schema"]!["name"]!.DeepClone(), ["schema"] = Schema(chat).ToJsonString() }, // a string
                    },
                },
            },
        };
    }

    private static JsonObject Custom(JsonObject chat, string model, string template)
    {
        var (system, turns) = Split(chat);
        return AiRestTemplate.Fill(template, model, system, [.. turns.Select(t => (t.Assistant, t.Text))], chat["messages"]!.AsArray(), Schema(chat), Limit(chat));
    }

    /// <summary>The answer is the JSON object itself, or a string that holds it. Such an endpoint has no known way to say that it refused or stopped early.</summary>
    private static AiExtractResult FromCustom(JsonElement? body, string path, long durationMs)
    {
        var value = AiRestTemplate.Read(body, path);
        return value.ValueKind == JsonValueKind.Object
            ? AiExtractResult.Success(value, durationMs)
            : Answer(value.ValueKind == JsonValueKind.String ? value.GetString() : null, durationMs, (null, null));
    }

    private static JsonArray Text(string text) => new(new JsonObject { ["text"] = text });

    private static JsonArray Parts(Turn turn, Func<string, JsonNode> picture) => new([.. turn.Pictures.Select(picture), new JsonObject { ["text"] = turn.Text }]);

    /// <param name="Pictures">PNG pictures as base64 (ADR 0090), sent before the text.</param>
    private sealed record Turn(bool Assistant, string Text, IReadOnlyList<string> Pictures);

    private static int Limit(JsonObject chat) => (chat["max_completion_tokens"] ?? chat["max_tokens"])!.GetValue<int>();

    private static JsonObject Schema(JsonObject chat) => chat["response_format"]!["json_schema"]!["schema"]!.AsObject();

    private static (string System, List<Turn> Turns) Split(JsonObject chat)
    {
        var system = new List<string>();
        var turns = new List<Turn>();
        foreach (var message in chat["messages"]!.AsArray())
        {
            var (text, pictures) = AiRequestForm.Read(message);
            var role = message!["role"]!.GetValue<string>();
            if (role == "system")
            {
                system.Add(text);
            }
            else
            {
                turns.Add(new Turn(role == "assistant", text, pictures));
            }
        }

        return (string.Join("\n\n", system), turns);
    }

    /// <summary>Google's own schema form: one type in capitals, "may be empty" as <c>nullable</c>, and no <c>additionalProperties</c>.</summary>
    private static JsonObject GeminiSchema(JsonObject schema)
    {
        var types = schema["type"] is JsonArray several ? [.. several.Select(t => t!.GetValue<string>())] : new List<string> { schema["type"]!.GetValue<string>() };
        var result = new JsonObject { ["type"] = types.Single(t => t != "null").ToUpperInvariant() };
        if (types.Contains("null"))
        {
            result["nullable"] = true;
        }

        foreach (var name in new[] { "description", "enum", "required" })
        {
            if (schema[name] is { } value)
            {
                // Google's enum holds text only; "may be empty" is said by nullable.
                result[name] = name == "enum" ? new JsonArray([.. value.AsArray().Where(v => v is not null).Select(v => v!.DeepClone())]) : value.DeepClone();
            }
        }

        if (schema["properties"] is JsonObject properties)
        {
            result["properties"] = new JsonObject(properties.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)GeminiSchema(p.Value!.AsObject()))));
        }

        if (schema["items"] is JsonObject items)
        {
            result["items"] = GeminiSchema(items);
        }

        return result;
    }

    private static AiExtractResult FromAnthropic(JsonElement? body, long durationMs)
    {
        var root = body ?? default;
        var tokens = Tokens(Get(root, "usage"), "input_tokens", "output_tokens");
        return String(root, "stop_reason") switch
        {
            "end_turn" or "stop_sequence" => Answer(TextOf(Get(root, "content"), b => String(b, "type") == "text"), durationMs, tokens),
            "refusal" => Failed("ai.refused", false, durationMs, tokens),
            "max_tokens" => Failed("ai.answer_truncated", false, durationMs, tokens),
            "schema_enforcement_failed" => Failed("ai.bad_answer", true, durationMs, tokens), // a second try can work
            _ => Failed("ai.bad_answer", false, durationMs, tokens),
        };
    }

    private static AiExtractResult FromGemini(JsonElement? body, long durationMs)
    {
        var root = body ?? default;
        var tokens = Tokens(Get(root, "usageMetadata"), "promptTokenCount", "candidatesTokenCount");
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Failed("ai.bad_answer", false, durationMs, tokens);
        }

        var candidates = Get(root, "candidates");
        if (candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
        {
            return Failed("ai.content_filtered", false, durationMs, tokens); // the prompt itself was blocked
        }

        const string prefix = "FINISH_REASON_"; // Google documents the reasons with and without it
        var reason = String(candidates[0], "finishReason") ?? "";
        return (reason.StartsWith(prefix, StringComparison.Ordinal) ? reason[prefix.Length..] : reason) switch
        {
            "STOP" => Answer(TextOf(Get(Get(candidates[0], "content"), "parts"), p => Get(p, "thought").ValueKind != JsonValueKind.True), durationMs, tokens),
            "MAX_TOKENS" => Failed("ai.answer_truncated", false, durationMs, tokens),
            "SAFETY" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "RECITATION" => Failed("ai.content_filtered", false, durationMs, tokens),
            _ => Failed("ai.bad_answer", false, durationMs, tokens),
        };
    }

    private static AiExtractResult FromConverse(JsonElement? body, long durationMs)
    {
        var root = body ?? default;
        var tokens = Tokens(Get(root, "usage"), "inputTokens", "outputTokens");
        return String(root, "stopReason") switch
        {
            "end_turn" or "stop_sequence" => Answer(TextOf(Get(Get(Get(root, "output"), "message"), "content"), _ => true), durationMs, tokens),
            "content_filtered" or "guardrail_intervened" => Failed("ai.content_filtered", false, durationMs, tokens),
            "refusal" => Failed("ai.refused", false, durationMs, tokens),
            "max_tokens" => Failed("ai.answer_truncated", false, durationMs, tokens),
            "malformed_model_output" => Failed("ai.bad_answer", true, durationMs, tokens),
            _ => Failed("ai.bad_answer", false, durationMs, tokens),
        };
    }

    private static AiExtractResult Answer(string? text, long durationMs, (int? Prompt, int? Answer) tokens) =>
        ExtractFieldsStep.ParseAnswer(text) is { } answer
            ? AiExtractResult.Success(answer, durationMs) with { PromptTokens = tokens.Prompt, AnswerTokens = tokens.Answer }
            : Failed("ai.bad_answer", false, durationMs, tokens);

    private static AiExtractResult Failed(string code, bool retryable, long durationMs, (int? Prompt, int? Answer) tokens) =>
        AiExtractResult.Failure(code, retryable, durationMs) with { PromptTokens = tokens.Prompt, AnswerTokens = tokens.Answer };

    /// <summary>The <c>text</c> of the wanted parts, joined; parts without text (hidden reasoning) are skipped.</summary>
    private static string? TextOf(JsonElement parts, Func<JsonElement, bool> wanted) =>
        parts.ValueKind != JsonValueKind.Array ? null : string.Concat(parts.EnumerateArray().Where(wanted).Select(p => String(p, "text")));

    private static JsonElement Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement element, string name) => Get(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static (int? Prompt, int? Answer) Tokens(JsonElement usage, string prompt, string answer)
    {
        int? Count(string name) => Get(usage, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var count) ? count : null;
        return (Count(prompt), Count(answer));
    }
}
