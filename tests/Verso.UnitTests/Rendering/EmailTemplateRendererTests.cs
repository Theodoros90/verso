using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Domain.Templates;
using Verso.Rendering;
using Verso.Rendering.Email;
using Verso.Rendering.Layout;
using static Verso.UnitTests.Rendering.TestFiles;

namespace Verso.UnitTests.Rendering;

/// <summary>Email templates (ADR 0079): the strict layout, safe links and the HTML a mail program gets.</summary>
public sealed class EmailTemplateRendererTests
{
    private const string Picture = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static readonly JsonElement Data = Json("""
        { "invoice": { "number": "INV-1", "due": "2026-12-01", "total": 1234.5, "overdue": 0 },
          "customer": { "name": "Kestrel <Logistics> & Co", "evil": "javascript:alert(1)", "ref": "a/b?c=d&e f" },
          "form": { "url": "https://bank.example/f/abc?x=1&y=2" },
          "lines": [ { "name": "Supply <b>", "amount": 10.5 }, { "name": "Rental", "amount": 2 } ], "empty": [] }
        """);

    private static string Layout(string blocks = "", string subject = "Invoice {{invoice.number}}", string preview = "", string theme = "{}") =>
        $$"""{ "emailSchemaVersion": 1, "subject": {{JsonSerializer.Serialize(subject)}}, "previewText": {{JsonSerializer.Serialize(preview)}}, "theme": {{theme}}, "blocks": [ {{blocks}} ] }""";

    private static EmailDesign Parse(string json)
    {
        var (design, errors) = LayoutParser.ParseEmail(json);
        Assert.True(design is not null, string.Join("; ", errors.Select(e => $"{e.Path}: {e.Message}")));
        return design!;
    }

    private static EmailTemplateResult Render(string json) => EmailTemplateRenderer.Render(Parse(json), Data, RenderMode.Final);

    private static IReadOnlyList<string> ErrorPaths(string json) => [.. LayoutParser.ParseEmail(json).Errors.Select(e => e.Path)];

    private static string Text(string text, string extra = "") => $$"""{ "id": "t1", "type": "text"{{extra}}, "props": { "text": {{JsonSerializer.Serialize(text)}} } }""";

    private static string Button(string link) => $$"""{ "id": "b1", "type": "button", "props": { "label": "Pay now", "link": {{JsonSerializer.Serialize(link)}} } }""";

    /// <summary>A picture of the given size; the seed makes it a different one.</summary>
    private static string Image(int i, int seed, int bytes) =>
        $$"""{ "id": "i{{i}}", "type": "image", "props": { "alt": "Logo", "widthPx": 100, "src": "data:image/png;base64,{{Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, (byte)seed, .. new byte[bytes]])}}" } }""";

    // ----- Layout -----

    [Fact]
    public void Golden_EveryBlock()
    {
        var blocks = string.Join(',',
            Text("Dear {{customer.name}},\nThank you."),
            """{ "id": "f1", "type": "field", "spaceBeforeMm": 4, "props": { "label": "Total due", "binding": "invoice.total", "filter": "money", "style": { "bold": true, "color": "#0A6E8A" } } }""",
            """{ "id": "tb1", "type": "table", "props": { "binding": "lines", "columns": [ { "header": "Item", "binding": "name", "widthPct": 70 }, { "header": "Amount", "binding": "amount", "filter": "money", "align": "right" } ] } }""",
            """{ "id": "g1", "type": "grid", "props": { "columns": [ { "widthPct": 40 }, { "widthPct": 60 } ], "borders": "rows", "rows": [ { "cells": [ { "text": "Totals", "span": 2, "fill": "#F2F4F6" } ] }, { "cells": [ { "text": "Due" }, { "text": "{{invoice.due|date}}" } ] } ] } }""",
            """{ "id": "d1", "type": "divider", "props": {} }""",
            $$"""{ "id": "i1", "type": "image", "props": { "src": "{{Picture}}", "alt": "Example Bank", "widthPx": 160, "align": "center", "link": "https://bank.example" } }""",
            Button("https://pay.example/{{invoice.number}}"));

        var result = Render(Layout(blocks, preview: "Due {{invoice.due|date}}"));

        Assert.Empty(result.Issues);
        Assert.Equal("Invoice INV-1", result.Subject);
        AssertGolden("email-template", result.Html);
    }

    [Fact]
    public void TheStarter_IsValid_AndRendersItsSampleDataWithoutProblems()
    {
        var starter = TemplateContent.EmailStarter;
        var result = EmailTemplateRenderer.Render(Parse(starter.Layout), Json(starter.SampleData), RenderMode.Final);

        Assert.Empty(result.Issues);
        Assert.Contains("Dear Maria Example,", result.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownProperty_OrABlockThatDoesNotFitAnEmail_IsRefused()
    {
        var unknown = JsonNode.Parse(Layout())!;
        unknown["html"] = "<b>raw</b>";
        Assert.Contains("html", ErrorPaths(unknown.ToJsonString()));
        Assert.Contains("theme.logo", ErrorPaths(Layout(theme: """{ "logo": "x" }""")));

        foreach (var type in new[] { "barcode", "signature", "box", "html" })
        {
            Assert.NotEmpty(ErrorPaths(Layout($$"""{ "id": "x", "type": "{{type}}", "props": {} }""")));
        }
    }

    [Fact]
    public void EachKindOfLayout_IsReadOnlyByItsOwnParser()
    {
        Assert.NotEmpty(ErrorPaths("""{ "layoutSchemaVersion": 1 }"""));
        Assert.NotNull(LayoutParser.Parse("""{ "layoutSchemaVersion": 1 }""").Layout);
        Assert.Null(LayoutParser.Parse(Layout()).Layout);
        Assert.Null(LayoutParser.Parse($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ {{Button("https://bank.example")}} ] } }""").Layout);
    }

    [Fact]
    public void ASubject_AndAlternativeText_AreRequired()
    {
        Assert.Contains("subject", ErrorPaths(Layout(subject: "  ")));
        Assert.Contains(ErrorPaths(Layout($$"""{ "id": "i", "type": "image", "props": { "src": "{{Picture}}" } }""")), p => p.EndsWith("props.alt", StringComparison.Ordinal));
        Assert.Contains(ErrorPaths(Layout($$"""{ "id": "i", "type": "image", "props": { "src": "{{Picture}}", "alt": "Logo", "widthPx": 700 } }""")), p => p.EndsWith("props.widthPx", StringComparison.Ordinal));
    }

    [Fact]
    public void AHundredBlocks_AreAllowed_AndNotOneMore()
    {
        static string Blocks(int count) => string.Join(',', Enumerable.Range(1, count).Select(i => $$"""{ "id": "t{{i}}", "type": "text", "props": { "text": "x" } }"""));
        Assert.Empty(ErrorPaths(Layout(Blocks(100))));
        Assert.Contains("blocks", ErrorPaths(Layout(Blocks(101))));
    }

    // ----- Values -----

    [Fact]
    public void Values_AreEncodedOnce_AndNothingIsLoadedOrRun()
    {
        var html = Render(Layout(Text("{{customer.name}} <script>alert(1)</script>"), subject: "{{customer.name}}")).Html;

        Assert.Contains("<title>Kestrel &lt;Logistics&gt; &amp; Co</title>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("&amp;lt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", html, StringComparison.Ordinal);
        Assert.DoesNotContain("@import", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSubject_IsAlwaysOneLine()
    {
        var data = Json("""{ "name": "A\r\nBcc: x@evil.example" }""");
        Assert.Equal("Hi A Bcc: x@evil.example", EmailTemplateRenderer.Render(Parse(Layout(subject: "Hi {{name}}")), data, RenderMode.Final).Subject);
    }

    [Fact]
    public void MissingData_IsAnError_WhereverItIsUsed()
    {
        var blocks = string.Join(',', Text("{{no.text}}"), Button("https://bank.example/{{no.link}}"),
            """{ "id": "tb", "type": "table", "props": { "binding": "no.list", "columns": [ { "header": "A", "binding": "a" } ] } }""");
        var issues = Render(Layout(blocks, subject: "{{no.subject}}", preview: "{{no.preview}}")).Issues;

        Assert.All(issues, i => Assert.Equal(IssueSeverity.Error, i.Severity));
        Assert.Equal(["no.link", "no.list", "no.preview", "no.subject", "no.text"], issues.Where(i => i.Code == "binding.missing").Select(i => i.Path!).Order(StringComparer.Ordinal));
        Assert.Contains(issues, i => i.Code == "email.subject_empty");
    }

    [Fact]
    public void ShowWhen_LeavesABlockOut_AndDoesNotReadItsValues()
    {
        var result = Render(Layout(Text("Overdue {{no.value}}", """, "showWhen": { "path": "invoice.overdue", "op": "greater", "value": "0" }""")));

        Assert.Empty(result.Issues);
        Assert.DoesNotContain("Overdue", result.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public void ALongList_IsRefused_NeverCut(int rows, bool refused)
    {
        var data = new JsonObject
        {
            ["invoice"] = new JsonObject { ["number"] = "1" },
            ["lines"] = new JsonArray([.. Enumerable.Range(0, rows).Select(i => new JsonObject { ["name"] = "row" + i })]),
        };
        var design = Parse(Layout("""{ "id": "tb", "type": "table", "props": { "binding": "lines", "columns": [ { "header": "Item", "binding": "name" } ] } }"""));
        var result = EmailTemplateRenderer.Render(design, Json(data.ToJsonString()), RenderMode.Final);

        Assert.Equal(refused, result.Issues.Any(i => i is { Code: "email.too_many_rows", Severity: IssueSeverity.Error }));
        Assert.Equal(!refused, result.Html.Contains("row199", StringComparison.Ordinal));
    }

    [Fact]
    public void ALongMessage_IsOnlyAWarning_AndPicturesDoNotCount()
    {
        var large = Render(Layout(string.Join(',', Enumerable.Range(0, 12).Select(i => $$"""{ "id": "t{{i}}", "type": "text", "props": { "text": "{{new string('x', 9_900)}}" } }"""))));
        var issue = Assert.Single(large.Issues);
        Assert.Equal(("email.html_large", IssueSeverity.Warning), (issue.Code, issue.Severity));

        Assert.Empty(Render(Layout(Image(1, 1, 300_000))).Issues);
    }

    [Fact]
    public void PicturesOverOneMegabyteTogether_AreAnError_ButARepeatedOneCountsOnce()
    {
        const int size = 450_000;
        Assert.Contains(Render(Layout(string.Join(',', Image(1, 1, size), Image(2, 2, size), Image(3, 3, size)))).Issues, i => i is { Code: "email.images_too_large", Severity: IssueSeverity.Error });
        Assert.Empty(Render(Layout(string.Join(',', Image(1, 1, size), Image(2, 1, size), Image(3, 1, size)))).Issues);
    }

    [Fact]
    public void DarkMode_ChangesOnlyTextWithoutItsOwnColour_AndNotFilledCells()
    {
        const string blocks = """
            { "id": "a", "type": "text", "props": { "text": "plain" } },
            { "id": "b", "type": "text", "props": { "text": "brand", "style": { "color": "#AA0000" } } },
            { "id": "g", "type": "grid", "props": { "columns": [ {} ], "rows": [ { "cells": [ { "text": "filled", "fill": "#FFEECC" } ] } ] } }
            """;
        var dark = Render(Layout(blocks)).Html;

        string TagBefore(string text)
        {
            var at = dark.IndexOf(">" + text + "<", StringComparison.Ordinal);
            return dark[dark.LastIndexOf('<', at)..at];
        }

        Assert.Contains("prefers-color-scheme:dark", dark, StringComparison.Ordinal);
        Assert.Contains("v-text", TagBefore("plain"), StringComparison.Ordinal);
        Assert.DoesNotContain("v-text", TagBefore("brand"), StringComparison.Ordinal);
        Assert.DoesNotContain("v-text", TagBefore("filled"), StringComparison.Ordinal);
        Assert.DoesNotContain("prefers-color-scheme", Render(Layout(blocks, theme: """{ "darkMode": false }""")).Html, StringComparison.Ordinal);
    }

    [Fact]
    public void ASharedPictureThatIsNotFilledIn_IsAnError()
    {
        var layout = Layout("""{ "id": "i", "type": "image", "props": { "shared": "bank-logo", "alt": "Example Bank", "widthPx": 160 } }""");
        Assert.Equal(["bank-logo"], LayoutParser.SharedImageKeys(layout));
        Assert.Equal("image.shared_missing", Assert.Single(Render(layout).Issues).Code);
    }

    // ----- Links -----

    [Theory]
    [InlineData("https://pay.example")]
    [InlineData("https://pay.example/{{invoice.number}}")]
    [InlineData("https://pay.example?ref={{invoice.number}}")]
    [InlineData("mailto:help@bank.example")]
    [InlineData("{{form.url}}")]
    public void ASafeLink_IsAccepted(string link) => Assert.Empty(ErrorPaths(Layout(Button(link))));

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("/pay")]
    [InlineData("https://{{customer.ref}}/pay")]
    [InlineData("https://pay.example{{customer.ref}}")]
    [InlineData("https://pay.example:{{customer.ref}}/")]
    [InlineData("https://user@{{customer.ref}}/")]
    [InlineData("https://good.example\\{{customer.ref}}/")]
    [InlineData("{{form.url}}{{invoice.number}}")]
    [InlineData("{{form.url}}/x")]
    [InlineData("https://pay.example/a b{{invoice.number}}")]
    public void AnOpenOrUnsafeLink_IsRefusedWhenSaved(string link) => Assert.Contains(ErrorPaths(Layout(Button(link))), p => p.EndsWith("props.link", StringComparison.Ordinal));

    [Fact]
    public void ValuesInALink_AreUrlEncoded_AndOneFieldAloneIsUsedAsItIs()
    {
        Assert.Contains("href=\"https://pay.example/a%2Fb%3Fc%3Dd%26e%20f\"", Render(Layout(Button("https://pay.example/{{customer.ref}}"))).Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://bank.example/f/abc?x=1&amp;y=2\"", Render(Layout(Button("{{form.url}}"))).Html, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnsafeAddressInTheData_IsAnError_AndNeverWritten()
    {
        var result = Render(Layout(Button("{{customer.evil}}")));
        var issue = Assert.Single(result.Issues);
        Assert.Equal(("email.url_invalid", IssueSeverity.Error), (issue.Code, issue.Severity));
        Assert.DoesNotContain("javascript", result.Html, StringComparison.OrdinalIgnoreCase);
    }
}
