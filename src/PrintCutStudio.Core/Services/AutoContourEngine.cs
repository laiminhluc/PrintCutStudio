using Clipper2Lib;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

public sealed record AutoContourOptions(
    double OffsetMm = 0.0,
    double Smoothness = 35.0,
    int BackgroundThreshold = 240,
    bool IncludeInnerHoles = false,
    ContourShapeMode ShapeMode = ContourShapeMode.AutoDetect,
    double CornerRadiusMm = 0.0,
    bool KeepLargestOuterOnly = false);

public sealed record ContourGenerationResult(
    List<CutPolyline> Contours,
    string ShapeLabel,
    ContourShapeMode DetectedShape,
    double DetectedCornerRadiusMm);

/// <summary>
/// Commercial-grade Auto-Contour Engine powered by Potrace Global Dynamic Programming
/// (Optimal Polygon DP + Least-Squares Vertex Adjustment + Corner/Curve alpha classification + OptiCurve DP)
/// with native Cubic Bézier output, chroma-aware white-background removal, and high-precision Clipper2 offsetting.
/// </summary>
public static class AutoContourEngine
{
    private const double ClipperScale = 1000.0; // 1 micron integer precision

    /// <summary>
    /// Generates compass-smooth, corner-preserving vector cut contours (both native Cubic Bézier segments
    /// and cutter-ready flattened polylines) in local sticker mm coordinates (Bottom-Left origin).
    /// </summary>
    public static List<CutPolyline> GenerateContours(
        byte[] pixelBytes,
        int pixelWidth,
        int pixelHeight,
        double widthMm,
        double heightMm,
        AutoContourOptions options,
        bool isBgra = true,
        string contourNamePrefix = "Contour")
        => GenerateContoursWithInfo(pixelBytes, pixelWidth, pixelHeight, widthMm, heightMm, options, isBgra, contourNamePrefix).Contours;

    /// <summary>
    /// Generates cut contours together with primitive-shape recognition metadata (shape label, detected shape & corner radius).
    /// </summary>
    public static ContourGenerationResult GenerateContoursWithInfo(
        byte[] pixelBytes,
        int pixelWidth,
        int pixelHeight,
        double widthMm,
        double heightMm,
        AutoContourOptions options,
        bool isBgra = true,
        string contourNamePrefix = "Contour")
    {
        ArgumentNullException.ThrowIfNull(pixelBytes);
        if (pixelWidth < 2 || pixelHeight < 2 || widthMm <= 0 || heightMm <= 0)
            return new ContourGenerationResult(
                CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
                "Khung chữ nhật mặc định",
                ContourShapeMode.Rectangle,
                0.0);

        if (pixelBytes.Length < pixelWidth * pixelHeight * 4)
            throw new ArgumentException("Pixel buffer size does not match width * height * 4.");

        // Explicit Rectangle / Square mode: strip ONLY real Alpha transparency (if present);
        // NEVER flood-fill remove light/white opaque JPG/BMP backdrops (otherwise a square cream-backdrop logo
        // shrinks tightly to text and its leftover opaque backdrop overwrites neighboring stickers when nested!).
        if (options.ShapeMode == ContourShapeMode.Rectangle)
            return GenerateForcedRectangleContour(pixelBytes, pixelWidth, pixelHeight, widthMm, heightMm, options, contourNamePrefix);

        // 1. Build 1-px padded clean foreground mask (Alpha 50% default for PNG/SVG/PDF; chroma-aware flood-fill for JPG)
        bool[] paddedMask = BuildForegroundMask(pixelBytes, pixelWidth, pixelHeight, isBgra, options.BackgroundThreshold);

        // When inner holes are excluded, flood-fill exterior background from the 1-px border so EVERY
        // enclosed hole AND any floating text/graphics inside a hollow frame become solid interior.
        // This guarantees outer-silhouette-only contours consistently for Offset == 0, Offset > 0, and Offset < 0!
        if (!options.IncludeInnerHoles)
            FillEnclosedInteriors(paddedMask, pixelWidth + 2, pixelHeight + 2);

        double smoothNorm = Math.Clamp(options.Smoothness, 0.0, 100.0) / 100.0;
        double alphaMax = smoothNorm < 0.02 ? 0.0 : (0.72 + smoothNorm * 0.56);
        double optTolPx = 0.14 + smoothNorm * 0.34;

        // 2. Full Potrace Global DP vectorization -> wobble-free true Cubic Bézier loops
        var potraceLoops = PotraceVectorizer.VectorizeMask(
            paddedMask,
            pixelWidth,
            pixelHeight,
            widthMm,
            heightMm,
            alphaMax: alphaMax,
            optTolerance: optTolPx,
            includeHoles: options.IncludeInnerHoles);

        if (potraceLoops.Count == 0)
            return new ContourGenerationResult(
                CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
                "Khung chữ nhật mặc định",
                ContourShapeMode.Rectangle,
                0.0);

        // 2A. Auto-filter tiny backdrop dust specks (< 0.2% of main sticker, max 4 mm²) or keep only largest outer loop
        potraceLoops = FilterPotraceLoops(potraceLoops, options.KeepLargestOuterOnly, options.IncludeInnerHoles, out double preOuterAreaMm2);
        int outerLoopCountBeforeOffset = potraceLoops.Count(l => !l.IsHole);

        // 2B. Basic-Shape Recognition & Normalization (AutoDetect on single outer loop, or explicit manual shape override)
        if (options.ShapeMode != ContourShapeMode.Freeform)
        {
            var outerLoops = potraceLoops.Where(l => !l.IsHole).ToList();
            bool canAutoSnap = options.ShapeMode == ContourShapeMode.AutoDetect
                               && !options.IncludeInnerHoles
                               && outerLoops.Count == 1;
            bool isManualPrimitive = options.ShapeMode != ContourShapeMode.AutoDetect && outerLoops.Count >= 1;

            if (canAutoSnap || isManualPrimitive)
            {
                List<PointMm> fitBoundary;
                if (outerLoops.Count == 1)
                {
                    fitBoundary = PotraceVectorizer.FlattenBezierLoopToPolyline(outerLoops[0].Start, outerLoops[0].Segments, flatnessMm: 0.025);
                }
                else
                {
                    // Multi-island manual override: merge outer points into convex hull so the forced shape wraps the whole design
                    var allPts = new List<PointMm>();
                    foreach (var ol in outerLoops)
                        allPts.AddRange(PotraceVectorizer.FlattenBezierLoopToPolyline(ol.Start, ol.Segments, flatnessMm: 0.05));
                    fitBoundary = ComputeSimpleConvexHull(allPts);
                }

                var fit = PrimitiveShapeFitter.TryFit(
                    fitBoundary,
                    options.ShapeMode,
                    options.OffsetMm,
                    options.CornerRadiusMm,
                    $"{contourNamePrefix}_1");

                if (fit != null)
                {
                    return new ContourGenerationResult(
                        new List<CutPolyline> { fit.Contour },
                        fit.Label,
                        fit.Shape,
                        fit.DetectedCornerRadiusMm);
                }
            }
        }

        string freeformLabel = options.ShapeMode == ContourShapeMode.Freeform
            ? "Bám biên thật (Tự do)"
            : "Đường bế tự do (Potrace)";

        // 3A. Zero-offset fast & pure path: preserve 100% pure Potrace Cubic Bézier curves untouched!
        if (Math.Abs(options.OffsetMm) <= 0.005)
        {
            var zeroResults = new List<CutPolyline>(potraceLoops.Count);
            int zIdx = 1;
            foreach (var loop in potraceLoops)
            {
                var flatPts = PotraceVectorizer.FlattenBezierLoopToPolyline(loop.Start, loop.Segments, flatnessMm: 0.015);
                if (flatPts.Count < 3)
                    continue;

                zeroResults.Add(new CutPolyline
                {
                    Name = $"{contourNamePrefix}_{zIdx++}",
                    LayerName = "CutContour",
                    IsClosed = true,
                    IsVisible = true,
                    Points = flatPts,
                    BezierStart = loop.Start,
                    BezierSegments = loop.Segments
                });
            }

            return zeroResults.Count > 0
                ? new ContourGenerationResult(zeroResults, freeformLabel, ContourShapeMode.Freeform, 0.0)
                : new ContourGenerationResult(
                    CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
                    "Khung chữ nhật mặc định",
                    ContourShapeMode.Rectangle,
                    0.0);
        }

        // 3B. Non-zero offset path:
        // Flatten clean Potrace base curves at 12 microns -> Clipper2 Union + ultra-fine Round Offset (10 microns)
        // -> re-fit with Potrace OptiCurve DP so offset arcs become minimal, compass-round Cubic Bézier curves!
        var clipperSubject = new Paths64(potraceLoops.Count);
        foreach (var loop in potraceLoops)
        {
            var basePts = PotraceVectorizer.FlattenBezierLoopToPolyline(loop.Start, loop.Segments, flatnessMm: 0.012);
            if (basePts.Count < 3)
                continue;

            var path64 = new Path64(basePts.Count);
            foreach (var pt in basePts)
            {
                path64.Add(new Point64(
                    (long)Math.Round(pt.X * ClipperScale),
                    (long)Math.Round(pt.Y * ClipperScale)));
            }
            clipperSubject.Add(path64);
        }

        if (clipperSubject.Count == 0)
            return new ContourGenerationResult(
                CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
                "Khung chữ nhật mặc định",
                ContourShapeMode.Rectangle,
                0.0);

        Paths64 cleaned = Clipper.Union(clipperSubject, FillRule.NonZero);
        if (cleaned.Count == 0)
            return new ContourGenerationResult(
                CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
                "Khung chữ nhật mặc định",
                ContourShapeMode.Rectangle,
                0.0);

        var offsetter = new ClipperOffset
        {
            ArcTolerance = 0.010 * ClipperScale, // 10 microns -> silky-circular offset arcs
            MiterLimit = 2.5
        };
        offsetter.AddPaths(cleaned, JoinType.Round, EndType.Polygon);
        var offsetTree = new PolyTree64();
        offsetter.Execute(options.OffsetMm * ClipperScale, offsetTree);

        var collectedPaths = CollectPathsFromPolyTree(offsetTree, options.IncludeInnerHoles);
        if (options.KeepLargestOuterOnly)
            collectedPaths = KeepLargestOuterComponentInCollected(collectedPaths, options.IncludeInnerHoles);

        if (options.ShapeMode == ContourShapeMode.AutoDetect &&
            !options.IncludeInnerHoles &&
            options.OffsetMm > 0.005 &&
            collectedPaths.Count == 1 &&
            !collectedPaths[0].IsHole)
        {
            double postAreaMm2 = Math.Abs(Clipper.Area(collectedPaths[0].Path)) / (ClipperScale * ClipperScale);
            if (outerLoopCountBeforeOffset > 1 || postAreaMm2 > preOuterAreaMm2 * 1.25)
            {
                var postPts = Path64ToPointMmList(collectedPaths[0].Path);
                var postFit = PrimitiveShapeFitter.TryFit(
                    postPts,
                    ContourShapeMode.AutoDetect,
                    offsetMm: 0.0,
                    manualCornerRadiusMm: options.CornerRadiusMm,
                    $"{contourNamePrefix}_1");
                if (postFit != null)
                {
                    return new ContourGenerationResult(
                        new List<CutPolyline> { postFit.Contour },
                        postFit.Label,
                        postFit.Shape,
                        postFit.DetectedCornerRadiusMm);
                }
            }
        }

        double postOptTolMm = 0.016 + smoothNorm * 0.032;
        var result = ConvertCollectedPathsToCutPolylines(
            collectedPaths, options.IncludeInnerHoles, alphaMax, postOptTolMm, contourNamePrefix);

        return result.Count > 0
            ? new ContourGenerationResult(result, freeformLabel, ContourShapeMode.Freeform, 0.0)
            : new ContourGenerationResult(
                CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
                "Khung chữ nhật mặc định",
                ContourShapeMode.Rectangle,
                0.0);
    }

    /// <summary>
    /// Offsets already-vectorized contours (such as native PDF Spot CutContours) in millimeters
    /// using Clipper2 Round-Join offset + Potrace Cubic Bézier re-fitting.
    /// When <paramref name="offsetMm"/> is effectively zero, clones the original native Bézier paths untouched.
    /// </summary>
    public static List<CutPolyline> OffsetContoursMm(
        IReadOnlyList<CutPolyline> sourceContours,
        double offsetMm,
        double smoothness = 35.0,
        bool includeInnerHoles = true,
        string contourNamePrefix = "Contour",
        bool keepLargestOuterOnly = false)
    {
        if (sourceContours == null || sourceContours.Count == 0)
            return new List<CutPolyline>();

        if (Math.Abs(offsetMm) <= 0.005)
        {
            var keptContours = !includeInnerHoles && sourceContours.Count > 1
                ? FilterOutEnclosedContours(sourceContours)
                : sourceContours;
            if (keepLargestOuterOnly && keptContours.Count > 1)
                keptContours = KeepSingleLargestCutPolyline(keptContours);

            var cloned = new List<CutPolyline>(keptContours.Count);
            int idx0 = 1;
            foreach (var c in keptContours)
            {
                var copy = c.Clone();
                copy.Name = $"{contourNamePrefix}_{idx0++}";
                copy.LayerName = "CutContour";
                copy.IsVisible = true;
                cloned.Add(copy);
            }
            return cloned;
        }

        var subject = new Paths64(sourceContours.Count);
        foreach (var c in sourceContours)
        {
            var basePts = c.HasBezierCurve
                ? PotraceVectorizer.FlattenBezierLoopToPolyline(c.BezierStart, c.BezierSegments!, flatnessMm: 0.012)
                : c.Points;
            if (basePts == null || basePts.Count < 3)
                continue;

            var path64 = new Path64(basePts.Count);
            foreach (var pt in basePts)
                path64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));

            // Normalize to CCW so pre-existing CW holes are filled solid before offsetting when inner holes are disabled.
            if (!includeInnerHoles && Clipper.Area(path64) < 0)
                path64.Reverse();

            subject.Add(path64);
        }

        if (subject.Count == 0)
            return sourceContours.Select(c => c.Clone()).ToList();

        Paths64 cleaned = Clipper.Union(subject, FillRule.NonZero);
        if (cleaned.Count == 0)
            return sourceContours.Select(c => c.Clone()).ToList();

        var offsetter = new ClipperOffset
        {
            ArcTolerance = 0.010 * ClipperScale,
            MiterLimit = 2.5
        };
        offsetter.AddPaths(cleaned, JoinType.Round, EndType.Polygon);
        var offsetTree = new PolyTree64();
        offsetter.Execute(offsetMm * ClipperScale, offsetTree);
        var collectedPaths = CollectPathsFromPolyTree(offsetTree, includeInnerHoles);
        if (keepLargestOuterOnly)
            collectedPaths = KeepLargestOuterComponentInCollected(collectedPaths, includeInnerHoles);

        double smoothNorm = Math.Clamp(smoothness, 0.0, 100.0) / 100.0;
        double alphaMax = smoothNorm < 0.02 ? 0.0 : (0.72 + smoothNorm * 0.56);
        double postOptTolMm = 0.016 + smoothNorm * 0.032;

        var result = ConvertCollectedPathsToCutPolylines(
            collectedPaths, includeInnerHoles, alphaMax, postOptTolMm, contourNamePrefix);

        return result.Count > 0 ? result : sourceContours.Select(c => c.Clone()).ToList();
    }

    private static ContourGenerationResult GenerateForcedRectangleContour(
        byte[] pixels,
        int pixelWidth,
        int pixelHeight,
        double widthMm,
        double heightMm,
        AutoContourOptions options,
        string contourNamePrefix)
    {
        double minX = 0.0, minY = 0.0, maxX = widthMm, maxY = heightMm;

        if (HasMeaningfulAlphaTransparency(pixels, pixelWidth, pixelHeight))
        {
            int alphaCutoff = Math.Clamp(128 - (options.BackgroundThreshold - 240) * 2, 16, 235);
            int minPxX = pixelWidth, maxPxX = -1, minPxY = pixelHeight, maxPxY = -1;

            for (int y = 0; y < pixelHeight; y++)
            {
                int row = y * pixelWidth;
                for (int x = 0; x < pixelWidth; x++)
                {
                    if (pixels[(row + x) * 4 + 3] >= alphaCutoff)
                    {
                        if (x < minPxX) minPxX = x;
                        if (x > maxPxX) maxPxX = x;
                        if (y < minPxY) minPxY = y;
                        if (y > maxPxY) maxPxY = y;
                    }
                }
            }

            if (maxPxX >= minPxX && maxPxY >= minPxY)
            {
                double mmPerPxX = widthMm / pixelWidth;
                double mmPerPxY = heightMm / pixelHeight;
                minX = minPxX * mmPerPxX;
                maxX = (maxPxX + 1) * mmPerPxX;
                minY = (pixelHeight - 1 - maxPxY) * mmPerPxY;
                maxY = (pixelHeight - minPxY) * mmPerPxY;
            }
        }

        var rectPts = new List<PointMm>
        {
            new(minX, minY),
            new(maxX, minY),
            new(maxX, maxY),
            new(minX, maxY)
        };

        var fit = PrimitiveShapeFitter.TryFit(
            rectPts,
            ContourShapeMode.Rectangle,
            options.OffsetMm,
            options.CornerRadiusMm,
            $"{contourNamePrefix}_1");

        if (fit != null)
        {
            return new ContourGenerationResult(
                new List<CutPolyline> { fit.Contour },
                fit.Label,
                fit.Shape,
                fit.DetectedCornerRadiusMm);
        }

        return new ContourGenerationResult(
            CreateFallbackRectangle(widthMm, heightMm, options.OffsetMm, contourNamePrefix),
            "Khung chữ nhật mặc định",
            ContourShapeMode.Rectangle,
            0.0);
    }

    private static List<PointMm> ComputeSimpleConvexHull(List<PointMm> pts)
    {
        if (pts.Count <= 3) return pts;
        var sorted = pts.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        var hull = new List<PointMm>(sorted.Count);
        static double Cross(PointMm o, PointMm a, PointMm b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        foreach (var p in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        int lower = hull.Count;
        for (int i = sorted.Count - 2; i >= 0; i--)
        {
            var p = sorted[i];
            while (hull.Count > lower && Cross(hull[^2], hull[^1], p) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>
    /// Builds a compact downsampled foreground pixel occupancy mask (1 = visible non-transparent ink pixel,
    /// 0 = transparent or flood-filled background) using conservative OR pooling so pixel-accurate
    /// mark avoidance never misses visible ink while allowing transparent corners to sit safely beside marks.
    /// </summary>
    public static (byte[] Mask, int Width, int Height) BuildCompactOpaquePixelMask(
        byte[] pixelBytes,
        int pixelWidth,
        int pixelHeight,
        bool isBgra = true,
        int bgThreshold = 240,
        int maxEdge = 160)
    {
        ArgumentNullException.ThrowIfNull(pixelBytes);
        if (pixelWidth < 1 || pixelHeight < 1 || pixelBytes.Length < pixelWidth * pixelHeight * 4)
            return (Array.Empty<byte>(), 0, 0);

        bool[] paddedFg = BuildForegroundMask(pixelBytes, pixelWidth, pixelHeight, isBgra, bgThreshold);
        int pw = pixelWidth + 2;

        double scale = Math.Min(1.0, (double)maxEdge / Math.Max(pixelWidth, pixelHeight));
        int outW = Math.Max(1, (int)Math.Round(pixelWidth * scale));
        int outH = Math.Max(1, (int)Math.Round(pixelHeight * scale));
        var compact = new byte[outW * outH];

        for (int oy = 0; oy < outH; oy++)
        {
            int sy0 = (int)((long)oy * pixelHeight / outH);
            int sy1 = Math.Max(sy0 + 1, (int)((long)(oy + 1) * pixelHeight / outH));
            if (sy1 > pixelHeight) sy1 = pixelHeight;

            for (int ox = 0; ox < outW; ox++)
            {
                int sx0 = (int)((long)ox * pixelWidth / outW);
                int sx1 = Math.Max(sx0 + 1, (int)((long)(ox + 1) * pixelWidth / outW));
                if (sx1 > pixelWidth) sx1 = pixelWidth;

                bool hasInk = false;
                for (int sy = sy0; sy < sy1 && !hasInk; sy++)
                {
                    int rowOffset = (sy + 1) * pw + 1;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        if (paddedFg[rowOffset + sx])
                        {
                            hasInk = true;
                            break;
                        }
                    }
                }

                if (hasInk)
                    compact[oy * outW + ox] = 1;
            }
        }

        return (compact, outW, outH);
    }

    public static bool HasMeaningfulAlphaTransparency(byte[] pixelBytes, int pixelWidth, int pixelHeight)
    {
        if (pixelBytes == null || pixelWidth < 1 || pixelHeight < 1 || pixelBytes.Length < pixelWidth * pixelHeight * 4)
            return false;

        int transparentCount = 0;
        int totalPixels = pixelWidth * pixelHeight;
        for (int i = 0; i < totalPixels; i++)
        {
            if (pixelBytes[i * 4 + 3] < 245)
                transparentCount++;
        }

        return transparentCount >= Math.Max(4, totalPixels / 200);
    }

    private static bool[] BuildForegroundMask(byte[] pixels, int w, int h, bool isBgra, int bgThreshold)
    {
        int pw = w + 2;
        int ph = h + 2;
        var mask = new bool[pw * ph];

        // Check if image uses meaningful alpha transparency (PNG / SVG / PDF)
        bool hasTransparency = HasMeaningfulAlphaTransparency(pixels, w, h);

        if (hasTransparency)
        {
            // Default bgThreshold=240 -> alphaCutoff=128 (exact 50% visual anti-aliased edge, eliminating PNG fringe noise!)
            int alphaCutoff = Math.Clamp(128 - (bgThreshold - 240) * 2, 16, 235);
            for (int y = 0; y < h; y++)
            {
                int dstRow = (y + 1) * pw + 1;
                int srcRow = y * w;
                for (int x = 0; x < w; x++)
                {
                    if (pixels[(srcRow + x) * 4 + 3] >= alphaCutoff)
                        mask[dstRow + x] = true;
                }
            }
            return mask;
        }

        // Opaque image (JPG / BMP without alpha): ONLY run edge flood-fill when the image actually sits on a
        // removable white/light-neutral backdrop (>= 3 consistent bright-neutral corners).
        // Full-bleed colored posters, menus, photos, and dark-background cards have NO background to remove ->
        // keep the entire rectangle solid so AutoDetect immediately produces a crisp 4-node outer rectangle!
        if (!TryDetectWhiteNeutralBackdrop(pixels, w, h, isBgra, bgThreshold, out int bgR, out int bgG, out int bgB))
        {
            for (int y = 0; y < h; y++)
            {
                int dstRow = (y + 1) * pw + 1;
                for (int x = 0; x < w; x++)
                    mask[dstRow + x] = true;
            }
            return mask;
        }

        int bgChroma = Math.Max(bgR, Math.Max(bgG, bgB)) - Math.Min(bgR, Math.Min(bgG, bgB));
        bool isNeutralBg = bgChroma <= 26;

        int colorTol = Math.Clamp(265 - bgThreshold, 8, 130);
        int tolSq = colorTol * colorTol * 3;
        int maxAllowedChroma = Math.Max(20, (int)(colorTol * 0.85));

        var isBackground = new bool[w * h];
        var queue = new Queue<int>(w * 2 + h * 2);

        bool IsBgColor(int idx)
        {
            int o = idx * 4;
            int r = isBgra ? pixels[o + 2] : pixels[o];
            int g = pixels[o + 1];
            int b = isBgra ? pixels[o] : pixels[o + 2];

            if (isNeutralBg)
            {
                int pxChroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (pxChroma > maxAllowedChroma)
                    return false;
            }

            int dr = r - bgR;
            int dg = g - bgG;
            int db = b - bgB;
            return (dr * dr + dg * dg + db * db) <= tolSq;
        }

        void TrySeed(int x, int y)
        {
            int idx = y * w + x;
            if (!isBackground[idx] && IsBgColor(idx))
            {
                isBackground[idx] = true;
                queue.Enqueue(idx);
            }
        }

        for (int x = 0; x < w; x++)
        {
            TrySeed(x, 0);
            TrySeed(x, h - 1);
        }
        for (int y = 0; y < h; y++)
        {
            TrySeed(0, y);
            TrySeed(w - 1, y);
        }

        while (queue.Count > 0)
        {
            int idx = queue.Dequeue();
            int x = idx % w;
            int y = idx / w;

            if (x > 0) TrySeed(x - 1, y);
            if (x + 1 < w) TrySeed(x + 1, y);
            if (y > 0) TrySeed(x, y - 1);
            if (y + 1 < h) TrySeed(x, y + 1);
        }

        for (int y = 0; y < h; y++)
        {
            int dstRow = (y + 1) * pw + 1;
            int srcRow = y * w;
            for (int x = 0; x < w; x++)
            {
                if (!isBackground[srcRow + x])
                    mask[dstRow + x] = true;
            }
        }

        // Remove 1-px isolated JPG ringing specks and fill 1-px interior pinholes without blunting corners
        DespeckleOpaqueMaskInPlace(mask, pw, ph);

        return mask;
    }

    /// <summary>
    /// Fills all enclosed interior regions (transparent holes AND any islands/text floating inside holes)
    /// by 4-connected BFS from the guaranteed-exterior 1-px border of <paramref name="paddedMask"/>.
    /// Separate non-nested shapes remain distinct; 4-connected exterior flow respects even 1-px diagonal outlines.
    /// </summary>
    private static void FillEnclosedInteriors(bool[] paddedMask, int pw, int ph)
    {
        int total = pw * ph;
        if (total == 0 || paddedMask[0])
            return;

        var isExterior = new bool[total];
        var queue = new int[total];
        int head = 0, tail = 0;

        isExterior[0] = true;
        queue[tail++] = 0;

        while (head < tail)
        {
            int idx = queue[head++];
            int x = idx % pw;
            int y = idx / pw;

            if (x > 0)
            {
                int n = idx - 1;
                if (!isExterior[n] && !paddedMask[n])
                {
                    isExterior[n] = true;
                    queue[tail++] = n;
                }
            }
            if (x + 1 < pw)
            {
                int n = idx + 1;
                if (!isExterior[n] && !paddedMask[n])
                {
                    isExterior[n] = true;
                    queue[tail++] = n;
                }
            }
            if (y > 0)
            {
                int n = idx - pw;
                if (!isExterior[n] && !paddedMask[n])
                {
                    isExterior[n] = true;
                    queue[tail++] = n;
                }
            }
            if (y + 1 < ph)
            {
                int n = idx + pw;
                if (!isExterior[n] && !paddedMask[n])
                {
                    isExterior[n] = true;
                    queue[tail++] = n;
                }
            }
        }

        // Everything NOT reachable from the outer border belongs to the solid outer silhouette
        for (int i = 0; i < total; i++)
        {
            if (!isExterior[i])
                paddedMask[i] = true;
        }
    }

    private static bool TryDetectWhiteNeutralBackdrop(
        byte[] pixels,
        int w,
        int h,
        bool isBgra,
        int bgThreshold,
        out int bgR,
        out int bgG,
        out int bgB)
    {
        int patch = Math.Min(3, Math.Min(w, h));
        var corners = new (int R, int G, int B)[4]
        {
            SampleCornerPatch(pixels, w, isBgra, 0, 0, patch),
            SampleCornerPatch(pixels, w, isBgra, w - patch, 0, patch),
            SampleCornerPatch(pixels, w, isBgra, 0, h - patch, patch),
            SampleCornerPatch(pixels, w, isBgra, w - patch, h - patch, patch)
        };

        int minNeutralLum = Math.Clamp(bgThreshold - 35, 160, 225);
        const int maxBackdropChroma = 26;

        var whiteCorners = new List<(int R, int G, int B)>(4);
        foreach (var c in corners)
        {
            int maxC = Math.Max(c.R, Math.Max(c.G, c.B));
            int minC = Math.Min(c.R, Math.Min(c.G, c.B));
            int chroma = maxC - minC;
            int lum = (c.R + c.G + c.B) / 3;
            if (chroma <= maxBackdropChroma && lum >= minNeutralLum && minC >= minNeutralLum - 18)
                whiteCorners.Add(c);
        }

        // Require at least 3 consistent bright-neutral corners so colored posters or white-sky photos stay full-bleed
        if (whiteCorners.Count < 3)
        {
            bgR = bgG = bgB = 0;
            return false;
        }

        int avgR = (int)Math.Round(whiteCorners.Average(c => c.R));
        int avgG = (int)Math.Round(whiteCorners.Average(c => c.G));
        int avgB = (int)Math.Round(whiteCorners.Average(c => c.B));

        int consistent = 0;
        foreach (var c in whiteCorners)
        {
            if (Math.Abs(c.R - avgR) <= 24 && Math.Abs(c.G - avgG) <= 24 && Math.Abs(c.B - avgB) <= 24)
                consistent++;
        }

        if (consistent < 3)
        {
            bgR = bgG = bgB = 0;
            return false;
        }

        bgR = avgR;
        bgG = avgG;
        bgB = avgB;
        return true;
    }

    private static (int R, int G, int B) SampleCornerPatch(byte[] pixels, int w, bool isBgra, int x0, int y0, int patch)
    {
        int sumR = 0, sumG = 0, sumB = 0, cnt = 0;
        for (int dy = 0; dy < patch; dy++)
        {
            int row = (y0 + dy) * w;
            for (int dx = 0; dx < patch; dx++)
            {
                int o = (row + x0 + dx) * 4;
                sumR += isBgra ? pixels[o + 2] : pixels[o];
                sumG += pixels[o + 1];
                sumB += isBgra ? pixels[o] : pixels[o + 2];
                cnt++;
            }
        }
        return (sumR / cnt, sumG / cnt, sumB / cnt);
    }

    public static List<CutPolyline> CreateFallbackRectangle(double widthMm, double heightMm, double offsetMm, string name)
    {
        // Guard against extreme negative offset inverting the fallback rectangle
        double minOffset = -Math.Min(widthMm, heightMm) * 0.45;
        double o = Math.Max(offsetMm, minOffset);
        var p0 = new PointMm(-o, -o);
        var p1 = new PointMm(widthMm + o, -o);
        var p2 = new PointMm(widthMm + o, heightMm + o);
        var p3 = new PointMm(-o, heightMm + o);

        return new List<CutPolyline>
        {
            new()
            {
                Name = $"{name}_Rect",
                LayerName = "CutContour",
                IsClosed = true,
                IsVisible = true,
                Points = new List<PointMm> { p0, p1, p2, p3 },
                BezierStart = p0,
                BezierSegments = new List<ContourSegment>
                {
                    ContourSegment.LineTo(p1),
                    ContourSegment.LineTo(p2),
                    ContourSegment.LineTo(p3),
                    ContourSegment.LineTo(p0)
                }
            }
        };
    }

    private static List<(Path64 Path, bool IsHole)> CollectPathsFromPolyTree(PolyTree64 tree, bool includeInnerHoles)
    {
        var collected = new List<(Path64 Path, bool IsHole)>();
        if (!includeInnerHoles)
        {
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                if (!node.IsHole && node.Polygon is { Count: >= 3 })
                    collected.Add((node.Polygon, false));
            }
            return collected;
        }

        void Walk(PolyPath64 parent)
        {
            for (int i = 0; i < parent.Count; i++)
            {
                var child = parent[i];
                if (child.Polygon is { Count: >= 3 })
                    collected.Add((child.Polygon, child.IsHole));
                if (child.Count > 0)
                    Walk(child);
            }
        }

        Walk(tree);
        return collected;
    }

    private static IReadOnlyList<CutPolyline> FilterOutEnclosedContours(IReadOnlyList<CutPolyline> sourceContours)
    {
        int count = sourceContours.Count;
        var paths = new Path64?[count];
        var absAreas = new double[count];
        var bounds = new Rect64[count];
        var isClosed = new bool[count];

        for (int i = 0; i < count; i++)
        {
            var c = sourceContours[i];
            var basePts = c.HasBezierCurve
                ? PotraceVectorizer.FlattenBezierLoopToPolyline(c.BezierStart, c.BezierSegments!, flatnessMm: 0.02)
                : c.Points;
            if (basePts == null || basePts.Count < 3)
                continue;

            var p64 = new Path64(basePts.Count);
            foreach (var pt in basePts)
                p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));

            double signedArea = Clipper.Area(p64);
            if (signedArea < 0)
                p64.Reverse();

            paths[i] = p64;
            absAreas[i] = Math.Abs(signedArea);
            bounds[i] = Clipper.GetBounds(p64);
            isClosed[i] = c.IsClosed;
        }

        var kept = new List<CutPolyline>(count);
        for (int i = 0; i < count; i++)
        {
            var pi = paths[i];
            if (pi == null)
            {
                kept.Add(sourceContours[i]);
                continue;
            }

            var bi = bounds[i];
            bool enclosed = false;
            int sampleCount = Math.Min(16, pi.Count);

            for (int j = 0; j < count; j++)
            {
                if (i == j || !isClosed[j] || paths[j] == null)
                    continue;
                if (absAreas[j] <= absAreas[i] + 1.0)
                    continue;

                var bj = bounds[j];
                if (bj.left > bi.left + 50 || bj.right < bi.right - 50 ||
                    bj.top > bi.top + 50 || bj.bottom < bi.bottom - 50)
                    continue;

                var pj = paths[j]!;
                bool anyOutside = false;
                bool anyInside = false;
                for (int s = 0; s < sampleCount; s++)
                {
                    var pt = pi[(int)((long)s * pi.Count / sampleCount)];
                    var pip = Clipper.PointInPolygon(pt, pj);
                    if (pip == PointInPolygonResult.IsOutside)
                    {
                        anyOutside = true;
                        break;
                    }
                    if (pip == PointInPolygonResult.IsInside)
                        anyInside = true;
                }

                if (!anyOutside && anyInside)
                {
                    enclosed = true;
                    break;
                }
            }

            if (!enclosed)
                kept.Add(sourceContours[i]);
        }

        return kept.Count > 0 ? kept : sourceContours;
    }

    private static List<PointMm> Path64ToPointMmList(Path64 path)
    {
        var pts = new List<PointMm>(path.Count);
        foreach (var p64 in path)
            pts.Add(new PointMm(p64.X / ClipperScale, p64.Y / ClipperScale));
        return pts;
    }

    private static List<CutPolyline> ConvertCollectedPathsToCutPolylines(
        List<(Path64 Path, bool IsHole)> collectedPaths,
        bool includeInnerHoles,
        double alphaMax,
        double postOptTolMm,
        string contourNamePrefix)
    {
        var result = new List<CutPolyline>(collectedPaths.Count);
        int idx = 1;
        foreach (var (path, isHole) in collectedPaths)
        {
            if (path.Count < 3)
                continue;

            double areaMm2 = Clipper.Area(path) / (ClipperScale * ClipperScale);
            if (Math.Abs(areaMm2) < 0.35)
                continue;
            if (!includeInnerHoles && isHole)
                continue;

            var rawPts = Path64ToPointMmList(path);
            var fittedLoop = PotraceVectorizer.FitBezierToCleanPolygonMm(rawPts, isHole, alphaMax, postOptTolMm);
            var flatPts = fittedLoop.Segments.Count >= 2
                ? PotraceVectorizer.FlattenBezierLoopToPolyline(fittedLoop.Start, fittedLoop.Segments, flatnessMm: 0.015)
                : rawPts;
            if (flatPts.Count < 3)
                flatPts = rawPts;

            result.Add(new CutPolyline
            {
                Name = $"{contourNamePrefix}_{idx++}",
                LayerName = "CutContour",
                IsClosed = true,
                IsVisible = true,
                Points = flatPts,
                BezierStart = fittedLoop.Segments.Count >= 2 ? fittedLoop.Start : default,
                BezierSegments = fittedLoop.Segments.Count >= 2 ? fittedLoop.Segments : null
            });
        }

        return result;
    }

    private static List<PotraceVectorizer.VectorLoop> FilterPotraceLoops(
        List<PotraceVectorizer.VectorLoop> loops,
        bool keepLargestOuterOnly,
        bool includeInnerHoles,
        out double totalOuterAreaMm2)
    {
        var areas = new double[loops.Count];
        var flattened = new List<PointMm>[loops.Count];
        int outerCount = 0;
        int largestIdx = -1;
        double maxOuterArea = 0.0;
        totalOuterAreaMm2 = 0.0;

        for (int i = 0; i < loops.Count; i++)
        {
            var pts = PotraceVectorizer.FlattenBezierLoopToPolyline(loops[i].Start, loops[i].Segments, flatnessMm: 0.05);
            flattened[i] = pts;
            double a = ComputePolyAreaAbsMm2(pts);
            areas[i] = a;
            if (!loops[i].IsHole)
            {
                outerCount++;
                totalOuterAreaMm2 += a;
                if (a > maxOuterArea)
                {
                    maxOuterArea = a;
                    largestIdx = i;
                }
            }
        }

        if (outerCount <= 1 || largestIdx < 0)
            return loops;

        double dustThreshold = keepLargestOuterOnly
            ? maxOuterArea - 1e-6
            : Math.Min(3.5, Math.Max(0.35, maxOuterArea * 0.002));

        var survivingOuters = new List<int>(outerCount);
        var kept = new List<PotraceVectorizer.VectorLoop>(loops.Count);
        double keptOuterArea = 0.0;

        for (int i = 0; i < loops.Count; i++)
        {
            if (loops[i].IsHole)
                continue;
            bool keep = keepLargestOuterOnly ? i == largestIdx : areas[i] >= dustThreshold;
            if (keep)
            {
                survivingOuters.Add(i);
                kept.Add(loops[i]);
                keptOuterArea += areas[i];
            }
        }

        if (kept.Count == 0)
            return loops;

        if (includeInnerHoles)
        {
            for (int i = 0; i < loops.Count; i++)
            {
                if (!loops[i].IsHole || flattened[i].Count == 0)
                    continue;
                var testPt = flattened[i][0];
                foreach (int oi in survivingOuters)
                {
                    if (IsPointInPolygonMm(testPt, flattened[oi]))
                    {
                        kept.Add(loops[i]);
                        break;
                    }
                }
            }
        }

        totalOuterAreaMm2 = keptOuterArea;
        return kept;
    }

    private static List<(Path64 Path, bool IsHole)> KeepLargestOuterComponentInCollected(
        List<(Path64 Path, bool IsHole)> items,
        bool includeInnerHoles)
    {
        int largestIdx = -1;
        double maxArea = -1.0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].IsHole) continue;
            double a = Math.Abs(Clipper.Area(items[i].Path));
            if (a > maxArea) { maxArea = a; largestIdx = i; }
        }
        if (largestIdx < 0)
            return items;

        var res = new List<(Path64 Path, bool IsHole)> { items[largestIdx] };
        if (includeInnerHoles)
        {
            var outerPath = items[largestIdx].Path;
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsHole || items[i].Path.Count == 0) continue;
                if (Clipper.PointInPolygon(items[i].Path[0], outerPath) != PointInPolygonResult.IsOutside)
                    res.Add(items[i]);
            }
        }
        return res;
    }

    private static IReadOnlyList<CutPolyline> KeepSingleLargestCutPolyline(IReadOnlyList<CutPolyline> contours)
    {
        int bestIdx = 0;
        double bestArea = -1.0;
        for (int i = 0; i < contours.Count; i++)
        {
            double a = ComputePolyAreaAbsMm2(contours[i].Points);
            if (a > bestArea) { bestArea = a; bestIdx = i; }
        }
        return new[] { contours[bestIdx] };
    }

    private static double ComputePolyAreaAbsMm2(IReadOnlyList<PointMm> pts)
    {
        if (pts.Count < 3) return 0.0;
        double sum = 0.0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(0.5 * sum);
    }

    private static bool IsPointInPolygonMm(PointMm p, IReadOnlyList<PointMm> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if (((a.Y > p.Y) != (b.Y > p.Y)) &&
                (p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private static void DespeckleOpaqueMaskInPlace(bool[] mask, int pw, int ph)
    {
        var snap = (bool[])mask.Clone();
        for (int y = 1; y < ph - 1; y++)
        {
            int row = y * pw;
            for (int x = 1; x < pw - 1; x++)
            {
                int idx = row + x;
                int n4 = (snap[idx - pw] ? 1 : 0) +
                         (snap[idx + pw] ? 1 : 0) +
                         (snap[idx - 1] ? 1 : 0) +
                         (snap[idx + 1] ? 1 : 0);
                if (snap[idx] && n4 <= 1)
                    mask[idx] = false;
                else if (!snap[idx] && n4 == 4)
                    mask[idx] = true;
            }
        }
    }
}
