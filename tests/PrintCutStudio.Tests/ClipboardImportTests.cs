using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Projects;
using SkiaSharp;
using Xunit;

namespace PrintCutStudio.Tests;

/// <summary>
/// Automated tests for Clipboard image decoding (PNG with alpha + pHYs DPI, JPEG passthrough + JFIF DPI,
/// Win32/WPF CF_DIB all-zero-alpha repair) and end-to-end Contour -> PDF/X-4 -> .pcs roundtrip without a disk file.
/// </summary>
public sealed class ClipboardImportTests
{
    [Fact]
    public void DecodePngBytes_WithAlphaAndPhys300Dpi_PreservesTransparencyAndPhysicalDpi()
    {
        byte[] rawPng = CreateTransparentCirclePngBytes(600, 300);
        // 300 DPI = 11811 pixels per meter (unit = 1)
        byte[] pngWithPhys = InjectPngPhysChunk(rawPng, pixelsPerMeterX: 11811, pixelsPerMeterY: 11811);

        using var decoded = ClipboardImageDecoder.TryDecodePngBytes(pngWithPhys);
        Assert.NotNull(decoded);
        Assert.Equal("PNG", decoded!.FileType);
        Assert.Equal(600, decoded.Bitmap.Width);
        Assert.Equal(300, decoded.Bitmap.Height);
        Assert.NotNull(decoded.SourceDpi);
        Assert.InRange(decoded.SourceDpi!.Value, 299.5, 300.5);

        // Verify physical size matches 600x300 px @ 300 DPI = 50.8 x 25.4 mm
        double wMm = Math.Round(decoded.Bitmap.Width * 25.4 / decoded.SourceDpi.Value, 1);
        double hMm = Math.Round(decoded.Bitmap.Height * 25.4 / decoded.SourceDpi.Value, 1);
        Assert.Equal(50.8, wMm);
        Assert.Equal(25.4, hMm);

        // Corner stays fully transparent (Alpha == 0); center stays opaque colored
        Assert.Equal(0, decoded.Bitmap.GetPixel(2, 2).Alpha);
        SKColor center = decoded.Bitmap.GetPixel(300, 150);
        Assert.Equal(255, center.Alpha);
        Assert.True(center.Blue > 150);
    }

    [Fact]
    public void DecodePngBytes_WithoutPhysChunk_ReturnsNullDpiAndPreservesAlpha()
    {
        byte[] rawPng = CreateTransparentCirclePngBytes(200, 200);

        using var decoded = ClipboardImageDecoder.TryDecodePngBytes(rawPng);
        Assert.NotNull(decoded);
        Assert.Equal("PNG", decoded!.FileType);
        Assert.Null(decoded.SourceDpi);
        Assert.Equal(0, decoded.Bitmap.GetPixel(0, 0).Alpha);
        Assert.Equal(255, decoded.Bitmap.GetPixel(100, 100).Alpha);
    }

    [Fact]
    public void DecodeJpegBytes_PreservesRawJpegPassthroughAndReadsJfifDpi()
    {
        byte[] rawJpeg = CreateSolidJpegBytes(300, 200, SKColors.DarkOrange, dpi: 200);

        using var decoded = ClipboardImageDecoder.TryDecodeJpegBytes(rawJpeg);
        Assert.NotNull(decoded);
        Assert.Equal("JPG", decoded!.FileType);
        Assert.Equal(300, decoded.Bitmap.Width);
        Assert.Equal(200, decoded.Bitmap.Height);
        Assert.Equal(rawJpeg, decoded.OriginalJpegBytes);
        Assert.False(decoded.OriginalJpegIsCmyk);
        Assert.NotNull(decoded.SourceDpi);
        Assert.InRange(decoded.SourceDpi!.Value, 199.0, 201.0);
    }

    [Fact]
    public void DecodeBgra32Pixels_RepairsBrokenAllZeroAlpha_WhilePreservingRealAlphaTransparency()
    {
        // Case A: Classic Win32/WPF CF_DIB corruption where every pixel has Alpha == 0 despite real green RGB
        const int w = 20, h = 10;
        var brokenPixels = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            brokenPixels[i * 4 + 0] = 30;  // B
            brokenPixels[i * 4 + 1] = 180; // G
            brokenPixels[i * 4 + 2] = 20;  // R
            brokenPixels[i * 4 + 3] = 0;   // Broken A == 0 everywhere
        }

        using (var repaired = ClipboardImageDecoder.TryDecodeBgra32Pixels(brokenPixels, w, h, w * 4, isPremultiplied: false))
        {
            Assert.NotNull(repaired);
            SKColor px = repaired!.Bitmap.GetPixel(5, 5);
            Assert.Equal(255, px.Alpha);
            Assert.Equal(20, px.Red);
            Assert.Equal(180, px.Green);
            Assert.Equal(30, px.Blue);
        }

        // Case B: Genuine transparent image (corner A == 0, center A == 255, edge A == 128)
        var realAlphaPixels = new byte[w * h * 4];
        // Center pixel (5,5): solid red
        int cOff = (5 * w + 5) * 4;
        realAlphaPixels[cOff + 2] = 220;
        realAlphaPixels[cOff + 3] = 255;
        // Semi-transparent pixel (6,5): 50% alpha blue
        int sOff = (5 * w + 6) * 4;
        realAlphaPixels[sOff + 0] = 200;
        realAlphaPixels[sOff + 3] = 128;

        using (var preserved = ClipboardImageDecoder.TryDecodeBgra32Pixels(realAlphaPixels, w, h, w * 4, isPremultiplied: false))
        {
            Assert.NotNull(preserved);
            Assert.Equal(0, preserved!.Bitmap.GetPixel(0, 0).Alpha);
            Assert.Equal(255, preserved.Bitmap.GetPixel(5, 5).Alpha);
            Assert.Equal(220, preserved.Bitmap.GetPixel(5, 5).Red);
            SKColor semi = preserved.Bitmap.GetPixel(6, 5);
            Assert.Equal(128, semi.Alpha);
            Assert.InRange(semi.Blue, 196, 202); // GetPixel un-premultiplies back to ~200 (proving premultiplied storage was exact)
        }
    }

    [Fact]
    public void ClipboardDecodedImage_RoundtripsContourPdfX4ExportAndPcsArchive()
    {
        byte[] pngBytes = InjectPngPhysChunk(CreateTransparentCirclePngBytes(360, 360), 11811, 11811);
        using var decoded = ClipboardImageDecoder.TryDecodePngBytes(pngBytes);
        Assert.NotNull(decoded);

        // Extract unpremultiplied pixel buffer for AutoContourEngine (matching DesignImportService)
        using var unpremul = new SKBitmap(new SKImageInfo(360, 360, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var c = new SKCanvas(unpremul))
        {
            c.Clear(SKColors.Transparent);
            c.DrawBitmap(decoded!.Bitmap, 0, 0);
        }
        var contourBuf = new byte[360 * 360 * 4];
        Marshal.Copy(unpremul.GetPixels(), contourBuf, 0, contourBuf.Length);

        double wMm = Math.Round(360 * 25.4 / decoded.SourceDpi!.Value, 1); // 30.5 mm
        double hMm = wMm;

        var contourResult = AutoContourEngine.GenerateContoursWithInfo(
            contourBuf, 360, 360, wMm, hMm,
            new AutoContourOptions(OffsetMm: 0, ShapeMode: ContourShapeMode.AutoDetect),
            isBgra: true,
            contourNamePrefix: "Clipboard_01");

        Assert.NotEmpty(contourResult.Contours);

        var design = new StickerDesign
        {
            Name = "Clipboard_01",
            SourceFilePath = string.Empty, // No disk source path!
            FileType = "PNG",
            WidthMm = wMm,
            HeightMm = hMm,
            Quantity = 1,
            CutContoursMm = contourResult.Contours
        };

        using var asset = new ArtworkRenderAsset { Bitmap = decoded.Bitmap.Copy() };
        var paper = new PaperSheet
        {
            Name = "A4",
            WidthMm = 210,
            HeightMm = 297,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            MarginLeftMm = 5,
            MarginRightMm = 5,
            MarginTopMm = 5,
            MarginBottomMm = 5
        };

        var placement = new NestedPlacement
        {
            DesignId = design.Id,
            DesignName = design.Name,
            ArtworkXMm = 20,
            ArtworkYMm = 20,
            ArtworkWidthMm = wMm,
            ArtworkHeightMm = hMm,
            RotationDegrees = 0,
            CutPathsMm = design.CutContoursMm.Select(cp => new CutPolyline
            {
                Name = cp.Name,
                LayerName = cp.LayerName,
                IsClosed = cp.IsClosed,
                IsVisible = cp.IsVisible,
                Points = cp.Points.Select(p => NestedPlacement.TransformLocalToCutArea(p, wMm, hMm, 0, 20, 20)).ToList()
            }).ToList()
        };

        var sheet = new NestedSheet
        {
            SheetIndex = 1,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = true },
            Placements = new List<NestedPlacement> { placement }
        };

        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };

        // 1. Export PDF/X-4 and verify sticker center renders blue artwork
        using var pdfMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(pdfMs, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.CmykIcc,
            CutLineMode = PdfCutLineMode.RedProof,
            IncludeRegistrationMarks = true
        });
        byte[] pdfBytes = pdfMs.ToArray();
        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(pdfBytes));

        using var rendered = PDFtoImage.Conversion.ToImage(pdfBytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
        int cx = (int)Math.Round((paper.MarginLeftMm + 20.0 + wMm * 0.5) / paper.WidthMm * rendered.Width);
        int cy = (int)Math.Round((1.0 - (paper.MarginBottomMm + 20.0 + hMm * 0.5) / paper.HeightMm) * rendered.Height);
        SKColor centerPx = rendered.GetPixel(cx, cy);
        Assert.True(centerPx.Blue > 120 && centerPx.Red < 120, $"Expected blue clipboard sticker in PDF, got {centerPx}");

        // 2. Save & reload .pcs archive losslessly even with SourceFilePath == ""
        string tempDir = Path.Combine(Path.GetTempPath(), "pcs_clip_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var archiveSvc = new ProjectArchiveService(Path.Combine(tempDir, "settings.json"));
            string pcsPath = Path.Combine(tempDir, "clipboard_job.pcs");
            var doc = new ProjectDocument
            {
                Name = "ClipboardJob",
                Paper = paper.Clone(),
                RegistrationMarks = sheet.RegistrationMarks.Clone(),
                Stickers = new List<ProjectStickerEntry>
                {
                    new() { Design = design.Clone(), AssetFileName = "clip.png", PdfPageIndex = 0 }
                },
                Sheets = new List<NestedSheet> { sheet.Clone() }
            };

            archiveSvc.SaveProject(doc, lookup, pcsPath);
            var loaded = archiveSvc.LoadProjectRaw(pcsPath);
            string assetKey = loaded.Document.Stickers[0].AssetFileName;
            Assert.True(loaded.AssetsByFileName.TryGetValue(assetKey, out byte[]? storedPng));
            Assert.NotNull(storedPng);

            using var restoredBmp = SKBitmap.Decode(storedPng);
            Assert.NotNull(restoredBmp);
            Assert.Equal(360, restoredBmp!.Width);
            Assert.Equal(360, restoredBmp.Height);
            Assert.Equal(0, restoredBmp.GetPixel(2, 2).Alpha);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // ==================== HELPERS ====================

    private static byte[] CreateTransparentCirclePngBytes(int width, int height)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.RoyalBlue, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawCircle(width * 0.5f, height * 0.5f, Math.Min(width, height) * 0.35f, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] InjectPngPhysChunk(byte[] pngBytes, uint pixelsPerMeterX, uint pixelsPerMeterY)
    {
        // Insert pHYs right after the IHDR chunk (8-byte sig + 25-byte IHDR = offset 33)
        const int insertOffset = 33;
        var chunk = new byte[4 + 4 + 9 + 4];
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), 9);
        chunk[4] = (byte)'p';
        chunk[5] = (byte)'H';
        chunk[6] = (byte)'Y';
        chunk[7] = (byte)'s';
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8, 4), pixelsPerMeterX);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(12, 4), pixelsPerMeterY);
        chunk[16] = 1; // meters
        uint crc = ComputePngCrc32(chunk.AsSpan(4, 13));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(17, 4), crc);

        var result = new byte[pngBytes.Length + chunk.Length];
        Buffer.BlockCopy(pngBytes, 0, result, 0, insertOffset);
        Buffer.BlockCopy(chunk, 0, result, insertOffset, chunk.Length);
        Buffer.BlockCopy(pngBytes, insertOffset, result, insertOffset + chunk.Length, pngBytes.Length - insertOffset);
        return result;
    }

    private static uint ComputePngCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static byte[] CreateSolidJpegBytes(int width, int height, SKColor color, ushort dpi)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
            canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 95);
        byte[] jpeg = data.ToArray();

        // Patch or inject JFIF APP0 header right after SOI (FF D8) with units=1 (DPI)
        var jfif = new byte[]
        {
            0xFF, 0xE0, 0x00, 0x10,
            (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00,
            0x01, 0x01,
            0x01, // units = DPI
            (byte)(dpi >> 8), (byte)(dpi & 0xFF),
            (byte)(dpi >> 8), (byte)(dpi & 0xFF),
            0x00, 0x00
        };

        var outBytes = new byte[jpeg.Length + jfif.Length];
        outBytes[0] = jpeg[0];
        outBytes[1] = jpeg[1];
        Buffer.BlockCopy(jfif, 0, outBytes, 2, jfif.Length);
        Buffer.BlockCopy(jpeg, 2, outBytes, 2 + jfif.Length, jpeg.Length - 2);
        return outBytes;
    }
}
