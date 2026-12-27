namespace Verso.Rendering.Layout;

// Layout model v1 (plan decision D4): fixed-height header and footer regions with absolutely positioned
// elements, and a flowing body whose blocks stack and may break across pages. Units are millimetres
// for geometry and points for type. JSON shape and rules: docs/layout-model.md.

public sealed record TemplateLayout(FixedRegion Header, FlowRegion Body, FixedRegion Footer)
{
    public static TemplateLayout Empty { get; } = new(FixedRegion.Empty, FlowRegion.Empty, FixedRegion.Empty);
}

/// <param name="ShowOn">On which pages the band is printed. The designer preview shows it once; the PDF and DOCX follow the rule.</param>
public sealed record FixedRegion(decimal HeightMm, IReadOnlyList<PositionedElement> Elements, PageVisibility ShowOn = PageVisibility.All)
{
    public static FixedRegion Empty { get; } = new(0, []);
}

public sealed record FlowRegion(IReadOnlyList<FlowBlock> Blocks)
{
    public static FlowRegion Empty { get; } = new([]);
}

/// <param name="ShowWhen">When set, the element appears only if it holds for the data (ADR 0062).</param>
public sealed record PositionedElement(LayoutElement Element, decimal XMm, decimal YMm, decimal WidthMm, decimal HeightMm, ShowCondition? ShowWhen = null);

/// <param name="ShowWhen">When set, the block (and its space before) appears only if it holds for the data (ADR 0062).</param>
public sealed record FlowBlock(LayoutElement Element, decimal SpaceBeforeMm, ShowCondition? ShowWhen = null);

public enum TextAlign { Left, Center, Right }

public enum FontFamily { Sans, Serif, Mono }

public enum ImageFit { Contain, Cover }

/// <summary>Typography for text-bearing elements. Color is always a validated <c>#RRGGBB</c>.</summary>
public sealed record TextStyle(decimal FontSizePt, bool Bold, bool Italic, TextAlign Align, string Color, FontFamily Font)
{
    public static TextStyle Default { get; } = new(10, false, false, TextAlign.Left, "#1A232C", FontFamily.Sans);
}

public abstract record LayoutElement(string Id);

/// <summary>Static text that may contain <c>{{path}}</c> / <c>{{path|filter}}</c> tokens.</summary>
public sealed record TextElement(string Id, string Text, TextStyle Style) : LayoutElement(Id);

/// <summary>One bound value, with an optional label in front of it.</summary>
public sealed record FieldElement(string Id, string Binding, string? Filter, string? Label, TextStyle Style) : LayoutElement(Id);

/// <summary>A table with one row per item of an array; column bindings are relative to the row.</summary>
public sealed record TableElement(string Id, string Binding, IReadOnlyList<TableColumn> Columns, string? EmptyText, TextStyle Style) : LayoutElement(Id);

public sealed record TableColumn(string Header, string Binding, string? Filter, TextAlign Align, decimal? WidthPct);

public enum GridBorders { All, Rows, None }

/// <summary>
/// A fixed table (ADR 0037): rows and columns typed into the template, not repeated over data. Each cell's text may contain
/// <c>{{path}}</c> tokens like a text element. The spans of every row add up to the number of columns.
/// </summary>
public sealed record GridElement(string Id, IReadOnlyList<decimal?> ColumnWidthsPct, IReadOnlyList<GridRow> Rows, GridBorders Borders, string BorderColor) : LayoutElement(Id);

public sealed record GridRow(IReadOnlyList<GridCell> Cells);

/// <param name="Style">The cell's style: the table's style with the cell's own properties applied over it.</param>
public sealed record GridCell(string Text, TextStyle Style, string? Fill, int Span);

public sealed record DividerElement(string Id, decimal ThicknessPt, string Color) : LayoutElement(Id);

public sealed record BoxElement(string Id, string BorderColor, string? Fill, decimal RadiusMm) : LayoutElement(Id);

/// <summary>
/// An embedded PNG or JPEG (<c>data:</c> URI). External URLs are never allowed. With <paramref name="Shared"/> the picture is a shared image
/// (ADR 0050) named by its key: the layout holds no picture, <paramref name="DataUri"/> is empty until <see cref="SharedImages.Bind"/> fills it in.
/// </summary>
/// <param name="WidthPx">Emails only (ADR 0079), with <paramref name="Align"/> and <paramref name="Link"/>: the width in pixels.</param>
public sealed record ImageElement(
    string Id, string DataUri, string Alt, ImageFit Fit, string? Shared = null, int WidthPx = 0, TextAlign Align = TextAlign.Left, string? Link = null) : LayoutElement(Id);

/// <summary>A button in an email template (ADR 0079). <paramref name="Color"/> null uses the theme's accent colour.</summary>
public sealed record ButtonElement(string Id, string Label, string Link, string? Color, TextAlign Align) : LayoutElement(Id);

public sealed record SignatureElement(string Id, string Label) : LayoutElement(Id);

/// <summary>
/// A barcode or QR code (ADR 0060) whose <paramref name="Value"/> may contain <c>{{path}}</c> tokens. In the body it is
/// <paramref name="BodyWidthMm"/> by <paramref name="BodyHeightMm"/> (defaults by format); in a header or footer it fills the element's own box.
/// </summary>
public sealed record BarcodeElement(string Id, Barcodes.BarcodeFormat Format, string Value, bool ShowText, string Color, Barcodes.QrLevel Level, decimal? BodyWidthMm, decimal? BodyHeightMm) : LayoutElement(Id);

/// <summary>How a rule compares the value at its path (ADR 0062). JSON: filled, empty, equals, not-equals, greater, greater-or-equal, less, less-or-equal.</summary>
public enum ConditionOp { Filled, Empty, Is, IsNot, Greater, GreaterOrEqual, Less, LessOrEqual }

/// <summary>
/// An element's "Show when" (ADR 0062): a structured rule or a group of them, never an expression. The element appears only when it holds;
/// left out, it takes no space (in the body, its space before goes too).
/// </summary>
public abstract record ShowCondition;

/// <summary>
/// The value at <paramref name="Path"/> compared with the typed <paramref name="Value"/> or with the value at <paramref name="OtherPath"/>
/// (one of them, neither for filled / empty).
/// </summary>
public sealed record ConditionRule(string Path, ConditionOp Op, string? Value = null, string? OtherPath = null) : ShowCondition;

/// <summary>Holds when all (<paramref name="MatchAll"/>) or any of its rules hold. Groups nest.</summary>
public sealed record ConditionGroup(bool MatchAll, IReadOnlyList<ShowCondition> Rules) : ShowCondition;
