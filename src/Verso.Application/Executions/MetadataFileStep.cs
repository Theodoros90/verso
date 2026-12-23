using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>A reason the XML template can't be used. <see cref="Code"/> is stable (<c>metadata.*</c>); the message never contains a data value.</summary>
public sealed record MetadataProblem(string Code, string Message);

/// <summary>
/// Settings and rules of the Write metadata file step (ADR 0046): one XML file of the author's design, to an SFTP connection or a configured local
/// location. The template is checked at design time and again in the Worker; filling it in XML-encodes every value, so a value can never add or close
/// an element, an attribute or a comment. No message here contains a data value: only the data path of the piece or the name of the rule.
/// </summary>
public static partial class MetadataFileStep
{
    public const string Written = "written";
    public const string Failed = "failed";
    public const string TargetSftp = "sftp";
    public const string TargetFolder = "folder";
    public const int MaxXmlTemplateLength = 32 * 1024;
    public const int MaxFileBytes = 256 * 1024;

    /// <summary>The values Verso fills in under <c>verso.</c>. The <c>verso.document.*</c> ones need a document on the path (<c>metadata.no_document</c>).</summary>
    public static readonly IReadOnlyList<string> ReservedNames =
    [
        "verso.document.fileName", "verso.document.sizeBytes", "verso.document.sha256", "verso.document.contentType",
        "verso.executionId", "verso.workflow", "verso.workflowVersion", "verso.startedAt",
    ];

    public static readonly IReadOnlyDictionary<string, string> Targets = new Dictionary<string, string>
    {
        [TargetSftp] = "SFTP server",
        [TargetFolder] = "Local folder",
    };

    /// <summary>A location key as typed in the step (the same shape as a print queue key).</summary>
    public const string LocationKeyPattern = PrintQueues.KeyPattern;

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string Target(JsonElement config) => Text(config, "target");

    public static bool IsSftp(JsonElement config) => Target(config) == TargetSftp;

    public static bool IsFolder(JsonElement config) => Target(config) == TargetFolder;

    public static bool Overwrite(JsonElement config) => UploadSftpStep.Overwrite(config);

    /// <summary>A sub-folder below a location: empty, or <c>/</c>-separated names of letters, digits, <c>-</c>, <c>_</c>, <c>.</c> and spaces, none starting with <c>.</c> or <c>~</c>, none ending with a space or a dot, never <c>..</c>.</summary>
    public static bool IsValidSubFolder(string? subFolder)
    {
        if (string.IsNullOrEmpty(subFolder))
        {
            return true;
        }

        if (subFolder.Length > 300 || subFolder.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return subFolder.Split('/').All(s => s.Length > 0 && SubFolderNameRegex().IsMatch(s) && s[0] is not ('.' or '~' or ' ') && s[^1] is not (' ' or '.'));
    }

    /// <summary>Why the file-name template can't be used, or null. Empty is fine (the document's own name with the format's ending); otherwise it must end as the format allows.</summary>
    public static string? ValidateFileNameTemplate(string? template, string format = FormatXml)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        if (UploadSftpStep.ValidateFileNameTemplate(template) is { } problem)
        {
            return problem;
        }

        return HasAllowedExtension(format, template.Trim()) ? null : ExtensionRule(format);
    }

    /// <summary>
    /// The XML template checked without any data: pieces only in text and attribute values, every piece a data path or a <c>verso.</c> value, well-formed once
    /// the pieces are filled in, no DTD, UTF-8 only, at most 32 KB. Null when it can be used.
    /// </summary>
    public static MetadataProblem? ValidateTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return new("metadata.xml_invalid", "Type the XML of the file.");
        }

        if (template.Length > MaxXmlTemplateLength)
        {
            return new("metadata.xml_invalid", $"The XML is at most {MaxXmlTemplateLength / 1024} KB.");
        }

        var text = template.Trim();
        if (text.Contains("<!DOCTYPE", StringComparison.Ordinal) || text.Contains("<!ENTITY", StringComparison.Ordinal))
        {
            return new("metadata.dtd_not_allowed", "The XML can't have a DOCTYPE or entity declarations.");
        }

        // Every piece becomes a private-use marker: a marker where only a name, a comment, a CDATA section or an instruction may be is then caught below.
        var withMarkers = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    return new("metadata.xml_invalid", "A {{ has no closing }}.");
                }

                var path = text[(i + 2)..close].Trim();
                if (!DataPath.IsValid(path))
                {
                    return new("metadata.xml_invalid", "A piece inside {{ }} isn't a valid data path (such as invoice.number).");
                }

                if (path.StartsWith("verso.", StringComparison.Ordinal) && !ReservedNames.Contains(path))
                {
                    return new("metadata.reserved_unknown", $"'{Short(path)}' isn't a value Verso fills in. Choose one from the list.");
                }

                withMarkers.Append(Marker);
                i = close + 2;
                continue;
            }

            if (text.AsSpan(i).StartsWith("}}", StringComparison.Ordinal))
            {
                return new("metadata.xml_invalid", "A }} has no opening {{.");
            }

            withMarkers.Append(text[i++]);
        }

        return CheckWellFormed(withMarkers.ToString());
    }

    /// <summary>Well-formedness and where the markers sit, for text that may contain <see cref="Marker"/>.</summary>
    private static MetadataProblem? CheckWellFormed(string xml)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = false };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var elements = 0;
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.XmlDeclaration:
                        if (EncodingRegex().Match(reader.Value) is { Success: true } encoding && !encoding.Groups[1].Value.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
                        {
                            return new("metadata.encoding_not_supported", "Only UTF-8 is supported: leave the encoding out of the XML declaration or write encoding=\"UTF-8\".");
                        }

                        break;
                    case XmlNodeType.Comment or XmlNodeType.CDATA or XmlNodeType.ProcessingInstruction when reader.Value.Contains(Marker):
                        return new("metadata.token_not_allowed", "A {{ }} piece can't be inside a comment, a CDATA section or a processing instruction: use it in text or in an attribute value.");
                    case XmlNodeType.Element:
                        elements++;
                        break;
                }
            }

            return elements > 0 ? null : new("metadata.xml_invalid", "The XML has no element.");
        }
        catch (XmlException ex)
        {
            // The marker is not a name character, so a piece in a tag or attribute name ends up here too.
            var inName = xml.Contains(Marker);
            return new(
                inName ? "metadata.token_not_allowed" : "metadata.xml_invalid",
                $"The XML isn't well-formed (line {ex.LineNumber}, position {ex.LinePosition}). A {{{{ }}}} piece can only be used in text or in an attribute value, never in a name.");
        }
    }

    /// <summary>
    /// The finished XML for this run: every piece filled in and XML-encoded. Issues (code, message, field), never a value: <c>metadata.value_missing</c>,
    /// <c>metadata.value_invalid</c>, <c>metadata.character_invalid</c>, <c>metadata.too_large</c>. <paramref name="reserved"/> holds the <c>verso.</c> values
    /// that exist for this run; a missing <c>verso.document.*</c> one throws <c>metadata.no_document</c>.
    /// </summary>
    public static (byte[]? Bytes, IReadOnlyList<object> Issues) Render(string template, JsonElement data, IReadOnlyDictionary<string, string> reserved)
    {
        var text = template.Trim();
        var issues = new List<object>();
        var result = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (!text.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                result.Append(text[i++]);
                continue;
            }

            var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                throw new StepException("metadata.xml_invalid", "The XML template has a {{ without a closing }}.", retryable: false);
            }

            var path = text[(i + 2)..close].Trim();
            i = close + 2;
            string? value;
            if (path.StartsWith("verso.", StringComparison.Ordinal))
            {
                if (!reserved.TryGetValue(path, out value))
                {
                    if (path.StartsWith("verso.document.", StringComparison.Ordinal))
                    {
                        throw new StepException("metadata.no_document", "The XML uses a value of the run's document, but there is no generated document: put a Generate PDF, Generate DOCX, Generate HTML email or Combine PDFs step before Write metadata file on this path.", retryable: false);
                    }

                    issues.Add(Issue("metadata.value_missing", $"'{Short(path)}' has no value.", path));
                    continue;
                }
            }
            else
            {
                if (!DataPath.IsValid(path) || !DataPath.TryResolve(data, path, out var element) || element.ValueKind == JsonValueKind.Null)
                {
                    issues.Add(Issue("metadata.value_missing", $"The file needs a value, but '{Short(path)}' is missing or null in the data.", path));
                    continue;
                }

                value = ApiFetchStep.ScalarText(element);
                if (value is null)
                {
                    issues.Add(Issue("metadata.value_invalid", $"'{Short(path)}' holds {(element.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be written.", path));
                    continue;
                }
            }

            if (HasInvalidXmlCharacter(value))
            {
                issues.Add(Issue("metadata.character_invalid", $"'{Short(path)}' has a character that XML can't hold (a control character).", path));
                continue;
            }

            result.Append(Encode(value));
        }

        if (issues.Count > 0)
        {
            return (null, issues);
        }

        var xml = result.ToString();
        if (CheckWellFormed(xml) is { } broken)
        {
            // The design-time check makes this impossible; it is the defence if a template reached the Worker some other way.
            throw new StepException(broken.Code, broken.Message, retryable: false);
        }

        var bytes = new UTF8Encoding(false).GetBytes(xml);
        return bytes.Length > MaxFileBytes
            ? (null, [Issue("metadata.too_large", $"The finished file is larger than {MaxFileBytes / 1024} KB.", "xml")])
            : (bytes, issues);
    }

    /// <summary>Text for an element or attribute: <c>&amp; &lt; &gt; " '</c> and the white space an attribute would normalise, as references.</summary>
    internal static string Encode(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                '\t' => "&#9;",
                '\n' => "&#10;",
                '\r' => "&#13;",
                _ => c.ToString(),
            });
        }

        return sb.ToString();
    }

    /// <summary>Whether the text has a character XML 1.0 doesn't allow (a control character other than tab, line feed and carriage return, a lone surrogate, U+FFFE / U+FFFF).</summary>
    public static bool HasInvalidXmlCharacter(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
                continue;
            }

            if (!XmlConvert.IsXmlChar(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The values under <c>verso.</c> for one run (the document ones only when there is a document).</summary>
    public static Dictionary<string, string> ReservedValues(Guid executionId, string workflowKey, int workflowVersion, DateTimeOffset startedAt, (string FileName, long SizeBytes, string Sha256, string ContentType)? document)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["verso.executionId"] = executionId.ToString("D"),
            ["verso.workflow"] = workflowKey,
            ["verso.workflowVersion"] = workflowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["verso.startedAt"] = startedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        };
        if (document is { } d)
        {
            values["verso.document.fileName"] = d.FileName;
            values["verso.document.sizeBytes"] = d.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            values["verso.document.sha256"] = d.Sha256;
            values["verso.document.contentType"] = d.ContentType;
        }

        return values;
    }

    /// <summary>The file name for this run: the template filled in (see <see cref="UploadSftpStep.ResolveFileName"/>), or the document's name with the format's ending; it must end as the format allows.</summary>
    public static (string? Name, IReadOnlyList<object> Issues) ResolveFileName(string template, JsonElement data, string? documentFileName, string format = FormatXml)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            if (documentFileName is null)
            {
                throw new StepException("metadata.no_document", "The step has no file name and there is no generated document to take one from: type a file name in the step.", retryable: false);
            }

            template = "";
            documentFileName = Path.ChangeExtension(documentFileName, DefaultExtension(format));
        }

        var (name, issues) = UploadSftpStep.ResolveFileName(template, data, documentFileName ?? "", "metadata");
        if (name is not null && !HasAllowedExtension(format, name))
        {
            return (null, [Issue("metadata.file_name_invalid", ExtensionRule(format), "fileName")]);
        }

        return (name, issues);
    }

    private const char Marker = '';

    private static object Issue(string code, string message, string field) => new { code, message, field };

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"^[A-Za-z0-9 ._-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SubFolderNameRegex();

    [GeneratedRegex(@"encoding\s*=\s*[""']([^""']+)[""']", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EncodingRegex();
}

/// <summary>Verso's own wording for the unknown outcome of a metadata file (never the server's or the file system's).</summary>
public static class MetadataMessages
{
    public const string OutcomeUnknown = "The file was being put in place when the step failed, so it may or may not be in the folder. It is not written again automatically: check the folder, then run the step again if it isn't there.";
}

/// <summary>One metadata file to put in a configured local location: written to <see cref="TempName"/> in the folder, then renamed to <see cref="FileName"/>.</summary>
public sealed record MetadataFileWrite(string Location, string SubFolder, string FileName, string TempName, byte[] Content, bool Overwrite, string? ExpectedSha256 = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Location = {Location}, SubFolder = {SubFolder}, FileName = {FileName}, Content = [{Content.Length} bytes], Overwrite = {Overwrite}");
        return true;
    }
}

/// <summary>A file that couldn't be written. <see cref="OutcomeUnknown"/>: the rename was sent, so the file may be in place (never retried). <see cref="Retryable"/>: nothing is under the final name and trying again is safe.</summary>
public sealed class MetadataFileException(string code, string message, bool retryable, bool outcomeUnknown = false, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public bool OutcomeUnknown { get; } = outcomeUnknown;
}

/// <summary>
/// Puts a metadata file in a local location the administrator configured (<c>FileOutput:Locations</c>, ADR 0046), under a temporary name and then renamed.
/// Implemented in Infrastructure, registered in the Worker only. Returns whether it replaced a file. Failures are <see cref="MetadataFileException"/>s.
/// </summary>
public interface IMetadataFolderWriter
{
    /// <summary>
    /// Writes the file. With <see cref="MetadataFileWrite.ExpectedSha256"/> (Add rows to Excel, ADR 0065) the file already there must still have that SHA-256
    /// and be free to replace, else nothing is changed and a retryable <c>file.changed</c> / <c>file.in_use</c> is thrown.
    /// </summary>
    Task<bool> WriteAsync(MetadataFileWrite write, CancellationToken ct);

    /// <summary>
    /// Reads a file of a configured location (Add rows to Excel, ADR 0065) under the same location, sub-folder and link rules as <see cref="WriteAsync"/>.
    /// Null when there is no such file. Larger than <paramref name="maxBytes"/> is a <c>file.too_large</c> exception, never read.
    /// </summary>
    Task<byte[]?> ReadAsync(string location, string subFolder, string fileName, long maxBytes, CancellationToken ct);
}
