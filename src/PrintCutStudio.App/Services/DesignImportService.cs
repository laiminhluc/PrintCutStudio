using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PDFtoImage;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using SkiaSharp;

namespace PrintCutStudio.App.Services;

public sealed class ImportedDesignPackage : IDisposable
{
    public required StickerDesign Design { get; init; }
    public required ArtworkRenderAsset RenderAsset { get; init; }
    public required byte[] ContourPixelBuffer { get; init; }
    public required int ContourPixelWidth { get; init; }
    public required int ContourPixelHeight { get; init; }
    public BitmapSource? Thumbnail { get; init; }

    /// <summary>
    /// Native vector Spot CutContour paths extracted directly from a customer PDF (in mm at BaseWidth/BaseHeight).
    /// Used automatically when ShapeMode == AutoDetect without going through raster tracing.
    /// </summary>
    public List<CutPolyline>? EmbeddedPdfCutContoursMm { get; init; }
    public string? EmbeddedPdfSpotName { get; init; }
    public double EmbeddedPdfContourBaseWidthMm { get; init; }
    public double EmbeddedPdfContourBaseHeightMm { get; init; }

    public ImportedDesignPackage Clone() => new()
    {
        Design = Design.Clone(),
        RenderAsset = RenderAsset.Clone(),
        ContourPixelBuffer = (byte[])ContourPixelBuffer.Clone(),
        ContourPixelWidth = ContourPixelWidth,
        ContourPixelHeight = ContourPixelHeight,
        Thumbnail = Thumbnail,
        EmbeddedPdfCutContoursMm = EmbeddedPdfCutContoursMm?.Select(c => c.Clone()).ToList(),
        EmbeddedPdfSpotName = EmbeddedPdfSpotName,
        EmbeddedPdfContourBaseWidthMm = EmbeddedPdfContourBaseWidthMm,
        EmbeddedPdfContourBaseHeightMm = EmbeddedPdfContourBaseHeightMm
    };

    public void Dispose()
    {
        RenderAsset.Dispose();
    }
}

/// <summary>
/// Imports customer artwork in Bitmap (PNG, JPG/JPEG, BMP, WEBP) and PDF formats into ready-to-contour,
/// ready-to-nest StickerDesign packages with high-res SkiaSharp render assets and fast working contour buffers.
/// </summary>
public static class DesignImportService
{
    private const int MaxContourBufferEdgePx = 1800;
    private const double DefaultBitmapDpi = 300.0;

    public static IReadOnlyList<ImportedDesignPackage> ImportFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Không tìm thấy file thiết kế.", filePath);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => ImportPdf(filePath),
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" => new[] { ImportBitmapFile(filePath, ext.TrimStart('.').ToUpperInvariant()) },
            _ => throw new NotSupportedException($"Định dạng '{ext}' không được hỗ trợ. Ứng dụng chỉ hỗ trợ ảnh Bitmap (PNG, JPG, BMP, WEBP) và PDF.")
        };
    }

    public static void RecomputeContours(ImportedDesignPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var d = package.Design;

        if (package.EmbeddedPdfCutContoursMm is { Count: > 0 } &&
            d.ShapeMode == ContourShapeMode.AutoDetect &&
            d.CornerRadiusMm <= 0.02)
        {
            var scaledContours = ScaleContoursIfResized(
                package.EmbeddedPdfCutContoursMm,
                package.EmbeddedPdfContourBaseWidthMm,
                package.EmbeddedPdfContourBaseHeightMm,
                d.WidthMm,
                d.HeightMm);

            d.CutContoursMm = AutoContourEngine.OffsetContoursMm(
                scaledContours,
                d.ContourOffsetMm,
                d.ContourSmoothness,
                d.IncludeInnerHoles,
                d.Name,
                keepLargestOuterOnly: d.KeepLargestOuterOnly);
            d.DetectedShape = ContourShapeMode.Freeform;
            d.DetectedCornerRadiusMm = 0.0;
            int bezierNodes = d.CutContoursMm.Sum(c => c.VectorNodeCount);
            string spotLabel = string.IsNullOrWhiteSpace(package.EmbeddedPdfSpotName) ? "CutContour" : package.EmbeddedPdfSpotName;
            d.DetectedShapeLabel = $"Đường bế Spot gốc từ PDF ({spotLabel}) · {bezierNodes} node";
        }
        else
        {
            var opts = new AutoContourOptions(
                OffsetMm: d.ContourOffsetMm,
                Smoothness: d.ContourSmoothness,
                BackgroundThreshold: d.BackgroundThreshold,
                IncludeInnerHoles: d.IncludeInnerHoles,
                ShapeMode: d.ShapeMode,
                CornerRadiusMm: d.CornerRadiusMm,
                KeepLargestOuterOnly: d.KeepLargestOuterOnly);

            var gen = AutoContourEngine.GenerateContoursWithInfo(
                package.ContourPixelBuffer,
                package.ContourPixelWidth,
                package.ContourPixelHeight,
                d.WidthMm,
                d.HeightMm,
                opts,
                isBgra: true,
                contourNamePrefix: d.Name);

            d.CutContoursMm = gen.Contours;
            d.DetectedShape = gen.DetectedShape;
            d.DetectedCornerRadiusMm = gen.DetectedCornerRadiusMm;
            d.DetectedShapeLabel = gen.ShapeLabel;
        }

        var (opaqueMask, maskW, maskH) = AutoContourEngine.BuildCompactOpaquePixelMask(
            package.ContourPixelBuffer,
            package.ContourPixelWidth,
            package.ContourPixelHeight,
            isBgra: true,
            bgThreshold: d.BackgroundThreshold,
            maxEdge: 160);
        d.OpaquePixelMask = opaqueMask;
        d.OpaquePixelMaskWidth = maskW;
        d.OpaquePixelMaskHeight = maskH;
        d.HasAlphaTransparency = AutoContourEngine.HasMeaningfulAlphaTransparency(
            package.ContourPixelBuffer,
            package.ContourPixelWidth,
            package.ContourPixelHeight);
    }

    private static List<CutPolyline> ScaleContoursIfResized(
        IReadOnlyList<CutPolyline> contours,
        double baseWidthMm,
        double baseHeightMm,
        double targetWidthMm,
        double targetHeightMm)
    {
        if (baseWidthMm <= 0.1 || baseHeightMm <= 0.1)
            return contours.Select(c => c.Clone()).ToList();

        double sx = targetWidthMm / baseWidthMm;
        double sy = targetHeightMm / baseHeightMm;
        if (Math.Abs(sx - 1.0) <= 1e-4 && Math.Abs(sy - 1.0) <= 1e-4)
            return contours.Select(c => c.Clone()).ToList();

        var scaled = new List<CutPolyline>(contours.Count);
        foreach (var c in contours)
        {
            var copy = new CutPolyline
            {
                Name = c.Name,
                LayerName = c.LayerName,
                IsClosed = c.IsClosed,
                IsVisible = c.IsVisible,
                Points = c.Points.Select(p => new PointMm(p.X * sx, p.Y * sy)).ToList(),
                BezierStart = new PointMm(c.BezierStart.X * sx, c.BezierStart.Y * sy),
                BezierSegments = c.BezierSegments?.Select(seg => seg.Transform(p => new PointMm(p.X * sx, p.Y * sy))).ToList()
            };
            scaled.Add(copy);
        }
        return scaled;
    }

    public static ImportedDesignPackage ImportDecodedBitmap(
        SKBitmap sourceBitmap,
        string displayName,
        string fileType = "PNG",
        double? sourceDpi = null,
        byte[]? originalJpegBytes = null,
        bool originalJpegIsCmyk = false,
        string sourceFilePath = "")
    {
        ArgumentNullException.ThrowIfNull(sourceBitmap);
        var highRes = ConvertToStandardBgra(sourceBitmap);

        double effectiveDpi = sourceDpi is >= 36.0 and <= 2400.0 ? sourceDpi.Value : DefaultBitmapDpi;
        double widthMm = Math.Round(highRes.Width * 25.4 / effectiveDpi, 1);
        double heightMm = Math.Round(highRes.Height * 25.4 / effectiveDpi, 1);
        if (sourceDpi == null)
        {
            NormalizeDefaultSizeIfExtreme(ref widthMm, ref heightMm, highRes.Width, highRes.Height);
        }
        else
        {
            widthMm = Math.Max(5.0, widthMm);
            heightMm = Math.Max(5.0, heightMm);
        }

        var design = new StickerDesign
        {
            Name = string.IsNullOrWhiteSpace(displayName) ? "Clipboard" : displayName.Trim(),
            SourceFilePath = sourceFilePath,
            FileType = string.IsNullOrWhiteSpace(fileType) ? "PNG" : fileType.ToUpperInvariant(),
            WidthMm = widthMm,
            HeightMm = heightMm,
            NaturalAspectRatio = (double)highRes.Width / Math.Max(1, highRes.Height),
            Quantity = 1
        };

        var renderAsset = new ArtworkRenderAsset
        {
            Bitmap = highRes,
            OriginalJpegBytes = originalJpegBytes,
            OriginalJpegIsCmyk = originalJpegIsCmyk
        };

        return FinalizePackage(design, renderAsset, highRes);
    }

    private static ImportedDesignPackage ImportBitmapFile(string filePath, string fileType)
    {
        using var decoded = SKBitmap.Decode(filePath)
            ?? throw new InvalidOperationException($"Không thể giải mã ảnh '{Path.GetFileName(filePath)}'.");

        // Preserve original JPEG bytes for zero-loss DCTDecode passthrough (including original CMYK JPEGs!)
        byte[]? origJpegBytes = null;
        bool origJpegIsCmyk = false;
        if (string.Equals(fileType, "JPG", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileType, "JPEG", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                byte[] raw = File.ReadAllBytes(filePath);
                var jpegInfo = IccColorConverter.InspectJpegHeader(raw);
                if (jpegInfo.IsValidJpeg && jpegInfo.Width == decoded.Width && jpegInfo.Height == decoded.Height)
                {
                    origJpegBytes = raw;
                    origJpegIsCmyk = jpegInfo.IsCmyk;
                }
            }
            catch
            {
                // Non-fatal: fall back to decoded bitmap
            }
        }

        return ImportDecodedBitmap(
            decoded,
            Path.GetFileNameWithoutExtension(filePath),
            fileType,
            sourceDpi: null,
            originalJpegBytes: origJpegBytes,
            originalJpegIsCmyk: origJpegIsCmyk,
            sourceFilePath: filePath);
    }

    private static IReadOnlyList<ImportedDesignPackage> ImportPdf(string filePath)
    {
        byte[] pdfBytes = File.ReadAllBytes(filePath);
        int pageCount = Conversion.GetPageCount(pdfBytes);
        if (pageCount <= 0)
            throw new InvalidOperationException("File PDF không có trang nào.");

        // Import up to 10 pages cleanly (most sticker PDFs are 1-4 pages)
        int pagesToImport = Math.Min(pageCount, 10);
        var results = new List<ImportedDesignPackage>(pagesToImport);
        string baseName = Path.GetFileNameWithoutExtension(filePath);

        for (int p = 0; p < pagesToImport; p++)
        {
            var pageSizePt = Conversion.GetPageSize(pdfBytes, page: p);
            double widthMm = Math.Max(5.0, Math.Round(pageSizePt.Width * 25.4 / 72.0, 1));
            double heightMm = Math.Max(5.0, Math.Round(pageSizePt.Height * 25.4 / 72.0, 1));

            // Detect native Spot CutContour paths directly from PDF vector streams and strip them from print preview/export
            var spotRes = PdfSpotCutContourExtractor.ExtractAndStripSpotCutContours(pdfBytes, p, widthMm, heightMm);
            byte[] renderSourcePdf = spotRes.CleanPrintPdfBytes is { Length: > 0 } ? spotRes.CleanPrintPdfBytes : pdfBytes;

            // Render sharp 400 DPI preview/contour bitmap (capped safely at 3600px) while keeping original PDF vector bytes intact for export!
            double maxIn = Math.Max(pageSizePt.Width, pageSizePt.Height) / 72.0;
            int previewDpi = Math.Clamp((int)Math.Floor(3600.0 / Math.Max(0.5, maxIn)), 300, 400);

            using var rendered = Conversion.ToImage(
                renderSourcePdf,
                page: p,
                options: new PDFtoImage.RenderOptions(Dpi: previewDpi, BackgroundColor: SKColors.Transparent));

            var highRes = ConvertToStandardBgra(rendered);
            string name = pagesToImport > 1 ? $"{baseName}_P{p + 1}" : baseName;

            var design = new StickerDesign
            {
                Name = name,
                SourceFilePath = filePath,
                FileType = "PDF",
                WidthMm = widthMm,
                HeightMm = heightMm,
                NaturalAspectRatio = Math.Max(0.01, pageSizePt.Width / Math.Max(0.01, pageSizePt.Height)),
                Quantity = 1
            };

            var renderAsset = new ArtworkRenderAsset
            {
                Bitmap = highRes,
                OriginalPdfBytes = pdfBytes,
                CleanPrintPdfBytes = spotRes.CleanPrintPdfBytes,
                OriginalPdfPageIndex = p,
                OriginalPdfWidthPt = pageSizePt.Width,
                OriginalPdfHeightPt = pageSizePt.Height
            };

            List<CutPolyline>? embeddedContours = spotRes.ExtractedContoursMm.Count > 0 ? spotRes.ExtractedContoursMm : null;
            string? embeddedSpotName = embeddedContours != null ? spotRes.DetectedSpotName : null;
            results.Add(FinalizePackage(design, renderAsset, highRes, embeddedContours, embeddedSpotName, widthMm, heightMm));
        }

        return results;
    }

    private static ImportedDesignPackage FinalizePackage(
        StickerDesign design,
        ArtworkRenderAsset asset,
        SKBitmap sourceBitmap,
        List<CutPolyline>? embeddedPdfCutContoursMm = null,
        string? embeddedPdfSpotName = null,
        double embeddedBaseWidthMm = 0,
        double embeddedBaseHeightMm = 0)
    {
        var (buf, cw, ch) = BuildContourBuffer(sourceBitmap, design.WidthMm, design.HeightMm);
        var thumb = CreateWpfThumbnail(sourceBitmap, 52);

        var package = new ImportedDesignPackage
        {
            Design = design,
            RenderAsset = asset,
            ContourPixelBuffer = buf,
            ContourPixelWidth = cw,
            ContourPixelHeight = ch,
            Thumbnail = thumb,
            EmbeddedPdfCutContoursMm = embeddedPdfCutContoursMm,
            EmbeddedPdfSpotName = embeddedPdfSpotName,
            EmbeddedPdfContourBaseWidthMm = embeddedBaseWidthMm,
            EmbeddedPdfContourBaseHeightMm = embeddedBaseHeightMm
        };

        RecomputeContours(package);
        return package;
    }

    /// <summary>
    /// Reconstructs an <see cref="ImportedDesignPackage"/> from embedded lossless bytes inside a saved .pcs archive
    /// WITHOUT overwriting <paramref name="savedDesign"/>'s exact frozen CutContoursMm!
    /// </summary>
    public static ImportedDesignPackage RestorePackageFromBytes(
        StickerDesign savedDesign,
        byte[] assetBytes,
        string assetExtension,
        int pdfPageIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(savedDesign);
        ArgumentNullException.ThrowIfNull(assetBytes);

        string ext = assetExtension.Trim().ToLowerInvariant();
        if (!ext.StartsWith('.'))
            ext = "." + ext;

        ArtworkRenderAsset asset;
        SKBitmap sourceBitmap;
        List<CutPolyline>? embeddedContours = null;
        string? embeddedSpotName = null;
        double embeddedBaseW = 0, embeddedBaseH = 0;

        if (ext == ".pdf")
        {
            int pageCount = Conversion.GetPageCount(assetBytes);
            int safePage = Math.Clamp(pdfPageIndex, 0, Math.Max(0, pageCount - 1));
            var pageSizePt = Conversion.GetPageSize(assetBytes, page: safePage);
            double maxIn = Math.Max(pageSizePt.Width, pageSizePt.Height) / 72.0;
            int previewDpi = Math.Clamp((int)Math.Floor(3600.0 / Math.Max(0.5, maxIn)), 300, 400);

            double baseW = Math.Max(5.0, savedDesign.WidthMm);
            double baseH = Math.Max(5.0, savedDesign.HeightMm);
            var spotRes = PdfSpotCutContourExtractor.ExtractAndStripSpotCutContours(assetBytes, safePage, baseW, baseH);
            byte[] renderSourcePdf = spotRes.CleanPrintPdfBytes is { Length: > 0 } ? spotRes.CleanPrintPdfBytes : assetBytes;

            using var rendered = Conversion.ToImage(
                renderSourcePdf,
                page: safePage,
                options: new PDFtoImage.RenderOptions(Dpi: previewDpi, BackgroundColor: SKColors.Transparent));

            sourceBitmap = ConvertToStandardBgra(rendered);
            asset = new ArtworkRenderAsset
            {
                Bitmap = sourceBitmap,
                OriginalPdfBytes = assetBytes,
                CleanPrintPdfBytes = spotRes.CleanPrintPdfBytes,
                OriginalPdfPageIndex = safePage,
                OriginalPdfWidthPt = pageSizePt.Width,
                OriginalPdfHeightPt = pageSizePt.Height
            };

            if (spotRes.ExtractedContoursMm.Count > 0)
            {
                embeddedContours = spotRes.ExtractedContoursMm;
                embeddedSpotName = spotRes.DetectedSpotName;
                embeddedBaseW = baseW;
                embeddedBaseH = baseH;
            }
        }
        else if (ext == ".svg")
        {
            throw new NotSupportedException($"Định dạng SVG đã ngừng hỗ trợ (tem '{savedDesign.Name}'). Ứng dụng hiện chỉ hỗ trợ ảnh Bitmap (PNG/JPG/BMP/WEBP) và PDF.");
        }
        else
        {
            using var decoded = SKBitmap.Decode(assetBytes)
                ?? throw new InvalidOperationException($"Không thể giải mã ảnh cho tem '{savedDesign.Name}'.");
            sourceBitmap = ConvertToStandardBgra(decoded);

            byte[]? origJpeg = null;
            bool origJpegCmyk = false;
            if (ext is ".jpg" or ".jpeg")
            {
                var info = IccColorConverter.InspectJpegHeader(assetBytes);
                if (info.IsValidJpeg && info.Width == sourceBitmap.Width && info.Height == sourceBitmap.Height)
                {
                    origJpeg = assetBytes;
                    origJpegCmyk = info.IsCmyk;
                }
            }

            asset = new ArtworkRenderAsset
            {
                Bitmap = sourceBitmap,
                OriginalJpegBytes = origJpeg,
                OriginalJpegIsCmyk = origJpegCmyk
            };
        }

        var (buf, cw, ch) = BuildContourBuffer(sourceBitmap, savedDesign.WidthMm, savedDesign.HeightMm);
        var thumb = CreateWpfThumbnail(sourceBitmap, 52);

        // Rebuild compact opaque pixel mask for mark avoidance if user later edits settings,
        // while keeping savedDesign.CutContoursMm 100% untouched!
        var (opaqueMask, maskW, maskH) = AutoContourEngine.BuildCompactOpaquePixelMask(
            buf, cw, ch, isBgra: true, bgThreshold: savedDesign.BackgroundThreshold, maxEdge: 160);
        savedDesign.OpaquePixelMask = opaqueMask;
        savedDesign.OpaquePixelMaskWidth = maskW;
        savedDesign.OpaquePixelMaskHeight = maskH;
        savedDesign.HasAlphaTransparency = AutoContourEngine.HasMeaningfulAlphaTransparency(buf, cw, ch);

        return new ImportedDesignPackage
        {
            Design = savedDesign,
            RenderAsset = asset,
            ContourPixelBuffer = buf,
            ContourPixelWidth = cw,
            ContourPixelHeight = ch,
            Thumbnail = thumb,
            EmbeddedPdfCutContoursMm = embeddedContours,
            EmbeddedPdfSpotName = embeddedSpotName,
            EmbeddedPdfContourBaseWidthMm = embeddedBaseW,
            EmbeddedPdfContourBaseHeightMm = embeddedBaseH
        };
    }

    public static byte[]? EncodeThumbnailPngBytes(SKBitmap? sourceBitmap, int maxEdge = 240)
    {
        if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
            return null;

        double scale = Math.Min(1.0, (double)maxEdge / Math.Max(sourceBitmap.Width, sourceBitmap.Height));
        int tw = Math.Max(12, (int)Math.Round(sourceBitmap.Width * scale));
        int th = Math.Max(12, (int)Math.Round(sourceBitmap.Height * scale));

        using var resized = sourceBitmap.Resize(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
        using var img = SKImage.FromBitmap(resized ?? sourceBitmap);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        return data?.ToArray();
    }

    private static SKBitmap ConvertToStandardBgra(SKBitmap src)
    {
        var targetInfo = new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var copy = new SKBitmap(targetInfo);
        using var canvas = new SKCanvas(copy);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(src, 0, 0);
        return copy;
    }

    private static (byte[] Buffer, int Width, int Height) BuildContourBuffer(
        SKBitmap src,
        double widthMm = 0.0,
        double heightMm = 0.0)
    {
        int w = src.Width;
        int h = src.Height;
        int maxEdge = Math.Max(w, h);
        int targetMaxEdge = widthMm > 1.0 && heightMm > 1.0
            ? Math.Clamp((int)Math.Round(Math.Max(widthMm, heightMm) * 16.0), 800, 2200)
            : MaxContourBufferEdgePx;

        SKBitmap? resizedPremul = null;
        SKBitmap drawSrc = src;

        if (maxEdge > targetMaxEdge)
        {
            double scale = (double)targetMaxEdge / maxEdge;
            int nw = Math.Max(8, (int)Math.Round(w * scale));
            int nh = Math.Max(8, (int)Math.Round(h * scale));
            // Resize in Premul with Medium filter before Unpremul to avoid bicubic alpha overshoot/ringing
            resizedPremul = src.Resize(new SKImageInfo(nw, nh, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
            if (resizedPremul != null)
                drawSrc = resizedPremul;
        }

        using var working = new SKBitmap(new SKImageInfo(drawSrc.Width, drawSrc.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(working))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(drawSrc, 0, 0);
        }

        try
        {
            int byteCount = working.Width * working.Height * 4;
            var bytes = new byte[byteCount];
            Marshal.Copy(working.GetPixels(), bytes, 0, byteCount);
            return (bytes, working.Width, working.Height);
        }
        finally
        {
            resizedPremul?.Dispose();
        }
    }

    private static BitmapSource? CreateWpfThumbnail(SKBitmap src, int maxSize)
    {
        try
        {
            double scale = Math.Min((double)maxSize / Math.Max(1, src.Width), (double)maxSize / Math.Max(1, src.Height));
            int tw = Math.Max(8, (int)Math.Round(src.Width * scale));
            int th = Math.Max(8, (int)Math.Round(src.Height * scale));

            using var resized = src.Resize(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
            if (resized == null)
                return null;

            int stride = resized.Width * 4;
            var pixels = new byte[stride * resized.Height];
            Marshal.Copy(resized.GetPixels(), pixels, 0, pixels.Length);

            var bmpSource = BitmapSource.Create(
                resized.Width,
                resized.Height,
                96,
                96,
                PixelFormats.Pbgra32,
                null,
                pixels,
                stride);
            bmpSource.Freeze();
            return bmpSource;
        }
        catch
        {
            return null;
        }
    }

    private static void NormalizeDefaultSizeIfExtreme(ref double widthMm, ref double heightMm, double rawW, double rawH)
    {
        double maxSide = Math.Max(widthMm, heightMm);
        if (maxSide < 15.0 || maxSide > 220.0)
        {
            double targetMax = 60.0;
            double ratio = rawW / Math.Max(0.01, rawH);
            if (ratio >= 1.0)
            {
                widthMm = targetMax;
                heightMm = Math.Round(targetMax / ratio, 1);
            }
            else
            {
                heightMm = targetMax;
                widthMm = Math.Round(targetMax * ratio, 1);
            }
        }
    }
}
