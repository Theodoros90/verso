namespace Verso.UnitTests.Ocr;

/// <summary>
/// ADR 0068: only the core TesseractOCR package (Apache-2.0) is used. Its add-ons are not: TesseractOCR.CheckBoxes (an AGPL-3.0 model) and the PDF add-ons
/// (the ImageMagick one needs Ghostscript, AGPL; the SkiaSharp one brings PDFium and SkiaSharp, never approved). And only the Worker references Verso.Ocr.
/// </summary>
public sealed class OcrPackageTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Verso.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (Verso.slnx) not found.");
    }

    [Fact]
    public void Only_the_core_tesseractocr_package_is_pinned()
    {
        var packages = File.ReadAllText(Path.Combine(Root(), "Directory.Packages.props"));

        Assert.Contains("<PackageVersion Include=\"TesseractOCR\" Version=\"5.5.11\" />", packages, StringComparison.Ordinal);
        Assert.DoesNotContain("Include=\"TesseractOCR.", packages, StringComparison.Ordinal); // no add-on, language or PDF package
    }

    [Fact]
    public void Only_the_worker_references_the_ocr_project()
    {
        var src = Path.Combine(Root(), "src");
        var referencing = Directory.GetFiles(src, "*.csproj", SearchOption.AllDirectories)
            .Where(p => File.ReadAllText(p).Contains("Verso.Ocr.csproj", StringComparison.Ordinal))
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        Assert.Equal(["Verso.Worker"], referencing);
    }

    [Fact]
    public void Only_the_ocr_project_references_tesseractocr_and_no_ghostscript_or_pdf_drawing_package_is_used()
    {
        var root = Root();
        var projects = Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
            .ToList();

        var tesseract = projects.Where(p => File.ReadAllText(p).Contains("Include=\"TesseractOCR", StringComparison.Ordinal)).Select(Path.GetFileNameWithoutExtension).ToList();
        Assert.Equal(["Verso.Ocr"], tesseract); // Rendering, Application, Api and the Worker get it only through Verso.Ocr

        string[] forbidden = ["Ghostscript", "Magick", "PDFium", "PdfiumViewer", "SkiaSharp", "Docnet"];
        foreach (var file in projects.Append(Path.Combine(root, "Directory.Packages.props")))
        {
            var text = File.ReadAllText(file);
            foreach (var name in forbidden)
            {
                Assert.False(text.Contains("Include=\"" + name, StringComparison.OrdinalIgnoreCase),
                    $"{Path.GetFileName(file)} references a {name} package, which ADR 0068 does not allow.");
            }
        }
    }
}
