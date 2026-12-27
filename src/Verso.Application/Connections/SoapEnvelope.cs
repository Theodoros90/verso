using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Verso.Application.Executions;

namespace Verso.Application.Connections;

/// <summary>
/// A SOAP fault (ADR 0082). <see cref="Code"/> and <see cref="Subcode"/> are local names cut to safe characters; <see cref="Reason"/> and
/// <see cref="Detail"/> are the service's own text and may hold customer data: they go into the run's data and step result only, never to a log or audit.
/// </summary>
public sealed record SoapFault(string Code, string? Subcode, string Reason, string Side, JsonNode? Detail)
{
    public const string Sender = "sender";
    public const string Receiver = "receiver";

    /// <summary>The fault as run data: <c>{ code, subcode, reason, side, detail }</c>.</summary>
    public JsonObject ToData() => new()
    {
        ["code"] = Code,
        ["subcode"] = Subcode,
        ["reason"] = Reason,
        ["side"] = Side,
        ["detail"] = Detail?.DeepClone(),
    };

    /// <summary>A fault that is a mistake in the step's settings rather than the service's answer to its data; null for any other.</summary>
    public string? SettingsProblem => Code switch
    {
        "VersionMismatch" => "soap.version_mismatch",
        "MustUnderstand" => "soap.header_not_understood",
        "DataEncodingUnknown" => "soap.encoding_not_supported",
        _ => null,
    };

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Code = ").Append(Code).Append(", Side = ").Append(Side).Append(", Reason = [redacted], Detail = [redacted]");
        return true;
    }
}

/// <summary>
/// The envelope around a SOAP request and its answer, versions 1.1 and 1.2 (ADR 0082). Verso writes it; the author writes only what goes inside. An answer is
/// read with DTDs refused and no resolver.
/// </summary>
public sealed record SoapEnvelope(XElement? Content, SoapFault? Fault)
{
    public const string Version11 = "1.1";
    public const string Version12 = "1.2";
    public const string Namespace11 = "http://schemas.xmlsoap.org/soap/envelope/";
    public const string Namespace12 = "http://www.w3.org/2003/05/soap-envelope";
    public const int MaxCodeLength = 100;
    public const int MaxReasonLength = 1000;
    public const int MaxDetailBytes = 16 * 1024;

    public static string NamespaceOf(string version) => version == Version12 ? Namespace12 : Namespace11;

    /// <summary>The request: both pieces are finished, well-formed XML. <paramref name="header"/> is the whole Header element, or empty for none.</summary>
    public static byte[] Write(string version, byte[] header, byte[] body)
    {
        using var buffer = new MemoryStream(header.Length + body.Length + 256);
        buffer.Write(Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"utf-8\"?><soap:Envelope xmlns:soap=\"{NamespaceOf(version)}\">"));
        buffer.Write(header);
        buffer.Write("<soap:Body>"u8);
        buffer.Write(body);
        buffer.Write("</soap:Body></soap:Envelope>"u8);
        return buffer.ToArray();
    }

    /// <summary>
    /// The answer: the first element inside the Body (null for an empty one) or the fault. Null when the bytes aren't a SOAP envelope of either version.
    /// <paramref name="charset"/> is the content type's, which wins over the XML declaration (RFC 7303); an unknown one is ignored.
    /// </summary>
    public static SoapEnvelope? Read(byte[] bytes, string? charset = null)
    {
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true };
            using var stream = new MemoryStream(bytes, writable: false);
            using var text = EncodingOf(charset) is { } encoding ? new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true) : null;
            using var reader = text is null ? XmlReader.Create(stream, settings) : XmlReader.Create(text, settings);
            document = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or DecoderFallbackException or ArgumentException)
        {
            return null;
        }

        var root = document.Root!;
        var ns = root.Name.Namespace;
        if (root.Name.LocalName != "Envelope" || ns.NamespaceName is not (Namespace11 or Namespace12) || root.Element(ns + "Body") is not { } body)
        {
            return null;
        }

        var content = body.Elements().FirstOrDefault();
        return content?.Name == ns + "Fault" ? new(null, ReadFault(content, ns)) : new(content, null);
    }

    private static Encoding? EncodingOf(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            return null;
        }

        try
        {
            return Encoding.GetEncoding(charset.Trim().Trim('"'), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static SoapFault ReadFault(XElement fault, XNamespace ns)
    {
        // 1.1 has unqualified children (some services qualify them), 1.2 its own names.
        XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        string code;
        string? subcode = null;
        string reason;
        XElement? detail;
        if (ns.NamespaceName == Namespace12)
        {
            var codeElement = Child(fault, "Code");
            code = LocalName(Child(codeElement, "Value")?.Value);
            subcode = Child(Child(codeElement, "Subcode"), "Value") is { } value ? LocalName(value.Value) : null;
            var texts = Child(fault, "Reason")?.Elements().Where(e => e.Name.LocalName == "Text").ToList() ?? [];
            reason = (texts.FirstOrDefault(t => t.Attribute(XNamespace.Xml + "lang")?.Value.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true) ?? texts.FirstOrDefault())?.Value ?? "";
            detail = Child(fault, "Detail");
        }
        else
        {
            code = LocalName(Child(fault, "faultcode")?.Value);
            reason = Child(fault, "faultstring")?.Value ?? "";
            detail = Child(fault, "detail");
        }

        // A 1.1 code may be refined with dots (Client.Authentication). A code of the service's own says nothing about whose fault it is: the receiver's,
        // so an unhandled one fails the run where a person sees it instead of blaming the data.
        var side = code.Split('.')[0] is "Client" or "Sender" ? SoapFault.Sender : SoapFault.Receiver;
        return new(code, subcode, Cut(reason.Trim(), MaxReasonLength), side, ReadDetail(detail));
    }

    private static JsonNode? ReadDetail(XElement? detail) =>
        detail is not null && RecordParser.TryReadElement(detail, out var node) && node is not null && Encoding.UTF8.GetByteCount(node.ToJsonString()) <= MaxDetailBytes ? node : null;

    /// <summary>The part of a qualified name after its prefix, only letters, digits and <c>. _ -</c>: it is shown to people and written to the audit.</summary>
    private static string LocalName(string? qualified)
    {
        var name = (qualified ?? "").Trim();
        name = name[(name.LastIndexOf(':') + 1)..];
        var safe = new string([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(MaxCodeLength)]);
        return safe.Length == 0 ? "unknown" : safe;
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return char.IsHighSurrogate(text[max - 1]) ? text[..(max - 1)] : text[..max];
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(Fault is null ? "Content = [redacted]" : "Fault = " + Fault);
        return true;
    }
}
