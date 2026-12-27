using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Rendering.Layout;

/// <summary>A structural problem in layout JSON. <see cref="Path"/> is relative to the layout root, e.g. <c>body.blocks[2].props.style.color</c>.</summary>
public sealed record LayoutError(string Path, string Message);

/// <summary>
/// Parses and validates layout JSON (model v1). Strict: unknown properties, unknown element types,
/// out-of-range numbers and unsafe values (colors, image sources) are errors, so stored layouts are always renderable.
/// </summary>
public static partial class LayoutParser
{
    public const int SchemaVersion = 1;
    public const int MaxElements = 500;
    public const decimal MaxRegionHeightMm = 150;
    public const decimal MaxCoordinateMm = 420; // A3 long edge; generous for A4 in either orientation
    public const int MaxImageDataUriChars = 700_000; // ≈ 500 KB image
    public const int MaxTextChars = 10_000;
    public const int MaxGridColumns = 12;
    public const int MaxGridRows = 200;
    public const int MaxGridCells = 1_200;
    public const int MaxGridCellChars = 2_000;

    public const int MaxConditionValueChars = 200;
    public const int MaxConditionRules = 30;
    public const int MaxConditionGroupRules = 20;
    public const int MaxConditionDepth = 3;

    private static readonly string[] FixedRegionTypes = ["text", "field", "divider", "box", "image", "barcode", "signature"];
    private static readonly string[] FlowRegionTypes = ["text", "field", "table", "grid", "divider", "image", "barcode", "signature"];

    private static readonly Dictionary<string, ConditionOp> ConditionOps = new(StringComparer.Ordinal)
    {
        ["filled"] = ConditionOp.Filled,
        ["empty"] = ConditionOp.Empty,
        ["equals"] = ConditionOp.Is,
        ["not-equals"] = ConditionOp.IsNot,
        ["greater"] = ConditionOp.Greater,
        ["greater-or-equal"] = ConditionOp.GreaterOrEqual,
        ["less"] = ConditionOp.Less,
        ["less-or-equal"] = ConditionOp.LessOrEqual,
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex("^data:image/(png|jpeg);base64,([A-Za-z0-9+/]+={0,2})$")]
    private static partial Regex ImageDataUriPattern();

    public static (TemplateLayout? Layout, IReadOnlyList<LayoutError> Errors) Parse(JsonElement root)
    {
        var ctx = new Context();
        if (root.ValueKind != JsonValueKind.Object)
        {
            ctx.Error("", "The layout must be a JSON object.");
            return (null, ctx.Errors);
        }

        ctx.AllowOnly(root, "", "layoutSchemaVersion", "header", "body", "footer");
        if (!root.TryGetProperty("layoutSchemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var v) || v != SchemaVersion)
        {
            ctx.Error("layoutSchemaVersion", $"Must be {SchemaVersion}.");
        }

        var header = root.TryGetProperty("header", out var h) ? ParseFixedRegion(h, "header", ctx) : FixedRegion.Empty;
        var body = root.TryGetProperty("body", out var b) ? ParseFlowRegion(b, "body", ctx) : FlowRegion.Empty;
        var footer = root.TryGetProperty("footer", out var f) ? ParseFixedRegion(f, "footer", ctx) : FixedRegion.Empty;

        if (ctx.ElementCount > MaxElements)
        {
            ctx.Error("", $"Too many elements ({ctx.ElementCount}); at most {MaxElements}.");
        }

        var layout = new TemplateLayout(header, body, footer);
        if (SharedImages.Keys(layout).Count > SharedImages.MaxPerLayout)
        {
            ctx.Error("", $"Too many different shared images; at most {SharedImages.MaxPerLayout}.");
        }

        return ctx.Errors.Count == 0 ? (layout, ctx.Errors) : (null, ctx.Errors);
    }

    public static (TemplateLayout? Layout, IReadOnlyList<LayoutError> Errors) Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return (null, [new LayoutError("", "Not valid JSON.")]);
        }
    }

    private static FixedRegion ParseFixedRegion(JsonElement region, string path, Context ctx)
    {
        if (!ctx.RequireObject(region, path))
        {
            return FixedRegion.Empty;
        }

        ctx.AllowOnly(region, path, "heightMm", "elements", "showOn");
        var height = ctx.Number(region, path, "heightMm", 0, MaxRegionHeightMm, required: true) ?? 0;
        var elements = new List<PositionedElement>();
        foreach (var (item, itemPath) in ctx.Array(region, path, "elements"))
        {
            if (!ctx.RequireObject(item, itemPath))
            {
                continue;
            }

            ctx.AllowOnly(item, itemPath, "id", "type", "xMm", "yMm", "widthMm", "heightMm", "props", "showWhen");
            var x = ctx.Number(item, itemPath, "xMm", 0, MaxCoordinateMm, required: true);
            var y = ctx.Number(item, itemPath, "yMm", 0, MaxCoordinateMm, required: true);
            var w = ctx.Number(item, itemPath, "widthMm", 0.1m, MaxCoordinateMm, required: true);
            var hgt = ctx.Number(item, itemPath, "heightMm", 0.1m, MaxCoordinateMm, required: true);
            var element = ParseElement(item, itemPath, FixedRegionTypes, ctx);
            var showWhen = ParseShowWhen(item, itemPath, ctx);
            if (element is not null && x is not null && y is not null && w is not null && hgt is not null)
            {
                elements.Add(new PositionedElement(element, x.Value, y.Value, w.Value, hgt.Value, showWhen));
            }
        }

        var showOn = PageVisibility.All;
        var showOnText = ctx.String(region, path, "showOn", required: false, maxLength: 16);
        if (showOnText is not null && !PageVisibilityExtensions.TryParse(showOnText, out showOn))
        {
            ctx.Error(path + ".showOn", "Use one of: all, first, last, not-first, not-last.");
        }

        return new FixedRegion(height, elements, showOn);
    }

    private static FlowRegion ParseFlowRegion(JsonElement region, string path, Context ctx)
    {
        if (!ctx.RequireObject(region, path))
        {
            return FlowRegion.Empty;
        }

        ctx.AllowOnly(region, path, "blocks");
        return ParseBlocks(region, path, FlowRegionTypes, ctx);
    }

    /// <summary>The blocks under <paramref name="region"/>: a page's body, or an email's column (ADR 0079).</summary>
    private static FlowRegion ParseBlocks(JsonElement region, string path, string[] allowedTypes, Context ctx)
    {
        var blocks = new List<FlowBlock>();
        foreach (var (item, itemPath) in ctx.Array(region, path, "blocks"))
        {
            if (!ctx.RequireObject(item, itemPath))
            {
                continue;
            }

            ctx.AllowOnly(item, itemPath, "id", "type", "spaceBeforeMm", "props", "showWhen");
            var space = ctx.Number(item, itemPath, "spaceBeforeMm", 0, 100, required: false) ?? 0;
            var element = ParseElement(item, itemPath, allowedTypes, ctx);
            var showWhen = ParseShowWhen(item, itemPath, ctx);
            if (element is not null)
            {
                blocks.Add(new FlowBlock(element, space, showWhen));
            }
        }

        return new FlowRegion(blocks);
    }

    private static LayoutElement? ParseElement(JsonElement item, string path, string[] allowedTypes, Context ctx)
    {
        ctx.ElementCount++;
        var id = ctx.String(item, path, "id", required: true, maxLength: 64);
        if (id is not null)
        {
            if (!IdPattern().IsMatch(id))
            {
                ctx.Error($"{path}.id", "Use 1–64 letters, digits, '-' or '_'.");
            }
            else if (!ctx.Ids.Add(id))
            {
                ctx.Error($"{path}.id", $"Duplicate element id '{id}'.");
            }
        }

        var type = ctx.String(item, path, "type", required: true, maxLength: 32);
        if (type is null)
        {
            return null;
        }

        if (!allowedTypes.Contains(type))
        {
            ctx.Error($"{path}.type", $"'{type}' isn't allowed here. Allowed: {string.Join(", ", allowedTypes)}.");
            return null;
        }

        var propsPath = $"{path}.props";
        if (!item.TryGetProperty("props", out var props))
        {
            ctx.Error(propsPath, "Required.");
            return null;
        }

        if (!ctx.RequireObject(props, propsPath))
        {
            return null;
        }

        id ??= "";
        return type switch
        {
            "text" => ParseText(id, props, propsPath, ctx),
            "field" => ParseField(id, props, propsPath, ctx),
            "table" => ParseTable(id, props, propsPath, ctx),
            "grid" => ParseGrid(id, props, propsPath, ctx),
            "divider" => ParseDivider(id, props, propsPath, ctx),
            "box" => ParseBox(id, props, propsPath, ctx),
            "image" => ParseImage(id, props, propsPath, ctx),
            "barcode" => ParseBarcode(id, props, propsPath, ctx),
            "signature" => ParseSignature(id, props, propsPath, ctx),
            "button" => ParseButton(id, props, propsPath, ctx),
            _ => null,
        };
    }

    private static TextElement? ParseText(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "text", "style");
        var text = ctx.String(props, path, "text", required: true, maxLength: MaxTextChars, allowEmpty: true);
        var style = ParseStyle(props, path, ctx);
        return text is null ? null : new TextElement(id, text, style);
    }

    private static FieldElement? ParseField(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "binding", "filter", "label", "style");
        var binding = ctx.Binding(props, path, "binding");
        var filter = ctx.Filter(props, path, "filter");
        var label = ctx.String(props, path, "label", required: false, maxLength: 200, allowEmpty: true);
        var style = ParseStyle(props, path, ctx);
        return binding is null ? null : new FieldElement(id, binding, filter, label, style);
    }

    private static TableElement? ParseTable(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "binding", "columns", "emptyText", "style");
        var binding = ctx.Binding(props, path, "binding");
        var emptyText = ctx.String(props, path, "emptyText", required: false, maxLength: 200, allowEmpty: true);
        var style = ParseStyle(props, path, ctx);

        var columns = new List<TableColumn>();
        foreach (var (col, colPath) in ctx.Array(props, path, "columns"))
        {
            if (!ctx.RequireObject(col, colPath))
            {
                continue;
            }

            ctx.AllowOnly(col, colPath, "header", "binding", "filter", "align", "widthPct");
            var header = ctx.String(col, colPath, "header", required: true, maxLength: 100, allowEmpty: true);
            var colBinding = ctx.Binding(col, colPath, "binding");
            var filter = ctx.Filter(col, colPath, "filter");
            var align = ctx.Enum(col, colPath, "align", TextAlign.Left);
            var width = ctx.Number(col, colPath, "widthPct", 1, 100, required: false);
            if (header is not null && colBinding is not null)
            {
                columns.Add(new TableColumn(header, colBinding, filter, align, width));
            }
        }

        if (columns.Count == 0 && !ctx.HasErrorUnder($"{path}.columns"))
        {
            ctx.Error($"{path}.columns", "Add at least one column.");
        }

        if (columns.Sum(c => c.WidthPct ?? 0) > 100)
        {
            ctx.Error($"{path}.columns", "Column widths add up to more than 100%.");
        }

        return binding is null || columns.Count == 0 ? null : new TableElement(id, binding, columns, emptyText, style);
    }

    private static GridElement? ParseGrid(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "columns", "rows", "borders", "borderColor", "style");
        var style = ParseStyle(props, path, ctx);
        var borders = ctx.Enum(props, path, "borders", GridBorders.All);
        var borderColor = ctx.Color(props, path, "borderColor") ?? "#C4CDD6";

        var widths = new List<decimal?>();
        var columnItems = ctx.Array(props, path, "columns");
        foreach (var (col, colPath) in columnItems)
        {
            if (!ctx.RequireObject(col, colPath))
            {
                continue;
            }

            ctx.AllowOnly(col, colPath, "widthPct");
            widths.Add(ctx.Number(col, colPath, "widthPct", 1, 100, required: false));
        }

        if (columnItems.Count is < 1 or > MaxGridColumns && !ctx.HasErrorUnder($"{path}.columns"))
        {
            ctx.Error($"{path}.columns", $"Use 1–{MaxGridColumns} columns.");
        }

        if (widths.Sum(w => w ?? 0) > 100)
        {
            ctx.Error($"{path}.columns", "Column widths add up to more than 100%.");
        }

        var rows = new List<GridRow>();
        var rowItems = ctx.Array(props, path, "rows");
        if (rowItems.Count is < 1 or > MaxGridRows && !ctx.HasErrorUnder($"{path}.rows"))
        {
            ctx.Error($"{path}.rows", $"Use 1–{MaxGridRows} rows.");
        }

        var cellCount = 0;
        foreach (var (row, rowPath) in rowItems)
        {
            if (!ctx.RequireObject(row, rowPath))
            {
                continue;
            }

            ctx.AllowOnly(row, rowPath, "cells");
            var cells = new List<GridCell>();
            var cellItems = ctx.Array(row, rowPath, "cells");
            if (!row.TryGetProperty("cells", out _))
            {
                ctx.Error($"{rowPath}.cells", "Required.");
            }

            foreach (var (cell, cellPath) in cellItems)
            {
                cellCount++;
                if (!ctx.RequireObject(cell, cellPath))
                {
                    continue;
                }

                ctx.AllowOnly(cell, cellPath, "text", "style", "fill", "span");
                var text = ctx.String(cell, cellPath, "text", required: true, maxLength: MaxGridCellChars, allowEmpty: true);
                var cellStyle = ParseStyle(cell, cellPath, ctx, style);
                var fill = ctx.Color(cell, cellPath, "fill");
                var span = ctx.Number(cell, cellPath, "span", 1, MaxGridColumns, required: false) ?? 1;
                if (span != decimal.Truncate(span))
                {
                    ctx.Error($"{cellPath}.span", "Must be a whole number.");
                }

                if (text is not null)
                {
                    cells.Add(new GridCell(text, cellStyle, fill, (int)span));
                }
            }

            var spanned = cells.Sum(c => c.Span);
            if (columnItems.Count > 0 && cells.Count == cellItems.Count && spanned != columnItems.Count)
            {
                ctx.Error($"{rowPath}.cells", $"The cells cover {spanned} column(s); the table has {columnItems.Count}.");
            }

            rows.Add(new GridRow(cells));
        }

        if (cellCount > MaxGridCells)
        {
            ctx.Error($"{path}.rows", $"Too many cells ({cellCount}); at most {MaxGridCells}.");
        }

        return ctx.HasErrorUnder(path) ? null : new GridElement(id, widths, rows, borders, borderColor);
    }

    private static DividerElement ParseDivider(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "thicknessPt", "color");
        var thickness = ctx.Number(props, path, "thicknessPt", 0.25m, 6, required: false) ?? 0.75m;
        var color = ctx.Color(props, path, "color") ?? (ctx.Email ? "" : "#1A232C"); // an email's divider follows its theme
        return new DividerElement(id, thickness, color);
    }

    private static BoxElement ParseBox(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "borderColor", "fill", "radiusMm");
        var border = ctx.Color(props, path, "borderColor") ?? "#C4CDD6";
        var fill = ctx.Color(props, path, "fill");
        var radius = ctx.Number(props, path, "radiusMm", 0, 20, required: false) ?? 1;
        return new BoxElement(id, border, fill, radius);
    }

    private static ImageElement? ParseImage(string id, JsonElement props, string path, Context ctx)
    {
        // In an email (ADR 0079) a picture has a width, a side and perhaps a link; its description is required because mail programs hide pictures at first.
        ctx.AllowOnly(props, path, ctx.Email ? ["src", "shared", "alt", "widthPx", "align", "link"] : ["src", "shared", "alt", "fit"]);
        var alt = ctx.String(props, path, "alt", required: ctx.Email, maxLength: 200, allowEmpty: !ctx.Email) ?? "";
        var fit = ctx.Email ? ImageFit.Contain : ctx.Enum(props, path, "fit", ImageFit.Contain);
        var width = ctx.Email ? ctx.Number(props, path, "widthPx", 16, MaxEmailImageWidthPx, required: true) ?? 0 : 0;
        if (width != decimal.Truncate(width))
        {
            ctx.Error($"{path}.widthPx", "Must be a whole number.");
        }

        var align = ctx.Email ? ctx.Enum(props, path, "align", TextAlign.Left) : TextAlign.Left;
        var link = ctx.Email ? EmailLinkOf(props, path, required: false, ctx) : null;
        if (props.TryGetProperty("shared", out _))
        {
            // A shared image (ADR 0050): the layout names it by key and holds no picture of its own.
            var key = ctx.String(props, path, "shared", required: true, maxLength: SharedImages.MaxKeyLength);
            if (props.TryGetProperty("src", out _))
            {
                ctx.Error($"{path}.src", "An image uses either its own picture (src) or a shared image (shared), not both.");
                return null;
            }

            if (key is not null && !SharedImages.IsValidKey(key))
            {
                ctx.Error($"{path}.shared", SharedImages.KeyRule);
                return null;
            }

            return key is null ? null : new ImageElement(id, "", alt, fit, key, (int)width, align, link);
        }

        var src = ctx.String(props, path, "src", required: true, maxLength: MaxImageDataUriChars);
        if (src is null)
        {
            return null;
        }

        var match = ImageDataUriPattern().Match(src);
        if (!match.Success || !IsBase64(match.Groups[2].Value))
        {
            ctx.Error($"{path}.src", "Must be an embedded PNG or JPEG: data:image/png;base64,… or data:image/jpeg;base64,… (external URLs aren't allowed).");
            return null;
        }

        return new ImageElement(id, src, alt, fit, null, (int)width, align, link);

        static bool IsBase64(string s)
        {
            var buffer = new byte[s.Length];
            return s.Length % 4 == 0 && Convert.TryFromBase64String(s, buffer, out _);
        }
    }

    private static BarcodeElement? ParseBarcode(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "format", "value", "showText", "color", "level", "widthMm", "heightMm");
        var formatName = ctx.String(props, path, "format", required: true, maxLength: 16);
        var format = Barcodes.BarcodeFormat.Code128;
        if (formatName is not null && !Barcodes.BarcodeEncoder.TryParseFormat(formatName, out format))
        {
            ctx.Error($"{path}.format", $"Use one of: {string.Join(", ", Barcodes.BarcodeEncoder.FormatNames)}.");
            formatName = null;
        }

        var value = ctx.String(props, path, "value", required: true, maxLength: Barcodes.BarcodeEncoder.MaxValueChars);
        var showText = ctx.Bool(props, path, "showText") ?? format != Barcodes.BarcodeFormat.Qr;
        var color = ctx.Color(props, path, "color") ?? "#000000";
        var level = ctx.Enum(props, path, "level", Barcodes.QrLevel.M);
        var width = ctx.Number(props, path, "widthMm", 5, 200, required: false);
        var height = ctx.Number(props, path, "heightMm", 5, 200, required: false);
        return formatName is null || value is null ? null : new BarcodeElement(id, format, value, showText, color, level, width, height);
    }

    private static SignatureElement ParseSignature(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "label");
        var label = ctx.String(props, path, "label", required: false, maxLength: 200, allowEmpty: true) ?? "Authorised signatory";
        return new SignatureElement(id, label);
    }

    /// <summary>An element's optional "Show when" (ADR 0062): a rule, or a group of rules that nests up to <see cref="MaxConditionDepth"/> levels.</summary>
    private static ShowCondition? ParseShowWhen(JsonElement item, string path, Context ctx)
    {
        if (!item.TryGetProperty("showWhen", out var when))
        {
            return null;
        }

        var count = 0;
        var condition = ParseCondition(when, $"{path}.showWhen", ctx, 1, ref count);
        if (count > MaxConditionRules)
        {
            ctx.Error($"{path}.showWhen", $"Too many rules ({count}); at most {MaxConditionRules}.");
            return null;
        }

        return condition;
    }

    private static ShowCondition? ParseCondition(JsonElement when, string path, Context ctx, int depth, ref int count)
    {
        if (!ctx.RequireObject(when, path))
        {
            return null;
        }

        if (when.TryGetProperty("rules", out _) || when.TryGetProperty("match", out _))
        {
            ctx.AllowOnly(when, path, "match", "rules");
            var match = ctx.String(when, path, "match", required: true, maxLength: 8);
            if (match is not null and not ("all" or "any"))
            {
                ctx.Error($"{path}.match", "Use one of: all, any.");
            }

            if (depth > MaxConditionDepth)
            {
                ctx.Error($"{path}.rules", $"Groups nest at most {MaxConditionDepth} levels.");
                return null;
            }

            var items = ctx.Array(when, path, "rules");
            if (items.Count is < 1 or > MaxConditionGroupRules && !ctx.HasErrorUnder($"{path}.rules"))
            {
                ctx.Error($"{path}.rules", $"Use 1–{MaxConditionGroupRules} rules.");
            }

            var rules = new List<ShowCondition>();
            foreach (var (rule, rulePath) in items)
            {
                if (ParseCondition(rule, rulePath, ctx, depth + 1, ref count) is { } parsed)
                {
                    rules.Add(parsed);
                }
            }

            return match is "all" or "any" && rules.Count == items.Count && items.Count is >= 1 and <= MaxConditionGroupRules
                ? new ConditionGroup(match == "all", rules)
                : null;
        }

        count++;
        ctx.AllowOnly(when, path, "path", "op", "value", "field");
        var dataPath = ctx.Binding(when, path, "path");
        var opName = ctx.String(when, path, "op", required: true, maxLength: 32);
        ConditionOp? op = null;
        if (opName is not null)
        {
            if (ConditionOps.TryGetValue(opName, out var parsedOp))
            {
                op = parsedOp;
            }
            else
            {
                ctx.Error($"{path}.op", $"Use one of: {string.Join(", ", ConditionOps.Keys)}.");
            }
        }

        var hasValue = when.TryGetProperty("value", out _);
        var hasField = when.TryGetProperty("field", out _);
        string? value = null;
        string? field = null;
        if (op is ConditionOp.Filled or ConditionOp.Empty)
        {
            if (hasValue || hasField)
            {
                ctx.Error($"{path}.{(hasValue ? "value" : "field")}", $"'{opName}' compares with nothing: leave the value and field out.");
                return null;
            }
        }
        else if (op is not null)
        {
            if (hasValue == hasField)
            {
                ctx.Error($"{path}.value", "Compare with either a value or another field (field), not both and not neither.");
                return null;
            }

            value = hasValue ? ctx.String(when, path, "value", required: true, maxLength: MaxConditionValueChars) : null;
            field = hasField ? ctx.Binding(when, path, "field") : null;
            if (value is null && field is null)
            {
                return null;
            }
        }

        return dataPath is null || op is null ? null : new ConditionRule(dataPath, op.Value, value, field);
    }

    /// <param name="baseStyle">What properties left out fall back to: the defaults, or a fixed table's style for its cells.</param>
    private static TextStyle ParseStyle(JsonElement props, string path, Context ctx, TextStyle? baseStyle = null)
    {
        if (!props.TryGetProperty("style", out var style))
        {
            return baseStyle ?? ctx.BaseStyle;
        }

        var stylePath = $"{path}.style";
        if (!ctx.RequireObject(style, stylePath))
        {
            return baseStyle ?? ctx.BaseStyle;
        }

        ctx.AllowOnly(style, stylePath, "fontSizePt", "bold", "italic", "align", "color", "font");
        var d = baseStyle ?? ctx.BaseStyle;
        return new TextStyle(
            ctx.Number(style, stylePath, "fontSizePt", 5, 48, required: false) ?? d.FontSizePt,
            ctx.Bool(style, stylePath, "bold") ?? d.Bold,
            ctx.Bool(style, stylePath, "italic") ?? d.Italic,
            ctx.Enum(style, stylePath, "align", d.Align),
            ctx.Color(style, stylePath, "color") ?? d.Color,
            ctx.Enum(style, stylePath, "font", d.Font));
    }

    /// <summary>Collects errors and the set of element ids while parsing.</summary>
    private sealed class Context
    {
        public List<LayoutError> Errors { get; } = [];
        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
        public int ElementCount { get; set; }

        /// <summary>Parsing an email's blocks (ADR 0079) rather than a page.</summary>
        public bool Email { get; set; }

        /// <summary>What style properties left out fall back to.</summary>
        public TextStyle BaseStyle { get; set; } = TextStyle.Default;

        public void Error(string path, string message) => Errors.Add(new LayoutError(path, message));

        public bool HasErrorUnder(string path) => Errors.Any(e => e.Path.StartsWith(path, StringComparison.Ordinal));

        public bool RequireObject(JsonElement e, string path)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            Error(path, "Must be a JSON object.");
            return false;
        }

        public void AllowOnly(JsonElement obj, string path, params string[] allowed)
        {
            foreach (var p in obj.EnumerateObject())
            {
                if (!allowed.Contains(p.Name, StringComparer.Ordinal))
                {
                    Error(Join(path, p.Name), $"Unknown property. Allowed: {string.Join(", ", allowed)}.");
                }
            }
        }

        public List<(JsonElement Item, string Path)> Array(JsonElement obj, string path, string name)
        {
            var arrayPath = Join(path, name);
            if (!obj.TryGetProperty(name, out var array))
            {
                return [];
            }

            if (array.ValueKind != JsonValueKind.Array)
            {
                Error(arrayPath, "Must be an array.");
                return [];
            }

            return array.EnumerateArray().Select((item, i) => (item, $"{arrayPath}[{i}]")).ToList();
        }

        public decimal? Number(JsonElement obj, string path, string name, decimal min, decimal max, bool required)
        {
            var p = Join(path, name);
            if (!obj.TryGetProperty(name, out var e))
            {
                if (required)
                {
                    Error(p, "Required.");
                }

                return null;
            }

            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDecimal(out var value) || value < min || value > max)
            {
                Error(p, string.Create(CultureInfo.InvariantCulture, $"Must be a number from {min} to {max}."));
                return null;
            }

            return value;
        }

        public string? String(JsonElement obj, string path, string name, bool required, int maxLength, bool allowEmpty = false)
        {
            var p = Join(path, name);
            if (!obj.TryGetProperty(name, out var e))
            {
                if (required)
                {
                    Error(p, "Required.");
                }

                return null;
            }

            if (e.ValueKind != JsonValueKind.String)
            {
                Error(p, "Must be a string.");
                return null;
            }

            var s = e.GetString()!;
            if ((!allowEmpty && s.Length == 0) || s.Length > maxLength)
            {
                Error(p, allowEmpty ? $"At most {maxLength} characters." : $"1–{maxLength} characters.");
                return null;
            }

            return s;
        }

        public bool? Bool(JsonElement obj, string path, string name)
        {
            if (!obj.TryGetProperty(name, out var e))
            {
                return null;
            }

            if (e.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return e.GetBoolean();
            }

            Error(Join(path, name), "Must be true or false.");
            return null;
        }

        public TEnum Enum<TEnum>(JsonElement obj, string path, string name, TEnum fallback)
            where TEnum : struct, System.Enum
        {
            var s = String(obj, path, name, required: false, maxLength: 32);
            if (s is null)
            {
                return fallback;
            }

            // JSON uses lower case ("right", "serif"); enum names are PascalCase. Only exact lower-case spellings are accepted.
            var match = s.All(char.IsLower)
                ? System.Enum.GetNames<TEnum>().FirstOrDefault(n => string.Equals(n, s, StringComparison.OrdinalIgnoreCase))
                : null;
            if (match is null)
            {
                Error(Join(path, name), $"Use one of: {string.Join(", ", System.Enum.GetNames<TEnum>().Select(LowerCase))}.");
                return fallback;
            }

            return System.Enum.Parse<TEnum>(match);
        }

        public string? Color(JsonElement obj, string path, string name)
        {
            var s = String(obj, path, name, required: false, maxLength: 7);
            if (s is not null && !ColorPattern().IsMatch(s))
            {
                Error(Join(path, name), "Use a hex color like #1A232C.");
                return null;
            }

            return s;
        }

        public string? Binding(JsonElement obj, string path, string name)
        {
            var s = String(obj, path, name, required: true, maxLength: 200);
            if (s is not null && !DataPath.IsValid(s))
            {
                Error(Join(path, name), "Use a data path like invoice.number (letters, digits and _, separated by dots).");
                return null;
            }

            return s;
        }

        public string? Filter(JsonElement obj, string path, string name)
        {
            var s = String(obj, path, name, required: false, maxLength: 32);
            if (s is not null && !Filters.IsKnown(s))
            {
                Error(Join(path, name), $"Unknown filter. Use one of: {string.Join(", ", Filters.Names)}.");
                return null;
            }

            return s;
        }

        private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

        private static string LowerCase(string enumName) => string.Concat(enumName.Select(char.ToLowerInvariant));
    }
}
