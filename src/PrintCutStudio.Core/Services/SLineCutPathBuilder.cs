using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

public sealed record SLineBuildResult(
    List<CutPolyline> Paths,
    int SharpRectCount,
    int SharpSerpentineCount,
    int CurvedSLineCount,
    int CurvedLoopCount,
    int FallbackClosedCount);

/// <summary>
/// Orthogonal S-Line continuous cut-toolpath post-processor (operates on existing NestedSheet placements with 0.00 mm shift):
/// - Sharp Squares &amp; Rectangles (CornerRadius &lt;= 0.15 mm): 2 unbroken continuous horizontal &amp; vertical serpentine S-Lines
///   with configurable outer over-extension (default 1.5 mm) and 90° outer-margin turnarounds.
/// - Basic Geometric Shapes (Circle, Ellipse, Rounded-Rect / Capsule, Hexagon, Triangle):
///   * Auto-selects optimal chain axis (Horizontal rows vs Vertical columns) to support both aligned grids and honeycomb staggered layouts.
///   * Connects touching (0 mm) AND spaced (&lt;= 8.0 mm) shapes using C1-smooth Cubic Bézier curved loop-bridges inside the waste matrix
///     (never 90° corners, 3-layer collision-checked against all sticker polygons, registration marks, and paper edges).
///   * Merges forward + return waves into 1 single closed continuous infinity loop (∞∞∞) per row/column cutting 100% of every shape's perimeter.
/// - Freeform irregular contours &amp; isolated items (&gt; 8.0 mm away): preserved untouched as standard closed loops.
/// </summary>
public static class SLineCutPathBuilder
{
    public const string LayerPhaseA = "SLineCutA";
    public const string LayerPhaseB = "SLineCutB";
    public const double DefaultMaxBridgeGapMm = 8.0;

    private enum ShapeCategory
    {
        FallbackClosed,
        SharpRect,
        LoopBridgeBasic
    }

    private sealed class BasicLoopItem
    {
        public required NestedPlacement Placement { get; init; }
        public required CutPolyline Outer { get; init; }
        public required List<PointMm> Ring { get; init; }
        public required List<CutPolyline> InnerHoles { get; init; }
        public required double MinX { get; init; }
        public required double MaxX { get; init; }
        public required double MinY { get; init; }
        public required double MaxY { get; init; }
        public bool Consumed { get; set; }

        public double MinU(bool vertical) => vertical ? MinY : MinX;
        public double MaxU(bool vertical) => vertical ? MaxY : MaxX;
        public double MidU(bool vertical) => 0.5 * (MinU(vertical) + MaxU(vertical));
        public double SizeU(bool vertical) => MaxU(vertical) - MinU(vertical);

        public double MinV(bool vertical) => vertical ? MinX : MinY;
        public double MaxV(bool vertical) => vertical ? MaxX : MaxY;
        public double MidV(bool vertical) => 0.5 * (MinV(vertical) + MaxV(vertical));
        public double SizeV(bool vertical) => MaxV(vertical) - MinV(vertical);
    }

    private sealed class SheetObstaclePolygon
    {
        public required List<PointMm> Ring { get; init; }
        public required double MinX { get; init; }
        public required double MinY { get; init; }
        public required double MaxX { get; init; }
        public required double MaxY { get; init; }
    }

    public static SLineBuildResult Build(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, StickerDesign> designLookup,
        double sharpExtendMm,
        Func<IReadOnlyList<NestedPlacement>, IReadOnlyList<NestedPlacement>, List<CutPolyline>> buildSharpSerpentineLines,
        Func<PointMm, bool>? isWasteBridgePointSafe = null,
        double maxBridgeGapMm = DefaultMaxBridgeGapMm)
    {
        if (sheet.Placements.Count == 0)
            return new SLineBuildResult(new List<CutPolyline>(), 0, 0, 0, 0, 0);

        var sharpPlacements = new List<NestedPlacement>();
        var basicItems = new List<BasicLoopItem>();
        var fallbackPaths = new List<CutPolyline>();
        var innerHolePaths = new List<CutPolyline>();
        var allObstacles = new List<SheetObstaclePolygon>(sheet.Placements.Count);
        int fallbackPlacementCount = 0;

        foreach (var pl in sheet.Placements)
        {
            if (pl.CutPathsMm.Count == 0)
                continue;

            var (outer, holes) = SplitOuterAndHoles(pl.CutPathsMm);
            var cleanRing = ExtractCleanRing(outer);
            var (oMinX, oMinY, oMaxX, oMaxY) = ComputeBounds(outer);
            if (cleanRing.Count >= 3 && oMaxX > oMinX && oMaxY > oMinY)
            {
                allObstacles.Add(new SheetObstaclePolygon
                {
                    Ring = cleanRing,
                    MinX = oMinX,
                    MinY = oMinY,
                    MaxX = oMaxX,
                    MaxY = oMaxY
                });
            }

            designLookup.TryGetValue(pl.DesignId, out var design);
            var category = ClassifyPlacement(outer, cleanRing, design);

            switch (category)
            {
                case ShapeCategory.SharpRect:
                    sharpPlacements.Add(pl);
                    foreach (var h in holes)
                        innerHolePaths.Add(h.Clone());
                    break;

                case ShapeCategory.LoopBridgeBasic when oMaxX - oMinX >= 1.0 && oMaxY - oMinY >= 1.0 && cleanRing.Count >= 3:
                    basicItems.Add(new BasicLoopItem
                    {
                        Placement = pl,
                        Outer = outer,
                        Ring = cleanRing,
                        InnerHoles = holes,
                        MinX = oMinX,
                        MaxX = oMaxX,
                        MinY = oMinY,
                        MaxY = oMaxY
                    });
                    break;

                default:
                    fallbackPlacementCount++;
                    foreach (var p in pl.CutPathsMm)
                        fallbackPaths.Add(p.Clone());
                    break;
            }
        }

        double paperMinX = -sheet.Paper.MarginLeftMm + 0.2;
        double paperMaxX = sheet.Paper.WidthMm - sheet.Paper.MarginLeftMm - 0.2;
        double paperMinY = -sheet.Paper.MarginBottomMm + 0.2;
        double paperMaxY = sheet.Paper.HeightMm - sheet.Paper.MarginBottomMm - 0.2;

        double obsMinX = double.MaxValue, obsMinY = double.MaxValue;
        double obsMaxX = double.MinValue, obsMaxY = double.MinValue;
        double sumObsW = 0.0;
        for (int i = 0; i < allObstacles.Count; i++)
        {
            var obs = allObstacles[i];
            if (obs.MinX < obsMinX) obsMinX = obs.MinX;
            if (obs.MinY < obsMinY) obsMinY = obs.MinY;
            if (obs.MaxX > obsMaxX) obsMaxX = obs.MaxX;
            if (obs.MaxY > obsMaxY) obsMaxY = obs.MaxY;
            sumObsW += obs.MaxX - obs.MinX;
        }

        double cellSize = allObstacles.Count > 0 ? Math.Clamp(sumObsW / allObstacles.Count, 10.0, 40.0) : 20.0;
        int gridCols = allObstacles.Count > 0 ? Math.Clamp((int)Math.Ceiling((obsMaxX - obsMinX) / cellSize) + 1, 1, 64) : 1;
        int gridRows = allObstacles.Count > 0 ? Math.Clamp((int)Math.Ceiling((obsMaxY - obsMinY) / cellSize) + 1, 1, 64) : 1;
        var obstacleGrid = new List<SheetObstaclePolygon>?[gridCols * gridRows];
        for (int i = 0; i < allObstacles.Count; i++)
        {
            var obs = allObstacles[i];
            int cx0 = Math.Clamp((int)Math.Floor((obs.MinX - obsMinX) / cellSize), 0, gridCols - 1);
            int cx1 = Math.Clamp((int)Math.Floor((obs.MaxX - obsMinX) / cellSize), cx0, gridCols - 1);
            int cy0 = Math.Clamp((int)Math.Floor((obs.MinY - obsMinY) / cellSize), 0, gridRows - 1);
            int cy1 = Math.Clamp((int)Math.Floor((obs.MaxY - obsMinY) / cellSize), cy0, gridRows - 1);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int rowBase = cy * gridCols;
                for (int cx = cx0; cx <= cx1; cx++)
                    (obstacleGrid[rowBase + cx] ??= new List<SheetObstaclePolygon>(4)).Add(obs);
            }
        }

        bool IsBridgePointSafe(PointMm pt)
        {
            if (pt.X < paperMinX || pt.X > paperMaxX || pt.Y < paperMinY || pt.Y > paperMaxY)
                return false;
            if (isWasteBridgePointSafe != null && !isWasteBridgePointSafe(pt))
                return false;

            if (allObstacles.Count == 0 || pt.X <= obsMinX || pt.X >= obsMaxX || pt.Y <= obsMinY || pt.Y >= obsMaxY)
                return true;

            int gx = (int)Math.Floor((pt.X - obsMinX) / cellSize);
            int gy = (int)Math.Floor((pt.Y - obsMinY) / cellSize);
            if ((uint)gx >= (uint)gridCols || (uint)gy >= (uint)gridRows)
                return true;

            var cell = obstacleGrid[gy * gridCols + gx];
            if (cell == null)
                return true;

            const double eps = 0.04;
            for (int i = 0; i < cell.Count; i++)
            {
                var obs = cell[i];
                if (pt.X <= obs.MinX + eps || pt.X >= obs.MaxX - eps ||
                    pt.Y <= obs.MinY + eps || pt.Y >= obs.MaxY - eps)
                {
                    continue;
                }

                if (IsPointStrictlyInsidePolygon(pt, obs.Ring, eps))
                    return false;
            }
            return true;
        }

        var curvedLoops = new List<CutPolyline>();
        var unconsumedBasicPaths = new List<CutPolyline>();
        int curvedSLineCount = 0;
        int curvedLoopCount = 0;

        if (basicItems.Count > 0)
        {
            var (loops, consumedCount) = BuildAdaptiveInfinityLoops(
                basicItems,
                innerHolePaths,
                IsBridgePointSafe,
                Math.Max(0.1, maxBridgeGapMm));

            curvedLoops.AddRange(loops);
            curvedSLineCount = consumedCount;
            curvedLoopCount = loops.Count;

            foreach (var item in basicItems)
            {
                if (!item.Consumed)
                {
                    fallbackPlacementCount++;
                    foreach (var h in item.InnerHoles)
                        unconsumedBasicPaths.Add(h.Clone());
                    unconsumedBasicPaths.Add(item.Outer.Clone());
                }
            }
        }

        var outputPaths = new List<CutPolyline>();

        // 1. Always cut inner holes first while decal stock is fully anchored
        outputPaths.AddRange(innerHolePaths);

        // 2. Sharp squares & rectangles -> existing continuous horizontal & vertical serpentine S-Lines (untouched!)
        int sharpSerpentineCount = 0;
        if (sharpPlacements.Count > 0)
        {
            var serpentineLines = buildSharpSerpentineLines(sharpPlacements, sheet.Placements);
            sharpSerpentineCount = serpentineLines.Count;
            outputPaths.AddRange(serpentineLines);
        }

        // 3. Basic geometric shapes -> closed C1-smooth continuous infinity loops (∞∞∞) with curved waste-gap bridges
        outputPaths.AddRange(curvedLoops);
        outputPaths.AddRange(unconsumedBasicPaths);

        // 4. Freeform & isolated fallback closed loops
        outputPaths.AddRange(fallbackPaths);

        return new SLineBuildResult(
            outputPaths,
            sharpPlacements.Count,
            sharpSerpentineCount,
            curvedSLineCount,
            curvedLoopCount,
            fallbackPlacementCount);
    }

    // ==================== ADAPTIVE AXIS & INFINITY-LOOP (∞∞∞) BUILDER ====================

    private sealed record ChainPlanCandidate(
        bool VerticalAxis,
        List<CutPolyline> Loops,
        HashSet<BasicLoopItem> ConsumedSet,
        double TotalBridgeGapMm);

    private static (List<CutPolyline> Loops, int ConsumedCount) BuildAdaptiveInfinityLoops(
        List<BasicLoopItem> items,
        List<CutPolyline> innerHolePaths,
        Func<PointMm, bool> isBridgePointSafe,
        double maxBridgeGapMm)
    {
        if (items.Count < 2)
            return (new List<CutPolyline>(), 0);

        // Evaluate Horizontal chains (0°, preferred for Rotate90CW Y-carriage) vs Vertical chains (90°, needed when TrueShapeSaving picks vertical honeycomb!)
        var horizPlan = TryPlanAxisInfinityLoops(items, verticalAxis: false, isBridgePointSafe, maxBridgeGapMm);
        var vertPlan = TryPlanAxisInfinityLoops(items, verticalAxis: true, isBridgePointSafe, maxBridgeGapMm);

        ChainPlanCandidate winner;
        if (vertPlan.ConsumedSet.Count > horizPlan.ConsumedSet.Count)
        {
            winner = vertPlan;
        }
        else if (horizPlan.ConsumedSet.Count > vertPlan.ConsumedSet.Count)
        {
            winner = horizPlan;
        }
        else
        {
            // Tie-break: prefer markedly shorter bridge gaps; if similar, prefer Horizontal (Canvas X = cutter Y carriage)
            winner = vertPlan.TotalBridgeGapMm + 1.0 < horizPlan.TotalBridgeGapMm ? vertPlan : horizPlan;
        }

        foreach (var item in winner.ConsumedSet)
        {
            item.Consumed = true;
            foreach (var h in item.InnerHoles)
                innerHolePaths.Add(h.Clone());
        }

        return (winner.Loops, winner.ConsumedSet.Count);
    }

    private static ChainPlanCandidate TryPlanAxisInfinityLoops(
        List<BasicLoopItem> items,
        bool verticalAxis,
        Func<PointMm, bool> isBridgePointSafe,
        double maxBridgeGapMm)
    {
        // Group items into lanes by MidV & compatible SizeV (handles aligned rows, staggered honeycomb rows/cols, and interlocked ▲▼▲▼ triangles!)
        var sorted = items
            .OrderBy(i => i.MidV(verticalAxis))
            .ThenBy(i => i.MidU(verticalAxis))
            .ToList();

        var lanes = new List<List<BasicLoopItem>>();
        foreach (var item in sorted)
        {
            List<BasicLoopItem>? bestLane = null;
            double bestDeltaV = double.MaxValue;

            foreach (var lane in lanes)
            {
                var anchor = lane[0];
                double laneTol = Math.Max(0.45, 0.16 * Math.Min(item.SizeV(verticalAxis), anchor.SizeV(verticalAxis)));
                double sizeTol = Math.Max(0.60, 0.25 * Math.Max(item.SizeV(verticalAxis), anchor.SizeV(verticalAxis)));
                double dV = Math.Abs(item.MidV(verticalAxis) - anchor.MidV(verticalAxis));

                if (dV <= laneTol && Math.Abs(item.SizeV(verticalAxis) - anchor.SizeV(verticalAxis)) <= sizeTol && dV < bestDeltaV)
                {
                    bestDeltaV = dV;
                    bestLane = lane;
                }
            }

            if (bestLane != null)
                bestLane.Add(item);
            else
                lanes.Add(new List<BasicLoopItem> { item });
        }

        var loops = new List<CutPolyline>();
        var consumed = new HashSet<BasicLoopItem>();
        double totalGapSum = 0.0;
        int loopIndex = 0;

        foreach (var lane in lanes)
        {
            if (lane.Count < 2)
                continue;

            lane.Sort((a, b) => a.MidU(verticalAxis).CompareTo(b.MidU(verticalAxis)));

            // Greedily build contiguous bridgeable sub-runs where every adjacent pair has gap <= maxBridgeGapMm AND a valid collision-free bridge!
            int start = 0;
            while (start + 1 < lane.Count)
            {
                int end = start;
                var pairLinks = new List<PairBridgeLink>();

                while (end + 1 < lane.Count)
                {
                    var a = lane[end];
                    var b = lane[end + 1];
                    if (!TryPreparePairLink(a, b, verticalAxis, maxBridgeGapMm, out var link))
                        break;

                    pairLinks.Add(link);
                    end++;
                }

                int count = end - start + 1;
                if (count >= 2)
                {
                    var runSlice = lane.GetRange(start, count);
                    if (TryAssembleClosedInfinityLoop(
                            runSlice,
                            pairLinks,
                            verticalAxis,
                            isBridgePointSafe,
                            loopNumber: loopIndex + 1,
                            out var infinityLoop,
                            out double runGapSum))
                    {
                        loopIndex++;
                        loops.Add(infinityLoop);
                        totalGapSum += runGapSum;
                        foreach (var it in runSlice)
                            consumed.Add(it);

                        start = end + 1;
                        continue;
                    }
                }

                // If assembling the full run failed (e.g. one middle bridge hit a mark), advance by 1 and retry remaining items
                start++;
            }
        }

        return new ChainPlanCandidate(verticalAxis, loops, consumed, totalGapSum);
    }

    private sealed record PairBridgeLink(
        PointMm AnchorA,
        PointMm AnchorB,
        double GapMm);

    private static bool TryPreparePairLink(
        BasicLoopItem a,
        BasicLoopItem b,
        bool verticalAxis,
        double maxBridgeGapMm,
        out PairBridgeLink link)
    {
        link = default!;

        // Must progress strictly forward along U without overlapping interiors
        if (b.MidU(verticalAxis) <= a.MidU(verticalAxis) + 0.2)
            return false;

        // Fast bounding-box gap reject
        double bboxGapU = b.MinU(verticalAxis) - a.MaxU(verticalAxis);
        if (bboxGapU > maxBridgeGapMm + 0.15)
            return false;

        double polyDist = FindFacingBoundaryAnchors(a.Ring, b.Ring, verticalAxis, out var anchorA, out var anchorB);
        if (polyDist > maxBridgeGapMm + 0.05)
            return false;

        // Ensure anchorB is not behind anchorA along the chain direction
        double uA = verticalAxis ? anchorA.Y : anchorA.X;
        double uB = verticalAxis ? anchorB.Y : anchorB.X;
        if (uB < uA - 0.15)
            return false;

        link = new PairBridgeLink(anchorA, anchorB, polyDist);
        return true;
    }

    private static bool TryAssembleClosedInfinityLoop(
        List<BasicLoopItem> run,
        List<PairBridgeLink> links,
        bool verticalAxis,
        Func<PointMm, bool> isBridgePointSafe,
        int loopNumber,
        out CutPolyline loopPoly,
        out double gapSum)
    {
        loopPoly = default!;
        gapSum = 0.0;
        int m = run.Count;

        // Split items 0 .. m-2 into (PlusArc, MinusArc) from leftAnchor[k] -> rightAnchor[k]
        var splitArcs = new (List<PointMm> Plus, List<PointMm> Minus)[m - 1];
        PointMm firstOuterPole = FindOuterStartPole(run[0], links[0].AnchorA, verticalAxis);

        for (int k = 0; k < m - 1; k++)
        {
            PointMm leftAnchor = k == 0 ? firstOuterPole : links[k - 1].AnchorB;
            PointMm rightAnchor = links[k].AnchorA;

            if (!TrySplitRingBetweenAnchors(run[k].Ring, leftAnchor, rightAnchor, verticalAxis, out var plusArc, out var minusArc))
                return false;

            splitArcs[k] = (plusArc, minusArc);
        }

        // Last item (m - 1) sweeps 100% of its closed 360° perimeter starting & ending at leftAnchor[m - 1]
        PointMm lastAnchor = links[m - 2].AnchorB;
        bool lastEntersOnPlus = ((m - 1) % 2) == 0;
        if (!TryBuildFull360TurnaroundArc(run[m - 1].Ring, lastAnchor, verticalAxis, enterTowardPlusV: lastEntersOnPlus, out var turnaround360))
            return false;

        var pts = new List<PointMm>(m * 72);

        // 1. Forward Wave (0 -> m - 2) + smooth curved forward bridges
        for (int k = 0; k < m - 1; k++)
        {
            var arc = (k % 2 == 0) ? splitArcs[k].Plus : splitArcs[k].Minus;
            AppendPointsDedup(pts, arc, reverse: false);

            var nextArcStart = (k + 1 == m - 1)
                ? turnaround360
                : (((k + 1) % 2 == 0) ? splitArcs[k + 1].Plus : splitArcs[k + 1].Minus);

            PointMm p0 = arc[^1];
            PointMm tOut = EstimateExitTangent(arc, reverse: false);
            PointMm p3 = nextArcStart[0];
            PointMm tIn = EstimateEntryTangent(nextArcStart, reverse: false);
            double refSizeV = Math.Min(run[k].SizeV(verticalAxis), run[k + 1].SizeV(verticalAxis));

            if (!TryBuildSafeCurvedBridge(p0, tOut, p3, tIn, refSizeV, isBridgePointSafe, out var bridgeFwd))
                return false;

            AppendPointsDedup(pts, bridgeFwd, reverse: false);
            gapSum += links[k].GapMm;
        }

        // 2. Full 360° sweep around the last sticker (0 pen-ups at row turnaround!)
        AppendPointsDedup(pts, turnaround360, reverse: false);

        // 3. Return Wave (m - 2 down to 0) + smooth curved return bridges closing seamlessly at firstOuterPole!
        List<PointMm> prevReturnArc = turnaround360;
        bool prevWasReversed = false;

        for (int k = m - 2; k >= 0; k--)
        {
            var compArc = (k % 2 == 0) ? splitArcs[k].Minus : splitArcs[k].Plus;

            PointMm p0 = prevWasReversed ? prevReturnArc[0] : prevReturnArc[^1];
            PointMm tOut = EstimateExitTangent(prevReturnArc, reverse: prevWasReversed);
            PointMm p3 = compArc[^1];
            PointMm tIn = EstimateEntryTangent(compArc, reverse: true);
            double refSizeV = Math.Min(run[k].SizeV(verticalAxis), run[k + 1].SizeV(verticalAxis));

            if (!TryBuildSafeCurvedBridge(p0, tOut, p3, tIn, refSizeV, isBridgePointSafe, out var bridgeRet))
                return false;

            AppendPointsDedup(pts, bridgeRet, reverse: false);
            AppendPointsDedup(pts, compArc, reverse: true);

            prevReturnArc = compArc;
            prevWasReversed = true;
        }

        if (pts.Count >= 3 && pts[0].DistanceTo(pts[^1]) <= 0.04)
            pts.RemoveAt(pts.Count - 1);

        if (pts.Count < 4)
            return false;

        string axisTag = verticalAxis ? "C" : "R";
        loopPoly = new CutPolyline
        {
            Name = $"SLine_{axisTag}{loopNumber}",
            LayerName = LayerPhaseA,
            IsClosed = true,
            IsVisible = true,
            Points = pts
        };
        return true;
    }

    // ==================== CURVED CUBIC BÉZIER LOOP-BRIDGE ("BẮC CẦU VÒNG") ====================

    private static bool TryBuildSafeCurvedBridge(
        PointMm p0,
        PointMm tOutRaw,
        PointMm p3,
        PointMm tInRaw,
        double refSizeV,
        Func<PointMm, bool> isBridgePointSafe,
        out List<PointMm> bridgePoints)
    {
        bridgePoints = new List<PointMm>();
        double d = p0.DistanceTo(p3);
        if (d <= 0.08)
            return true; // Direct touching contact (0.00 mm)

        var u = NormalizeOrFallback(new PointMm(p3.X - p0.X, p3.Y - p0.Y), new PointMm(1, 0));
        var tOut = ClampForwardTangent(NormalizeOrFallback(tOutRaw, u), u);
        var tIn = ClampForwardTangent(NormalizeOrFallback(tInRaw, u), u);

        double maxHandle = Math.Max(0.8, 0.35 * refSizeV);
        double[] candidateHandles =
        {
            Math.Clamp(0.95 * d, 1.05, maxHandle),
            Math.Clamp(0.58 * d, 0.65, maxHandle * 0.7),
            Math.Clamp(0.35 * d, 0.40, maxHandle * 0.45)
        };

        int steps = Math.Clamp((int)Math.Ceiling(d / 0.35), 10, 32);

        foreach (double handleLen in candidateHandles)
        {
            var c0 = new PointMm(p0.X + handleLen * tOut.X, p0.Y + handleLen * tOut.Y);
            var c1 = new PointMm(p3.X - handleLen * tIn.X, p3.Y - handleLen * tIn.Y);

            var samples = new List<PointMm>(steps - 1);
            bool safe = true;

            for (int s = 1; s < steps; s++)
            {
                double t = (double)s / steps;
                var pt = EvalCubicBezier(p0, c0, c1, p3, t);

                // Endpoint neighborhood (within 0.06 mm of p0/p3) touches the sticker boundary itself; check interior strictly
                if (pt.DistanceTo(p0) > 0.06 && pt.DistanceTo(p3) > 0.06 && !isBridgePointSafe(pt))
                {
                    safe = false;
                    break;
                }
                samples.Add(pt);
            }

            if (safe)
            {
                bridgePoints = samples;
                return true;
            }
        }

        return false;
    }

    private static PointMm ClampForwardTangent(PointMm t, PointMm uGap)
    {
        double dot = t.X * uGap.X + t.Y * uGap.Y;
        if (dot >= -0.01)
            return t; // Already perpendicular or forward -> preserves exact 0.00° C1 tangent!

        // Pointed polygon vertex sloping backward: project out backward component + slight forward bias so loop stays strictly inside waste gap
        var projected = new PointMm(
            t.X - dot * uGap.X + 0.22 * uGap.X,
            t.Y - dot * uGap.Y + 0.22 * uGap.Y);
        return NormalizeOrFallback(projected, uGap);
    }

    private static PointMm EvalCubicBezier(PointMm p0, PointMm c0, PointMm c1, PointMm p3, double t)
    {
        double mt = 1.0 - t;
        double w0 = mt * mt * mt;
        double w1 = 3.0 * mt * mt * t;
        double w2 = 3.0 * mt * t * t;
        double w3 = t * t * t;
        return new PointMm(
            w0 * p0.X + w1 * c0.X + w2 * c1.X + w3 * p3.X,
            w0 * p0.Y + w1 * c0.Y + w2 * c1.Y + w3 * p3.Y);
    }

    private static PointMm EstimateEntryTangent(List<PointMm> arc, bool reverse)
    {
        if (!reverse)
        {
            var p0 = arc[0];
            for (int i = 1; i < arc.Count; i++)
            {
                if (p0.DistanceTo(arc[i]) > 0.04)
                    return NormalizeOrFallback(new PointMm(arc[i].X - p0.X, arc[i].Y - p0.Y), new PointMm(1, 0));
            }
        }
        else
        {
            var p0 = arc[^1];
            for (int i = arc.Count - 2; i >= 0; i--)
            {
                if (p0.DistanceTo(arc[i]) > 0.04)
                    return NormalizeOrFallback(new PointMm(arc[i].X - p0.X, arc[i].Y - p0.Y), new PointMm(-1, 0));
            }
        }
        return new PointMm(1, 0);
    }

    private static PointMm EstimateExitTangent(List<PointMm> arc, bool reverse)
    {
        if (!reverse)
        {
            var pEnd = arc[^1];
            for (int i = arc.Count - 2; i >= 0; i--)
            {
                if (pEnd.DistanceTo(arc[i]) > 0.04)
                    return NormalizeOrFallback(new PointMm(pEnd.X - arc[i].X, pEnd.Y - arc[i].Y), new PointMm(1, 0));
            }
        }
        else
        {
            var pEnd = arc[0];
            for (int i = 1; i < arc.Count; i++)
            {
                if (pEnd.DistanceTo(arc[i]) > 0.04)
                    return NormalizeOrFallback(new PointMm(pEnd.X - arc[i].X, pEnd.Y - arc[i].Y), new PointMm(-1, 0));
            }
        }
        return new PointMm(1, 0);
    }

    private static PointMm NormalizeOrFallback(PointMm v, PointMm fallback)
    {
        double len = Math.Sqrt(v.X * v.X + v.Y * v.Y);
        return len > 1e-6 ? new PointMm(v.X / len, v.Y / len) : fallback;
    }

    // ==================== RING SPLITTING & FACING ANCHOR GEOMETRY ====================

    private static double FindFacingBoundaryAnchors(
        List<PointMm> ringA,
        List<PointMm> ringB,
        bool verticalAxis,
        out PointMm anchorA,
        out PointMm anchorB)
    {
        int nA = ringA.Count;
        int nB = ringB.Count;
        double minDist = double.MaxValue;
        var candidates = new List<(PointMm Pa, PointMm Pb, double Dist)>(16);

        for (int i = 0; i < nA; i++)
        {
            var a0 = ringA[i];
            var a1 = ringA[(i + 1) % nA];

            for (int j = 0; j < nB; j++)
            {
                var b0 = ringB[j];
                var b1 = ringB[(j + 1) % nB];

                ClosestPointsBetweenSegments(a0, a1, b0, b1, out var pa, out var pb, out double dist);
                if (dist < minDist - 0.04)
                {
                    minDist = dist;
                    candidates.Clear();
                    candidates.Add((pa, pb, dist));
                }
                else if (dist <= minDist + 0.04)
                {
                    if (dist < minDist) minDist = dist;
                    candidates.Add((pa, pb, dist));
                }
            }
        }

        var tied = candidates.Where(c => c.Dist <= minDist + 0.035).ToList();
        if (tied.Count <= 1)
        {
            anchorA = candidates[0].Pa;
            anchorB = candidates[0].Pb;
            return minDist;
        }

        // Multiple tied closest pairs (e.g. parallel vertical sides of RoundedRects or parallel slanted edges of ▲▼ Triangles):
        // average their midpoints and project back onto ringA & ringB so the bridge sits cleanly centered on the facing edge!
        double avgAx = tied.Average(c => c.Pa.X);
        double avgAy = tied.Average(c => c.Pa.Y);
        double avgBx = tied.Average(c => c.Pb.X);
        double avgBy = tied.Average(c => c.Pb.Y);

        anchorA = ProjectPointOntoRing(ringA, new PointMm(avgAx, avgAy));
        anchorB = ProjectPointOntoRing(ringB, new PointMm(avgBx, avgBy));
        return anchorA.DistanceTo(anchorB);
    }

    private static PointMm FindOuterStartPole(BasicLoopItem firstItem, PointMm rightAnchor, bool verticalAxis)
    {
        double targetU = firstItem.MinU(verticalAxis);
        double targetV = firstItem.MidV(verticalAxis);
        var target = verticalAxis ? new PointMm(targetV, targetU) : new PointMm(targetU, targetV);
        var projected = ProjectPointOntoRing(firstItem.Ring, target);

        if (projected.DistanceTo(rightAnchor) >= 0.5)
            return projected;

        // Fallback: pick vertex furthest from rightAnchor
        PointMm best = firstItem.Ring[0];
        double bestSq = -1;
        foreach (var pt in firstItem.Ring)
        {
            double dSq = (pt.X - rightAnchor.X) * (pt.X - rightAnchor.X) + (pt.Y - rightAnchor.Y) * (pt.Y - rightAnchor.Y);
            if (dSq > bestSq)
            {
                bestSq = dSq;
                best = pt;
            }
        }
        return best;
    }

    private static bool TrySplitRingBetweenAnchors(
        List<PointMm> sourceRing,
        PointMm anchorStart,
        PointMm anchorEnd,
        bool verticalAxis,
        out List<PointMm> plusArc,
        out List<PointMm> minusArc)
    {
        plusArc = new List<PointMm>();
        minusArc = new List<PointMm>();
        if (anchorStart.DistanceTo(anchorEnd) < 0.25)
            return false;

        var ring = new List<PointMm>(sourceRing);
        InsertVertexOnRing(ring, anchorStart);
        InsertVertexOnRing(ring, anchorEnd);

        int idxS = FindClosestVertex(ring, anchorStart);
        int idxE = FindClosestVertex(ring, anchorEnd);
        if (idxS == idxE)
            return false;

        int n = ring.Count;
        var path1 = new List<PointMm>();
        for (int idx = idxS; ; idx = (idx + 1) % n)
        {
            path1.Add(ring[idx]);
            if (idx == idxE) break;
        }

        var path2 = new List<PointMm>();
        for (int idx = idxS; ; idx = (idx - 1 + n) % n)
        {
            path2.Add(ring[idx]);
            if (idx == idxE) break;
        }

        if (path1.Count < 2 || path2.Count < 2)
            return false;

        double avgV1 = SamplePathAverageV(path1, verticalAxis);
        double avgV2 = SamplePathAverageV(path2, verticalAxis);
        if (Math.Abs(avgV1 - avgV2) < 0.05)
            return false;

        if (avgV1 >= avgV2)
        {
            plusArc = path1;
            minusArc = path2;
        }
        else
        {
            plusArc = path2;
            minusArc = path1;
        }

        return true;
    }

    private static bool TryBuildFull360TurnaroundArc(
        List<PointMm> sourceRing,
        PointMm anchor,
        bool verticalAxis,
        bool enterTowardPlusV,
        out List<PointMm> fullLoop)
    {
        fullLoop = new List<PointMm>();
        var ring = new List<PointMm>(sourceRing);
        InsertVertexOnRing(ring, anchor);
        int idx = FindClosestVertex(ring, anchor);
        int n = ring.Count;
        if (n < 3)
            return false;

        var forwardLoop = new List<PointMm>(n + 1);
        for (int step = 0; step <= n; step++)
            forwardLoop.Add(ring[(idx + step) % n]);

        var backwardLoop = new List<PointMm>(n + 1);
        for (int step = 0; step <= n; step++)
            backwardLoop.Add(ring[(idx - step + n) % n]);

        var tFwd = EstimateEntryTangent(forwardLoop, reverse: false);
        var tBwd = EstimateEntryTangent(backwardLoop, reverse: false);
        double vFwd = verticalAxis ? tFwd.X : tFwd.Y;
        double vBwd = verticalAxis ? tBwd.X : tBwd.Y;

        if (enterTowardPlusV)
            fullLoop = vFwd >= vBwd ? forwardLoop : backwardLoop;
        else
            fullLoop = vFwd <= vBwd ? forwardLoop : backwardLoop;

        return fullLoop.Count >= 4;
    }

    private static double SamplePathAverageV(List<PointMm> path, bool verticalAxis)
    {
        // Weight by segment lengths so sparse long edges (e.g. flat base of a Triangle ▲) don't skew vs dense corners!
        double weightedSum = 0.0;
        double totalLen = 0.0;
        for (int i = 1; i < path.Count; i++)
        {
            double len = path[i - 1].DistanceTo(path[i]);
            if (len <= 1e-6) continue;
            double midV = 0.5 * ((verticalAxis ? path[i - 1].X : path[i - 1].Y) + (verticalAxis ? path[i].X : path[i].Y));
            weightedSum += midV * len;
            totalLen += len;
        }
        return totalLen > 1e-6
            ? weightedSum / totalLen
            : path.Average(p => verticalAxis ? p.X : p.Y);
    }

    private static void InsertVertexOnRing(List<PointMm> ring, PointMm target)
    {
        int closestIdx = FindClosestVertex(ring, target);
        if (ring[closestIdx].DistanceTo(target) <= 0.03)
            return;

        int n = ring.Count;
        int bestSeg = 0;
        double bestDistSq = double.MaxValue;
        PointMm bestProj = target;

        for (int i = 0; i < n; i++)
        {
            var proj = ProjectPointOntoSegment(target, ring[i], ring[(i + 1) % n]);
            double dx = proj.X - target.X;
            double dy = proj.Y - target.Y;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestSeg = i;
                bestProj = proj;
            }
        }

        if (ring[bestSeg].DistanceTo(bestProj) > 0.02 && ring[(bestSeg + 1) % n].DistanceTo(bestProj) > 0.02)
            ring.Insert(bestSeg + 1, bestProj);
    }

    private static PointMm ProjectPointOntoRing(List<PointMm> ring, PointMm target)
    {
        int n = ring.Count;
        PointMm best = ring[0];
        double bestSq = double.MaxValue;

        for (int i = 0; i < n; i++)
        {
            var proj = ProjectPointOntoSegment(target, ring[i], ring[(i + 1) % n]);
            double dx = proj.X - target.X;
            double dy = proj.Y - target.Y;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestSq)
            {
                bestSq = dSq;
                best = proj;
            }
        }
        return best;
    }

    private static PointMm ProjectPointOntoSegment(PointMm p, PointMm a, PointMm b)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-10)
            return a;
        double t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / lenSq, 0.0, 1.0);
        return new PointMm(a.X + t * vx, a.Y + t * vy);
    }

    private static void ClosestPointsBetweenSegments(
        PointMm a0, PointMm a1,
        PointMm b0, PointMm b1,
        out PointMm bestA, out PointMm bestB, out double bestDist)
    {
        // Exact candidate evaluation across endpoints & projections handles parallel & skew 2D segments cleanly
        Span<PointMm> candA = stackalloc PointMm[4];
        Span<PointMm> candB = stackalloc PointMm[4];

        candA[0] = a0; candB[0] = ProjectPointOntoSegment(a0, b0, b1);
        candA[1] = a1; candB[1] = ProjectPointOntoSegment(a1, b0, b1);
        candB[2] = b0; candA[2] = ProjectPointOntoSegment(b0, a0, a1);
        candB[3] = b1; candA[3] = ProjectPointOntoSegment(b1, a0, a1);

        bestA = candA[0];
        bestB = candB[0];
        double bestSq = (bestA.X - bestB.X) * (bestA.X - bestB.X) + (bestA.Y - bestB.Y) * (bestA.Y - bestB.Y);

        for (int i = 1; i < 4; i++)
        {
            double dx = candA[i].X - candB[i].X;
            double dy = candA[i].Y - candB[i].Y;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestSq)
            {
                bestSq = dSq;
                bestA = candA[i];
                bestB = candB[i];
            }
        }

        bestDist = Math.Sqrt(bestSq);
    }

    private static void AppendPointsDedup(List<PointMm> target, List<PointMm> pts, bool reverse)
    {
        if (pts.Count == 0)
            return;

        if (!reverse)
        {
            for (int i = 0; i < pts.Count; i++)
            {
                var pt = pts[i];
                if (target.Count == 0 || target[^1].DistanceTo(pt) > 0.025)
                    target.Add(pt);
            }
        }
        else
        {
            for (int i = pts.Count - 1; i >= 0; i--)
            {
                var pt = pts[i];
                if (target.Count == 0 || target[^1].DistanceTo(pt) > 0.025)
                    target.Add(pt);
            }
        }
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

    private static bool IsPointStrictlyInsidePolygon(PointMm pt, List<PointMm> ring, double boundaryClearanceMm)
    {
        int n = ring.Count;
        bool inside = false;
        double clearSq = boundaryClearanceMm * boundaryClearanceMm;

        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var a = ring[j];
            var b = ring[i];

            var proj = ProjectPointOntoSegment(pt, a, b);
            double dx = pt.X - proj.X;
            double dy = pt.Y - proj.Y;
            if (dx * dx + dy * dy <= clearSq)
                return false; // On or within tolerance of boundary (e.g. contact point), not strictly inside interior

            if (((b.Y > pt.Y) != (a.Y > pt.Y)) &&
                (pt.X < (a.X - b.X) * (pt.Y - b.Y) / (a.Y - b.Y) + b.X))
            {
                inside = !inside;
            }
        }

        return inside;
    }

    // ==================== AUTOMATIC BASIC-SHAPE CLASSIFICATION ====================

    private static ShapeCategory ClassifyPlacement(CutPolyline outer, List<PointMm> cleanRing, StickerDesign? design)
    {
        if (!outer.IsClosed || cleanRing.Count < 3)
            return ShapeCategory.FallbackClosed;

        if (design != null)
        {
            // Explicit Freeform override always stays closed loop
            if (design.ShapeMode == ContourShapeMode.Freeform)
                return ShapeCategory.FallbackClosed;

            if (design.ShapeMode is ContourShapeMode.Circle or ContourShapeMode.Ellipse or ContourShapeMode.Triangle or ContourShapeMode.Hexagon)
                return ShapeCategory.LoopBridgeBasic;

            if (design.ShapeMode == ContourShapeMode.Rectangle)
                return design.CornerRadiusMm > 0.15 ? ShapeCategory.LoopBridgeBasic : ShapeCategory.SharpRect;

            // AutoDetect mode: trust AutoContourEngine's detected primitive first
            var detected = design.DetectedShape;
            if (detected is ContourShapeMode.Circle or ContourShapeMode.Ellipse or ContourShapeMode.Triangle or ContourShapeMode.Hexagon)
                return ShapeCategory.LoopBridgeBasic;

            if (detected == ContourShapeMode.Rectangle)
                return design.DetectedCornerRadiusMm > 0.15 ? ShapeCategory.LoopBridgeBasic : ShapeCategory.SharpRect;
        }

        // Pure geometric fallback for vector PDF/SVG contours that did not run through raster AutoContourEngine
        if (IsAxisAlignedSharpRectangle(outer))
            return ShapeCategory.SharpRect;

        if (IsAxisSymmetricCurvedBasicPolygon(outer, cleanRing))
            return ShapeCategory.LoopBridgeBasic;

        if (IsConvexTriangleOrHexagonPolygon(cleanRing))
            return ShapeCategory.LoopBridgeBasic;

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

    private static bool IsAxisSymmetricCurvedBasicPolygon(CutPolyline poly, List<PointMm> ring)
    {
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

    private static bool IsConvexTriangleOrHexagonPolygon(List<PointMm> ring)
    {
        if (ring.Count < 3 || ring.Count > 32)
            return false;

        // Strip collinear intermediate vertices along straight edges
        var corners = new List<PointMm>(ring.Count);
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            var prev = ring[(i - 1 + n) % n];
            var curr = ring[i];
            var next = ring[(i + 1) % n];

            double ux = curr.X - prev.X, uy = curr.Y - prev.Y;
            double vx = next.X - curr.X, vy = next.Y - curr.Y;
            double lu = Math.Sqrt(ux * ux + uy * uy);
            double lv = Math.Sqrt(vx * vx + vy * vy);
            if (lu < 0.05 || lv < 0.05)
                continue;

            double sinTurn = Math.Abs(ux * vy - uy * vx) / (lu * lv);
            if (sinTurn > 0.09) // > ~5.2° corner
                corners.Add(curr);
        }

        if (corners.Count is not (3 or 6))
            return false;

        if (ComputeUnsignedArea(corners) < 1.0)
            return false;

        // Verify strict single-sign convexity
        int m = corners.Count;
        int sign = 0;
        for (int i = 0; i < m; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % m];
            var c = corners[(i + 2) % m];
            double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (Math.Abs(cross) < 1e-4)
                return false;
            int s = cross > 0 ? 1 : -1;
            if (sign == 0) sign = s;
            else if (sign != s) return false;
        }

        if (m == 3)
            return true;

        // For 6-corner polygon (Hexagon): verify opposite edges are parallel within ~8°
        for (int i = 0; i < 3; i++)
        {
            var e1 = NormalizeOrFallback(
                new PointMm(corners[(i + 1) % 6].X - corners[i].X, corners[(i + 1) % 6].Y - corners[i].Y),
                new PointMm(1, 0));
            var e2 = NormalizeOrFallback(
                new PointMm(corners[(i + 4) % 6].X - corners[i + 3].X, corners[(i + 4) % 6].Y - corners[i + 3].Y),
                new PointMm(-1, 0));
            double sinAngle = Math.Abs(e1.X * e2.Y - e1.Y * e2.X);
            if (sinAngle > 0.14)
                return false;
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
