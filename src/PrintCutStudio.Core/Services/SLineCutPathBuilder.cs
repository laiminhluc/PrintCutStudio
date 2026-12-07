using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

public sealed record SLineBuildResult(
    List<CutPolyline> Paths,
    int SharpRectCount,
    int SharpSerpentineCount,
    int CurvedSLineCount,
    int CurvedWaveCount,
    int FallbackClosedCount);

/// <summary>
/// Generates true continuous S-Line cutting toolpaths for touching basic geometric shapes:
/// - Sharp Rectangles (CornerRadius <= 0.15 mm): continuous horizontal & vertical serpentine S-Lines
///   with configurable outer over-extension (default 1.5 mm) and 90° outer-margin turnarounds
///   (safely breaking around corner registration marks, paper borders, and internal T-junctions).
/// - Circles, Ellipses, and Rounded Rectangles / Capsules (when Spacing <= 0.15 mm): 2 out-of-phase
///   C1-smooth alternating horizontal S-waves per contiguous row (⌒◡⌒◡ forward + ◡⌒◡⌒ return)
///   with 0° tangent discontinuity at every contact point and 0.00 mm pen-up turnaround.
/// - Freeform / Triangle / Hexagon / isolated non-touching stickers: preserved untouched as standard closed loops.
/// </summary>
public static class SLineCutPathBuilder
{
    public const string LayerPhaseA = "SLineCutA";
    public const string LayerPhaseB = "SLineCutB";

    private enum ShapeCategory
    {
        FallbackClosed,
        SharpRect,
        CurvedBasic
    }

    private sealed class CurvedItem
    {
        public required NestedPlacement Placement { get; init; }
        public required CutPolyline Outer { get; init; }
        public required List<CutPolyline> InnerHoles { get; init; }
        public required double MinX { get; init; }
        public required double MaxX { get; init; }
        public required double MinY { get; init; }
        public required double MaxY { get; init; }
        public double MidY => 0.5 * (MinY + MaxY);
        public double Height => MaxY - MinY;
        public bool Consumed { get; set; }
    }

    /// <summary>
    /// Returns true when a design's outer cut contour is an S-Line-eligible basic shape
    /// (Sharp Rectangle, Rounded Rectangle / Capsule, Circle, or Ellipse), allowing AutoNestingEngine
    /// in <see cref="NestingMode.SLineContinuous"/> mode to pack tightly by exact cut-contour bounds.
    /// </summary>
    public static bool IsEligibleBasicShape(StickerDesign design, IReadOnlyList<CutPolyline> sourcePaths)
    {
        if (sourcePaths.Count == 0)
            return false;

        var (outer, _) = SplitOuterAndHoles(sourcePaths);
        return ClassifyPlacement(outer, design) != ShapeCategory.FallbackClosed;
    }

    public static SLineBuildResult Build(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, StickerDesign> designLookup,
        double spacingMm,
        double sharpExtendMm,
        Func<IReadOnlyList<NestedPlacement>, IReadOnlyList<NestedPlacement>, List<CutPolyline>> buildSharpSerpentineLines)
    {
        if (sheet.Placements.Count == 0)
            return new SLineBuildResult(new List<CutPolyline>(), 0, 0, 0, 0, 0);

        var sharpPlacements = new List<NestedPlacement>();
        var curvedItems = new List<CurvedItem>();
        var fallbackPaths = new List<CutPolyline>();
        var innerHolePaths = new List<CutPolyline>();
        int fallbackPlacementCount = 0;

        foreach (var pl in sheet.Placements)
        {
            if (pl.CutPathsMm.Count == 0)
                continue;

            designLookup.TryGetValue(pl.DesignId, out var design);
            var (outer, holes) = SplitOuterAndHoles(pl.CutPathsMm);
            var category = ClassifyPlacement(outer, design);

            switch (category)
            {
                case ShapeCategory.SharpRect:
                    sharpPlacements.Add(pl);
                    foreach (var h in holes)
                        innerHolePaths.Add(h.Clone());
                    break;

                case ShapeCategory.CurvedBasic when spacingMm <= 0.15:
                    var (minX, minY, maxX, maxY) = ComputeBounds(outer);
                    if (maxX - minX >= 1.0 && maxY - minY >= 1.0)
                    {
                        curvedItems.Add(new CurvedItem
                        {
                            Placement = pl,
                            Outer = outer,
                            InnerHoles = holes,
                            MinX = minX,
                            MaxX = maxX,
                            MinY = minY,
                            MaxY = maxY
                        });
                    }
                    else
                    {
                        fallbackPlacementCount++;
                        foreach (var p in pl.CutPathsMm)
                            fallbackPaths.Add(p.Clone());
                    }
                    break;

                default:
                    fallbackPlacementCount++;
                    foreach (var p in pl.CutPathsMm)
                        fallbackPaths.Add(p.Clone());
                    break;
            }
        }

        // Pre-build curved S-waves first so any inner holes belonging to consumed curved items are emitted BEFORE outer waves!
        var curvedWaves = new List<CutPolyline>();
        var unconsumedCurvedPaths = new List<CutPolyline>();
        int curvedSLineCount = 0;
        int curvedWaveCount = 0;

        if (curvedItems.Count > 0)
        {
            var (waves, consumedCount) = BuildCurvedHorizontalSWaves(curvedItems, innerHolePaths);
            curvedWaves.AddRange(waves);
            curvedSLineCount = consumedCount;
            curvedWaveCount = waves.Count;

            // Any curved item that sat alone (e.g., isolated next to a corner mark) stays safely as its original closed contour
            foreach (var item in curvedItems)
            {
                if (!item.Consumed)
                {
                    fallbackPlacementCount++;
                    foreach (var h in item.InnerHoles)
                        unconsumedCurvedPaths.Add(h.Clone());
                    unconsumedCurvedPaths.Add(item.Outer.Clone());
                }
            }
        }

        var outputPaths = new List<CutPolyline>();

        // 1. Emit ALL inner holes first (cut before outer perimeters/S-lines to keep decal stock stable)
        outputPaths.AddRange(innerHolePaths);

        // 2. Sharp rectangles -> continuous horizontal (Phase A) & vertical (Phase B) serpentine S-Lines + outer turnaround extensions
        int sharpSerpentineCount = 0;
        if (sharpPlacements.Count > 0)
        {
            var serpentineLines = buildSharpSerpentineLines(sharpPlacements, sheet.Placements);
            sharpSerpentineCount = serpentineLines.Count;
            outputPaths.AddRange(serpentineLines);
        }

        // 3. Curved basic shapes -> 2 C1-smooth alternating horizontal S-Line waves per row (⌒◡⌒◡ + ◡⌒◡⌒)
        outputPaths.AddRange(curvedWaves);
        outputPaths.AddRange(unconsumedCurvedPaths);

        // 4. Freeform / Triangle / Hexagon / non-touching fallback closed contours
        outputPaths.AddRange(fallbackPaths);

        return new SLineBuildResult(
            outputPaths,
            sharpPlacements.Count,
            sharpSerpentineCount,
            curvedSLineCount,
            curvedWaveCount,
            fallbackPlacementCount);
    }

    private static (List<CutPolyline> Waves, int ConsumedItems) BuildCurvedHorizontalSWaves(
        List<CurvedItem> items,
        List<CutPolyline> innerHolePaths)
    {
        const double rowMidYTol = 0.35;
        const double rowHeightTol = 0.45;
        const double contactGapTol = 0.25;

        // Group items into horizontal rows by MidY & matching Height
        var sortedByY = items.OrderBy(i => i.MidY).ThenBy(i => i.MinX).ToList();
        var rows = new List<List<CurvedItem>>();

        foreach (var item in sortedByY)
        {
            List<CurvedItem>? bestRow = null;
            foreach (var row in rows)
            {
                var anchor = row[0];
                if (Math.Abs(item.MidY - anchor.MidY) <= rowMidYTol &&
                    Math.Abs(item.Height - anchor.Height) <= rowHeightTol)
                {
                    bestRow = row;
                    break;
                }
            }

            if (bestRow != null)
                bestRow.Add(item);
            else
                rows.Add(new List<CurvedItem> { item });
        }

        var waves = new List<CutPolyline>();
        int consumedTotal = 0;
        int rowNumber = 0;

        foreach (var row in rows)
        {
            row.Sort((a, b) => a.MinX.CompareTo(b.MinX));

            // Split row into strictly touching contiguous runs (automatically breaks cleanly around corner marks!)
            var runs = new List<List<CurvedItem>>();
            var currentRun = new List<CurvedItem> { row[0] };
            for (int i = 1; i < row.Count; i++)
            {
                double gap = row[i].MinX - row[i - 1].MaxX;
                if (Math.Abs(gap) <= contactGapTol)
                {
                    currentRun.Add(row[i]);
                }
                else
                {
                    runs.Add(currentRun);
                    currentRun = new List<CurvedItem> { row[i] };
                }
            }
            runs.Add(currentRun);

            foreach (var run in runs)
            {
                if (run.Count < 2)
                    continue;

                // Split every item in the run into exact TopArc (L->R) & BotArc (L->R)
                var arcs = new List<(List<PointMm> Top, List<PointMm> Bot)>(run.Count);
                bool allSplitOk = true;
                foreach (var item in run)
                {
                    if (!TrySplitIntoTopBottomArcs(item.Outer, item.MinX, item.MaxX, item.MidY, out var top, out var bot))
                    {
                        allSplitOk = false;
                        break;
                    }
                    arcs.Add((top, bot));
                }

                if (!allSplitOk)
                    continue;

                rowNumber++;
                foreach (var item in run)
                {
                    item.Consumed = true;
                    consumedTotal++;
                    foreach (var h in item.InnerHoles)
                        innerHolePaths.Add(h.Clone());
                }

                // Wave A (Forward L -> R): Top_0 -> Bot_1 -> Top_2 -> Bot_3 ... (C1 smooth at every contact point!)
                var waveA = new List<PointMm>(run.Count * 40);
                for (int k = 0; k < run.Count; k++)
                {
                    var seg = (k % 2 == 0) ? arcs[k].Top : arcs[k].Bot;
                    AppendArcPoints(waveA, seg, reverse: false);
                }

                // Wave B (Return R -> L): complementary arcs from right end back to left start (0.00 mm pen-up from Wave A end!)
                var waveB = new List<PointMm>(run.Count * 40);
                for (int k = run.Count - 1; k >= 0; k--)
                {
                    var seg = (k % 2 == 0) ? arcs[k].Bot : arcs[k].Top;
                    AppendArcPoints(waveB, seg, reverse: true);
                }

                if (waveA.Count >= 2)
                {
                    waves.Add(new CutPolyline
                    {
                        Name = $"SLine_R{rowNumber}_A",
                        LayerName = LayerPhaseA,
                        IsClosed = false,
                        IsVisible = true,
                        Points = waveA
                    });
                }

                if (waveB.Count >= 2)
                {
                    waves.Add(new CutPolyline
                    {
                        Name = $"SLine_R{rowNumber}_B",
                        LayerName = LayerPhaseB,
                        IsClosed = false,
                        IsVisible = true,
                        Points = waveB
                    });
                }
            }
        }

        return (waves, consumedTotal);
    }

    private static void AppendArcPoints(List<PointMm> target, List<PointMm> arc, bool reverse)
    {
        if (arc.Count == 0)
            return;

        if (!reverse)
        {
            for (int i = 0; i < arc.Count; i++)
            {
                var pt = arc[i];
                if (target.Count == 0 || target[^1].DistanceTo(pt) > 0.03)
                    target.Add(pt);
            }
        }
        else
        {
            for (int i = arc.Count - 1; i >= 0; i--)
            {
                var pt = arc[i];
                if (target.Count == 0 || target[^1].DistanceTo(pt) > 0.03)
                    target.Add(pt);
            }
        }
    }

    /// <summary>
    /// Splits a closed convex symmetric basic contour (Circle, Ellipse, RoundedRect/Capsule) at exact Left (minX, midY)
    /// and Right (maxX, midY) contact points into two open Left->Right arcs: TopArc and BotArc.
    /// </summary>
    internal static bool TrySplitIntoTopBottomArcs(
        CutPolyline outer,
        double minX,
        double maxX,
        double midY,
        out List<PointMm> topArc,
        out List<PointMm> botArc)
    {
        topArc = new List<PointMm>();
        botArc = new List<PointMm>();

        var ring = ExtractCleanRing(outer);
        if (ring.Count < 4)
            return false;

        // Ensure exact contact vertices exist at Left (minX, midY) and Right (maxX, midY)
        int idxL = EnsureBoundaryContactVertex(ring, targetX: minX, targetY: midY, isLeft: true);
        if (idxL < 0)
            return false;

        int idxR = EnsureBoundaryContactVertex(ring, targetX: maxX, targetY: midY, isLeft: false);
        if (idxR < 0)
            return false;

        // Re-locate idxL in case inserting idxR shifted indices
        idxL = FindClosestVertex(ring, new PointMm(minX, midY));
        idxR = FindClosestVertex(ring, new PointMm(maxX, midY));
        if (idxL == idxR)
            return false;

        int n = ring.Count;
        var path1 = new List<PointMm>();
        for (int idx = idxL; ; idx = (idx + 1) % n)
        {
            path1.Add(ring[idx]);
            if (idx == idxR) break;
        }

        var path2 = new List<PointMm>();
        for (int idx = idxL; ; idx = (idx - 1 + n) % n)
        {
            path2.Add(ring[idx]);
            if (idx == idxR) break;
        }

        if (path1.Count < 2 || path2.Count < 2)
            return false;

        double avgY1 = path1.Average(p => p.Y);
        double avgY2 = path2.Average(p => p.Y);
        if (Math.Abs(avgY1 - avgY2) < 0.1)
            return false;

        if (avgY1 > avgY2)
        {
            topArc = path1;
            botArc = path2;
        }
        else
        {
            topArc = path2;
            botArc = path1;
        }

        return true;
    }

    private static List<PointMm> ExtractCleanRing(CutPolyline poly)
    {
        var ring = new List<PointMm>(poly.Points.Count);
        foreach (var pt in poly.Points)
        {
            if (ring.Count == 0 || ring[^1].DistanceTo(pt) > 1e-4)
                ring.Add(pt);
        }
        if (ring.Count >= 2 && ring[0].DistanceTo(ring[^1]) <= 1e-4)
            ring.RemoveAt(ring.Count - 1);
        return ring;
    }

    private static int EnsureBoundaryContactVertex(List<PointMm> ring, double targetX, double targetY, bool isLeft)
    {
        var target = new PointMm(targetX, targetY);
        int closestIdx = FindClosestVertex(ring, target);
        if (ring[closestIdx].DistanceTo(target) <= 0.06)
            return closestIdx;

        // Check if a segment crosses y = targetY right along the targetX edge (e.g., flat vertical side of a RoundedRect or coarse arc)
        int n = ring.Count;
        int bestSeg = -1;
        double bestXErr = double.MaxValue;
        PointMm bestInsert = target;

        for (int i = 0; i < n; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % n];

            bool spansY = (a.Y <= targetY && b.Y >= targetY) || (a.Y >= targetY && b.Y <= targetY);
            if (!spansY || Math.Abs(b.Y - a.Y) < 1e-6)
                continue;

            double t = (targetY - a.Y) / (b.Y - a.Y);
            double xAtY = a.X + t * (b.X - a.X);
            double xErr = Math.Abs(xAtY - targetX);
            bool correctSide = isLeft ? xAtY <= targetX + 0.35 : xAtY >= targetX - 0.35;

            if (correctSide && xErr < bestXErr)
            {
                bestXErr = xErr;
                bestSeg = i;
                bestInsert = new PointMm(xAtY, targetY);
            }
        }

        if (bestSeg >= 0 && bestXErr <= 0.35)
        {
            ring.Insert(bestSeg + 1, bestInsert);
            return bestSeg + 1;
        }

        return ring[closestIdx].DistanceTo(target) <= 0.6 ? closestIdx : -1;
    }

    private static int FindClosestVertex(List<PointMm> ring, PointMm target)
    {
        int best = 0;
        double bestSq = double.MaxValue;
        for (int i = 0; i < ring.Count; i++)
        {
            double dx = ring[i].X - target.X;
            double dy = ring[i].Y - target.Y;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestSq)
            {
                bestSq = dSq;
                best = i;
            }
        }
        return best;
    }

    private static ShapeCategory ClassifyPlacement(CutPolyline outer, StickerDesign? design)
    {
        if (!outer.IsClosed || outer.Points.Count < 3)
            return ShapeCategory.FallbackClosed;

        if (design != null)
        {
            // Explicit user override to Freeform / Triangle / Hexagon always keeps standard closed loops
            if (design.ShapeMode is ContourShapeMode.Freeform or ContourShapeMode.Triangle or ContourShapeMode.Hexagon)
                return ShapeCategory.FallbackClosed;

            if (design.ShapeMode is ContourShapeMode.Circle or ContourShapeMode.Ellipse)
                return ShapeCategory.CurvedBasic;

            if (design.ShapeMode == ContourShapeMode.Rectangle)
                return design.CornerRadiusMm > 0.15 ? ShapeCategory.CurvedBasic : ShapeCategory.SharpRect;

            // AutoDetect mode: check AutoContourEngine's detected primitive first
            var detected = design.DetectedShape;
            if (detected is ContourShapeMode.Circle or ContourShapeMode.Ellipse)
                return ShapeCategory.CurvedBasic;

            if (detected == ContourShapeMode.Rectangle)
                return design.DetectedCornerRadiusMm > 0.15 ? ShapeCategory.CurvedBasic : ShapeCategory.SharpRect;

            if (detected is ContourShapeMode.Triangle or ContourShapeMode.Hexagon)
                return ShapeCategory.FallbackClosed;
        }

        // Pure geometric fallback (e.g., embedded vector PDF/SVG CutContour or fallback rectangle that bypassed AutoContourEngine)
        if (IsAxisAlignedSharpRectangle(outer))
            return ShapeCategory.SharpRect;

        if (IsAxisSymmetricCurvedBasicPolygon(outer))
            return ShapeCategory.CurvedBasic;

        return ShapeCategory.FallbackClosed;
    }

    private static bool IsAxisAlignedSharpRectangle(CutPolyline poly)
    {
        var pts = poly.Points;
        int n = pts.Count;
        if (n >= 2 && pts[0].DistanceTo(pts[^1]) < 1e-3)
            n--;
        if (n < 4 || n > 12)
            return false;

        var (minX, minY, maxX, maxY) = ComputeBounds(poly);
        double w = maxX - minX;
        double h = maxY - minY;
        if (w < 1.0 || h < 1.0)
            return false;

        const double tol = 0.08;
        bool hasBL = false, hasBR = false, hasTR = false, hasTL = false;

        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            bool isH = Math.Abs(a.Y - b.Y) <= tol && (Math.Abs(a.Y - minY) <= tol || Math.Abs(a.Y - maxY) <= tol);
            bool isV = Math.Abs(a.X - b.X) <= tol && (Math.Abs(a.X - minX) <= tol || Math.Abs(a.X - maxX) <= tol);
            if (!isH && !isV)
                return false;

            if (Math.Abs(a.X - minX) <= tol && Math.Abs(a.Y - minY) <= tol) hasBL = true;
            if (Math.Abs(a.X - maxX) <= tol && Math.Abs(a.Y - minY) <= tol) hasBR = true;
            if (Math.Abs(a.X - maxX) <= tol && Math.Abs(a.Y - maxY) <= tol) hasTR = true;
            if (Math.Abs(a.X - minX) <= tol && Math.Abs(a.Y - maxY) <= tol) hasTL = true;
        }

        return hasBL && hasBR && hasTR && hasTL;
    }

    /// <summary>
    /// Exact SDF-based recognition for vector PDF/SVG Circles, Ellipses, Capsules, and Rounded Rectangles
    /// that did not run through raster AutoContourEngine. Checks both vertices and segment midpoints so
    /// hexagons, octagons, stars, badges, and freeform shapes are strictly rejected.
    /// </summary>
    private static bool IsAxisSymmetricCurvedBasicPolygon(CutPolyline poly)
    {
        var ring = ExtractCleanRing(poly);
        if (ring.Count < 12)
            return false;

        var (minX, minY, maxX, maxY) = ComputeBounds(poly);
        double w = maxX - minX;
        double h = maxY - minY;
        if (w < 1.0 || h < 1.0)
            return false;

        double cx = 0.5 * (minX + maxX);
        double cy = 0.5 * (minY + maxY);
        double a = 0.5 * w;
        double b = 0.5 * h;
        double minHalf = Math.Min(a, b);
        double tol = Math.Max(0.22, 0.018 * Math.Min(w, h));
        double area = ComputeUnsignedArea(ring);

        // 1. Axis-aligned Circle / Ellipse check
        double ellipseArea = Math.PI * a * b;
        if (Math.Abs(area - ellipseArea) <= 0.045 * ellipseArea)
        {
            bool fitsEllipse = true;
            int n = ring.Count;
            for (int i = 0; i < n; i++)
            {
                var p = ring[i];
                var q = ring[(i + 1) % n];
                if (!PointFitsEllipse(p, cx, cy, a, b, minHalf, tol) ||
                    !PointFitsEllipse(new PointMm(0.5 * (p.X + q.X), 0.5 * (p.Y + q.Y)), cx, cy, a, b, minHalf, tol))
                {
                    fitsEllipse = false;
                    break;
                }
            }
            if (fitsEllipse)
                return true;
        }

        // 2. Axis-aligned Rounded-Rectangle / Capsule check (r > 0.15 mm)
        double boxArea = w * h;
        double fill = area / boxArea;
        if (fill < 0.76 || fill > 0.9998)
            return false;

        double r = Math.Sqrt(Math.Max(0.0, (boxArea - area) / (4.0 - Math.PI)));
        r = Math.Min(r, minHalf);
        if (r <= 0.15)
            return false;

        int count = ring.Count;
        for (int i = 0; i < count; i++)
        {
            var p = ring[i];
            var q = ring[(i + 1) % count];
            if (Math.Abs(RoundedBoxSdf(p.X - cx, p.Y - cy, a, b, r)) > tol ||
                Math.Abs(RoundedBoxSdf(0.5 * (p.X + q.X) - cx, 0.5 * (p.Y + q.Y) - cy, a, b, r)) > tol)
            {
                return false;
            }
        }

        return true;
    }

    private static bool PointFitsEllipse(PointMm pt, double cx, double cy, double a, double b, double minHalf, double tol)
    {
        double nx = (pt.X - cx) / a;
        double ny = (pt.Y - cy) / b;
        double rn = Math.Sqrt(nx * nx + ny * ny);
        return Math.Abs(rn - 1.0) * minHalf <= tol;
    }

    private static double RoundedBoxSdf(double dx, double dy, double halfW, double halfH, double r)
    {
        double qx = Math.Abs(dx) - (halfW - r);
        double qy = Math.Abs(dy) - (halfH - r);
        double ox = Math.Max(qx, 0.0);
        double oy = Math.Max(qy, 0.0);
        double outside = Math.Sqrt(ox * ox + oy * oy);
        double inside = Math.Min(Math.Max(qx, qy), 0.0);
        return outside + inside - r;
    }

    private static double ComputeUnsignedArea(List<PointMm> ring)
    {
        double sum = 0.0;
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % n];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return 0.5 * Math.Abs(sum);
    }

    private static (CutPolyline Outer, List<CutPolyline> Holes) SplitOuterAndHoles(IReadOnlyList<CutPolyline> paths)
    {
        if (paths.Count == 1)
            return (paths[0], new List<CutPolyline>(0));

        int outerIdx = 0;
        double maxArea = -1.0;
        for (int i = 0; i < paths.Count; i++)
        {
            var (minX, minY, maxX, maxY) = ComputeBounds(paths[i]);
            double area = (maxX - minX) * (maxY - minY);
            if (area > maxArea)
            {
                maxArea = area;
                outerIdx = i;
            }
        }

        var holes = new List<CutPolyline>(paths.Count - 1);
        for (int i = 0; i < paths.Count; i++)
        {
            if (i != outerIdx)
                holes.Add(paths[i]);
        }

        return (paths[outerIdx], holes);
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) ComputeBounds(CutPolyline poly)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var pt in poly.Points)
        {
            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.Y > maxY) maxY = pt.Y;
        }
        return (minX, minY, maxX, maxY);
    }
}
