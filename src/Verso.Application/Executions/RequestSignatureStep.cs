using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Workflows;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Request e-signature step (ADR 0042). An empty <c>connection</c> keeps the step simulated (every step saved before): it takes
/// <c>submitted</c>. A real step sends one DocuSign envelope and waits; it leaves by <c>signed</c>, <c>not-signed</c> or <c>failed</c>. No message here
/// contains a data value: only data paths, line numbers and the names of rules.
/// </summary>
public static partial class RequestSignatureStep
{
    public const string Submitted = "submitted";
    public const string SignedPort = "signed";
    public const string NotSigned = "not-signed";
    public const string Failed = "failed";

    public const string OrderSequential = "sequential";
    public const string OrderAny = "any";

    public const int MaxSigners = 10;
    public const int MaxRecipientsText = 2000;
    public const int MaxSubjectLength = 100;
    public const int MaxSubjectTemplateLength = 200;
    public const int MaxMessageLength = 1000;
    public const int MaxNameLength = 100;
    public const int MaxEmailLength = 100;
    public const int MaxAnchorLength = 30;
    public const string AnchorPlaceholder = "{n}";

    /// <summary>Verso's own due time is the envelope's expiry plus this: by then DocuSign has voided an unsigned envelope.</summary>
    public static readonly TimeSpan DueGrace = TimeSpan.FromDays(1);

    /// <summary>The largest document sent (DocuSign's own limit).</summary>
    public const long MaxDocumentBytes = 25L * 1024 * 1024;

    /// <summary>The name of the hidden envelope custom field that carries <see cref="RequestKey"/>.</summary>
    public const string CustomFieldName = "verso-request";

    public static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    /// <summary>The signature connection key, or empty for a simulated step.</summary>
    public static string Connection(JsonElement config) => Text(config, "connection").Trim();

    public static bool IsReal(JsonElement config) => Connection(config).Length > 0;

    /// <summary>The step's outputs, from its settings: a real step's or a simulated step's. Mirrored by <c>signaturePorts</c> in the designer.</summary>
    public static IReadOnlyList<PortDto> Ports(JsonElement config) => IsReal(config)
        ? [new PortDto(SignedPort, "Signed", true), new PortDto(NotSigned, "Not signed", false), new PortDto(Failed, "Failed", false)]
        : [new PortDto(Submitted, "Submitted", true), new PortDto(Failed, "Failed", false)];

    public static string Order(JsonElement config) => Text(config, "order") == OrderAny ? OrderAny : OrderSequential;

    /// <summary>The envelope's expiry in days from the <c>expires</c> setting (3, 7 or 30; anything else is 7).</summary>
    public static int ExpireDays(JsonElement config) => Text(config, "expires") switch
    {
        "3d" => 3,
        "30d" => 30,
        _ => 7,
    };

    /// <summary>When Verso stops waiting: the expiry plus a day.</summary>
    public static DateTimeOffset DueAt(DateTimeOffset sentAt, JsonElement config) => sentAt + TimeSpan.FromDays(ExpireDays(config)) + DueGrace;

    /// <summary>The value of the hidden custom field, the same on every attempt of one step of one run and item: <c>verso-</c> + 32 hex.</summary>
    public static string RequestKey(Guid executionId, string nodeId, int iteration) =>
        "verso-" + Documents.DocumentKeys.Sha256Hex(Encoding.UTF8.GetBytes($"signature/{executionId:N}/{nodeId}/{iteration}"))[..32];

    /// <summary>The text that marks signer <paramref name="number"/>'s place, or null when the step places no fields.</summary>
    public static string? AnchorFor(string anchor, int number) =>
        anchor.Length == 0 ? null : anchor.Replace(AnchorPlaceholder, number.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>Why the anchor can't be used, or null. Empty is fine (no fields placed).</summary>
    public static string? ValidateAnchor(string anchor)
    {
        if (anchor.Length == 0)
        {
            return null;
        }

        return anchor.Length > MaxAnchorLength || !AnchorRegex().IsMatch(anchor) || !anchor.Contains(AnchorPlaceholder, StringComparison.Ordinal)
            ? $"The signature text must contain {AnchorPlaceholder} for the signer's number, such as /sn{AnchorPlaceholder}/: at most {MaxAnchorLength} letters, digits and / \\ _ . - # * characters."
            : null;
    }

    /// <summary>Why the recipient lines can't be used, or null. Checked when the workflow is saved and published.</summary>
    public static string? ValidateRecipients(string text)
    {
        if (text.Length > MaxRecipientsText)
        {
            return $"The signers are at most {MaxRecipientsText} characters.";
        }

        var lines = Lines(text);
        if (lines.Count == 0)
        {
            return "Add at least one signer: one per line, as Name <email>, with values such as {{customer.email}}.";
        }

        if (lines.Count > MaxSigners)
        {
            return $"At most {MaxSigners} signers.";
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (TemplateProblem(lines[i]) is { } problem)
            {
                return $"Signer line {i + 1}: {problem}";
            }
        }

        return null;
    }

    /// <summary>Why a subject or message template can't be used, or null.</summary>
    public static string? ValidateText(string template, string what, int maxTemplateLength, bool required)
    {
        if (required && string.IsNullOrWhiteSpace(template))
        {
            return $"The {what} is required.";
        }

        if (template.Length > maxTemplateLength)
        {
            return $"The {what} is at most {maxTemplateLength} characters.";
        }

        return TemplateProblem(template) is { } problem ? $"The {what}: {problem}" : null;
    }

    /// <summary>
    /// The signers from the recipient lines, with values from <paramref name="data"/>. Issues (code, message, field), never a value: a missing or unusable
    /// value, a line that is not an address, no signer at all. A line that is empty once its values are filled in is left out.
    /// </summary>
    public static (IReadOnlyList<EnvelopeSignerLine> Signers, IReadOnlyList<object> Issues) Recipients(string text, JsonElement data)
    {
        var issues = new List<object>();
        var signers = new List<EnvelopeSignerLine>();
        var lines = Lines(text);
        for (var i = 0; i < lines.Count; i++)
        {
            var (value, lineIssues) = Resolve(lines[i], data, $"recipients line {i + 1}", singleLine: true);
            if (lineIssues.Count > 0)
            {
                issues.AddRange(lineIssues);
                continue;
            }

            var line = value!.Trim();
            if (line.Length == 0)
            {
                continue; // an optional signer whose values are empty
            }

            if (ParseSigner(line) is not { } signer)
            {
                issues.Add(Issue("signature.recipient_invalid", $"Signer line {i + 1} is not an email address (write it as Name <email> or email).", "recipients"));
                continue;
            }

            signers.Add(signer);
        }

        if (issues.Count == 0 && signers.Count == 0)
        {
            issues.Add(Issue("signature.no_signers", "No signer is left once the values are filled in.", "recipients"));
        }

        if (signers.Count > MaxSigners)
        {
            issues.Add(Issue("signature.too_many_signers", $"At most {MaxSigners} signers.", "recipients"));
        }

        return (issues.Count > 0 ? [] : signers, issues);
    }

    /// <summary>A subject (one line) or message, with values; issues when a value is missing or the text is too long once filled in.</summary>
    public static (string? Text, IReadOnlyList<object> Issues) Build(string template, JsonElement data, string field, int maxLength, bool singleLine)
    {
        var (value, issues) = Resolve(template, data, field, singleLine);
        if (issues.Count > 0)
        {
            return (null, issues);
        }

        var text = value!.Trim();
        if (text.Length > maxLength)
        {
            return (null, [Issue("signature.text_too_long", $"The {field} is longer than {maxLength} characters once the values are filled in.", field)]);
        }

        return (text, []);
    }

    /// <summary>One signer as parsed from a line: never stored.</summary>
    public sealed record EnvelopeSignerLine(string Name, string Email);

    private static EnvelopeSignerLine? ParseSigner(string line)
    {
        string name;
        string email;
        var match = NamedRegex().Match(line);
        if (match.Success)
        {
            name = match.Groups["name"].Value.Trim().Trim('"').Trim();
            email = match.Groups["email"].Value.Trim();
        }
        else
        {
            name = "";
            email = line;
        }

        if (email.Length > MaxEmailLength || !EmailRegex().IsMatch(email) || name.Length > MaxNameLength)
        {
            return null;
        }

        return new EnvelopeSignerLine(name.Length > 0 ? name : email, email);
    }

    private static List<string> Lines(string text) =>
        [.. text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];

    /// <summary>Unbalanced braces or a piece that is not a data path.</summary>
    private static string? TemplateProblem(string template)
    {
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
            {
                return template.IndexOf("}}", i, StringComparison.Ordinal) >= 0 ? "a }} has no opening {{." : null;
            }

            if (template.IndexOf("}}", i, StringComparison.Ordinal) is var stray && stray >= 0 && stray < open)
            {
                return "a }} has no opening {{.";
            }

            var close = template.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                return "a {{ has no closing }}.";
            }

            if (!DataPath.IsValid(template[(open + 2)..close].Trim()))
            {
                return "a {{…}} piece is not a data path such as customer.email.";
            }

            i = close + 2;
        }

        return null;
    }

    private static (string? Value, List<object> Issues) Resolve(string template, JsonElement data, string field, bool singleLine)
    {
        var issues = new List<object>();
        var result = new StringBuilder();
        var i = 0;
        while (i < template.Length)
        {
            if (!template.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                result.Append(template[i++]);
                continue;
            }

            var close = template.IndexOf("}}", i + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                issues.Add(Issue("signature.template_invalid", $"The {field} has a {{{{ without a closing }}}}.", field));
                break;
            }

            var path = template[(i + 2)..close].Trim();
            i = close + 2;
            if (!DataPath.IsValid(path) || !DataPath.TryResolve(data, path, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                issues.Add(Issue("signature.value_missing", $"The {field} needs a value, but '{Short(path)}' is missing or null in the data.", path));
                continue;
            }

            var text = ApiFetchStep.ScalarText(value);
            if (text is null)
            {
                issues.Add(Issue("signature.value_invalid", $"'{Short(path)}' holds {(value.ValueKind == JsonValueKind.Array ? "a list" : value.ValueKind == JsonValueKind.Object ? "a group of fields" : "text that can't be read")}; only text, a number or true/false can be used.", path));
                continue;
            }

            if (text.Any(c => char.IsControl(c) && (singleLine || c is not ('\n' or '\r' or '\t'))))
            {
                issues.Add(Issue("signature.value_invalid", $"'{Short(path)}' holds a line break or a control character, which the {field} can't have.", path));
                continue;
            }

            result.Append(text);
        }

        return (issues.Count > 0 ? null : result.ToString(), issues);
    }

    private static object Issue(string code, string message, string field) => new { code, message, field };

    private static string Short(string path) => path.Length > 40 ? path[..40] + "…" : path;

    [GeneratedRegex(@"^(?<name>[^<>]*)<(?<email>[^<>]+)>$", RegexOptions.CultureInvariant)]
    private static partial Regex NamedRegex();

    [GeneratedRegex(@"^[^@\s<>,;""]+@[^@\s<>,;""]+\.[^@\s<>,;""]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"^[A-Za-z0-9/\\_.#*{}-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex AnchorRegex();
}
