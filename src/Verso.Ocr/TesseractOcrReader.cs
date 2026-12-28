using System.Collections.Concurrent;
using TesseractOCR;
using TesseractOCR.Enums;
using Verso.Rendering;
using OcrImage = TesseractOCR.Pix.Image;

namespace Verso.Ocr;

/// <summary>
/// OCR of one page image (PNG, JPEG, or one page of a TIFF) with Tesseract (TesseractOCR 5.5.11, native Tesseract 5.5.5 / Leptonica 1.87.0; ADR 0068). The language data comes from
/// <see cref="OcrOptions.TessdataPath"/> (tessdata_best files, pinned by SHA-256 in the offline bundle) and is checked before any engine starts.
/// <para>
/// Each page: the size is read from the image's header and checked (<see cref="ImageHeader"/>) before Leptonica decodes it; Tesseract's orientation detection
/// (<c>osd</c>, legacy engine) runs first, and a page it finds turned is read both as it is and turned upright, the reading with the higher mean confidence
/// kept; the recognition itself uses the LSTM engine. At most <see cref="OcrOptions.MaxConcurrent"/> pages are read at once, each with its own engines (an
/// <see cref="Engine"/> is never shared between threads); an engine that reported an error is thrown away.
/// </para>
/// Nothing here logs or keeps the image or its words. A native crash in Leptonica or Tesseract can't be caught: it stops the Worker (ADR 0068, point 7).
/// </summary>
public sealed class TesseractOcrReader : IOcrReader, IDisposable
{
    /// <summary>Orientation detection's own language file (legacy engine data).</summary>
    public const string OsdLanguage = "osd";

    private readonly ConcurrentBag<Engines> _idle = [];
    private readonly SemaphoreSlim _slots;
    private readonly string? _setupProblem;

    public TesseractOcrReader(OcrOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options with
        {
            MaxPages = Math.Clamp(options.MaxPages, 1, 50),
            TimeoutSeconds = Math.Clamp(options.TimeoutSeconds, 5, OcrOptions.MaxTimeoutSeconds),
            MaxConcurrent = Math.Clamp(options.MaxConcurrent, 1, 16),
            MinConfidence = Math.Clamp(options.MinConfidence, 0, 1),
        };
        _slots = new SemaphoreSlim(Options.MaxConcurrent, Options.MaxConcurrent);
        _setupProblem = SetupProblem(Options);
    }

    public OcrOptions Options { get; }

    /// <summary>
    /// Why OCR can't run with these settings (for the Worker's startup log and for every page), or null: the folder must exist and hold a
    /// <c>.traineddata</c> file for each language and for <c>osd</c>. The message names files, never document content.
    /// </summary>
    public static string? SetupProblem(OcrOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.TessdataPath))
        {
            return $"OCR is not set up: {OcrOptions.Section}:TessdataPath is empty.";
        }

        if (!OcrOptions.ValidLanguages(options.Languages))
        {
            return $"OCR is not set up: {OcrOptions.Section}:Languages must be Tesseract language codes joined by +, such as eng or eng+ell.";
        }

        if (!Directory.Exists(options.TessdataPath))
        {
            return $"OCR is not set up: the folder {OcrOptions.Section}:TessdataPath names does not exist.";
        }

        var missing = options.Languages.Split('+').Append(OsdLanguage)
            .Where(l => !File.Exists(Path.Combine(options.TessdataPath, l + ".traineddata"))).ToList();
        return missing.Count == 0 ? null : $"OCR is not set up: {string.Join(", ", missing.Select(l => l + ".traineddata"))} missing from the {OcrOptions.Section}:TessdataPath folder.";
    }

    public Task<OcrPage> ReadAsync(byte[] image, CancellationToken ct) => ReadAsync(image, 0, ct);

    public async Task<OcrPage> ReadAsync(byte[] image, int page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (_setupProblem is not null)
        {
            return OcrPage.Unread(OcrPage.NotConfigured);
        }

        var (tiff, problem) = Check(image, page);
        if (problem is not null)
        {
            return OcrPage.Unread(problem);
        }

        await _slots.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            Engines? engines;
            try
            {
                engines = _idle.TryTake(out var idle) ? idle : new Engines(Options);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return OcrPage.Unread(OcrPage.NotConfigured); // the language data could not be loaded; the text is not kept
            }

            OcrImage? decoded;
            try
            {
                decoded = Decode(image, page, tiff);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _idle.Add(engines);
                return OcrPage.Unread(OcrPage.Unsupported);
            }

            using (decoded)
            {
                try
                {
                    var read = Recognise(engines, decoded);
                    _idle.Add(engines);
                    return read;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    engines.Dispose(); // an engine that failed is not reused
                    return OcrPage.Unread(OcrPage.Failed);
                }
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Whether the image is a TIFF, and why its page can't be decoded, from its header alone.</summary>
    private static (bool Tiff, string? Problem) Check(byte[] image, int page)
    {
        // A TIFF page's size comes from its own directory (ADR 0068 addendum 1); a PNG or JPEG has one page.
        var tiff = ImageHeader.TiffPages(image);
        int width, height;
        if (tiff is not null)
        {
            if (page < 0 || page >= tiff.Count)
            {
                return (true, OcrPage.Unsupported);
            }

            (width, height) = (tiff[page].Width, tiff[page].Height);
            if (width == 0 || height == 0)
            {
                return (true, OcrPage.Unsupported);
            }
        }
        else if (page != 0 || !ImageHeader.TryRead(image, out _, out width, out height))
        {
            return (false, OcrPage.Unsupported);
        }

        return (tiff is not null, ImageHeader.WithinLimits(width, height) ? null : OcrPage.TooLarge);
    }

    private static OcrImage Decode(byte[] image, int page, bool tiff) => tiff ? OcrImage.LoadTiffFromMemory(image, page) : OcrImage.LoadFromMemory(image);

    /// <inheritdoc />
    public async Task<PagePicture> PictureAsync(byte[] image, int page, int rotation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        var (tiff, problem) = Check(image, page);
        if (problem is not null)
        {
            return new PagePicture(null, problem);
        }

        await _slots.WaitAsync(ct); // decoding takes as much memory as reading, so it counts as a page being read
        try
        {
            ct.ThrowIfCancellationRequested();
            using var decoded = Decode(image, page, tiff);
            using var upright = Upright(decoded, rotation);
            using var grey = upright.ConvertToGray();
            var scale = Math.Min(1f, (float)PagePicture.MaxSide / Math.Max(grey.Width, grey.Height));
            while (true)
            {
                using var scaled = scale < 1f ? grey.Scale(scale, scale) : grey.Clone();
                var png = GreyPng.Write(Pixels(scaled), scaled.Width, scaled.Height);
                if (png.Length <= PagePicture.MaxBytes)
                {
                    return new PagePicture(png, null);
                }

                scale *= 0.85f; // a noisy photo packs badly: a little smaller each time until it fits
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            return new PagePicture(null, OcrPage.Unsupported); // the text could describe the picture: not kept
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>The pixels of an 8-bit grey image. Leptonica keeps each row in 32-bit words with the first pixel in the highest byte.</summary>
    private static byte[] Pixels(OcrImage image)
    {
        if (image.Depth != 8)
        {
            throw new InvalidOperationException("The picture is not 8-bit grey.");
        }

        var data = image.GetData();
        var (width, height) = (image.Width, image.Height);
        var pixels = new byte[width * height];
        var line = new byte[data.WordsPerLine * 4];
        for (var y = 0; y < height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(data.PixData + (y * line.Length), line, 0, line.Length);
            for (var x = 0; x < width; x++)
            {
                pixels[(y * width) + x] = line[x ^ 3];
            }
        }

        return pixels;
    }

    private static OcrPage Recognise(Engines engines, OcrImage image)
    {
        var upright = Read(engines.Text, image, 0);
        var turned = Orientation(engines.Osd, image);
        if (turned == 0)
        {
            return upright;
        }

        // The detected clockwise turn is undone; the reading that Tesseract is surer of is kept (orientation detection can be wrong on sparse pages).
        using var corrected = Upright(image, turned);
        var rotated = Read(engines.Text, corrected, turned);
        return rotated.MeanConfidence >= upright.MeanConfidence ? rotated : upright;
    }

    /// <summary>A new image with the given clockwise turn undone.</summary>
    private static OcrImage Upright(OcrImage image, int turned) => turned switch
    {
        90 => image.Rotate90(RotationDirection.CounterClockwise),
        180 => Half(image),
        270 => image.Rotate90(RotationDirection.Clockwise),
        _ => image.Clone(),
    };

    private static OcrImage Half(OcrImage image)
    {
        using var quarter = image.Rotate90(RotationDirection.Clockwise);
        return quarter.Rotate90(RotationDirection.Clockwise);
    }

    /// <summary>The clockwise turn (0, 90, 180, 270) orientation detection reports; 0 when it can't tell (too little text).</summary>
    private static int Orientation(Engine osd, OcrImage image)
    {
        try
        {
            using var page = osd.Process(image, PageSegMode.OsdOnly);
            page.DetectOrientation(out var degrees, out _);
            return degrees is 90 or 180 or 270 ? degrees : 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    private static OcrPage Read(Engine engine, OcrImage image, int rotation)
    {
        using var page = engine.Process(image);
        var words = new List<LayoutWord>();
        foreach (var block in page.Layout)
        {
            foreach (var paragraph in block.Paragraphs)
            {
                foreach (var line in paragraph.TextLines)
                {
                    foreach (var word in line.Words)
                    {
                        var text = word.Text?.Trim();
                        if (string.IsNullOrEmpty(text) || word.BoundingBox is not { } box)
                        {
                            continue;
                        }

                        var baseline = word.Baseline is { } b ? Math.Max(b.Y1, b.Y2) : box.Y2;
                        words.Add(new LayoutWord(text, box.X1, box.X2, baseline, box.Y2 - box.Y1));
                    }
                }
            }
        }

        return new OcrPage(words, words.Count == 0 ? 0 : Math.Clamp(page.MeanConfidence, 0, 1), rotation, null);
    }

    public void Dispose()
    {
        while (_idle.TryTake(out var engines))
        {
            engines.Dispose();
        }

        _slots.Dispose();
    }

    /// <summary>One slot's engines: recognition (LSTM, the configured languages) and orientation detection (legacy engine, <c>osd</c>).</summary>
    private sealed class Engines : IDisposable
    {
        public Engines(OcrOptions options)
        {
            Text = new Engine(options.TessdataPath, options.Languages, EngineMode.LstmOnly);
            try
            {
                Osd = new Engine(options.TessdataPath, OsdLanguage, EngineMode.TesseractOnly);
            }
            catch
            {
                Text.Dispose();
                throw;
            }
        }

        public Engine Text { get; }

        public Engine Osd { get; }

        public void Dispose()
        {
            Text.Dispose();
            Osd.Dispose();
        }
    }
}
