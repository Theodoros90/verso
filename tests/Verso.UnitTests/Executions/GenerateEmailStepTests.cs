using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>What Send email reads back from a stored HTML email (ADR 0079).</summary>
public sealed class GenerateEmailStepTests
{
    private const string A = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string B = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

    [Fact]
    public void Pictures_MoveIntoTheMessage_EachOnce()
    {
        static string Img(string alt, string source) => $"<img alt=\"{alt}\" src=\"{source}\">";
        var (html, pictures) = GenerateEmailStep.InlinePictures(
            Img("a", "data:image/png;base64," + A) + Img("b", "data:image/png;base64," + B) + Img("a again", "data:image/png;base64," + A));

        Assert.Equal(2, pictures.Count);
        Assert.Equal(Convert.FromBase64String(A), pictures[0].Content);
        Assert.Equal(Img("a", "cid:" + pictures[0].ContentId) + Img("b", "cid:" + pictures[1].ContentId) + Img("a again", "cid:" + pictures[0].ContentId), html);
    }

    [Theory]
    [InlineData("<p>No pictures</p>")]
    [InlineData("<p>src=&quot;data:image/png;base64,AAAA&quot; as text</p>")]
    [InlineData("<img src=\"data:image/svg+xml;base64,AAAA\">")]
    public void EverythingElse_IsLeftAsItIs(string source)
    {
        var (html, pictures) = GenerateEmailStep.InlinePictures(source);
        Assert.Equal(source, html);
        Assert.Empty(pictures);
    }

    [Fact]
    public void TheSubject_IsReadBackDecoded()
    {
        Assert.Equal("Kestrel <L> & Co", GenerateEmailStep.SubjectOf("<head><title>Kestrel &lt;L&gt; &amp; Co</title></head>"));
        Assert.Null(GenerateEmailStep.SubjectOf("<p>no title</p>"));
    }

    [Fact]
    public void AStepSavedBeforeEmailTemplates_IsTyped()
    {
        using var config = JsonDocument.Parse("""{ "layout": "invoice" }""");
        Assert.False(GenerateEmailStep.FromTemplate(config.RootElement));
    }
}
