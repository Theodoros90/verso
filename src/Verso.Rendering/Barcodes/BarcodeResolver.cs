using System.Text;
using System.Text.Json;
using Verso.Rendering.Binding;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;

namespace Verso.Rendering.Barcodes;

/// <summary>
/// Fills a barcode element's value from the data and encodes it, for the HTML and DOCX renderers. A missing value or a value the
/// format can't carry is reported (<c>binding.missing</c>, <c>binding.not_scalar</c>, <c>barcode.invalid_value</c>) and gives no symbol.
/// The value itself is never put in a message.
/// </summary>
internal static class BarcodeResolver
{
    /// <param name="Failure">Why there is no symbol; null when there is one.</param>
    internal sealed record Result(BarcodeSymbol? Symbol, string? Failure);

    public static Result Resolve(BarcodeElement b, JsonElement data, RenderContext ctx)
    {
        var sb = new StringBuilder();
        var complete = true;
        foreach (var part in TextTemplate.Parse(b.Value))
        {
            switch (part)
            {
                case LiteralPart literal:
                    sb.Append(literal.Text);
                    break;
                case TokenPart token:
                    if (TokenText(data, token, b.Id, ctx) is { } text)
                    {
                        sb.Append(text);
                    }
                    else
                    {
                        complete = false;
                    }

                    break;
                case MalformedTokenPart bad:
                    ctx.Report(IssueSeverity.Error, "token.malformed", $"'{bad.Source}' isn't a valid binding. Use {{{{path}}}} or {{{{path|filter}}}}.", b.Id, null);
                    complete = false;
                    break;
            }
        }

        if (!complete)
        {
            return new Result(null, "The value isn't available.");
        }

        if (!BarcodeEncoder.TryEncode(b.Format, sb.ToString(), b.Level, out var symbol, out var error))
        {
            ctx.Report(IssueSeverity.Error, "barcode.invalid_value", $"The {BarcodeEncoder.Name(b.Format)} barcode can't be made: {error}", b.Id, null);
            return new Result(null, error);
        }

        return new Result(symbol, null);
    }

    private static string? TokenText(JsonElement data, TokenPart token, string elementId, RenderContext ctx)
    {
        if (!DataPath.TryResolve(data, token.Path, out var value))
        {
            ctx.Report(IssueSeverity.Error, "binding.missing", $"No value for '{token.Path}'.", elementId, token.Path);
            return null;
        }

        if (!Filters.TryGetScalarText(value, out var text))
        {
            ctx.Report(IssueSeverity.Error, "binding.not_scalar", $"'{token.Path}' is a {value.ValueKind.ToString().ToLowerInvariant()}, not a single value.", elementId, token.Path);
            return null;
        }

        if (token.Filter is not null)
        {
            if (Filters.TryApply(token.Filter, value, out var formatted, ctx.Formats))
            {
                return formatted;
            }

            ctx.Report(IssueSeverity.Warning, "filter.invalid_input", $"Filter '{token.Filter}' can't format '{text}' at '{token.Path}'; using it as is.", elementId, token.Path);
        }

        return text;
    }
}
