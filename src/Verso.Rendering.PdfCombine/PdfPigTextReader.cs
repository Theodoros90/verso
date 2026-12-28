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
    /// <summary>A page's largest picture must cover at least this share of the page to be read through OCR (ADR 0068).</summary>
    internal const double MinImageCoverage = 0.5;

    public PdfText Read(byte[] pdf, int maxPages) => Read(pdf, maxPages, 0);

    public PdfText Read(byte[] pdf, int maxPages, int maxImagePages) => Read(pdf, maxPages, maxImagePages, textPagesToo: false);

    public PdfText ReadWithPictures(byte[] pdf, int maxPages, int maxImagePages) => Read(pdf, maxPages, maxImagePages, textPagesToo: true);

    private static PdfText Read(byte[] pdf, int maxPages, int maxImagePages, bool textPagesToo)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        try
        {
            using var document = PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = true });
            var pages = Math.Min(document.NumberOfPages, Math.Max(1, maxPages));
            var text = new StringBuilder();
            var pageTexts = new List<string>(pages);
            var images = new List<PdfPageImage>();
            var leftOut = 0;
            for (var number = 1; number <= pages; number++)
            {
                var pdfPage = document.GetPage(number);
                var page = PdfLayoutText.Page(pdfPage).Trim('\n'); // columns kept lined up (ADR 0067)
                pageTexts.Add(page);
                if (maxImagePages > 0 && (page.Length == 0 || textPagesToo) && LargestImage(pdfPage) is { } picture)
                {
                    if (images.Count < maxImagePages)
                    {
                        images.Add(ScannedImage(picture, number) with { HasVisibleText = page.Length > 0 && HasVisibleText(pdfPage) });
                    }
                    else
                    {
                        leftOut++;
                    }
                }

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
            if (text.Length == 0 && fields.Count == 0 && images.Count == 0)
            {
                return new PdfText(null, pages, PdfText.NoText);
            }

            return new PdfText(text.Length == 0 ? null : text.ToString(), pages, null)
            {
                FormFields = fields,
                PageTexts = maxImagePages > 0 ? pageTexts : [],
                ImagePages = images,
                ImagePagesLeftOut = leftOut,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PdfText(null, 0, PdfText.Unreadable); // the exception's text may quote the file: not kept
        }
    }

    /// <summary>
    /// The picture of a page without text (ADR 0068): its largest image, when it covers at least <see cref="MinImageCoverage"/> of the page; null for a page
    /// without such a picture (blank, or vector drawing only: not read). The size is checked from the PDF's image dictionary before anything is decoded. A
    /// JPEG (DCTDecode alone) is handed over as stored; JBIG2 and JPEG 2000 are not supported; anything else is decoded to PNG by PdfPig (Flate, LZW, CCITT
    /// fax, run length), or is unsupported when PdfPig can't.
    /// </summary>
    private static UglyToad.PdfPig.Content.IPdfImage? LargestImage(UglyToad.PdfPig.Content.Page page)
    {
        var pageArea = Math.Abs(page.Width * page.Height);
        var image = page.GetImages().OrderByDescending(i => Math.Abs(i.BoundingBox.Width * i.BoundingBox.Height)).FirstOrDefault();
        return image is null || pageArea <= 0 || Math.Abs(image.BoundingBox.Width * image.BoundingBox.Height) < MinImageCoverage * pageArea ? null : image;
    }

    /// <summary>Scanners write their text layer with rendering mode 3 ("neither fill nor stroke"), so it can be searched but not seen.</summary>
    private static bool HasVisibleText(UglyToad.PdfPig.Content.Page page) =>
        page.Letters.Any(l => !string.IsNullOrWhiteSpace(l.Value) && l.RenderingMode is not (UglyToad.PdfPig.Core.TextRenderingMode.Neither or UglyToad.PdfPig.Core.TextRenderingMode.NeitherClip));

    private static PdfPageImage ScannedImage(UglyToad.PdfPig.Content.IPdfImage image, int number)
    {

        if (!ImageHeader.WithinLimits(image.WidthInSamples, image.HeightInSamples))
        {
            return new PdfPageImage(number, null, PdfPageImage.TooLarge);
        }

        var filters = Filters(image.ImageDictionary);
        if (filters.Any(f => f is "JBIG2Decode" or "JPXDecode"))
        {
            return new PdfPageImage(number, null, PdfPageImage.Unsupported);
        }

        if (filters is ["DCTDecode" or "DCT"])
        {
            var jpeg = image.RawMemory.ToArray();
            return ImageHeader.TryRead(jpeg, out _, out var w, out var h) && ImageHeader.WithinLimits(w, h)
                ? new PdfPageImage(number, jpeg, null)
                : new PdfPageImage(number, null, ImageHeader.TryRead(jpeg, out _, out _, out _) ? PdfPageImage.TooLarge : PdfPageImage.Unsupported);
        }

        try
        {
            return image.TryGetPng(out var png) && png is { Length: > 0 } ? new PdfPageImage(number, png, null) : new PdfPageImage(number, null, PdfPageImage.Unsupported);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PdfPageImage(number, null, PdfPageImage.Unsupported); // a filter PdfPig can't decode; the text may quote the file: not kept
        }
    }

    private static List<string> Filters(UglyToad.PdfPig.Tokens.DictionaryToken dictionary)
    {
        if (!dictionary.TryGet(UglyToad.PdfPig.Tokens.NameToken.Filter, out var token) && !dictionary.TryGet(UglyToad.PdfPig.Tokens.NameToken.F, out token))
        {
            return [];
        }

        return token switch
        {
            UglyToad.PdfPig.Tokens.NameToken name => [name.Data],
            UglyToad.PdfPig.Tokens.ArrayToken array => [.. array.Data.OfType<UglyToad.PdfPig.Tokens.NameToken>().Select(n => n.Data)],
            _ => [],
        };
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
