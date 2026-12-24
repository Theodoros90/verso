using System.Globalization;
using System.Text;
using Verso.Rendering;
using Verso.Rendering.PdfCombine;

namespace Verso.UnitTests.PdfCombine;

/// <summary>The PDF text reader of the Extract fields step (PdfPig, ADR 0027): pages joined, the page limit kept, scans and broken files reported, never thrown.</summary>
public sealed class PdfPigTextReaderTests
{
    /// <summary>A minimal, valid PDF with one page per text (Helvetica, not embedded); a null text gives a page with no text operators (like a scan).</summary>
    private static byte[] Pdf(params string?[] pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "", // the page tree, filled in below
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        var kids = new List<int>();
        foreach (var text in pages)
        {
            var content = text is null ? "" : $"BT /F1 12 Tf 72 720 Td ({text}) Tj ET";
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
            var contentId = objects.Count;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentId} 0 R >>");
            kids.Add(objects.Count);
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>";

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    /// <summary>
    /// A minimal fillable PDF (AcroForm, ADR 0066): one page with <paramref name="pageText"/> (none when null) and the given field objects. Objects 1..6 are
    /// fixed (catalog, pages, font, content, page, an empty appearance stream that check boxes and radio buttons point at as 6 0 R); <paramref name="fields"/>
    /// become objects 7, 8, ... in order and may refer to each other and to the page (5 0 R) by those numbers. <paramref name="roots"/> are the object
    /// numbers listed in the form's /Fields, <paramref name="widgets"/> those listed in the page's /Annots.
    /// </summary>
    private static byte[] FormPdf(string? pageText, int[] roots, int[] widgets, params string[] fields)
    {
        var content = pageText is null ? "" : $"BT /F1 12 Tf 72 720 Td ({pageText}) Tj ET";
        string Refs(IEnumerable<int> ids) => string.Join(' ', ids.Select(i => $"{i} 0 R"));
        var objects = new List<string>
        {
            $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{Refs(roots)}] >> >>",
            "<< /Type /Pages /Kids [5 0 R] /Count 1 >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents 4 0 R /Annots [{Refs(widgets)}] >>",
            "<< /Type /XObject /Subtype /Form /BBox [0 0 10 10] /Length 0 >>\nstream\n\nendstream",
        };
        objects.AddRange(fields);

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private const string Widget = "/Type /Annot /Subtype /Widget /P 5 0 R /Rect [72 600 200 620]";

    private static string TextField(string name, string? value, string extra = "") =>
        $"<< {Widget} /FT /Tx /T ({name}){(value is null ? "" : $" /V ({value})")}{extra} >>";

    private static string CheckBox(string name, bool on) =>
        $"<< {Widget} /FT /Btn /T ({name}) /V /{(on ? "Yes" : "Off")} /AS /{(on ? "Yes" : "Off")} /AP << /N << /Yes 6 0 R /Off 6 0 R >> >> >>";

    private readonly PdfPigTextReader _reader = new();

    /// <summary>One page whose content shows each (x, y, text) with Helvetica 10 pt at that position (ADR 0067 layout tests).</summary>
    private static byte[] PlacedPdf(params (int X, int Y, string Text)[] runs) =>
        RawPagePdf(string.Join('\n', runs.Select(r => $"BT /F1 10 Tf {r.X} {r.Y} Td ({r.Text}) Tj ET")));

    private static byte[] RawPagePdf(string content)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [5 0 R] /Count 1 >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents 4 0 R >>",
        };
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    [Fact]
    public void Keeps_a_tables_columns_lined_up()
    {
        // Written out of order on purpose: the reader places words by position, not by the order of the content stream.
        var result = _reader.Read(
            PlacedPdf(
                (72, 700, "Description"), (250, 700, "Qty"), (350, 700, "Unit price"), (450, 700, "Amount"),
                (250, 660, "3"), (72, 660, "Wire transfer"), (350, 660, "8.00"), (450, 660, "24.00"),
                (72, 680, "Account fee"), (250, 680, "1"), (350, 680, "12.50"), (450, 680, "12.50")),
            maxPages: 50);

        var lines = result.Text!.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("Description", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("Account fee", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("Wire transfer", lines[2], StringComparison.Ordinal);
        foreach (var (header, row1, row2) in new[] { ("Qty", "1", "3"), ("Unit price", "12.50", "8.00"), ("Amount", "12.50", "24.00") })
        {
            var column = lines[0].IndexOf(header, StringComparison.Ordinal);
            Assert.Equal(column, lines[1].IndexOf(row1, column > 0 ? column - 1 : 0, StringComparison.Ordinal));
            Assert.Equal(column, lines[2].IndexOf(row2, column > 0 ? column - 1 : 0, StringComparison.Ordinal));
        }

        Assert.Contains("Account fee  ", lines[1], StringComparison.Ordinal); // a wide gap is at least two spaces
        Assert.All(lines, l => Assert.Equal(l.TrimEnd(), l)); // no trailing spaces
    }

    [Fact]
    public void Separates_paragraphs_far_apart_with_a_blank_line_and_keeps_words_of_one_run_one_space_apart()
    {
        var result = _reader.Read(PlacedPdf((72, 700, "Dear customer,"), (72, 688, "your statement is ready."), (72, 600, "Kind regards")), maxPages: 50);

        Assert.Equal("Dear customer,\nyour statement is ready.\n\nKind regards", result.Text);
    }

    [Fact]
    public void Reads_filled_in_text_fields_and_check_boxes_in_the_form_order()
    {
        var result = _reader.Read(
            FormPdf("Account opening form", [7, 8, 9], [7, 8, 9],
                TextField("customerName", "Maria Georgiou"),
                CheckBox("agreesToTerms", on: true),
                CheckBox("wantsNewsletter", on: false)),
            maxPages: 50);

        Assert.Null(result.Problem);
        Assert.Contains("Account opening form", result.Text, StringComparison.Ordinal);
        Assert.Equal(
            [new PdfFormField("customerName", "Maria Georgiou"), new PdfFormField("agreesToTerms", "Yes"), new PdfFormField("wantsNewsletter", "No")],
            result.FormFields);
    }

    [Fact]
    public void Names_a_field_inside_a_group_with_its_parents_names_joined_by_dots()
    {
        var result = _reader.Read(
            FormPdf(null, [7], [8],
                "<< /T (applicant) /Kids [8 0 R] >>",
                TextField("iban", "CY17002001280000001200527600", " /Parent 7 0 R")),
            maxPages: 50);

        Assert.Equal([new PdfFormField("applicant.iban", "CY17002001280000001200527600")], result.FormFields);
    }

    [Fact]
    public void Reads_the_chosen_option_of_a_radio_group_and_of_a_combo_box()
    {
        var radio = $"/FT /Btn /Ff {1 << 15 | 1 << 14}";
        var result = _reader.Read(
            FormPdf(null, [7, 10], [8, 9, 10],
                $"<< {radio} /T (maritalStatus) /V /Married /Kids [8 0 R 9 0 R] >>",
                $"<< {Widget} /Parent 7 0 R /AS /Off /AP << /N << /Single 6 0 R /Off 6 0 R >> >> >>",
                $"<< {Widget} /Parent 7 0 R /AS /Married /AP << /N << /Married 6 0 R /Off 6 0 R >> >> >>",
                $"<< {Widget} /FT /Ch /Ff {1 << 17} /T (country) /Opt [(Cyprus) (Greece)] /V (Greece) >>"),
            maxPages: 50);

        Assert.Equal([new PdfFormField("maritalStatus", "Married"), new PdfFormField("country", "Greece")], result.FormFields);
    }

    [Fact]
    public void Leaves_out_empty_text_fields_signatures_and_buttons()
    {
        var result = _reader.Read(
            FormPdf("Signed form", [7, 8, 9, 10], [7, 8, 9, 10],
                TextField("notes", null),
                TextField("reference", "   "),
                $"<< {Widget} /FT /Sig /T (signature) >>",
                $"<< {Widget} /FT /Btn /Ff {1 << 16} /T (submit) >>"),
            maxPages: 50);

        Assert.Null(result.Problem);
        Assert.Empty(result.FormFields);
    }

    [Fact]
    public void A_form_with_filled_in_fields_but_no_page_text_is_not_no_text()
    {
        var result = _reader.Read(FormPdf(null, [7], [7], TextField("total", "1250.50")), maxPages: 50);

        Assert.Null(result.Problem);
        Assert.Null(result.Text);
        Assert.Equal([new PdfFormField("total", "1250.50")], result.FormFields);
    }

    [Fact]
    public void Keeps_a_value_on_one_line_and_cuts_long_names_and_values()
    {
        var longName = new string('n', PdfText.MaxFormNameLength + 20);
        var longValue = new string('v', PdfText.MaxFormValueLength + 20);
        var result = _reader.Read(
            FormPdf(null, [7, 8], [7, 8],
                TextField("address", @"1 Main Street\nNicosia\r\t1010"),
                TextField(longName, longValue)),
            maxPages: 50);

        Assert.Equal("1 Main Street Nicosia 1010", result.FormFields[0].Value);
        Assert.Equal(PdfText.MaxFormNameLength, result.FormFields[1].Name.Length);
        Assert.Equal(PdfText.MaxFormValueLength, result.FormFields[1].Value.Length);
    }

    [Fact]
    public void Reads_at_most_the_field_limit()
    {
        var count = PdfText.MaxFormFields + 5;
        var ids = Enumerable.Range(7, count).ToArray();
        var result = _reader.Read(
            FormPdf(null, ids, ids, [.. Enumerable.Range(0, count).Select(i => TextField($"f{i}", $"v{i}"))]),
            maxPages: 50);

        Assert.Equal(PdfText.MaxFormFields, result.FormFields.Count);
        Assert.Equal("f0", result.FormFields[0].Name);
    }

    [Fact]
    public void ToString_never_prints_a_form_value() =>
        Assert.DoesNotContain("Maria", _reader.Read(FormPdf(null, [7], [7], TextField("customerName", "Maria Georgiou")), 50).ToString(), StringComparison.Ordinal);

    [Fact]
    public void Reads_the_text_of_every_page_joined_by_a_blank_line()
    {
        var result = _reader.Read(Pdf("Invoice number INV-1001", "Total due 1250.50"), maxPages: 50);

        Assert.Null(result.Problem);
        Assert.Equal(2, result.Pages);
        Assert.Contains("Invoice number INV-1001", result.Text, StringComparison.Ordinal);
        Assert.Contains("\n\nTotal due 1250.50", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Stops_at_the_page_limit()
    {
        var result = _reader.Read(Pdf("first page", "second page", "third page"), maxPages: 2);

        Assert.Equal(2, result.Pages);
        Assert.DoesNotContain("third", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pdf_without_text_is_no_text()
    {
        var result = _reader.Read(Pdf(null, null), maxPages: 50);

        Assert.Equal(PdfText.NoText, result.Problem);
        Assert.Null(result.Text);
    }

    [Fact]
    public void Something_that_is_not_a_pdf_is_unreadable_and_never_throws()
    {
        Assert.Equal(PdfText.Unreadable, _reader.Read(Encoding.ASCII.GetBytes("not a pdf at all"), maxPages: 50).Problem);
        Assert.Equal(PdfText.Unreadable, _reader.Read([], maxPages: 50).Problem);
    }

    [Fact]
    public void ToString_never_prints_the_text() =>
        Assert.DoesNotContain("INV-1001", _reader.Read(Pdf("INV-1001"), 50).ToString(), StringComparison.Ordinal);
}
