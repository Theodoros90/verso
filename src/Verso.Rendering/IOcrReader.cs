namespace Verso.Rendering;

/// <summary>
/// Reads the words of one page image (OCR, ADR 0068) for the Extract fields and Classify document steps. The contract lives here (pure); the implementation
/// (Tesseract, in Verso.Ocr) is wired only in the Worker. The image may come from outside Verso (an upload, an email attachment, a scanned PDF): its size is
/// checked from its header before anything decodes it (<see cref="ImageHeader"/>).
/// </summary>
public interface IOcrReader
{
    /// <summary>The settings the reader runs with (the caller uses the page limit, the time limit and the confidence threshold).</summary>
    OcrOptions Options { get; }

    /// <summary>Recognises one PNG or JPEG image, or a TIFF's first page. Never throws for a bad image or a missing set-up: the result says why there are no words.</summary>
    Task<OcrPage> ReadAsync(byte[] image, CancellationToken ct) => ReadAsync(image, 0, ct);

    /// <summary>
    /// Recognises page <paramref name="page"/> (from 0) of a TIFF (ADR 0068 addendum 1); a PNG or JPEG has only page 0. A page the file doesn't have is
    /// <see cref="OcrPage.Unsupported"/>. Never throws for a bad image or a missing set-up.
    /// </summary>
    Task<OcrPage> ReadAsync(byte[] image, int page, CancellationToken ct);

    /// <summary>
    /// The same page as a new picture for a vision model (ADR 0090): turned upright by <paramref name="rotation"/> (the turn <see cref="ReadAsync(byte[], int, CancellationToken)"/>
    /// found), grey, at most <see cref="PagePicture.MaxSide"/> pixels a side and <see cref="PagePicture.MaxBytes"/>. Never throws for a bad image. A reader that can't make one says it is unsupported.
    /// </summary>
    Task<PagePicture> PictureAsync(byte[] image, int page, int rotation, CancellationToken ct) => Task.FromResult(new PagePicture(null, OcrPage.Unsupported));
}

/// <summary>A page prepared for a vision model (ADR 0090): a PNG that holds only pixels, or why there is none (a problem of <see cref="OcrPage"/>).</summary>
public sealed record PagePicture(byte[]? Png, string? Problem)
{
    /// <summary>The long side in pixels, about 200 DPI for an A4 page.</summary>
    public const int MaxSide = 2400;

    /// <summary>Five of these fit in a 20 MB request once written as base64.</summary>
    public const int MaxBytes = 2_800_000;

    /// <summary>The picture is document content: ToString shows only its size.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Png = [{Png?.Length ?? 0} bytes redacted], Problem = {Problem}");
        return true;
    }
}

/// <summary>
/// The words OCR found on one image, in image pixels (y grows downwards), ready for <see cref="LayoutText.Write"/>; or why there are none.
/// <paramref name="MeanConfidence"/> is Tesseract's mean word confidence, 0..1. <paramref name="Rotation"/> is the quarter-turn applied to read it (0, 90, 180, 270).
/// </summary>
public sealed record OcrPage(IReadOnlyList<LayoutWord> Words, double MeanConfidence, int Rotation, string? Problem)
{
    /// <summary>The language data folder or a language file is missing, or the engine could not start with it (a set-up fault).</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>The image is larger than <see cref="ImageHeader.MaxSide"/> on a side or <see cref="ImageHeader.MaxPixels"/> in all.</summary>
    public const string TooLarge = "too_large";

    /// <summary>The bytes are not a PNG, JPEG or TIFF image (or TIFF page) the reader can decode.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The OCR engine reported an error while reading a decodable image.</summary>
    public const string Failed = "failed";

    public static OcrPage Unread(string problem) => new([], 0, 0, problem);

    /// <summary>The words are document content: ToString shows only their count.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Words = [{Words.Count} redacted], MeanConfidence = {MeanConfidence:0.00}, Rotation = {Rotation}, Problem = {Problem}");
        return true;
    }
}

/// <summary>The Worker's OCR settings (section <c>Ocr</c>, ADR 0068). Without <see cref="TessdataPath"/> every scanned page fails <c>ocr.not_configured</c>.</summary>
public sealed record OcrOptions
{
    public const string Section = "Ocr";
    public const string DefaultLanguages = "eng";
    public const int DefaultMaxPages = 20;
    public const int DefaultTimeoutSeconds = 120;
    public const int MaxTimeoutSeconds = 300;
    public const double DefaultMinConfidence = 0.80;

    /// <summary>The folder holding the <c>.traineddata</c> files (the languages and <c>osd</c>).</summary>
    public string TessdataPath { get; init; } = "";

    /// <summary>Tesseract language codes joined by <c>+</c>, such as <c>eng</c> or <c>eng+ell</c>.</summary>
    public string Languages { get; init; } = DefaultLanguages;

    /// <summary>At most this many pages of one document are read through OCR (at most the 50-page limit of Extract fields).</summary>
    public int MaxPages { get; init; } = DefaultMaxPages;

    /// <summary>One deadline per document, checked between pages.</summary>
    public int TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;

    /// <summary>At most this many pages are recognised at once in the Worker (one engine each).</summary>
    public int MaxConcurrent { get; init; } = 1;

    /// <summary>A page whose mean confidence is below this is low confidence (0..1).</summary>
    public double MinConfidence { get; init; } = DefaultMinConfidence;

    /// <summary>Language codes are letters, digits and <c>_</c>, joined by <c>+</c> (as Tesseract names its files); anything else is refused.</summary>
    public static bool ValidLanguages(string? languages) =>
        !string.IsNullOrWhiteSpace(languages) && languages.Length <= 100 && System.Text.RegularExpressions.Regex.IsMatch(languages, "^[A-Za-z0-9_]{2,30}(\\+[A-Za-z0-9_]{2,30}){0,7}$");
}
