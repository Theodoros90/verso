using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms.Fields;

namespace Verso.Rendering.PdfCombine;

/// <summary>
/// Reads the text layer of a PDF with PdfPig (Apache-2.0, ADR 0027), page by page up to the limit, written from the words' positions so that table columns
/// line up (<see cref="PdfLayoutText"/>, ADR 0067), and the values of its form fields (AcroForm, ADR 0066).
/// A PDF that can't be opened (encrypted, damaged, not a PDF) is <see cref="PdfText.Unreadable"/>; one whose pages hold no text and whose form has no
/// filled-in field (a scan) is <see cref="PdfText.NoText"/>. Nothing in the PDF is run: no scripts, actions or links are followed; only the text operators
/// and the fields' stored values are read.
/// </summary>
public sealed class PdfPigTextReader : IPdfTextReader
{
    public PdfText Read(byte[] pdf, int maxPages)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        try
        {
            using var document = PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = true });
            var pages = Math.Min(document.NumberOfPages, Math.Max(1, maxPages));
            var text = new StringBuilder();
            for (var number = 1; number <= pages; number++)
            {
                var page = PdfLayoutText.Page(document.GetPage(number)).Trim('\n'); // columns kept lined up (ADR 0067)
                if (page.Length == 0)
                {
                    continue;
                }

                if (text.Length > 0)
                {
                    text.Append("\n\n");
                }

                text.Append(page);
            }

            var fields = FormFields(document);
            if (text.Length == 0 && fields.Count == 0)
            {
                return new PdfText(null, pages, PdfText.NoText);
            }

            return new PdfText(text.Length == 0 ? null : text.ToString(), pages, null) { FormFields = fields };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PdfText(null, 0, PdfText.Unreadable); // the exception's text may quote the file: not kept
        }
    }

    /// <summary>The filled-in fields of the document's form, in its order, at most <see cref="PdfText.MaxFormFields"/>.</summary>
    private static List<PdfFormField> FormFields(PdfDocument document)
    {
        var fields = new List<PdfFormField>();
        if (!document.TryGetForm(out var form) || form is null)
        {
            return fields;
        }

        foreach (var field in form.Fields)
        {
            Collect(field, null, fields);
        }

        return fields;
    }

    private static void Collect(AcroFieldBase field, string? parent, List<PdfFormField> into)
    {
        if (into.Count >= PdfText.MaxFormFields)
        {
            return;
        }

        var partial = field.Information?.PartialName;
        var name = string.IsNullOrWhiteSpace(partial) ? parent : parent is null ? partial : parent + "." + partial;
        switch (field)
        {
            case AcroTextField text:
                Add(into, name, text.Value);
                break;
            case AcroCheckboxField box:
                Add(into, name, box.IsChecked ? "Yes" : "No");
                break;
            case AcroCheckboxesField boxes:
                Add(into, name, boxes.Children.OfType<AcroCheckboxField>().Any(b => b.IsChecked) ? "Yes" : "No");
                break;
            case AcroRadioButtonsField radios:
                Add(into, name, radios.Children.OfType<AcroRadioButtonField>().FirstOrDefault(r => r.IsSelected)?.CurrentValue?.Data);
                break;
            case AcroRadioButtonField radio:
                Add(into, name, radio.IsSelected ? radio.CurrentValue?.Data : null);
                break;
            case AcroComboBoxField combo:
                Add(into, name, string.Join(", ", combo.SelectedOptions ?? []));
                break;
            case AcroListBoxField list:
                Add(into, name, string.Join(", ", list.SelectedOptions ?? []));
                break;
            case AcroNonTerminalField group:
                foreach (var child in group.Children)
                {
                    Collect(child, name, into);
                }

                break;
            default:
                break; // signatures, push buttons and unknown fields are never read
        }
    }

    /// <summary>A field with a value: name and value on one line (line breaks and control characters become spaces), each cut to its limit.</summary>
    private static void Add(List<PdfFormField> into, string? name, string? value)
    {
        var cleanValue = OneLine(value, PdfText.MaxFormValueLength);
        if (cleanValue.Length == 0 || into.Count >= PdfText.MaxFormFields)
        {
            return;
        }

        var cleanName = OneLine(name, PdfText.MaxFormNameLength);
        into.Add(new PdfFormField(cleanName.Length == 0 ? "field" : cleanName, cleanValue));
    }

    private static string OneLine(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var line = new StringBuilder(Math.Min(text.Length, max + 1));
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = line.Length > 0;
                continue;
            }

            if (space)
            {
                line.Append(' ');
                space = false;
            }

            line.Append(c);
            if (line.Length >= max)
            {
                break;
            }
        }

        var result = line.ToString();
        if (result.Length > max)
        {
            result = result[..max];
        }

        if (result.Length > 0 && char.IsHighSurrogate(result[^1]))
        {
            result = result[..^1];
        }

        return result;
    }
}
