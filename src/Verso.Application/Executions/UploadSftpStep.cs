using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Upload to SFTP step (ADR 0040). An empty <c>connection</c> keeps the step simulated (every step saved before). The file
/// name is a template with <c>{{data.path}}</c> pieces, checked at design time and, once filled in, against <see cref="IsValidFileName"/>. No message
/// here contains a data value: only the data path of the piece or the name of the rule.
/// </summary>
public static partial class UploadSftpStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const string IfExistsFail = "fail";
    public const string IfExistsOverwrite = "overwrite";
    public const int MaxFileNameLength = 200;
    public const int MaxFileNameTemplateLength = 300;

    public static readonly IReadOnlyDictionary<string, string> IfExists = new Dictionary<string, string>
    {
        [IfExistsFail] = "Fail (never overwrite)",
        [IfExistsOverwrite] = "Overwrite the old file",
    };

    public static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    /// <summary>The SFTP connection key, or empty for a simulated step.</summary>
    public static string Connection(JsonElement config) => Text(config, "connection");

    public static bool IsReal(JsonElement config) => Connection(config).Length > 0;

    public static bool Overwrite(JsonElement config) => Text(config, "ifExists") == IfExistsOverwrite;

    /// <summary>A remote folder: starts with <c>/</c>, only the safe characters of the step's pattern, no <c>.</c> or <c>..</c> segment, no empty segment.</summary>
    public static bool IsValidFolder(string? folder)
    {
        if (folder is null || !FolderRegex().IsMatch(folder) || folder.Length > 300)
        {
            return false;
        }

        var segments = folder.TrimEnd('/').Split('/');
        return segments.Skip(1).All(s => s.Length > 0 && s.Trim().Length == s.Length && s is not ("." or ".."));
    }

    /// <summary>A file name once filled in: 1–200 letters, digits, spaces, <c>.</c>, <c>-</c>, <c>_</c>; not starting with <c>.</c> or a space, no <c>..</c>, not ending with a space or a dot.</summary>
    public static bool IsValidFileName(string? name) =>
        name is { Length: > 0 and <= MaxFileNameLength } && FileNameRegex().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal)
        && name[0] is not ('.' or ' ') && name[^1] is not (' ' or '.');

    /// <summary>The temporary name the bytes are written to before the rename: a dot-file derived from (execution, step, iteration), so a retry reuses it.</summary>
    public static string TempName(Guid executionId, string nodeId, int iteration) =>
        ".verso-" + Documents.DocumentKeys.Sha256Hex(Encoding.UTF8.GetBytes($"{executionId:N}/{nodeId}/{iteration}"))[..32] + ".part";

    /// <summary>Why the file-name template can't be used, or null. Empty is fine (the document's own name).</summary>
    public static string? ValidateFileNameTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        if (template.Length > MaxFileNameTemplateLength)
        {
            return $"The file name is at most {MaxFileNameTemplateLength} characters.";
        }

        var fixedText = new StringBuilder();
        var i = 0;
        while (i < template.Length)
        {
            if (template.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                var close = template.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    return "A {{ has no closing }}.";
                }

                if (!DataPath.IsValid(template[(i + 2)..close].Trim()))
                {
                    return "A piece inside {{ }} isn't a valid data path (such as invoice.number).";
                }

                fixedText.Append('x');
                i = close + 2;
                continue;
            }

            if (template.AsSpan(i).StartsWith("}}", StringComparison.Ordinal))
            {
                return "A }} has no opening {{.";
            }

            fixedText.Append(template[i++]);
        }

        // Pieces count as one harmless letter: the fixed words must already follow the file-name rule.
        return IsValidFileName(fixedText.ToString().Trim())
            ? null
            : "The file name may only have letters, digits, spaces, '.', '-' and '_', must not start with '.' and must not contain '..' or a folder.";
    }

    /// <summary>
    /// The file name for this run: the template filled in from <paramref name="data"/> (trimmed), or <paramref name="documentFileName"/> when the template is
    /// empty. Issues (code, message, field), never a value: <c>sftp.value_missing</c>, <c>sftp.value_invalid</c>, <c>sftp.file_name_invalid</c>.
    /// </summary>
    public static (string? Name, IReadOnlyList<object> Issues) ResolveFileName(string template, JsonElement data, string documentFileName, string codePrefix = "sftp")
    {
        var issues = new List<object>();
        if (string.IsNullOrWhiteSpace(template))
        {
            return IsValidFileName(documentFileName)
                ? (documentFileName, issues)
                : (null, [Issue(codePrefix + ".file_name_invalid", "The document's file name can't be used on the server. Set a file name in the step.", "fileName")]);
        }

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
                return (null, [Issue(codePrefix + ".file_name_invalid", "The file name has a {{ without a closing }}.", "fileName")]);
            }

            var path = template[(i + 2)..close].Trim();
            i = close + 2;
            if (!DataPath.IsValid(path) || !DataPath.TryResolve(data, path, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                issues.Add(Issue(codePrefix + ".value_missing", $"The file name needs a value, but '{Short(path)}' is missing or null in the data.", path));
                continue;
            }

            if (ApiFetchStep.ScalarText(value) is not { } text)
            {
                issues.Add(Issue(codePrefix + ".value_invalid", $"'{Short(path)}' holds {(value.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be used in a file name.", path));
                continue;
            }

            result.Append(text);
        }

        if (issues.Count > 0)
        {
            return (null, issues);
        }

        var name = result.ToString().Trim();
        return IsValidFileName(name)
            ? (name, issues)
            : (null, [Issue(codePrefix + ".file_name_invalid", "Once the values are filled in, the file name has a character that isn't allowed (letters, digits, spaces, '.', '-' and '_' only), starts with '.', contains '..', or is longer than 200 characters.", "fileName")]);
    }

    private static object Issue(string code, string message, string field) => new { code, message, field };

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"^/[A-Za-z0-9._~/ -]*$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderRegex();

    [GeneratedRegex(@"^[A-Za-z0-9 ._-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNameRegex();
}
