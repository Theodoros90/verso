using System.Text;
using Verso.Ocr;
using Verso.Rendering;

namespace Verso.UnitTests.Ocr;

/// <summary>
/// Preparing a scanned page for a vision model (ADR 0090) with the real Leptonica: the new PNG holds only pixels, is upright, within the size limits, and a
/// picture that is too large or not an image is refused without throwing.
/// </summary>
public sealed class PagePictureTests : IDisposable
{
    private readonly TesseractOcrReader _reader = new(new OcrOptions { TessdataPath = OcrFiles.Tessdata() });

    public void Dispose() => _reader.Dispose();

    private static List<string> Chunks(byte[] png)
    {
        var names = new List<string>();
        for (var at = 8; at < png.Length;)
        {
            names.Add(Encoding.ASCII.GetString(png, at + 4, 4));
            at += 12 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
        }

        return names;
    }

    private static (int Width, int Height) Size(byte[] png)
    {
        Assert.True(ImageHeader.TryRead(png, out var format, out var width, out var height));
        Assert.Equal(ImageHeader.Png, format);
        return (width, height);
    }

    [Theory]
    [InlineData("invoice.png", 0)]
    [InlineData("invoice-rotated.png", 0)]
    [InlineData("invoice-g4.tif", 0)]
    [InlineData("invoice-2pages.tif", 1)]
    public async Task A_page_comes_back_upright_and_readable(string file, int number)
    {
        var image = OcrFiles.Fixture(file);
        var page = await _reader.ReadAsync(image, number, CancellationToken.None);

        var picture = await _reader.PictureAsync(image, number, page.Rotation, CancellationToken.None);

        Assert.Null(picture.Problem);
        var (width, height) = Size(picture.Png!);
        Assert.InRange(Math.Max(width, height), 1, PagePicture.MaxSide);
        Assert.Equal(["IHDR", "IDAT", "IEND"], Chunks(picture.Png!));

        // The pixels are right: the engine reads the new picture without turning it.
        var again = await _reader.ReadAsync(picture.Png!, CancellationToken.None);
        Assert.Equal(0, again.Rotation);
        Assert.True(again.MeanConfidence > 0.8, $"mean confidence {again.MeanConfidence}");
        Assert.Contains("2026", LayoutText.Write(again.Words), StringComparison.Ordinal);
        Assert.DoesNotContain("137", picture.ToString(), StringComparison.Ordinal); // a PNG's first byte
    }

    [Fact]
    public async Task The_picture_of_test_connection_is_a_real_picture()
    {
        var sample = Verso.Application.Connections.AiConnectionTestRunner.SamplePicture();
        Assert.Equal((256, 256), Size(sample));
        Assert.Null((await _reader.PictureAsync(sample, 0, 0, CancellationToken.None)).Problem); // Leptonica decodes it
    }

    [Fact]
    public async Task Hidden_data_of_a_photo_does_not_reach_the_new_picture()
    {
        var jpeg = OcrFiles.Fixture("invoice.jpg");
        var note = "GPS 35.1856 33.3823"u8.ToArray();
        byte[] photo = [.. jpeg[..2], 0xFF, 0xFE, 0, (byte)(note.Length + 2), .. note, .. jpeg[2..]]; // a comment right after the start marker

        var picture = await _reader.PictureAsync(photo, 0, 0, CancellationToken.None);

        Assert.Null(picture.Problem);
        Assert.Equal(["IHDR", "IDAT", "IEND"], Chunks(picture.Png!));
        Assert.True(picture.Png!.AsSpan().IndexOf("GPS"u8) < 0);
    }

    [Fact]
    public async Task A_large_noisy_picture_is_made_small_enough()
    {
        var pixels = new byte[3000 * 2000];
        new Random(7).NextBytes(pixels); // noise can't be compressed

        var picture = await _reader.PictureAsync(GreyPng.Write(pixels, 3000, 2000), 0, 0, CancellationToken.None);

        Assert.Null(picture.Problem);
        Assert.InRange(picture.Png!.Length, 1, PagePicture.MaxBytes);
        var (width, height) = Size(picture.Png);
        Assert.InRange(width, 1000, PagePicture.MaxSide);
        Assert.InRange((double)width / height, 1.49, 1.51);
    }

    [Fact]
    public async Task Pictures_that_are_too_large_or_not_images_are_refused_without_throwing()
    {
        var huge = OcrFiles.Fixture("invoice.png");
        (huge[16], huge[17], huge[18], huge[19]) = (0, 1, 0, 0); // width 65,536 in the header
        Assert.Equal(new PagePicture(null, OcrPage.TooLarge), await _reader.PictureAsync(huge, 0, 0, CancellationToken.None));
        Assert.Equal(OcrPage.Unsupported, (await _reader.PictureAsync("not an image"u8.ToArray(), 0, 0, CancellationToken.None)).Problem);
        Assert.Equal(OcrPage.Unsupported, (await _reader.PictureAsync(OcrFiles.Fixture("invoice.png")[..200], 0, 0, CancellationToken.None)).Problem);
        Assert.Equal(OcrPage.Unsupported, (await _reader.PictureAsync(OcrFiles.Fixture("invoice.png"), 1, 0, CancellationToken.None)).Problem);
    }
}
