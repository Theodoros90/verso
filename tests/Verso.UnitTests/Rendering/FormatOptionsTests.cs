using System.Text.Json;
using Verso.Rendering.Binding;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using static Verso.UnitTests.Rendering.TestFiles;

namespace Verso.UnitTests.Rendering;

public sealed class FormatOptionsTests
{
    private static readonly FormatOptions European = FormatOptions.Default with
    {
        DatePattern = "dd/MM/yyyy",
        TimePattern = "hh:mm tt",
        DateTimePattern = "dd.MM.yyyy HH:mm",
        DecimalSeparator = ",",
        ThousandsSeparator = ".",
        CurrencySymbol = "€",
        CurrencyPosition = "after",
        CurrencySpaced = true,
    };

    [Theory]
    [InlineData("money", "1234.5", "1.234,50 €")]
    [InlineData("money", "-12", "-12,00 €")]
    [InlineData("number", "18450.25", "18.450,25")]
    [InlineData("date", "\"2026-11-02\"", "02/11/2026")]
    [InlineData("time", "\"2026-11-02T14:05:00+02:00\"", "02:05 PM")]
    [InlineData("time", "\"14:05\"", "02:05 PM")]
    [InlineData("datetime", "\"2026-11-02T23:30:00Z\"", "02.11.2026 23:30")]
    [InlineData("datetime", "\"2026-11-02\"", "02.11.2026 00:00")]
    public void Filters_UseTheGivenFormats(string filter, string json, string expected)
    {
        Assert.True(Filters.TryApply(filter, Json(json), out var result, European));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("time", "\"2026-11-02T14:05:00\"", "14:05")]
    [InlineData("datetime", "\"2026-11-02T14:05:00+02:00\"", "02 Nov 2026 14:05")]
    public void Defaults_ForNewFilters(string filter, string json, string expected)
    {
        Assert.True(Filters.TryApply(filter, Json(json), out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("time", "\"2026-11-02\"")]
    [InlineData("time", "\"abc\"")]
    [InlineData("datetime", "\"02/11/2026\"")]
    [InlineData("datetime", "\"14:05\"")]
    public void NewFilters_RejectUnsuitableValues(string filter, string json) =>
        Assert.False(Filters.TryApply(filter, Json(json), out _));

    [Fact]
    public void Default_IsValid_AndRoundTrips()
    {
        Assert.Null(FormatOptions.Validate(FormatOptions.Default));
        Assert.Equal(European, FormatOptions.FromJson(European.ToJson()));
    }

    [Theory]
    [InlineData("datePattern", "yyyy-QQ")]
    [InlineData("datePattern", "dd MMM yyyy HH:mm")]
    [InlineData("datePattern", "")]
    [InlineData("datePattern", "d")]
    [InlineData("timePattern", "dd HH")]
    [InlineData("dateTimePattern", "'x' yyyy")]
    [InlineData("thousandsSeparator", ".")]
    [InlineData("decimalSeparator", ";")]
    [InlineData("currencySymbol", "<b>")]
    [InlineData("currencySymbol", "")]
    [InlineData("currencyPosition", "middle")]
    public void Validate_RejectsBadValues(string field, string value)
    {
        var options = field switch
        {
            "datePattern" => FormatOptions.Default with { DatePattern = value },
            "timePattern" => FormatOptions.Default with { TimePattern = value },
            "dateTimePattern" => FormatOptions.Default with { DateTimePattern = value },
            "thousandsSeparator" => FormatOptions.Default with { ThousandsSeparator = value },
            "decimalSeparator" => FormatOptions.Default with { DecimalSeparator = value },
            "currencySymbol" => FormatOptions.Default with { CurrencySymbol = value },
            _ => FormatOptions.Default with { CurrencyPosition = value },
        };

        var errors = FormatOptions.Validate(options);
        Assert.NotNull(errors);
        Assert.Contains(field, errors!.Keys);
    }

    [Fact]
    public void Validate_AcceptsNoThousandsSeparator() =>
        Assert.Null(FormatOptions.Validate(FormatOptions.Default with { ThousandsSeparator = "" }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"datePattern":"QQ"}""")]
    public void FromJson_UnusableValue_IsNull_AndOrDefaultFallsBack(string? json)
    {
        Assert.Null(FormatOptions.FromJson(json));
        Assert.Equal(FormatOptions.Default, FormatOptions.OrDefault(json));
    }

    [Fact]
    public void PatternText_UsesFormats()
    {
        var data = Json("""{ "d": "2026-11-02" }""");
        Assert.Equal("inv-02/11/2026", PatternText.Resolve("inv-{{d|date}}", data, European).Text);
        Assert.Equal("inv-02 Nov 2026", PatternText.Resolve("inv-{{d|date}}", data).Text);
    }

    [Fact]
    public void HtmlRenderer_UsesFormats()
    {
        var layout = ParseValid("""
            { "layoutSchemaVersion": 1, "body": { "blocks": [
              { "id": "b1", "type": "field", "props": { "binding": "amount", "filter": "money" } } ] } }
            """);
        var data = Json("""{ "amount": 1234.5 }""");

        Assert.Contains("1.234,50 €", HtmlRenderer.Render(layout, A4, data, Verso.Rendering.RenderMode.Final, "t", European).Html);
        Assert.Contains("€1,234.50", HtmlRenderer.Render(layout, A4, data, Verso.Rendering.RenderMode.Final, "t").Html);
        Assert.Contains("1.234,50 €", string.Concat(Verso.Rendering.Docx.DocumentResolver.Resolve(layout, A4, data, "t", European).Body
            .SelectMany(b => b is Verso.Rendering.Docx.ParagraphBlock p ? p.Runs.Select(r => r.Text) : [])));
    }
}
