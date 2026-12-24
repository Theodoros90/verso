using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Verso.Application.Executions;
using Verso.Rendering.Binding;

namespace Verso.Application.Forms;

/// <summary>
/// Keys for customer form links (ADR 0071), derived from <c>Secrets:MasterKey</c> with their own labels: the link token of a request id (the Worker
/// makes it; it can make it again on a resume) and the tag of a proof-of-work challenge (the API signs and checks it).
/// </summary>
public interface IFormLinkKeys
{
    /// <summary>False when no usable master key is configured; <see cref="Token"/> and <see cref="Tag"/> then throw.</summary>
    bool IsConfigured { get; }

    /// <summary>The link's token: 43 base64url characters.</summary>
    string Token(Guid requestId);

    /// <summary>The HMAC tag of a challenge's text: 43 base64url characters.</summary>
    string Tag(string text);
}

/// <summary>Settings of customer forms (ADR 0071), section <c>PublicForms</c>. The API reads Enabled and the limits; the Worker reads BaseUrl.</summary>
public sealed class PublicFormOptions
{
    public const string Section = "PublicForms";

    /// <summary>The public endpoints answer only while this is true (after the reverse proxy is set up).</summary>
    public bool Enabled { get; set; }

    /// <summary>The address the customer's link starts with, such as <c>https://forms.bank.example</c> (https; the page is <c>/f/{token}</c>).</summary>
    public string BaseUrl { get; set; } = "";

    public int PerAddressPerMinute { get; set; } = 10;
    public int ProofOfWorkBits { get; set; } = 16;
    public int DailyCapPerWorkflow { get; set; } = 500;
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>Rules shared by the Create form link step, the public endpoints and the Worker's expiry pass (ADR 0071).</summary>
public static partial class FormLinks
{
    /// <summary>The page a link opens: <c>{BaseUrl}/f/{token}</c>.</summary>
    public const string PagePath = "/f/";

    /// <summary>The run key of a form's run: this prefix plus the request id (<c>N</c> format).</summary>
    public const string RunKeyPrefix = "form:";

    public const string TestToken = "test-link";

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenPattern();

    public static bool IsToken(string? token) => token is not null && TokenPattern().IsMatch(token);

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public static string Base64Url(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The link for a token, or null when <paramref name="baseUrl"/> is not an absolute https address.</summary>
    public static string? Url(string baseUrl, string token) =>
        Uri.TryCreate(baseUrl?.Trim().TrimEnd('/'), UriKind.Absolute, out var b) && b.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(b.Query) && string.IsNullOrEmpty(b.Fragment)
            ? b.GetLeftPart(UriPartial.Path).TrimEnd('/') + PagePath + token
            : null;

    /// <summary>
    /// Whether SHA-256 of <c>challenge:nonce</c> starts with <paramref name="bits"/> zero bits: the browser's proof of work (ADR 0071).
    /// </summary>
    public static bool Solves(string challenge, string nonce, int bits)
    {
        if (nonce.Length is 0 or > 32 || !nonce.All(char.IsAsciiLetterOrDigit))
        {
            return false;
        }

        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(challenge + ":" + nonce));
        for (var i = 0; i < bits; i++)
        {
            if ((hash[i / 8] & (0x80 >> (i % 8))) != 0)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Settings and rules of the Create form link step (ADR 0071).</summary>
public static class CreateFormLinkStep
{
    public const string Created = "created";
    public const string Failed = "failed";

    /// <summary><c>{ requestId, workflowKey, expiresAt }</c>: never the token, the link or a carried value.</summary>
    public const string FormLinkCreatedAction = "FormLinkCreated";

    public const int DefaultExpiresDays = 7;
    public const int MaxExpiresDays = 30;
    public const string DefaultResultName = "formLink";

    public static string Setting(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    public static int ExpiresDays(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("expiresDays", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var days)
            ? Math.Clamp(days, 1, MaxExpiresDays)
            : DefaultExpiresDays;

    public static string ResultName(JsonElement config) => Setting(config, "resultName") is { Length: > 0 } name ? name : DefaultResultName;

    /// <summary>The carried values: <c>name = data.path</c> lines as Query database's parameters.</summary>
    public static (IReadOnlyList<(string Name, string Path)> Items, string? Problem) ParseCarry(string text)
    {
        var (items, problem) = DatabaseQueryStep.ParseParameters(text);
        return problem is null ? (items, null) : (items, problem.Replace("parameter", "carried value", StringComparison.Ordinal).Replace("Parameter", "Carried value", StringComparison.Ordinal).Replace(", without the @", "", StringComparison.Ordinal));
    }

    /// <summary>The carried values from the run data, as a JSON object, or the issues (names and paths, never values).</summary>
    public static (JsonObject Values, List<(string Code, string Message, string Field)> Issues) ResolveCarry(IReadOnlyList<(string Name, string Path)> items, JsonElement data)
    {
        var values = new JsonObject();
        var issues = new List<(string, string, string)>();
        foreach (var (name, path) in items)
        {
            if (!DataPath.TryResolve(data, path, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                issues.Add(("form_link.value_missing", $"Carried value '{name}': the data has no value at '{path}'.", path));
            }
            else if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                issues.Add(("form_link.value_invalid", $"Carried value '{name}': '{path}' is a list or a group; a carried value must be a plain value.", path));
            }
            else
            {
                values[name] = JsonNode.Parse(value.GetRawText());
            }
        }

        return (values, issues);
    }
}

/// <summary>What the Worker needs to make customer form links (ADR 0071): the key and the address the links start with.</summary>
public sealed class FormLinkSettings(IFormLinkKeys keys, Microsoft.Extensions.Options.IOptions<PublicFormOptions> options)
{
    public IFormLinkKeys Keys => keys;

    public string BaseUrl => options.Value.BaseUrl;
}
