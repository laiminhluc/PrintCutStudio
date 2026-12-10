using System.IO;
using PrintCutStudio.Core.Models;
using SkiaSharp;

namespace PrintCutStudio.Drivers.Export;

/// <summary>
/// Thrown when vector Form XObject imposition of a source PDF fails and silent raster fallback is disabled.
/// Allows the UI to ask the operator whether to abort and inspect the PDF or proceed with 300/600 DPI raster export.
/// </summary>
public sealed class VectorPdfImpositionException : InvalidOperationException
{
    public VectorPdfImpositionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Holds renderable artwork assets (high-res SKBitmap and/or lossless original PDF/JPEG bytes) for a StickerDesign,
/// plus a lazily cached downscaled preview sprite for ultra-fast 60 FPS canvas rendering of 1,000+ stickers.
/// </summary>
public sealed class ArtworkRenderAsset : IDisposable
{
    public SKBitmap? Bitmap { get; init; }

    /// <summary>
    /// Lossless original PDF bytes + page index + page size (pt) preserved for .pcs archiving and zero-rasterization Form XObject imposition.
    /// </summary>
    public byte[]? OriginalPdfBytes { get; init; }

    /// <summary>
    /// Optional sanitized PDF bytes with embedded Spot CutContour/DieCut paths stripped from page artwork
    /// so the cut line is never printed onto the stickers while preserving 100% of vector/image print content.
    /// </summary>
    public byte[]? CleanPrintPdfBytes { get; init; }

    public byte[]? EffectivePrintPdfBytes => CleanPrintPdfBytes is { Length: > 0 } ? CleanPrintPdfBytes : OriginalPdfBytes;

    public int OriginalPdfPageIndex { get; init; }
    public double OriginalPdfWidthPt { get; init; }
    public double OriginalPdfHeightPt { get; init; }

    /// <summary>
    /// Lossless original JPEG bytes preserved for zero-recompression DCTDecode passthrough (including original CMYK JPEGs).
    /// </summary>
    public byte[]? OriginalJpegBytes { get; init; }
    public bool OriginalJpegIsCmyk { get; init; }

    /// <summary>
    /// Creates an independent deep copy of unmanaged Skia handles (SKBitmap) so duplicated
    /// workspace tabs can be disposed independently without double-freeing or corrupting another tab.
    /// </summary>
    public ArtworkRenderAsset Clone() => new()
    {
        Bitmap = Bitmap?.Copy(),
        OriginalPdfBytes = OriginalPdfBytes,
        CleanPrintPdfBytes = CleanPrintPdfBytes,
        OriginalPdfPageIndex = OriginalPdfPageIndex,
        OriginalPdfWidthPt = OriginalPdfWidthPt,
        OriginalPdfHeightPt = OriginalPdfHeightPt,
        OriginalJpegBytes = OriginalJpegBytes,
        OriginalJpegIsCmyk = OriginalJpegIsCmyk
    };

    private SKBitmap? _previewSprite;
    private readonly object _spriteLock = new();

    /// <summary>
    /// Returns a compact (<= 192px) premultiplied RGBA preview sprite cached once per design,
    /// eliminating expensive full-resolution bicubic resampling when drawing hundreds or thousands of tiny stickers on screen.
    /// </summary>
    public SKBitmap? GetOrCreatePreviewSprite(int maxDim = 192)
    {
        if (_previewSprite != null)
            return _previewSprite;

        lock (_spriteLock)
        {
            if (_previewSprite != null)
                return _previewSprite;

            if (Bitmap != null && Bitmap.Width > 0 && Bitmap.Height > 0)
            {
                if (Bitmap.Width <= maxDim && Bitmap.Height <= maxDim)
                {
                    _previewSprite = Bitmap;
                    return _previewSprite;
                }

                float scale = Math.Min((float)maxDim / Bitmap.Width, (float)maxDim / Bitmap.Height);
                int pw = Math.Max(8, (int)Math.Round(Bitmap.Width * scale));
                int ph = Math.Max(8, (int)Math.Round(Bitmap.Height * scale));
                var resized = Bitmap.Resize(new SKImageInfo(pw, ph, SKColorType.Rgba8888, SKAlphaType.Premul), SKFilterQuality.Medium);
                _previewSprite = resized ?? Bitmap;
                return _previewSprite;
            }

            return null;
        }
    }

    public void Dispose()
    {
        if (_previewSprite != null && !ReferenceEquals(_previewSprite, Bitmap))
            _previewSprite.Dispose();
        _previewSprite = null;
        Bitmap?.Dispose();
    }
}

/// <summary>
/// Exports true 1:1 physical-scale multi-page Print PDFs using SkiaSharp's native PDF engine
/// (72 pt / 25.4 mm = 2.83464567 pt/mm), synchronizing artwork and 4-margin registration marks
/// to the exact millimeter coordinates sent to the cutter.
/// </summary>
public static class PrintPdfExporter
{
    public const float PointsPerMm = 72.0f / 25.4f;

    public static void ExportToFile(
        string outputPdfPath,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        bool includeRedCutLines = false,
        float rasterDpi = 300f)
    {
        var opts = new PdfExportOptions
        {
            Standard = PdfStandard.Pdf14,
            ColorSpace = PdfColorSpace.KeepOriginal,
            Dpi = rasterDpi >= 550f ? 600 : 300,
            KeepOriginalImageResolution = true,
            IncludeRegistrationMarks = true,
            CutLineMode = includeRedCutLines ? PdfCutLineMode.RedProof : PdfCutLineMode.None
        };
        ExportToFile(outputPdfPath, sheets, artworkLookup, opts);
    }

    public static void ExportToFile(
        string outputPdfPath,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        PdfExportOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPdfPath);
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(options);
        if (sheets.Count == 0)
            throw new InvalidOperationException("Không có tờ giấy nào để xuất PDF.");

        using var fileStream = File.Create(outputPdfPath);
        ExportToStream(fileStream, sheets, artworkLookup, options);
    }

    public static void ExportToStream(
        Stream outputStream,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        bool includeRedCutLines = false,
        float rasterDpi = 300f)
    {
        var opts = new PdfExportOptions
        {
            Standard = PdfStandard.Pdf14,
            ColorSpace = PdfColorSpace.KeepOriginal,
            Dpi = rasterDpi >= 550f ? 600 : 300,
            KeepOriginalImageResolution = true,
            IncludeRegistrationMarks = true,
            CutLineMode = includeRedCutLines ? PdfCutLineMode.RedProof : PdfCutLineMode.None
        };
        ExportToStream(outputStream, sheets, artworkLookup, opts);
    }

    public static void ExportToStream(
        Stream outputStream,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        PdfExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(options);
        if (sheets.Count == 0)
            throw new InvalidOperationException("Không có tờ giấy nào để xuất PDF.");

        // Check whether any placed design has native vector PDF artwork
        bool hasVectorSources = false;
        foreach (var sheet in sheets)
        {
            foreach (var pl in sheet.Placements)
            {
                if (artworkLookup.TryGetValue(pl.DesignId, out var asset) &&
                    asset.EffectivePrintPdfBytes is { Length: > 0 })
                {
                    hasVectorSources = true;
                    break;
                }
            }
            if (hasVectorSources) break;
        }

        // For PDF 1.4 & PDF/X-4 containing native PDF sources -> use PDFium Form XObject imposition
        // (0% rasterization, preserves original PDF vectors, fonts, CMYK & Spot colors!).
        if (hasVectorSources && options.Standard != PdfStandard.PdfX1a)
        {
            using var ms = new MemoryStream();
            if (PdfiumImpositionComposer.TryWriteVectorImposedPdf(ms, sheets, artworkLookup, options, out string? failureReason))
            {
                ms.Position = 0;
                ms.CopyTo(outputStream);
                return;
            }

            if (!options.AllowRasterFallbackOnVectorError)
            {
                throw new VectorPdfImpositionException(
                    string.IsNullOrWhiteSpace(failureReason)
                        ? "Không thể nhúng nguyên bản vector Form XObject từ file PDF đầu vào."
                        : failureReason);
            }
        }

        // Pure-C# ISO 32000-1 PDF writer (handles PDF 1.4, PDF/X-4, strict flattened PDF/X-1a:2001,
        // real ICC CMYK, JPEG passthrough, shared Image XObjects, vector K=100% marks & Spot CutContour).
        NativePdfWriter.WriteRasterDocument(outputStream, sheets, artworkLookup, options);
    }

    /// <summary>
    /// Canonical artwork transform matching NestedPlacement.TransformLocalToCutArea identically across all 4 rotations.
    /// Converts Y-up mm coordinates into SkiaSharp Y-down coordinates with the given scale (px/mm or pt/mm).
    /// </summary>
    public static void DrawPlacementArtwork(
        SKCanvas canvas,
        PaperSheet paper,
        NestedPlacement placement,
        ArtworkRenderAsset asset,
        float unitsPerMm,
        float originScreenX = 0f,
        float originScreenY = -1f,
        bool highQuality = true,
        SKPaint? reusablePaint = null,
        bool clipToCutBounds = false)
    {
        // When originScreenY < 0 (PDF mode), origin is at bottom-left of page (0, paper.HeightMm * unitsPerMm)
        float baseOriginY = originScreenY < 0 ? (float)(paper.HeightMm * unitsPerMm) : originScreenY;

        double sheetX = paper.MarginLeftMm + placement.ArtworkXMm;
        double sheetY = paper.MarginBottomMm + placement.ArtworkYMm;
        float w = (float)(placement.ArtworkWidthMm * unitsPerMm);
        float h = (float)(placement.ArtworkHeightMm * unitsPerMm);

        int deg = (((int)Math.Round(placement.RotationDegrees)) % 360 + 360) % 360;

        canvas.Save();

        if (placement.ArtworkClipPathsMm is { Count: > 0 } clipPolys)
        {
            using var clipPath = new SKPath { FillType = SKPathFillType.Winding };
            bool hasSubPath = false;
            foreach (var poly in clipPolys)
            {
                if (poly.Count < 3)
                    continue;
                clipPath.MoveTo(
                    originScreenX + (float)((paper.MarginLeftMm + poly[0].X) * unitsPerMm),
                    baseOriginY - (float)((paper.MarginBottomMm + poly[0].Y) * unitsPerMm));
                for (int k = 1; k < poly.Count; k++)
                {
                    clipPath.LineTo(
                        originScreenX + (float)((paper.MarginLeftMm + poly[k].X) * unitsPerMm),
                        baseOriginY - (float)((paper.MarginBottomMm + poly[k].Y) * unitsPerMm));
                }
                clipPath.Close();
                hasSubPath = true;
            }
            if (hasSubPath)
                canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: highQuality);
        }

        if (clipToCutBounds)
        {
            var (cMinX, cMinY, cMaxX, cMaxY) = placement.GetCutBoundsMm();
            if (cMaxX > cMinX && cMaxY > cMinY)
            {
                float clipLeft = originScreenX + (float)((paper.MarginLeftMm + cMinX) * unitsPerMm);
                float clipRight = originScreenX + (float)((paper.MarginLeftMm + cMaxX) * unitsPerMm);
                float clipTop = baseOriginY - (float)((paper.MarginBottomMm + cMaxY) * unitsPerMm);
                float clipBottom = baseOriginY - (float)((paper.MarginBottomMm + cMinY) * unitsPerMm);
                canvas.ClipRect(new SKRect(clipLeft, clipTop, clipRight, clipBottom), SKClipOperation.Intersect, antialias: highQuality);
            }
        }

        switch (deg)
        {
            case 90:
                canvas.Translate(
                    originScreenX + (float)(sheetX * unitsPerMm),
                    baseOriginY - (float)(sheetY * unitsPerMm));
                canvas.RotateDegrees(-90f);
                break;

            case 180:
                canvas.Translate(
                    originScreenX + (float)((sheetX + placement.ArtworkWidthMm) * unitsPerMm),
                    baseOriginY - (float)(sheetY * unitsPerMm));
                canvas.RotateDegrees(-180f);
                break;

            case 270:
                canvas.Translate(
                    originScreenX + (float)((sheetX + placement.ArtworkHeightMm) * unitsPerMm),
                    baseOriginY - (float)((sheetY + placement.ArtworkWidthMm) * unitsPerMm));
                canvas.RotateDegrees(90f);
                break;

            default: // 0 deg
                canvas.Translate(
                    originScreenX + (float)(sheetX * unitsPerMm),
                    baseOriginY - (float)((sheetY + placement.ArtworkHeightMm) * unitsPerMm));
                break;
        }

        var destRect = new SKRect(0, 0, w, h);

        // Fast interactive screen preview when zoomed out: use cached <=192px sprite + bilinear filter
        if (!highQuality && Math.Max(w, h) <= 180f)
        {
            var sprite = asset.GetOrCreatePreviewSprite();
            if (sprite != null)
            {
                if (reusablePaint != null)
                {
                    canvas.DrawBitmap(sprite, destRect, reusablePaint);
                }
                else
                {
                    using var fastPaint = new SKPaint { IsAntialias = false, FilterQuality = SKFilterQuality.Low };
                    canvas.DrawBitmap(sprite, destRect, fastPaint);
                }

                canvas.Restore();
                return;
            }
        }

        if (asset.Bitmap != null)
        {
            if (reusablePaint != null)
            {
                canvas.DrawBitmap(asset.Bitmap, destRect, reusablePaint);
            }
            else
            {
                using var paint = new SKPaint
                {
                    IsAntialias = highQuality,
                    FilterQuality = highQuality ? SKFilterQuality.High : SKFilterQuality.Low
                };
                canvas.DrawBitmap(asset.Bitmap, destRect, paint);
            }
        }

        canvas.Restore();
    }

    public static void DrawRegistrationMarks(
        SKCanvas canvas,
        PaperSheet paper,
        RegistrationMarkSpec spec,
        float unitsPerMm,
        float originScreenX = 0f,
        float originScreenY = -1f)
    {
        float baseOriginY = originScreenY < 0 ? (float)(paper.HeightMm * unitsPerMm) : originScreenY;
        var centers = spec.GetMarkCentersOnSheet(paper);

        using var fillPaint = new SKPaint
        {
            Color = SKColors.Black,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        using var strokePaint = new SKPaint
        {
            Color = SKColors.Black,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(0.8f, (float)(spec.CornerLThicknessMm * unitsPerMm)),
            StrokeCap = SKStrokeCap.Square,
            IsAntialias = true
        };

        float radius = (float)(spec.DiameterMm * 0.5 * unitsPerMm);
        float armLen = (float)(spec.CornerLLengthMm * unitsPerMm);

        for (int i = 0; i < centers.Count; i++)
        {
            var c = centers[i];
            float sx = originScreenX + (float)(c.X * unitsPerMm);
            float sy = baseOriginY - (float)(c.Y * unitsPerMm);

            switch (spec.Type)
            {
                case RegistrationMarkType.Cross:
                    canvas.DrawLine(sx - radius, sy, sx + radius, sy, strokePaint);
                    canvas.DrawLine(sx, sy - radius, sx, sy + radius, strokePaint);
                    break;

                case RegistrationMarkType.CornerL:
                    // Outward-facing L bracket anchored at the cut-area corner (0=BL, 1=BR, 2=TR, 3=TL)
                    float dx = (i == 0 || i == 3) ? armLen : -armLen;
                    float dy = (i == 0 || i == 1) ? -armLen : armLen;
                    canvas.DrawLine(sx, sy, sx + dx, sy, strokePaint);
                    canvas.DrawLine(sx, sy, sx, sy + dy, strokePaint);
                    break;

                case RegistrationMarkType.Circle:
                default:
                    canvas.DrawCircle(sx, sy, Math.Max(1.2f, radius), fillPaint);
                    break;
            }
        }
    }

    private static void DrawCutContours(SKCanvas canvas, PaperSheet paper, NestedSheet sheet, float ptPerMm)
    {
        float pageH = (float)(paper.HeightMm * ptPerMm);
        using var cutPaint = new SKPaint
        {
            Color = new SKColor(0xE5, 0x25, 0x2A),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0.5f,
            IsAntialias = true
        };

        IEnumerable<CutPolyline> pathsToDraw = sheet.SharedCutPathsMm is { Count: > 0 }
            ? sheet.SharedCutPathsMm
            : sheet.Placements.SelectMany(p => p.CutPathsMm);

        foreach (var poly in pathsToDraw)
        {
            if (!poly.IsVisible || poly.Points.Count < 2)
                continue;

            using var skPath = new SKPath();
            if (poly.HasBezierCurve && poly.BezierSegments != null)
            {
                skPath.MoveTo(
                    (float)((paper.MarginLeftMm + poly.BezierStart.X) * ptPerMm),
                    pageH - (float)((paper.MarginBottomMm + poly.BezierStart.Y) * ptPerMm));

                foreach (var seg in poly.BezierSegments)
                {
                    if (seg.IsCubic)
                    {
                        skPath.CubicTo(
                            (float)((paper.MarginLeftMm + seg.Control1.X) * ptPerMm),
                            pageH - (float)((paper.MarginBottomMm + seg.Control1.Y) * ptPerMm),
                            (float)((paper.MarginLeftMm + seg.Control2.X) * ptPerMm),
                            pageH - (float)((paper.MarginBottomMm + seg.Control2.Y) * ptPerMm),
                            (float)((paper.MarginLeftMm + seg.End.X) * ptPerMm),
                            pageH - (float)((paper.MarginBottomMm + seg.End.Y) * ptPerMm));
                    }
                    else
                    {
                        skPath.LineTo(
                            (float)((paper.MarginLeftMm + seg.End.X) * ptPerMm),
                            pageH - (float)((paper.MarginBottomMm + seg.End.Y) * ptPerMm));
                    }
                }
            }
            else
            {
                var p0 = poly.Points[0];
                skPath.MoveTo(
                    (float)((paper.MarginLeftMm + p0.X) * ptPerMm),
                    pageH - (float)((paper.MarginBottomMm + p0.Y) * ptPerMm));

                for (int i = 1; i < poly.Points.Count; i++)
                {
                    var p = poly.Points[i];
                    skPath.LineTo(
                        (float)((paper.MarginLeftMm + p.X) * ptPerMm),
                        pageH - (float)((paper.MarginBottomMm + p.Y) * ptPerMm));
                }
            }

            if (poly.IsClosed)
                skPath.Close();

            canvas.DrawPath(skPath, cutPaint);
        }
    }
}
