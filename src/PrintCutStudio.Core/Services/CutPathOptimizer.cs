using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Optimizes cutting sequence in physical machine-axis coordinates (X = feed length from leading edge 0..cutW,
/// Y = carriage width 0..cutH) without altering any vertex coordinate, paper header, or mark registration accuracy.
/// Supports None, ReduceFeed, ReduceTravel, StripMode, inner-hole-first enforcement, closed-loop start-vertex
/// optimization, and in-place multi-pass repetition (1x/2x/3x) for thick cardstock.
/// </summary>
public static class CutPathOptimizer
{
    private sealed class PathInfo
    {
        public required int OriginalIndex { get; init; }
        public required CutPolyline Source { get; init; }
        public required double MinX { get; init; }
        public required double MaxX { get; init; }
        public required double MinY { get; init; }
        public required double MaxY { get; init; }
        public double CenterX => 0.5 * (MinX + MaxX);
        public double CenterY => 0.5 * (MinY + MaxY);
        public double Width => MaxX - MinX;
        public required double Area { get; init; }
        public List<int> Prerequisites { get; } = new();
    }

    public static CutOrderOptimizationResult Optimize(
        IReadOnlyList<CutPolyline> machineSpacePaths,
        double cutWidthMm,
        double cutHeightMm,
        CutOrderOptions? options)
    {
        ArgumentNullException.ThrowIfNull(machineSpacePaths);
        var opts = options ?? new CutOrderOptions { Mode = CutOrderMode.None, CutInnerHolesFirst = false, OptimizeClosedStartPoint = false, CutPasses = 1 };

        double w = Math.Max(1.0, cutWidthMm);
        double h = Math.Max(1.0, cutHeightMm);
        int passes = Math.Clamp(opts.CutPasses, 1, 3);
        int workerCount = ComputeConcurrencyPolicy.ResolveWorkerCount(opts.MaxDegreeOfParallelism);
        var (startPt, forwardX, startLowY) = ResolveStartCorner(opts.StartCorner, w, h);

        var items = BuildPathInfos(machineSpacePaths);
        if (items.Count == 0)
        {
            var emptyMetrics = new CutOrderMetrics(0, 0, 0, 0, 0);
            return new CutOrderOptimizationResult(new List<CutPolyline>(), emptyMetrics, emptyMetrics, startPt);
        }

        if (opts.CutInnerHolesFirst)
            PopulateInnerHolePrerequisites(items, workerCount);

        // Baseline ("None" — simple unidirectional row scan starting from StartCorner, no zig-zag & no start-point shift)
        var noneSinglePass = OrderRowBands(items, startPt, forwardX, startLowY, zigZag: false, optimizeStart: false);
        var baselinePaths = ExpandPasses(noneSinglePass, passes);
        var baselineMetrics = ComputeMetrics(baselinePaths, items.Count, startPt, forwardX);

        if (opts.Mode == CutOrderMode.None)
            return new CutOrderOptimizationResult(baselinePaths, baselineMetrics, baselineMetrics, startPt);

        List<CutPolyline> orderedSinglePass = opts.Mode switch
        {
            CutOrderMode.ReduceFeed => OrderRowBands(items, startPt, forwardX, startLowY, zigZag: true, opts.OptimizeClosedStartPoint),
            CutOrderMode.StripMode => OrderStripMode(items, w, startPt, forwardX, Math.Clamp(opts.StripWidthMm, 20.0, 250.0), opts.OptimizeClosedStartPoint),
            CutOrderMode.ReduceTravel => OrderReduceTravel(items, startPt, forwardX, opts.OptimizeClosedStartPoint, workerCount),
            _ => noneSinglePass
        };

        var finalPaths = ExpandPasses(orderedSinglePass, passes);
        var metrics = ComputeMetrics(finalPaths, items.Count, startPt, forwardX);
        return new CutOrderOptimizationResult(finalPaths, metrics, baselineMetrics, startPt);
    }

    private static (PointMm Start, bool ForwardX, bool StartLowY) ResolveStartCorner(CutStartCorner corner, double w, double h) => corner switch
    {
        CutStartCorner.LeadingFar => (new PointMm(0.0, h), true, false),
        CutStartCorner.TrailingHome => (new PointMm(w, 0.0), false, true),
        CutStartCorner.TrailingFar => (new PointMm(w, h), false, false),
        _ => (new PointMm(0.0, 0.0), true, true)
    };

    private static List<PathInfo> BuildPathInfos(IReadOnlyList<CutPolyline> paths)
    {
        var list = new List<PathInfo>(paths.Count);
        for (int i = 0; i < paths.Count; i++)
        {
            var p = paths[i];
            if (!p.IsVisible || p.Points.Count < 2)
                continue;

            double minX = p.Points[0].X, maxX = minX;
            double minY = p.Points[0].Y, maxY = minY;
            for (int k = 1; k < p.Points.Count; k++)
            {
                var pt = p.Points[k];
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }

            double area = p.IsClosed && p.Points.Count >= 3 ? Math.Abs(PolygonArea(p.Points)) : 0.0;
            list.Add(new PathInfo
            {
                OriginalIndex = list.Count,
                Source = p,
                MinX = minX,
                MaxX = maxX,
                MinY = minY,
                MaxY = maxY,
                Area = area
            });
        }
        return list;
    }

    private static void PopulateInnerHolePrerequisites(List<PathInfo> items, int workerCount)
    {
        const double eps = 0.05;
        int n = items.Count;

        void CheckOuter(int outerIdx)
        {
            var outer = items[outerIdx];
            if (!outer.Source.IsClosed || outer.Source.Points.Count < 3 || outer.Area < 1.0)
                return;

            for (int innerIdx = 0; innerIdx < n; innerIdx++)
            {
                if (innerIdx == outerIdx) continue;
                var inner = items[innerIdx];
                if (inner.MinX < outer.MinX - eps || inner.MaxX > outer.MaxX + eps ||
                    inner.MinY < outer.MinY - eps || inner.MaxY > outer.MaxY + eps)
                    continue;

                if (inner.Source.IsClosed && inner.Area >= outer.Area * 0.98)
                    continue;

                // Verify at least 1 interior point of inner sits strictly inside outer polygon
                var sample = inner.Source.Points[0];
                if (PointInPolygon(sample, outer.Source.Points))
                    outer.Prerequisites.Add(innerIdx);
            }
        }

        if (workerCount > 1 && n >= 32)
        {
            Parallel.For(0, n, ComputeConcurrencyPolicy.CreateParallelOptions(workerCount), CheckOuter);
            return;
        }

        for (int outerIdx = 0; outerIdx < n; outerIdx++)
            CheckOuter(outerIdx);
    }

    // ==================== MODE 0 (NONE) & MODE 1 (REDUCE FEED): Progressive X bands ====================

    private static List<CutPolyline> OrderRowBands(
        List<PathInfo> items,
        PointMm startPt,
        bool forwardX,
        bool startLowY,
        bool zigZag,
        bool optimizeStart)
    {
        // Estimate natural X-row pitch from typical item widths (ignores full-sheet grid lines)
        var widths = items.Select(i => i.Width).Where(w => w > 1.0).OrderBy(w => w).ToList();
        double medianW = widths.Count > 0 ? widths[widths.Count / 2] : 30.0;
        double bandTol = Math.Clamp(medianW * 0.45, 5.0, 35.0);

        double FeedKey(PathInfo p) => forwardX ? p.MinX : -p.MaxX;

        var sortedByFeed = items.OrderBy(FeedKey).ThenBy(p => startLowY ? p.CenterY : -p.CenterY).ToList();

        // Cluster into progressive X-bands
        var bands = new List<List<PathInfo>>();
        foreach (var item in sortedByFeed)
        {
            if (bands.Count == 0)
            {
                bands.Add(new List<PathInfo> { item });
                continue;
            }

            double anchor = FeedKey(bands[^1][0]);
            if (Math.Abs(FeedKey(item) - anchor) <= bandTol)
                bands[^1].Add(item);
            else
                bands.Add(new List<PathInfo> { item });
        }

        var emitted = new bool[items.Count];
        var result = new List<CutPolyline>(items.Count);
        var pen = startPt;

        void EmitWithPrereqs(int idx)
        {
            if (emitted[idx]) return;
            foreach (int pre in items[idx].Prerequisites)
                EmitWithPrereqs(pre);

            emitted[idx] = true;
            var oriented = OrientPathForPen(items[idx].Source, pen, optimizeStart, out pen);
            result.Add(oriented);
        }

        for (int b = 0; b < bands.Count; b++)
        {
            bool ascY = (!zigZag || b % 2 == 0) ? startLowY : !startLowY;
            var orderedBand = ascY
                ? bands[b].OrderBy(p => p.CenterY).ThenBy(FeedKey).ToList()
                : bands[b].OrderByDescending(p => p.CenterY).ThenBy(FeedKey).ToList();

            foreach (var item in orderedBand)
                EmitWithPrereqs(item.OriginalIndex);
        }

        return result;
    }

    // ==================== MODE 2: STRIP MODE (Fixed StripWidthMm + Nearest-Neighbor inside strip) ====================

    private static List<CutPolyline> OrderStripMode(
        List<PathInfo> items,
        double cutW,
        PointMm startPt,
        bool forwardX,
        double stripWidthMm,
        bool optimizeStart)
    {
        int n = items.Count;
        var stripIndex = new int[n];
        for (int i = 0; i < n; i++)
        {
            double xCoord = forwardX ? Math.Max(0.0, items[i].MinX) : Math.Max(0.0, cutW - items[i].MaxX);
            stripIndex[i] = (int)Math.Floor(xCoord / stripWidthMm);
        }

        // Ensure inner holes are always eligible in or before their enclosing parent's strip
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < n; i++)
            {
                foreach (int pre in items[i].Prerequisites)
                    stripIndex[pre] = Math.Min(stripIndex[pre], stripIndex[i]);
            }
        }

        var distinctStrips = stripIndex.Distinct().OrderBy(s => s).ToList();
        var emitted = new bool[n];
        var result = new List<CutPolyline>(n);
        var pen = startPt;

        bool ArePrereqsDone(int idx)
        {
            foreach (int pre in items[idx].Prerequisites)
                if (!emitted[pre]) return false;
            return true;
        }

        foreach (int s in distinctStrips)
        {
            var stripCandidates = new List<int>();
            for (int i = 0; i < n; i++)
                if (!emitted[i] && stripIndex[i] == s)
                    stripCandidates.Add(i);

            while (stripCandidates.Count > 0)
            {
                int bestIdx = -1;
                double bestDist = double.MaxValue;

                foreach (int idx in stripCandidates)
                {
                    if (emitted[idx] || !ArePrereqsDone(idx))
                        continue;

                    double d = ComputeEntryDistance(items[idx].Source, pen, optimizeStart);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = idx;
                    }
                }

                if (bestIdx < 0)
                {
                    // Fallback: emit first remaining item with its prereqs if a cyclic edge case occurred
                    bestIdx = stripCandidates[0];
                    foreach (int pre in items[bestIdx].Prerequisites)
                    {
                        if (!emitted[pre])
                        {
                            emitted[pre] = true;
                            result.Add(OrientPathForPen(items[pre].Source, pen, optimizeStart, out pen));
                            stripCandidates.Remove(pre);
                        }
                    }
                }

                emitted[bestIdx] = true;
                stripCandidates.Remove(bestIdx);
                result.Add(OrientPathForPen(items[bestIdx].Source, pen, optimizeStart, out pen));
            }
        }

        return result;
    }

    // ==================== MODE 3: REDUCE TRAVEL (Global Nearest-Neighbor from StartCorner) ====================

    private static List<CutPolyline> OrderReduceTravel(
        List<PathInfo> items,
        PointMm startPt,
        bool forwardX,
        bool optimizeStart,
        int workerCount)
    {
        int n = items.Count;
        var emitted = new bool[n];
        var result = new List<CutPolyline>(n);
        var pen = startPt;
        bool useParallel = workerCount > 1 && optimizeStart && n >= 128;
        var parallelOpts = useParallel ? ComputeConcurrencyPolicy.CreateParallelOptions(workerCount) : null;
        var gate = new object();

        bool ArePrereqsDone(int idx)
        {
            foreach (int pre in items[idx].Prerequisites)
                if (!emitted[pre]) return false;
            return true;
        }

        for (int step = 0; step < n; step++)
        {
            int bestIdx = -1;
            double bestScore = double.MaxValue;

            if (useParallel && parallelOpts != null)
            {
                var currentPen = pen;
                Parallel.For(
                    0,
                    n,
                    parallelOpts,
                    () => (BestScore: double.MaxValue, BestIdx: -1),
                    (i, _, local) =>
                    {
                        if (emitted[i] || !ArePrereqsDone(i))
                            return local;

                        double dist = ComputeEntryDistance(items[i].Source, currentPen, optimizeStart: true);
                        double feedBias = (forwardX ? items[i].MinX : -items[i].MaxX) * 0.002;
                        double score = dist + feedBias;
                        if (score < local.BestScore || (score == local.BestScore && (local.BestIdx < 0 || i < local.BestIdx)))
                            return (score, i);

                        return local;
                    },
                    local =>
                    {
                        if (local.BestIdx < 0)
                            return;
                        lock (gate)
                        {
                            if (local.BestScore < bestScore || (local.BestScore == bestScore && (bestIdx < 0 || local.BestIdx < bestIdx)))
                            {
                                bestScore = local.BestScore;
                                bestIdx = local.BestIdx;
                            }
                        }
                    });
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    if (emitted[i] || !ArePrereqsDone(i))
                        continue;

                    double dist = ComputeEntryDistance(items[i].Source, pen, optimizeStart);
                    // Mild tie-breaker prefers progressing forward along feed axis when distances are nearly tied
                    double feedBias = (forwardX ? items[i].MinX : -items[i].MaxX) * 0.002;
                    double score = dist + feedBias;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
            }

            if (bestIdx < 0)
            {
                for (int i = 0; i < n; i++)
                    if (!emitted[i]) { bestIdx = i; break; }
            }

            emitted[bestIdx] = true;
            result.Add(OrientPathForPen(items[bestIdx].Source, pen, optimizeStart, out pen));
        }

        return result;
    }

    // ==================== PATH ORIENTATION, PASSES & METRICS ====================

    private static double ComputeEntryDistance(CutPolyline path, PointMm pen, bool optimizeStart)
    {
        var pts = path.Points;
        if (!optimizeStart)
            return pen.DistanceTo(pts[0]);

        if (!path.IsClosed)
            return Math.Min(pen.DistanceTo(pts[0]), pen.DistanceTo(pts[^1]));

        double bestSq = double.MaxValue;
        for (int i = 0; i < pts.Count; i++)
        {
            double dx = pts[i].X - pen.X;
            double dy = pts[i].Y - pen.Y;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestSq) bestSq = dSq;
        }
        return Math.Sqrt(bestSq);
    }

    private static CutPolyline OrientPathForPen(CutPolyline src, PointMm pen, bool optimizeStart, out PointMm endPos)
    {
        var pts = src.Points;
        List<PointMm> newPts;

        if (!optimizeStart)
        {
            newPts = new List<PointMm>(pts);
        }
        else if (!src.IsClosed)
        {
            bool reverse = pen.DistanceTo(pts[^1]) + 0.05 < pen.DistanceTo(pts[0]);
            newPts = new List<PointMm>(pts);
            if (reverse)
                newPts.Reverse();
        }
        else
        {
            int bestIdx = 0;
            double bestSq = double.MaxValue;
            for (int i = 0; i < pts.Count; i++)
            {
                double dx = pts[i].X - pen.X;
                double dy = pts[i].Y - pen.Y;
                double dSq = dx * dx + dy * dy;
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    bestIdx = i;
                }
            }

            if (bestIdx == 0)
            {
                newPts = new List<PointMm>(pts);
            }
            else
            {
                newPts = new List<PointMm>(pts.Count);
                for (int i = bestIdx; i < pts.Count; i++) newPts.Add(pts[i]);
                for (int i = 0; i < bestIdx; i++) newPts.Add(pts[i]);
            }
        }

        endPos = src.IsClosed ? newPts[0] : newPts[^1];
        return new CutPolyline
        {
            Name = src.Name,
            LayerName = src.LayerName,
            IsClosed = src.IsClosed,
            IsVisible = src.IsVisible,
            Points = newPts
        };
    }

    private static CutPolyline CloneWithoutBezier(CutPolyline src) => new()
    {
        Name = src.Name,
        LayerName = src.LayerName,
        IsClosed = src.IsClosed,
        IsVisible = src.IsVisible,
        Points = new List<PointMm>(src.Points)
    };

    private static List<CutPolyline> ExpandPasses(List<CutPolyline> singlePass, int passes)
    {
        if (passes <= 1)
            return singlePass;

        var expanded = new List<CutPolyline>(singlePass.Count * passes);
        foreach (var path in singlePass)
        {
            for (int p = 0; p < passes; p++)
            {
                expanded.Add(new CutPolyline
                {
                    Name = p == 0 ? path.Name : $"{path.Name}_P{p + 1}",
                    LayerName = path.LayerName,
                    IsClosed = path.IsClosed,
                    IsVisible = path.IsVisible,
                    Points = new List<PointMm>(path.Points)
                });
            }
        }
        return expanded;
    }

    private static CutOrderMetrics ComputeMetrics(List<CutPolyline> paths, int uniquePathCount, PointMm startPt, bool forwardX)
    {
        double cutLen = 0.0;
        double penUpLen = 0.0;
        double feedBacktrack = 0.0;
        var pen = startPt;

        foreach (var path in paths)
        {
            if (path.Points.Count < 2) continue;
            var entry = path.Points[0];
            penUpLen += pen.DistanceTo(entry);
            double penUpBack = forwardX ? (pen.X - entry.X) : (entry.X - pen.X);
            if (penUpBack > 0)
                feedBacktrack += penUpBack;

            var prev = entry;
            for (int i = 1; i < path.Points.Count; i++)
            {
                var cur = path.Points[i];
                cutLen += prev.DistanceTo(cur);
                prev = cur;
            }
            if (path.IsClosed)
            {
                cutLen += prev.DistanceTo(entry);
                pen = entry;
            }
            else
            {
                pen = prev;
            }
        }

        return new CutOrderMetrics(
            PathCount: uniquePathCount,
            TotalPassSegments: paths.Count,
            TotalCutLengthMm: Math.Round(cutLen, 1),
            TotalPenUpTravelMm: Math.Round(penUpLen, 1),
            TotalFeedBacktrackMm: Math.Round(feedBacktrack, 1));
    }

    private static double PolygonArea(List<PointMm> pts)
    {
        double s = 0;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            s += a.X * b.Y - b.X * a.Y;
        }
        return 0.5 * s;
    }

    private static bool PointInPolygon(PointMm p, List<PointMm> poly)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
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
}
