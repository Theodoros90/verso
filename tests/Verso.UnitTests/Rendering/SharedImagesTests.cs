using Verso.Rendering;
using Verso.Rendering.Docx;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using static Verso.UnitTests.Rendering.TestFiles;

namespace Verso.UnitTests.Rendering;

/// <summary>Shared images in layouts (ADR 0050): parsing <c>props.shared</c>, filling in pictures, and what the renderers do without one.</summary>
public sealed class SharedImagesTests
{
    private const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private const string LogoLayout = """
        { "layoutSchemaVersion": 1,
          "header": { "heightMm": 20, "elements": [ { "id": "h", "type": "image", "xMm": 0, "yMm": 0, "widthMm": 30, "heightMm": 12, "props": { "shared": "logo", "alt": "Logo" } } ] },
          "body": { "blocks": [ { "id": "b", "type": "image", "props": { "shared": "logo" } }, { "id": "s", "type": "image", "props": { "shared": "stamp" } } ] },
          "footer": { "heightMm": 10, "elements": [ { "id": "f", "type": "image", "xMm": 0, "yMm": 0, "widthMm": 10, "heightMm": 5, "props": { "src": "{{png}}" } } ] } }
        """;

    private static TemplateLayout Logo() => ParseValid(LogoLayout.Replace("{{png}}", Png, StringComparison.Ordinal));

    [Fact]
    public void Parse_SharedImage_HasNoPictureOfItsOwn_AndListsItsKeysOnce()
    {
        var layout = Logo();

        var header = Assert.IsType<ImageElement>(layout.Header.Elements[0].Element);
        Assert.Equal("logo", header.Shared);
        Assert.Equal("", header.DataUri);
        Assert.Equal(["logo", "stamp"], SharedImages.Keys(layout));
    }

    [Theory]
    [InlineData("""{ "shared": "logo", "src": "data:image/png;base64,AAAA" }""", "props.src")]
    [InlineData("""{ "shared": "Logo" }""", "props.shared")]
    [InlineData("""{ "shared": "1logo" }""", "props.shared")]
    [InlineData("""{ "shared": "" }""", "props.shared")]
    [InlineData("""{ "shared": 3 }""", "props.shared")]
    public void Parse_RefusesABadSharedImage(string props, string errorPathEnd)
    {
        var (layout, errors) = LayoutParser.Parse($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "b", "type": "image", "props": {{props}} } ] } }""");

        Assert.Null(layout);
        Assert.Contains(errors, e => e.Path.EndsWith(errorPathEnd, StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_RefusesMoreThanTwentyDifferentSharedImages()
    {
        var blocks = string.Join(",", Enumerable.Range(0, SharedImages.MaxPerLayout + 1).Select(i => $$"""{ "id": "b{{i}}", "type": "image", "props": { "shared": "img-{{i}}" } }"""));

        var (layout, errors) = LayoutParser.Parse($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ {{blocks}} ] } }""");

        Assert.Null(layout);
        Assert.Contains(errors, e => e.Message.Contains("shared images", StringComparison.Ordinal));
    }

    [Fact]
    public void Bind_FillsInEveryUseOfAKey_AndLeavesOwnPicturesAlone()
    {
        var bound = SharedImages.Bind(Logo(), new Dictionary<string, string> { ["logo"] = Png });

        Assert.Equal(Png, ((ImageElement)bound.Header.Elements[0].Element).DataUri);
        Assert.Equal(Png, ((ImageElement)bound.Body.Blocks[0].Element).DataUri);
        Assert.Equal("", ((ImageElement)bound.Body.Blocks[1].Element).DataUri); // 'stamp' wasn't given
        Assert.Equal(Png, ((ImageElement)bound.Footer.Elements[0].Element).DataUri);
    }

    [Fact]
    public void HtmlRenderer_BoundSharedImage_RendersThePicture_WithoutIssues()
    {
        var layout = SharedImages.Bind(Logo(), new Dictionary<string, string> { ["logo"] = Png, ["stamp"] = Png });

        var result = HtmlRenderer.Render(layout, A4, Json("{}"), RenderMode.Final, "T");

        Assert.Empty(result.Issues);
        Assert.Contains($"src=\"{Png}\"", result.Print.HeaderTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void HtmlRenderer_UnboundSharedImage_IsAnError_AndShowsAnEmptyFrame()
    {
        var layout = SharedImages.Bind(Logo(), new Dictionary<string, string> { ["logo"] = Png });

        var result = HtmlRenderer.Render(layout, A4, Json("{}"), RenderMode.Preview, "T");

        var issue = Assert.Single(result.Issues);
        Assert.Equal(("image.shared_missing", IssueSeverity.Error, "s"), (issue.Code, issue.Severity, issue.ElementId));
        Assert.Contains("'stamp'", issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("src=\"\"", result.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentResolver_UnboundSharedImage_IsAnError_AndLeftOut()
    {
        var layout = SharedImages.Bind(Logo(), new Dictionary<string, string> { ["logo"] = Png });

        var resolved = DocumentResolver.Resolve(layout, A4, Json("{}"), "T");

        Assert.Equal("image.shared_missing", Assert.Single(resolved.Issues).Code);
        Assert.Single(resolved.Body); // the bound logo only
    }
}
