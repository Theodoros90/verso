using System.Text;
using MimeKit;
using MimeKit.Text;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>
/// Turns a parsed message (MimeKit, every provider ends here) into what a run may hold (ADR 0024): the sender's and recipients' plain addresses, the
/// subject, the date, the plain-text body (an HTML-only body is converted to text: tags, scripts and styles are dropped, never kept as HTML) and the
/// attachments' names and bytes. Nothing here is logged.
/// </summary>
internal static class MimeConversion
{
    internal const int MaxTextChars = 200_000;

    internal static MailContent ToContent(MimeMessage message)
    {
        var text = message.TextBody ?? (message.HtmlBody is { } html ? HtmlToText(html) : "");
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (text.Length > MaxTextChars)
        {
            text = text[..MaxTextChars];
        }

        var attachments = new List<MailFile>();
        foreach (var entity in message.Attachments)
        {
            using var buffer = new MemoryStream();
            string name;
            switch (entity)
            {
                case MimePart part:
                    part.Content?.DecodeTo(buffer);
                    name = part.FileName ?? "attachment";
                    break;
                case MessagePart attached:
                    attached.Message?.WriteTo(buffer);
                    name = "message.eml"; // an attached email: listed, and refused by the type check
                    break;
                default:
                    continue;
            }

            attachments.Add(new MailFile(name, buffer.ToArray()));
        }

        return new MailContent(
            message.From.Mailboxes.FirstOrDefault()?.Address ?? "",
            [.. message.To.Mailboxes.Select(m => m.Address)],
            message.Subject ?? "",
            message.Date == DateTimeOffset.MinValue ? null : message.Date,
            text,
            attachments);
    }

    /// <summary>Parses a raw message (RFC 822). A message that is not MIME at all is <c>mail.unreadable</c>.</summary>
    internal static MailFetch Parse(Stream raw)
    {
        try
        {
            return MailFetch.Of(ToContent(MimeMessage.Load(raw)));
        }
        catch (Exception ex) when (ex is FormatException or ParseException or InvalidOperationException)
        {
            return MailFetch.Rejected("mail.unreadable");
        }
    }

    /// <summary>The plain address of a header such as <c>"Name" &lt;a@b.c&gt;</c>; empty when it has none.</summary>
    internal static string AddressOf(string? header) =>
        header is not null && InternetAddressList.TryParse(header, out var list) ? list.Mailboxes.FirstOrDefault()?.Address ?? "" : "";

    /// <summary>The text of an HTML body: data only, scripts and styles skipped, line breaks for block elements.</summary>
    internal static string HtmlToText(string html)
    {
        var text = new StringBuilder();
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader);
        var skip = 0;
        while (tokenizer.ReadNextToken(out var token))
        {
            switch (token)
            {
                case HtmlTagToken tag when tag.Id is HtmlTagId.Script or HtmlTagId.Style:
                    skip = tag.IsEndTag ? Math.Max(0, skip - 1) : tag.IsEmptyElement ? skip : skip + 1;
                    break;
                case HtmlTagToken tag when tag.Id is HtmlTagId.Br or HtmlTagId.P or HtmlTagId.Div or HtmlTagId.TR or HtmlTagId.LI or HtmlTagId.H1 or HtmlTagId.H2 or HtmlTagId.H3:
                    if (skip == 0)
                    {
                        text.Append('\n');
                    }

                    break;
                case HtmlDataToken data when skip == 0:
                    text.Append(data.Data);
                    if (text.Length > MaxTextChars)
                    {
                        return text.ToString();
                    }

                    break;
            }
        }

        return text.ToString();
    }
}
