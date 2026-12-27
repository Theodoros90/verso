using Verso.Domain.Documents;

namespace Verso.Application.Executions;

/// <summary>
/// The files a run's path carries (ADR 0077): the current document, which every step uses, and, for a Send email step that sends an HTML email with a
/// document attached, the latest HTML email and the latest other document made on the path. In memory only; rebuilt from the step rows on resume.
/// </summary>
public sealed record PathFiles(Document? Current, Document? Html, Document? File)
{
    public static readonly PathFiles None = new(null, null, null);

    /// <summary>A step made <paramref name="document"/>. Null (a restored step that made nothing) leaves the latest HTML email and the latest document as they were.</summary>
    public PathFiles With(Document? document) =>
        document is null ? this with { Current = null }
        : document.ContentType == Document.HtmlContentType ? this with { Current = document, Html = document }
        : this with { Current = document, File = document };

    /// <summary>
    /// The files after a join whose paths' data is merged (ADR 0038): each one separately from the path that made one, Branch B's when both did, otherwise
    /// the one from before the fork.
    /// </summary>
    public static PathFiles Join(PathFiles fork, PathFiles a, PathFiles b)
    {
        static Document? Pick(Document? fork, Document? a, Document? b) => b?.Id != fork?.Id ? b : a?.Id != fork?.Id ? a : fork;
        return new(Pick(fork.Current, a.Current, b.Current), Pick(fork.Html, a.Html, b.Html), Pick(fork.File, a.File, b.File));
    }
}
