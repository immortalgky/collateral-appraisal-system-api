using PDFtoImage;
using SkiaSharp;

// PDFtoImage is marked windows/linux/macos only, which is every platform this runs on (IIS on Windows, dev on macOS).
#pragma warning disable CA1416

namespace Request.Infrastructure.Ocr;

internal enum UploadKind
{
    Pdf,
    Png,
    Jpeg
}

/// <summary>
/// Turns an uploaded file into page images. Uploads are untrusted input, so the type comes from the
/// file's own first bytes (never its name or declared content type), pixel counts are capped before a
/// bitmap is allocated, and a PDF is rendered at 300 DPI but never above 3,600 px on its long side.
/// Failures are reported as <see cref="BadRequestException"/> with a message the user can act on.
/// </summary>
internal static class OcrUploadReader
{
    public const int RenderDpi = 300;
    public const int MaxLongSidePixels = 3600;
    private const long MaxImagePixels = 50_000_000; // a 48 MP phone photo fits; beyond this is not a document scan

    // PDFium is not thread-safe: one document operation at a time, process-wide.
    private static readonly object PdfLock = new();

    public static UploadKind? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith("%PDF-"u8)) return UploadKind.Pdf;
        if (head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return UploadKind.Png;
        if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return UploadKind.Jpeg;
        return null;
    }

    /// <summary>Number of pages, counted without rendering. An encrypted or broken PDF is a 400.</summary>
    public static int CountPages(byte[] content, UploadKind kind, string fileName)
    {
        if (kind != UploadKind.Pdf) return 1;
        try
        {
            lock (PdfLock) return Conversion.GetPageCount(content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new BadRequestException($"'{fileName}' is an encrypted or damaged PDF and cannot be read.");
        }
    }

    /// <summary>One page as a raster. <paramref name="pageIndex"/> is zero-based.</summary>
    public static Raster ReadPage(byte[] content, UploadKind kind, int pageIndex, string fileName)
    {
        try
        {
            return kind == UploadKind.Pdf ? RenderPdfPage(content, pageIndex) : DecodeImage(content, fileName);
        }
        catch (BadRequestException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new BadRequestException($"'{fileName}' could not be read as {(kind == UploadKind.Pdf ? "a PDF" : "an image")}.");
        }
    }

    private static Raster RenderPdfPage(byte[] pdf, int pageIndex)
    {
        lock (PdfLock)
        {
            var size = Conversion.GetPageSize(pdf, pageIndex); // points, 1/72 inch
            var longSide = Math.Max(size.Width, size.Height);
            if (!(longSide > 0)) throw new InvalidDataException("empty page");

            // 300 DPI, lowered just enough to keep the long side at or under the cap.
            var dpi = (int)Math.Clamp(Math.Floor(Math.Min(RenderDpi, 72.0 * MaxLongSidePixels / longSide)), 10, RenderDpi);
            using var bitmap = Conversion.ToImage(pdf, pageIndex, options: new RenderOptions(Dpi: dpi, BackgroundColor: SKColors.White));
            return Raster.FromBitmap(bitmap);
        }
    }

    private static Raster DecodeImage(byte[] content, string fileName)
    {
        using var data = SKData.CreateCopy(content);
        using var codec = SKCodec.Create(data) ?? throw new BadRequestException($"'{fileName}' is not a readable image.");
        if ((long)codec.Info.Width * codec.Info.Height > MaxImagePixels)
            throw new BadRequestException($"'{fileName}' is too large ({codec.Info.Width}x{codec.Info.Height}). Use a smaller scan.");

        // A JPEG can be decoded straight to a fraction of its size (DCT scaling), which keeps a big photo from
        // ever being held at full resolution. Other formats report their own size and decode whole.
        var scaled = Math.Max(codec.Info.Width, codec.Info.Height) > MaxLongSidePixels
            ? codec.GetScaledDimensions((float)MaxLongSidePixels / Math.Max(codec.Info.Width, codec.Info.Height))
            : codec.Info.Size;
        using var bitmap = SKBitmap.Decode(codec, new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Rgba8888, SKAlphaType.Premul))
                           ?? throw new BadRequestException($"'{fileName}' is not a readable image.");
        var raster = Raster.FromBitmap(bitmap);

        var longSide = Math.Max(raster.Width, raster.Height);
        if (longSide <= MaxLongSidePixels) return raster;
        var scale = (double)MaxLongSidePixels / longSide;
        return raster.Resize((int)(raster.Width * scale), (int)(raster.Height * scale));
    }
}
