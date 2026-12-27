using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;
using Verso.Domain.Templates;

namespace Verso.UnitTests.Workflows;

/// <summary>Design-time checks of Send email's "HTML email as the message, with the document attached" (ADR 0077).</summary>
public sealed class EmailFileRulesTests
{
    private static JsonObject Node(string id, string type, JsonObject? config = null) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config ?? JsonNode.Parse(NodeCatalog.Find(type)!.Defaults.GetRawText())!.AsObject() };

    private static JsonObject Send(string attach = "html-and-document", string body = "Hello") =>
        Node("send", "send-email", new JsonObject { ["to"] = "a@example.test", ["subject"] = "Hello", ["body"] = body, ["attach"] = attach });

    private static JsonObject Html(string body = "Hello")
    {
        var node = Node("html", "generate-email");
        node["config"]!["body"] = body;
        return node;
    }

    private static readonly Guid EmailTemplate = Guid.Parse("01a1c000-0000-7000-8000-0000000000e1");

    private static JsonObject HtmlFromTemplate(string version = "latest-published") => Node("html", "generate-email", new JsonObject
    {
        ["source"] = "template", ["templateId"] = EmailTemplate.ToString(), ["templateVersion"] = version, ["fileName"] = "message.html",
    });

    /// <summary>An email template whose version 1 is harmless and whose version 2 uses the generated password.</summary>
    private static readonly Dictionary<Guid, TemplateRef> Templates = new()
    {
        [EmailTemplate] = new(EmailTemplate, "Message", new HashSet<int> { 1, 2 }, Kind: TemplateKind.Email,
            Layouts: new Dictionary<int, string> { [1] = "Hello", [2] = "Open it with {{protection.password}}" }),
    };

    private static List<WorkflowIssueDto> Issues(JsonObject[] nodes, params (string From, string Port, string To)[] edges)
    {
        var json = new JsonObject
        {
            ["nodes"] = new JsonArray([.. nodes]),
            ["edges"] = new JsonArray([.. edges.Select((e, i) => new JsonObject { ["id"] = $"e{i}", ["source"] = e.From, ["sourcePort"] = e.Port, ["target"] = e.To, ["targetPort"] = "in" })]),
        };
        using var doc = JsonDocument.Parse(json.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, Templates).Issues.Where(i => i.Code.StartsWith("email.", StringComparison.Ordinal) || i.Code.StartsWith("protect.", StringComparison.Ordinal))];
    }

    /// <summary>The steps one after the other, each from the previous one's first output.</summary>
    private static List<WorkflowIssueDto> Chain(params JsonObject[] steps)
    {
        steps = [Node("trigger", "api-trigger"), .. steps];
        return Issues(steps, [.. steps.Zip(steps.Skip(1), (a, b) => ((string)a["id"]!, NodeCatalog.Find((string)a["type"]!)!.Outputs[0].Id, (string)b["id"]!))]);
    }

    private static JsonObject Pdf() => Node("pdf", "generate-pdf");

    [Fact]
    public void Both_files_before_the_step_in_any_order_are_fine()
    {
        Assert.Empty(Chain(Pdf(), Html(), Send()));
        Assert.Empty(Chain(Html(), Pdf(), Send()));
    }

    [Fact]
    public void A_missing_file_is_an_error_on_the_attach_setting()
    {
        var noHtml = Assert.Single(Chain(Pdf(), Send()));
        Assert.Equal(("email.no_html", GraphValidator.Error, "send", "attach"), (noHtml.Code, noHtml.Severity, noHtml.NodeId, noHtml.Field));
        var noDocument = Assert.Single(Chain(Html(), Send()));
        Assert.Equal(("email.no_document", GraphValidator.Error), (noDocument.Code, noDocument.Severity));
        Assert.Equal(2, Chain(Send(), Pdf(), Html()).Count); // made too late
    }

    [Fact]
    public void The_older_choices_are_not_checked()
    {
        Assert.Empty(Chain(Send("document")));
        Assert.Empty(Chain(Send("none")));
    }

    [Fact]
    public void A_simulated_pack_makes_no_document_and_a_real_one_does()
    {
        JsonObject Pack(string mode)
        {
            var pack = Node("pack", "assemble-pack");
            pack["config"]!["mode"] = mode;
            return pack;
        }

        Assert.Contains(Chain(Pack("simulated"), Html(), Send()), i => i.Code == "email.no_document");
        Assert.DoesNotContain(Chain(Pack("real"), Html(), Send()), i => i.Code == "email.no_document");
    }

    [Fact]
    public void A_file_made_before_a_for_each_or_on_a_failed_output_does_not_count()
    {
        Assert.Contains(Chain(Pdf(), Node("loop", "for-each"), Html(), Send()), i => i.Code == "email.no_document");
        Assert.Contains(Issues([Node("trigger", "api-trigger"), Pdf(), Html(), Send()], ("trigger", "out", "pdf"), ("pdf", "failed", "html"), ("html", "success", "send")), i => i.Code == "email.no_document");
    }

    [Fact]
    public void An_archive_that_would_keep_only_the_html_is_a_warning()
    {
        var issue = Assert.Single(Chain(Pdf(), Html(), Send(), Node("archive", "archive")));
        Assert.Equal(("email.archive_html", GraphValidator.Warning, "archive"), (issue.Code, issue.Severity, issue.NodeId));

        Assert.Empty(Chain(Html(), Pdf(), Send(), Node("archive", "archive")));
        Assert.Empty(Issues([Node("trigger", "api-trigger"), Pdf(), Node("fork", "parallel-branches"), Node("a1", "archive"), Html(), Send(), Node("a2", "archive")],
            ("trigger", "out", "pdf"), ("pdf", "success", "fork"), ("fork", "branch-a", "a1"), ("fork", "branch-b", "html"), ("html", "success", "send"), ("send", "sent", "a2"))); // the document is kept on its own path
        Assert.Empty(Chain(Pdf(), Html(), Send("document"), Node("archive", "archive"))); // only for the new choice
    }

    [Fact]
    public void The_generated_password_in_the_html_message_or_in_the_step_itself_is_an_error()
    {
        const string password = "Open it with {{protection.password}}";
        var inHtml = Chain(Pdf(), Node("protect", "protect-pdf"), Html(password), Send());
        Assert.Equal("send", Assert.Single(inHtml, i => i.Code == "protect.password_with_document" && i.Severity == GraphValidator.Error).NodeId);

        Assert.Contains(Chain(Pdf(), Node("protect", "protect-pdf"), Html(), Send(body: password)), i => i.Code == "protect.password_with_document");
        Assert.DoesNotContain(Chain(Pdf(), Node("protect", "protect-pdf"), Html(), Send()), i => i.Code.StartsWith("protect.", StringComparison.Ordinal));
    }

    [Fact]
    public void The_generated_password_in_the_email_template_is_an_error_too()
    {
        Assert.Contains(Chain(Pdf(), Node("protect", "protect-pdf"), HtmlFromTemplate(), Send()), i => i.Code == "protect.password_with_document" && i.Severity == GraphValidator.Error);
        Assert.DoesNotContain(Chain(Pdf(), Node("protect", "protect-pdf"), HtmlFromTemplate("1"), Send()), i => i.Code.StartsWith("protect.", StringComparison.Ordinal));
    }

    private static JsonObject SubjectFromHtml(string attach)
    {
        var send = Send(attach);
        send["config"]!["subjectFrom"] = "html-email";
        send["config"]!.AsObject().Remove("subject");
        return send;
    }

    [Fact]
    public void The_subject_of_the_html_email_needs_an_html_email_as_the_message()
    {
        Assert.Empty(Chain(Html(), SubjectFromHtml("document")));
        Assert.Empty(Chain(Pdf(), Html(), SubjectFromHtml("html-and-document")));

        var pdfOnly = Assert.Single(Chain(Html(), Pdf(), SubjectFromHtml("document"))); // the nearest document is the PDF
        Assert.Equal(("email.no_html", GraphValidator.Error, "subjectFrom"), (pdfOnly.Code, pdfOnly.Severity, pdfOnly.Field));
        Assert.Contains(Chain(Html(), SubjectFromHtml("none")), i => i.Code == "email.no_html");
    }

    [Fact]
    public void An_html_message_without_a_plain_text_version_is_a_warning()
    {
        var issue = Assert.Single(Chain(Html(), Send("document", body: "")));
        Assert.Equal(("email.no_plain_text", GraphValidator.Warning, "body"), (issue.Code, issue.Severity, issue.Field));
        Assert.Empty(Chain(Pdf(), Send("document", body: "")));
    }
}
