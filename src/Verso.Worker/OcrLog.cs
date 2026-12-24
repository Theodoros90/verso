namespace Verso.Worker;

/// <summary>Startup log of the OCR set-up (ADR 0068): names the missing setting or files, never document content.</summary>
internal static partial class OcrLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Problem} Scanned PDFs and images in Extract fields and Classify document will fail with ocr.not_configured; digital documents are not affected.")]
    public static partial void NotSetUp(ILogger logger, string problem);
}
