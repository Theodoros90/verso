using Verso.Rendering.Layout;

namespace Verso.Rendering.Docx;

// A layout with its data already applied: plain text, no bindings. The DOCX writer (Verso.Rendering.Docx, Worker only)
// maps this to Word; it never sees layout JSON or data, so it can't evaluate anything.

/// <summary>Word's editing restriction for the finished file. Advisory: it has no password, so a person can lift it in Word.</summary>
public enum DocxProtection
{
    AllowEdits,
    TrackedChangesOnly,
    ReadOnly,
}

/// <summary>Which page field a run stands for in a header or footer: this page's number or the page count.</summary>
public enum PageField
{
    Page,
    Pages,
}

/// <param name="Field">When set, the run is a Word PAGE or NUMPAGES field (and <paramref name="Text"/> is ignored).</param>
public sealed record ResolvedRun(string Text, bool Bold, PageField? Field = null);

public abstract record ResolvedBlock(decimal SpaceBeforeMm);

/// <summary>Runs share one style; a <c>\n</c> in a run's text is a line break.</summary>
public sealed record ParagraphBlock(IReadOnlyList<ResolvedRun> Runs, TextStyle Style, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

public sealed record ResolvedColumn(string Header, TextAlign Align, decimal? WidthPct);

public sealed record TableBlock(IReadOnlyList<ResolvedColumn> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, string? EmptyText, TextStyle Style, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

/// <summary>A fixed table (ADR 0037) with its values filled in: a <c>\n</c> in a cell's text is a line break.</summary>
public sealed record GridBlock(IReadOnlyList<decimal?> ColumnWidthsPct, IReadOnlyList<IReadOnlyList<ResolvedGridCell>> Rows, GridBorders Borders, string BorderColor, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

public sealed record ResolvedGridCell(string Text, TextStyle Style, string? Fill, int Span);

public sealed record DividerBlock(decimal ThicknessPt, string Color, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

/// <param name="WidthMm">The element's width (header/footer), or null in the body, where the image keeps its own size up to the content width.</param>
public sealed record ImageBlock(byte[] Bytes, bool IsPng, string Alt, decimal? WidthMm, decimal? HeightMm, TextAlign Align, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

/// <summary>A barcode (ADR 0060): the writer draws it as a picture and puts <paramref name="Caption"/> (the value) under it.</summary>
public sealed record BarcodeBlock(Barcodes.BarcodeSymbol Symbol, string Color, string Alt, decimal WidthMm, decimal HeightMm, string? Caption, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

public sealed record SignatureBlock(string Label, decimal SpaceBeforeMm) : ResolvedBlock(SpaceBeforeMm);

/// <summary>
/// Header and footer blocks repeat on every page (Word header/footer parts). Positioned elements become blocks in reading order
/// (top to bottom, then left to right): Word has no absolute positioning inside a header, so exact placement isn't kept.
/// </summary>
public sealed record ResolvedDocument(
    string Title,
    PageSetup Page,
    IReadOnlyList<ResolvedBlock> Header,
    IReadOnlyList<ResolvedBlock> Body,
    IReadOnlyList<ResolvedBlock> Footer,
    IReadOnlyList<RenderIssue> Issues,
    PageVisibility HeaderShow = PageVisibility.All,
    PageVisibility FooterShow = PageVisibility.All);

/// <summary>Writes a <see cref="ResolvedDocument"/> as a .docx file. The contract lives here (pure); the implementation is wired only in the Worker.</summary>
public interface IDocxWriter
{
    byte[] Write(ResolvedDocument document, DocxProtection protection);
}
