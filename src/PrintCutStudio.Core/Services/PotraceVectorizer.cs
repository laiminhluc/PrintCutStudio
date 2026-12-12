using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Pure C# implementation of Peter Selinger's Potrace Global Dynamic Programming vectorization algorithm
/// (CalcSums -> CalcLon -> BestPolygon DP -> AdjustVertices least-squares -> Smooth(alphaMax) -> OptiCurve Global DP),
/// plus a vector-space OptiCurve pass for re-fitting post-offset Clipper2 paths into minimal true Cubic Bézier curves.
/// </summary>
public static class PotraceVectorizer
{
    public sealed record VectorLoop(PointMm Start, List<ContourSegment> Segments, bool IsHole);

    private readonly record struct IntPt(int X, int Y);

    private readonly record struct DPt(double X, double Y)
    {
        public static DPt operator +(DPt a, DPt b) => new(a.X + b.X, a.Y + b.Y);
        public static DPt operator -(DPt a, DPt b) => new(a.X - b.X, a.Y - b.Y);
        public static DPt operator *(DPt a, double s) => new(a.X * s, a.Y * s);
    }

    private readonly struct PrefixSum
    {
        public readonly double X, Y, X2, XY, Y2;
        public PrefixSum(double x, double y, double x2, double xy, double y2)
        {
            X = x; Y = y; X2 = x2; XY = xy; Y2 = y2;
        }
    }

    private sealed class QuadForm
    {
        public readonly double[,] Data = new double[3, 3];

        public double Eval(DPt v)
        {
            double x = v.X, y = v.Y;
            return Data[0, 0] * x * x + 2.0 * Data[0, 1] * x * y + 2.0 * Data[0, 2] * x
                 + Data[1, 1] * y * y + 2.0 * Data[1, 2] * y
                 + Data[2, 2];
        }

        public void AddOuter(double a, double b, double c)
        {
            Data[0, 0] += a * a; Data[0, 1] += a * b; Data[0, 2] += a * c;
            Data[1, 0] += b * a; Data[1, 1] += b * b; Data[1, 2] += b * c;
            Data[2, 0] += c * a; Data[2, 1] += c * b; Data[2, 2] += c * c;
        }

        public void Add(QuadForm other)
        {
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    Data[r, c] += other.Data[r, c];
        }
    }

    private sealed class RawCurve
    {
        public int Count;
        public bool[] IsCorner = Array.Empty<bool>(); // true = Corner (c[1]=vertex, c[2]=end), false = Cubic (c[0], c[1], c[2])
        public DPt[] Vertex = Array.Empty<DPt>();
        public DPt[] C0 = Array.Empty<DPt>();
        public DPt[] C1 = Array.Empty<DPt>();
        public DPt[] C2 = Array.Empty<DPt>();
        public double[] Alpha = Array.Empty<double>();
        public double[] Alpha0 = Array.Empty<double>();
        public double[] Beta = Array.Empty<double>();
    }

    /// <summary>
    /// Traces all closed boundary loops from a 1-px padded binary foreground mask (size pw x ph)
    /// and vectorizes each loop via full Potrace Global DP into smooth, corner-preserving Cubic Bézier loops in mm.
    /// </summary>
    public static List<VectorLoop> VectorizeMask(
        bool[] paddedMask,
        int pixelWidth,
        int pixelHeight,
        double widthMm,
        double heightMm,
        double alphaMax = 1.0,
        double optTolerance = 0.22,
        bool includeHoles = false)
    {
        int pw = pixelWidth + 2;
        int ph = pixelHeight + 2;
        var rawLoops = TraceClosedCrackLoopsYUp(paddedMask, pw, ph, pixelHeight);
        var results = new List<VectorLoop>(rawLoops.Count);

        double scaleX = widthMm / pixelWidth;
        double scaleY = heightMm / pixelHeight;
        double minAreaPx2 = Math.Max(4.0, 0.35 / Math.Max(1e-6, scaleX * scaleY));

        foreach (var loop in rawLoops)
        {
            if (loop.Count < 4)
                continue;

            double signedAreaPx2 = ComputeSignedAreaInt(loop);
            if (Math.Abs(signedAreaPx2) < minAreaPx2)
                continue;

            bool isHole = signedAreaPx2 < 0;
            if (isHole && !includeHoles)
                continue;

            var curve = RunPotraceOnGridLoop(loop, alphaMax, optTolerance);
            if (curve.Count < 2)
                continue;

            // Convert grid coordinates [0..pixelWidth] x [0..pixelHeight] (Y-up) -> physical mm
            PointMm ToMm(DPt p) => new(p.X * scaleX, p.Y * scaleY);

            var startMm = ToMm(curve.C2[curve.Count - 1]);
            var segments = new List<ContourSegment>(curve.Count * 2);

            for (int i = 0; i < curve.Count; i++)
            {
                if (curve.IsCorner[i])
                {
                    var midCorner = ToMm(curve.C1[i]);
                    var endPt = ToMm(curve.C2[i]);
                    segments.Add(ContourSegment.LineTo(midCorner));
                    segments.Add(ContourSegment.LineTo(endPt));
                }
                else
                {
                    segments.Add(ContourSegment.CubicTo(
                        ToMm(curve.C0[i]),
                        ToMm(curve.C1[i]),
                        ToMm(curve.C2[i])));
                }
            }

            var cleaned = MergeCollinearLineSegments(startMm, segments, tolMm: 0.005);
            if (cleaned.Segments.Count >= 2)
                results.Add(new VectorLoop(cleaned.Start, cleaned.Segments, isHole));
        }

        return results;
    }

    /// <summary>
    /// Converts a high-resolution closed polygon (such as Clipper2's fine-arc Offset output in mm)
    /// into a minimal, compass-smooth true Cubic Bézier loop using exact corner pinning + Potrace Smooth + OptiCurve Global DP.
    /// Keeps straight edges as single LineTo segments, keeps sharp corners/V-notches razor-sharp,
    /// and merges multi-chord offset arcs into 1-2 sweeping Cubic Béziers with zero wobble.
    /// </summary>
    public static VectorLoop FitBezierToCleanPolygonMm(
        IReadOnlyList<PointMm> polygonMm,
        bool isHole,
        double alphaMax = 1.0,
        double optToleranceMm = 0.025)
    {
        if (polygonMm.Count < 3)
            return new VectorLoop(polygonMm.Count > 0 ? polygonMm[0] : default, new List<ContourSegment>(), isHole);

        // Work in normalized units where 1 unit = 0.1 mm so Potrace's exact dimensionless tolerances apply uniformly at any scale
        const double unitScale = 10.0; // 10 units per mm
        var clean = RemoveNearDuplicatePts(polygonMm, 0.008);
        if (clean.Count < 3)
            return new VectorLoop(clean[0], new List<ContourSegment>(), isHole);

        // Exact bounded Douglas-Peucker between pinned sharp corners (>= 28° across span):
        // collapses straight runs and 1-micron Clipper2 quantization blips while keeping small offset arcs smooth.
        clean = SimplifyPreserveCorners(clean, epsMm: 0.015, sharpAngleDeg: 28.0);
        if (clean.Count <= 4)
            return BuildPolygonLineLoop(clean, isHole);

        // Convert to Potrace vertex array V[0..m-1] and classify corners vs smooth curves via exact turning angle / alpha
        int m = clean.Count;
        var verts = new DPt[m];
        for (int i = 0; i < m; i++)
            verts[i] = new DPt(clean[i].X * unitScale, clean[i].Y * unitScale);

        var curve = SmoothPolygonToCurve(verts, alphaMax, useAngleCornerRule: true);

        double maxAllowedDevMm = Math.Max(0.18, optToleranceMm * 5.0);
        var fitted = RunOptiCurveToLoop(curve, unitScale, Math.Max(0.05, optToleranceMm * unitScale), isHole);
        var flatCheck = FlattenBezierLoopToPolyline(fitted.Start, fitted.Segments, flatnessMm: 0.02);

        if (flatCheck.Count >= 3 && ComputeMaxDeviationMm(polygonMm, flatCheck) <= maxAllowedDevMm)
            return fitted;

        // Aerospace safety-net: retry with tighter OptiCurve tolerance if any exotic geometry ever exceeded tolerance
        var tightFitted = RunOptiCurveToLoop(curve, unitScale, Math.Max(0.02, optToleranceMm * 0.25 * unitScale), isHole);
        var tightFlat = FlattenBezierLoopToPolyline(tightFitted.Start, tightFitted.Segments, flatnessMm: 0.02);
        if (tightFlat.Count >= 3 && ComputeMaxDeviationMm(polygonMm, tightFlat) <= maxAllowedDevMm)
            return tightFitted;

        // Ultimate fallback: exact bounded simplified polygon (guaranteed <= 0.015 mm error!)
        return BuildPolygonLineLoop(clean, isHole);
    }

    private static VectorLoop RunOptiCurveToLoop(RawCurve curve, double unitScale, double optTolUnits, bool isHole)
    {
        var opti = OptiCurve(curve, optTolUnits);
        PointMm FromUnits(DPt p) => new(p.X / unitScale, p.Y / unitScale);

        var startMm = FromUnits(opti.C2[opti.Count - 1]);
        var outSegs = new List<ContourSegment>(opti.Count * 2);

        for (int i = 0; i < opti.Count; i++)
        {
            if (opti.IsCorner[i])
            {
                outSegs.Add(ContourSegment.LineTo(FromUnits(opti.C1[i])));
                outSegs.Add(ContourSegment.LineTo(FromUnits(opti.C2[i])));
            }
            else
            {
                outSegs.Add(ContourSegment.CubicTo(
                    FromUnits(opti.C0[i]),
                    FromUnits(opti.C1[i]),
                    FromUnits(opti.C2[i])));
            }
        }

        var merged = MergeCollinearLineSegments(startMm, outSegs, tolMm: 0.005);
        return new VectorLoop(merged.Start, merged.Segments, isHole);
    }

    private static VectorLoop BuildPolygonLineLoop(IReadOnlyList<PointMm> clean, bool isHole)
    {
        var segs = new List<ContourSegment>(clean.Count);
        for (int i = 0; i < clean.Count; i++)
            segs.Add(ContourSegment.LineTo(clean[(i + 1) % clean.Count]));
        return new VectorLoop(clean[0], segs, isHole);
    }

    /// <summary>
    /// Adaptively flattens a true Cubic Bézier loop into a cutter-ready polyline with guaranteed maximum
    /// chord deviation <= <paramref name="flatnessMm"/> (default 15 microns -> < 0.6 motor step at 40 u/mm).
    /// Straight LineTo segments emit ONLY their endpoints (zero extra nodes!).
    /// </summary>
    public static List<PointMm> FlattenBezierLoopToPolyline(PointMm start, IReadOnlyList<ContourSegment> segments, double flatnessMm = 0.015)
    {
        var pts = new List<PointMm>(segments.Count * 6);
        if (segments.Count == 0)
            return pts;

        var curr = start;
        pts.Add(curr);

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (!seg.IsCubic)
            {
                if (seg.End.DistanceTo(pts[^1]) > 1e-4)
                    pts.Add(seg.End);
                curr = seg.End;
            }
            else
            {
                FlattenCubicRecursive(curr, seg.Control1, seg.Control2, seg.End, flatnessMm, depth: 0, pts);
                curr = seg.End;
            }
        }

        // Closed ring: drop duplicate closing point matching pts[0]
        while (pts.Count > 3 && pts[^1].DistanceTo(pts[0]) <= 1e-3)
            pts.RemoveAt(pts.Count - 1);

        return pts;
    }

    // ==================== CORE POTRACE PIPELINE (SELINGER) ====================

    private static RawCurve RunPotraceOnGridLoop(List<IntPt> pt, double alphaMax, double optTolerance)
    {
        pt = RotateLoopToBestCornerStart(pt);
        var sums = CalcSums(pt);
        var lon = CalcLon(pt);
        var po = BestPolygon(pt, lon, sums);
        var adjustedVerts = AdjustVertices(pt, po, sums);
        var smoothCurve = SmoothPolygonToCurve(adjustedVerts, alphaMax, useAngleCornerRule: false);
        return OptiCurve(smoothCurve, optTolerance);
    }

    /// <summary>
    /// Rotates the closed grid loop so index 0 lands on a true direction-change corner with the longest
    /// straight adjacent runs (so BestPolygon never anchors po[0] mid-edge 1px off a true 90° corner!).
    /// </summary>
    private static List<IntPt> RotateLoopToBestCornerStart(List<IntPt> pt)
    {
        int n = pt.Count;
        if (n < 4)
            return pt;

        // Precompute run lengths of each straight horizontal/vertical segment
        int bestIdx = 0;
        int bestScore = -1;

        for (int i = 0; i < n; i++)
        {
            var prev = pt[(i - 1 + n) % n];
            var curr = pt[i];
            var next = pt[(i + 1) % n];
            int dx1 = curr.X - prev.X, dy1 = curr.Y - prev.Y;
            int dx2 = next.X - curr.X, dy2 = next.Y - curr.Y;
            if (dx1 == dx2 && dy1 == dy2)
                continue; // mid-edge straight point, not a turn

            // Walk backward & forward to measure straight run lengths meeting at this turn
            int runBack = 1;
            while (runBack < n)
            {
                var a = pt[(i - runBack - 1 + n) % n];
                var b = pt[(i - runBack + n) % n];
                if (b.X - a.X != dx1 || b.Y - a.Y != dy1) break;
                runBack++;
            }

            int runFwd = 1;
            while (runFwd < n)
            {
                var a = pt[(i + runFwd) % n];
                var b = pt[(i + runFwd + 1) % n];
                if (b.X - a.X != dx2 || b.Y - a.Y != dy2) break;
                runFwd++;
            }

            int score = Math.Min(runBack, runFwd) * 4 + (runBack + runFwd);
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        if (bestIdx == 0)
            return pt;

        var rotated = new List<IntPt>(n);
        for (int k = 0; k < n; k++)
            rotated.Add(pt[(bestIdx + k) % n]);
        return rotated;
    }

    private static PrefixSum[] CalcSums(List<IntPt> pt)
    {
        int n = pt.Count;
        int x0 = pt[0].X;
        int y0 = pt[0].Y;
        var sums = new PrefixSum[n + 1];
        sums[0] = new PrefixSum(0, 0, 0, 0, 0);

        for (int i = 0; i < n; i++)
        {
            double x = pt[i].X - x0;
            double y = pt[i].Y - y0;
            var prev = sums[i];
            sums[i + 1] = new PrefixSum(
                prev.X + x,
                prev.Y + y,
                prev.X2 + x * x,
                prev.XY + x * y,
                prev.Y2 + y * y);
        }

        return sums;
    }

    private static int[] CalcLon(List<IntPt> pt)
    {
        int n = pt.Count;
        var nc = new int[n];
        var pivk = new int[n];

        // 1. Find next index where the step direction changes (turns)
        int k = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            if (pt[i].X != pt[k].X && pt[i].Y != pt[k].Y)
                k = i + 1;
            nc[i] = k;
        }

        // 2. Constraint cone walk for each vertex i
        var dirCount = new int[4];
        for (int i = n - 1; i >= 0; i--)
        {
            dirCount[0] = dirCount[1] = dirCount[2] = dirCount[3] = 0;
            int d0 = (3 + 3 * (pt[Mod(i + 1, n)].X - pt[i].X) + (pt[Mod(i + 1, n)].Y - pt[i].Y)) / 2;
            dirCount[d0]++;

            var c0 = new IntPt(0, 0);
            var c1 = new IntPt(0, 0);
            k = nc[i];
            int k1 = i;
            bool foundPivot = false;

            while (true)
            {
                int dir = (3 + 3 * Sign(pt[k].X - pt[k1].X) + Sign(pt[k].Y - pt[k1].Y)) / 2;
                dirCount[dir]++;

                if (dirCount[0] > 0 && dirCount[1] > 0 && dirCount[2] > 0 && dirCount[3] > 0)
                {
                    pivk[i] = k1;
                    foundPivot = true;
                    break;
                }

                var cur = new IntPt(pt[k].X - pt[i].X, pt[k].Y - pt[i].Y);

                // Violates constraint cone?
                if (XProd(c0, cur) < 0 || XProd(c1, cur) > 0)
                    break;

                if (Math.Abs(cur.X) > 1 || Math.Abs(cur.Y) > 1)
                {
                    var off0 = new IntPt(
                        cur.X + ((cur.Y >= 0 && (cur.Y > 0 || cur.X < 0)) ? 1 : -1),
                        cur.Y + ((cur.X <= 0 && (cur.X < 0 || cur.Y < 0)) ? 1 : -1));
                    if (XProd(c0, off0) >= 0)
                        c0 = off0;

                    var off1 = new IntPt(
                        cur.X + ((cur.Y <= 0 && (cur.Y < 0 || cur.X < 0)) ? 1 : -1),
                        cur.Y + ((cur.X >= 0 && (cur.X > 0 || cur.Y < 0)) ? 1 : -1));
                    if (XProd(c1, off1) <= 0)
                        c1 = off1;
                }

                k1 = k;
                k = nc[k1];
                if (!Cyclic(k, i, k1))
                    break;
            }

            if (!foundPivot)
            {
                int dkX = Sign(pt[k].X - pt[k1].X);
                int dkY = Sign(pt[k].Y - pt[k1].Y);
                var cur = new IntPt(pt[k1].X - pt[i].X, pt[k1].Y - pt[i].Y);
                var dk = new IntPt(dkX, dkY);

                int a = XProd(c0, cur);
                int b = XProd(c0, dk);
                int c = XProd(c1, cur);
                int d = XProd(c1, dk);

                int j = 10_000_000;
                if (b < 0) j = FloorDiv(a, -b);
                if (d > 0) j = Math.Min(j, FloorDiv(-c, d));

                pivk[i] = Mod(k1 + j, n);
            }
        }

        // 3. Enforce cyclic monotonicity to produce lon[0..n-1]
        var lon = new int[n];
        int jLast = pivk[n - 1];
        lon[n - 1] = jLast;
        for (int i = n - 2; i >= 0; i--)
        {
            if (Cyclic(i + 1, pivk[i], jLast))
                jLast = pivk[i];
            lon[i] = jLast;
        }

        for (int i = n - 1; Cyclic(Mod(i + 1, n), jLast, lon[i]); i--)
        {
            lon[i] = jLast;
            if (i == 0) break;
        }

        return lon;
    }

    private static double Penalty3(List<IntPt> pt, PrefixSum[] sums, int i, int j)
    {
        int n = pt.Count;
        int r = 0;
        if (j >= n)
        {
            j -= n;
            r = 1;
        }

        double x, y, x2, xy, y2, k;
        if (r == 0)
        {
            x = sums[j + 1].X - sums[i].X;
            y = sums[j + 1].Y - sums[i].Y;
            x2 = sums[j + 1].X2 - sums[i].X2;
            xy = sums[j + 1].XY - sums[i].XY;
            y2 = sums[j + 1].Y2 - sums[i].Y2;
            k = j + 1 - i;
        }
        else
        {
            x = sums[j + 1].X - sums[i].X + sums[n].X;
            y = sums[j + 1].Y - sums[i].Y + sums[n].Y;
            x2 = sums[j + 1].X2 - sums[i].X2 + sums[n].X2;
            xy = sums[j + 1].XY - sums[i].XY + sums[n].XY;
            y2 = sums[j + 1].Y2 - sums[i].Y2 + sums[n].Y2;
            k = j + 1 - i + n;
        }

        double px = (pt[i].X + pt[j].X) * 0.5 - pt[0].X;
        double py = (pt[i].Y + pt[j].Y) * 0.5 - pt[0].Y;
        double ey = pt[j].X - pt[i].X;
        double ex = -(pt[j].Y - pt[i].Y);

        double a = (x2 - 2.0 * x * px) / k + px * px;
        double b = (xy - x * py - y * px) / k + px * py;
        double c = (y2 - 2.0 * y * py) / k + py * py;

        double s = ex * ex * a + 2.0 * ex * ey * b + ey * ey * c;
        return Math.Sqrt(Math.Max(0.0, s));
    }

    private static int[] BestPolygon(List<IntPt> pt, int[] lon, PrefixSum[] sums)
    {
        int n = pt.Count;
        var clip0 = new int[n];
        var clip1 = new int[n + 1];
        var seg0 = new int[n + 1];
        var seg1 = new int[n + 1];

        for (int i = 0; i < n; i++)
        {
            int c = Mod(lon[Mod(i - 1, n)] - 1, n);
            if (c == i) c = Mod(i + 1, n);
            clip0[i] = c < i ? n : c;
        }

        int j = 1;
        for (int i = 0; i < n; i++)
        {
            while (j <= clip0[i])
            {
                clip1[j] = i;
                j++;
            }
        }

        int idx = 0;
        int m = 0;
        for (; idx < n; m++)
        {
            seg0[m] = idx;
            idx = clip0[idx];
        }
        seg0[m] = n;

        idx = n;
        for (int s = m; s > 0; s--)
        {
            seg1[s] = idx;
            idx = clip1[idx];
        }
        seg1[0] = 0;

        var pen = new double[n + 1];
        var prev = new int[n + 1];
        pen[0] = 0.0;

        for (int s = 1; s <= m; s++)
        {
            for (int i = seg1[s]; i <= seg0[s]; i++)
            {
                double best = -1.0;
                int bestK = seg0[s - 1];
                for (int k = seg0[s - 1]; k >= clip1[i]; k--)
                {
                    double thisPen = Penalty3(pt, sums, k, i) + pen[k];
                    if (best < 0.0 || thisPen < best)
                    {
                        best = thisPen;
                        bestK = k;
                    }
                }
                pen[i] = best;
                prev[i] = bestK;
            }
        }

        var po = new int[m];
        for (int i = n, s = m - 1; i > 0 && s >= 0; s--)
        {
            i = prev[i];
            po[s] = i;
        }

        return po;
    }

    private static DPt[] AdjustVertices(List<IntPt> pt, int[] po, PrefixSum[] sums)
    {
        int n = pt.Count;
        int m = po.Length;
        int x0 = pt[0].X;
        int y0 = pt[0].Y;

        var ctr = new DPt[m];
        var dir = new DPt[m];
        var q = new QuadForm[m];

        for (int i = 0; i < m; i++)
        {
            int j = po[(i + 1) % m];
            j = Mod(j - po[i], n) + po[i];
            PointSlope(sums, n, po[i], j, out ctr[i], out dir[i]);
        }

        for (int i = 0; i < m; i++)
        {
            q[i] = new QuadForm();
            double d = dir[i].X * dir[i].X + dir[i].Y * dir[i].Y;
            if (d > 1e-12)
            {
                double v0 = dir[i].Y;
                double v1 = -dir[i].X;
                double v2 = -v0 * ctr[i].X - v1 * ctr[i].Y;
                double invD = 1.0 / d;
                q[i].AddOuter(v0 * Math.Sqrt(invD), v1 * Math.Sqrt(invD), v2 * Math.Sqrt(invD));
            }
        }

        var verts = new DPt[m];
        for (int i = 0; i < m; i++)
        {
            var s = new DPt(pt[po[i]].X - x0, pt[po[i]].Y - y0);
            var Q = new QuadForm();
            Q.Add(q[(i - 1 + m) % m]);
            Q.Add(q[i]);

            DPt w;
            while (true)
            {
                double det = Q.Data[0, 0] * Q.Data[1, 1] - Q.Data[0, 1] * Q.Data[1, 0];
                if (Math.Abs(det) > 1e-9)
                {
                    w = new DPt(
                        (-Q.Data[0, 2] * Q.Data[1, 1] + Q.Data[1, 2] * Q.Data[0, 1]) / det,
                        (Q.Data[0, 2] * Q.Data[1, 0] - Q.Data[1, 2] * Q.Data[0, 0]) / det);
                    break;
                }

                // Singular matrix: add small orthogonal constraint toward s
                double v0, v1;
                if (Q.Data[0, 0] > Q.Data[1, 1])
                {
                    v0 = -Q.Data[0, 1];
                    v1 = Q.Data[0, 0];
                }
                else if (Math.Abs(Q.Data[1, 1]) > 1e-12)
                {
                    v0 = -Q.Data[1, 1];
                    v1 = Q.Data[1, 0];
                }
                else
                {
                    w = s;
                    break;
                }

                double len = Math.Sqrt(v0 * v0 + v1 * v1);
                if (len < 1e-12)
                {
                    w = s;
                    break;
                }
                v0 /= len; v1 /= len;
                double v2 = -v0 * s.X - v1 * s.Y;
                Q.AddOuter(v0, v1, v2);
            }

            double dx = Math.Abs(w.X - s.X);
            double dy = Math.Abs(w.Y - s.Y);
            if (dx <= 0.5 && dy <= 0.5)
            {
                verts[i] = new DPt(w.X + x0, w.Y + y0);
                continue;
            }

            // Clamp optimal solution to the ±0.5 pixel square around s
            double minVal = Q.Eval(s);
            double minX = s.X, minY = s.Y;

            // Check the 4 boundary lines of the square [s.X - 0.5, s.X + 0.5] x [s.Y - 0.5, s.Y + 0.5]
            if (Math.Abs(Q.Data[0, 0]) > 1e-12)
            {
                for (int z = 0; z < 2; z++)
                {
                    double cy = s.Y - 0.5 + z;
                    double cx = -(Q.Data[0, 1] * cy + Q.Data[0, 2]) / Q.Data[0, 0];
                    if (Math.Abs(cx - s.X) <= 0.5)
                    {
                        double cand = Q.Eval(new DPt(cx, cy));
                        if (cand < minVal) { minVal = cand; minX = cx; minY = cy; }
                    }
                }
            }

            if (Math.Abs(Q.Data[1, 1]) > 1e-12)
            {
                for (int z = 0; z < 2; z++)
                {
                    double cx = s.X - 0.5 + z;
                    double cy = -(Q.Data[1, 0] * cx + Q.Data[1, 2]) / Q.Data[1, 1];
                    if (Math.Abs(cy - s.Y) <= 0.5)
                    {
                        double cand = Q.Eval(new DPt(cx, cy));
                        if (cand < minVal) { minVal = cand; minX = cx; minY = cy; }
                    }
                }
            }

            // Check the 4 corners of the ±0.5 square
            for (int lx = 0; lx < 2; lx++)
            {
                for (int ly = 0; ly < 2; ly++)
                {
                    double cx = s.X - 0.5 + lx;
                    double cy = s.Y - 0.5 + ly;
                    double cand = Q.Eval(new DPt(cx, cy));
                    if (cand < minVal) { minVal = cand; minX = cx; minY = cy; }
                }
            }

            verts[i] = new DPt(minX + x0, minY + y0);
        }

        return verts;
    }

    private static void PointSlope(PrefixSum[] sums, int n, int i, int j, out DPt ctr, out DPt dir)
    {
        int r = 0;
        while (j >= n) { j -= n; r++; }
        while (i >= n) { i -= n; r--; }
        while (j < 0) { j += n; r--; }
        while (i < 0) { i += n; r++; }

        double x = sums[j + 1].X - sums[i].X + r * sums[n].X;
        double y = sums[j + 1].Y - sums[i].Y + r * sums[n].Y;
        double x2 = sums[j + 1].X2 - sums[i].X2 + r * sums[n].X2;
        double xy = sums[j + 1].XY - sums[i].XY + r * sums[n].XY;
        double y2 = sums[j + 1].Y2 - sums[i].Y2 + r * sums[n].Y2;
        double k = j + 1 - i + r * n;

        double cx = x / k;
        double cy = y / k;
        ctr = new DPt(cx, cy);

        double a = (x2 - x * x / k) / k;
        double b = (xy - x * y / k) / k;
        double c = (y2 - y * y / k) / k;

        // Principal eigenvector of covariance matrix [[a, b], [b, c]]
        double lambda2 = 0.5 * (a + c + Math.Sqrt((a - c) * (a - c) + 4.0 * b * b));
        a -= lambda2;
        c -= lambda2;

        double l;
        if (Math.Abs(a) >= Math.Abs(c))
        {
            l = Math.Sqrt(a * a + b * b);
            dir = l > 1e-12 ? new DPt(-b / l, a / l) : new DPt(1, 0);
        }
        else
        {
            l = Math.Sqrt(c * c + b * b);
            dir = l > 1e-12 ? new DPt(-c / l, b / l) : new DPt(0, 1);
        }
    }

    private static RawCurve SmoothPolygonToCurve(DPt[] verts, double alphaMax, bool useAngleCornerRule)
    {
        int m = verts.Length;
        var curve = new RawCurve
        {
            Count = m,
            IsCorner = new bool[m],
            Vertex = new DPt[m],
            C0 = new DPt[m],
            C1 = new DPt[m],
            C2 = new DPt[m],
            Alpha = new double[m],
            Alpha0 = new double[m],
            Beta = new double[m]
        };

        for (int i = 0; i < m; i++)
            curve.Vertex[i] = verts[i];

        for (int i = 0; i < m; i++)
        {
            int j = (i + 1) % m;
            int k = (i + 2) % m;
            var p4 = Interval(0.5, verts[k], verts[j]);

            double alpha;
            if (useAngleCornerRule)
            {
                // Vector-space offset polygon: preserve sharp corners and compute exact circular-arc Bézier alpha for smooth curves.
                var vIn = verts[j] - verts[i];
                var vOut = verts[k] - verts[j];
                double l1 = Math.Sqrt(vIn.X * vIn.X + vIn.Y * vIn.Y);
                double l2 = Math.Sqrt(vOut.X * vOut.X + vOut.Y * vOut.Y);
                double turnRad = 0.0;
                double turnDeg = 0.0;
                if (l1 > 1e-9 && l2 > 1e-9)
                {
                    double dot = Math.Clamp((vIn.X * vOut.X + vIn.Y * vOut.Y) / (l1 * l2), -1.0, 1.0);
                    turnRad = Math.Acos(dot);
                    turnDeg = turnRad * (180.0 / Math.PI);
                }

                // Short chord pairs (< 0.30 mm in unitScale=10) from rounded corners need a higher turn threshold to stay smooth.
                double sharpDeg = Math.Clamp(26.0 * alphaMax, 18.0, 42.0);
                if (l1 < 3.0 && l2 < 3.0)
                    sharpDeg = Math.Max(sharpDeg, 45.0);

                if (turnDeg >= sharpDeg)
                {
                    alpha = alphaMax + 0.35;
                }
                else
                {
                    double halfTheta = turnRad * 0.5;
                    double arcAlpha = halfTheta > 1e-4 && halfTheta < Math.PI * 0.49
                        ? (4.0 / 3.0) * (Math.Tan(halfTheta * 0.5) / Math.Tan(halfTheta))
                        : (2.0 / 3.0);
                    alpha = Math.Clamp(arcAlpha, 0.55, 1.0);
                }
            }
            else
            {
                // Exact Selinger Potrace alpha formula on optimal integer-band polygon
                double denom = DDenom(verts[i], verts[k]);
                double dd = denom > 1e-12 ? Math.Abs(DPara(verts[i], verts[j], verts[k]) / denom) : 4.0;
                alpha = dd > 1.0 ? (1.0 - 1.0 / dd) : 0.0;
                alpha /= 0.75; // (4/3) * (1 - 1/dd)
            }

            curve.Alpha0[j] = alpha;

            if (alpha >= alphaMax)
            {
                curve.IsCorner[j] = true;
                curve.C0[j] = verts[j];
                curve.C1[j] = verts[j];
                curve.C2[j] = p4;
                curve.Alpha[j] = alpha;
            }
            else
            {
                double clamped = Math.Clamp(alpha, 0.55, 1.0);
                double d = 0.5 + 0.5 * clamped;
                curve.IsCorner[j] = false;
                curve.C0[j] = Interval(d, verts[i], verts[j]);
                curve.C1[j] = Interval(d, verts[k], verts[j]);
                curve.C2[j] = p4;
                curve.Alpha[j] = clamped;
            }

            curve.Beta[j] = 0.5;
        }

        return curve;
    }

    /// <summary>
    /// Exact Selinger Potrace Global Dynamic Programming curve optimizer (`opticurve`):
    /// Merges consecutive monotone-convex Cubic Bézier segments into single sweeping Cubic Béziers
    /// within <paramref name="optTolerance"/>, eliminating S-wobble and cutting node count by 60–85%.
    /// </summary>
    private static RawCurve OptiCurve(RawCurve curve, double optTolerance)
    {
        int m = curve.Count;
        if (m < 3 || optTolerance <= 1e-6)
            return curve;

        var vert = curve.Vertex;
        var pt = new int[m + 1];
        var pen = new double[m + 1];
        var len = new int[m + 1];
        var opt = new (double Pen, DPt C0, DPt C1, double T, double S, double Alpha)[m + 1];

        var convc = new int[m];
        var areac = new double[m + 1];

        // 1. Precompute convexity sign at each vertex & cumulative enclosed area
        for (int i = 0; i < m; i++)
        {
            if (!curve.IsCorner[i])
                convc[i] = Sign(DPara(vert[(i - 1 + m) % m], vert[i], vert[(i + 1) % m]));
            else
                convc[i] = 0;
        }

        double area = 0.0;
        areac[0] = 0.0;
        var p0 = curve.Vertex[0];
        for (int i = 0; i < m; i++)
        {
            int i1 = (i + 1) % m;
            if (!curve.IsCorner[i1])
            {
                double a = curve.Alpha[i1];
                area += 0.3 * a * (4.0 - a) * DPara(curve.C2[i], vert[i1], curve.C2[i1]) * 0.5;
                area += DPara(p0, curve.C2[i], curve.C2[i1]) * 0.5;
            }
            areac[i + 1] = area;
        }

        // 2. Global DP minimizing (segmentCount, penalty)
        pt[0] = -1;
        pen[0] = 0.0;
        len[0] = 0;

        for (int j = 1; j <= m; j++)
        {
            // Default: keep segment j-1 unmerged
            pt[j] = j - 1;
            pen[j] = pen[j - 1];
            len[j] = len[j - 1] + 1;

            for (int i = j - 2; i >= 0; i--)
            {
                if (!TryOptiPenalty(curve, i, Mod(j, m), convc, areac, optTolerance, out var cand))
                    break;

                int candLen = len[i] + 1;
                double candPen = pen[i] + cand.Pen;
                if (candLen < len[j] || (candLen == len[j] && candPen < pen[j]))
                {
                    pt[j] = i;
                    pen[j] = candPen;
                    len[j] = candLen;
                    opt[j] = cand;
                }
            }
        }

        int om = len[m];
        var outCurve = new RawCurve
        {
            Count = om,
            IsCorner = new bool[om],
            Vertex = new DPt[om],
            C0 = new DPt[om],
            C1 = new DPt[om],
            C2 = new DPt[om],
            Alpha = new double[om],
            Alpha0 = new double[om],
            Beta = new double[om]
        };

        var sArr = new double[om];
        var tArr = new double[om];

        int curr = m;
        for (int i = om - 1; i >= 0; i--)
        {
            int prevIdx = pt[curr];
            int cMod = Mod(curr, m);
            if (prevIdx == curr - 1)
            {
                outCurve.IsCorner[i] = curve.IsCorner[cMod];
                outCurve.C0[i] = curve.C0[cMod];
                outCurve.C1[i] = curve.C1[cMod];
                outCurve.C2[i] = curve.C2[cMod];
                outCurve.Vertex[i] = curve.Vertex[cMod];
                outCurve.Alpha[i] = curve.Alpha[cMod];
                outCurve.Alpha0[i] = curve.Alpha0[cMod];
                outCurve.Beta[i] = curve.Beta[cMod];
                sArr[i] = 1.0;
                tArr[i] = 1.0;
            }
            else
            {
                outCurve.IsCorner[i] = false;
                outCurve.C0[i] = opt[curr].C0;
                outCurve.C1[i] = opt[curr].C1;
                outCurve.C2[i] = curve.C2[cMod];
                outCurve.Vertex[i] = Interval(opt[curr].S, curve.C2[cMod], vert[cMod]);
                outCurve.Alpha[i] = opt[curr].Alpha;
                outCurve.Alpha0[i] = opt[curr].Alpha;
                sArr[i] = opt[curr].S;
                tArr[i] = opt[curr].T;
            }

            curr = prevIdx;
        }

        for (int i = 0; i < om; i++)
        {
            int i1 = (i + 1) % om;
            double denom = sArr[i] + tArr[i1];
            outCurve.Beta[i] = denom > 1e-12 ? sArr[i] / denom : 0.5;
        }

        return outCurve;
    }

    private static bool TryOptiPenalty(
        RawCurve curve,
        int i,
        int j,
        int[] convc,
        double[] areac,
        double optTolerance,
        out (double Pen, DPt C0, DPt C1, double T, double S, double Alpha) res)
    {
        res = default;
        int m = curve.Count;
        if (i == j) return false;

        int k = i;
        int i1 = (i + 1) % m;
        int k1 = (k + 1) % m;
        int conv = convc[k1];
        if (conv == 0) return false;

        double d = Dist(curve.Vertex[i], curve.Vertex[i1]);
        for (k = k1; k != j; k = k1)
        {
            k1 = (k + 1) % m;
            int k2 = (k + 2) % m;
            if (convc[k1] != conv) return false;
            if (Sign(CProd(curve.Vertex[i], curve.Vertex[i1], curve.Vertex[k1], curve.Vertex[k2])) != conv) return false;
            if (IProd1(curve.Vertex[i], curve.Vertex[i1], curve.Vertex[k1], curve.Vertex[k2]) < d * Dist(curve.Vertex[k1], curve.Vertex[k2]) * -0.999847695156)
                return false;
        }

        var p0 = curve.C2[Mod(i, m)];
        var p1 = curve.Vertex[Mod(i + 1, m)];
        var p2 = curve.Vertex[Mod(j, m)];
        var p3 = curve.C2[Mod(j, m)];

        double area = areac[j] - areac[i];
        area -= DPara(curve.Vertex[0], curve.C2[i], curve.C2[j]) * 0.5;
        if (i >= j) area += areac[m];

        double A1 = DPara(p0, p1, p2);
        double A2 = DPara(p0, p1, p3);
        double A3 = DPara(p0, p2, p3);
        double A4 = A1 + A3 - A2;

        if (Math.Abs(A2 - A1) < 1e-12) return false;

        double t = A3 / (A3 - A4);
        double s = A2 / (A2 - A1);
        if (t <= 1e-6 || s <= 1e-6) return false;

        double A = A2 * t * 0.5;
        if (Math.Abs(A) < 1e-12) return false;

        double R = area / A;
        double disc = 4.0 - R / 0.3;
        if (disc < 0.0) return false;

        double alpha = 2.0 - Math.Sqrt(disc);
        if (alpha <= 0.05 || alpha > 1.35) return false;

        var c0 = Interval(t * alpha, p0, p1);
        var c1 = Interval(s * alpha, p3, p2);
        double resAlpha = alpha;
        double resT = t;
        double resS = s;

        p1 = c0;
        p2 = c1;

        double pen = 0.0;

        // Verify deviation at every intermediate curve endpoint
        for (k = (i + 1) % m; k != j; k = k1)
        {
            k1 = (k + 1) % m;
            double tt = Tangent(p0, p1, p2, p3, curve.Vertex[k], curve.Vertex[k1]);
            if (tt < -0.5) return false;
            var pt = EvalBezier(tt, p0, p1, p2, p3);
            double dd = Dist(curve.Vertex[k], curve.Vertex[k1]);
            if (dd < 1e-12) return false;
            double d1 = DPara(curve.Vertex[k], curve.Vertex[k1], pt) / dd;
            if (Math.Abs(d1) > optTolerance) return false;
            if (IProd(curve.Vertex[k], curve.Vertex[k1], pt) < 0 || IProd(curve.Vertex[k1], curve.Vertex[k], pt) < 0)
                return false;
            pen += d1 * d1;
        }

        // Verify deviation at every intermediate vertex
        for (k = i; k != j; k = k1)
        {
            k1 = (k + 1) % m;
            double tt = Tangent(p0, p1, p2, p3, curve.C2[k], curve.C2[k1]);
            if (tt < -0.5) return false;
            var pt = EvalBezier(tt, p0, p1, p2, p3);
            double dd = Dist(curve.C2[k], curve.C2[k1]);
            if (dd < 1e-12) return false;
            double d1 = DPara(curve.C2[k], curve.C2[k1], pt) / dd;
            double d2 = DPara(curve.C2[k], curve.C2[k1], curve.Vertex[k1]) / dd;
            d2 *= 0.75 * curve.Alpha[k1];
            if (d2 < 0) { d1 = -d1; d2 = -d2; }
            if (d1 < d2 - optTolerance) return false;
            if (d1 < d2) pen += (d1 - d2) * (d1 - d2);
        }

        res = (pen, c0, c1, resT, resS, resAlpha);
        return true;
    }

    // ==================== CRACK-EDGE LOOP TRACER (Y-UP INTEGER GRID) ====================

    private static List<List<IntPt>> TraceClosedCrackLoopsYUp(bool[] mask, int pw, int ph, int pixelHeight)
    {
        var edges = new Dictionary<long, List<long>>(pw * 4);
        static long Pack(int x, int y) => ((long)x << 32) | (uint)y;
        static IntPt Unpack(long k) => new((int)(k >> 32), (int)(uint)k);

        void AddEdge(int x0, int y0, int x1, int y1)
        {
            long k0 = Pack(x0, y0);
            long k1 = Pack(x1, y1);
            if (!edges.TryGetValue(k0, out var list))
            {
                list = new List<long>(2);
                edges[k0] = list;
            }
            list.Add(k1);
        }

        // Convert padded image pixel (x in 1..pw-2, y in 1..ph-2) -> Y-up grid cell [gx..gx+1] x [gy..gy+1]
        // where gx = x - 1 ∈ [0..W-1], gy = pixelHeight - y ∈ [0..H-1]
        for (int y = 1; y < ph - 1; y++)
        {
            int row = y * pw;
            int gy = pixelHeight - y;
            for (int x = 1; x < pw - 1; x++)
            {
                if (!mask[row + x]) continue;
                int gx = x - 1;

                // CCW in Y-up grid: foreground is strictly on the LEFT of every directed edge!
                if (!mask[(y + 1) * pw + x]) AddEdge(gx, gy, gx + 1, gy);             // Bottom (left -> right)
                if (!mask[row + (x + 1)]) AddEdge(gx + 1, gy, gx + 1, gy + 1);        // Right (bottom -> top)
                if (!mask[(y - 1) * pw + x]) AddEdge(gx + 1, gy + 1, gx, gy + 1);     // Top (right -> left)
                if (!mask[row + (x - 1)]) AddEdge(gx, gy + 1, gx, gy);                // Left (top -> bottom)
            }
        }

        var loops = new List<List<IntPt>>();

        while (edges.Count > 0)
        {
            var first = edges.First();
            long start = first.Key;
            long curr = start;
            long next = first.Value[^1];
            first.Value.RemoveAt(first.Value.Count - 1);
            if (first.Value.Count == 0) edges.Remove(start);

            var loop = new List<IntPt>(64) { Unpack(curr) };
            var prevPt = Unpack(curr);
            curr = next;

            int guard = 0;
            int maxSteps = pw * ph * 4;
            while (curr != start && guard++ < maxSteps)
            {
                var currPt = Unpack(curr);
                loop.Add(currPt);

                if (!edges.TryGetValue(curr, out var nextList) || nextList.Count == 0)
                    break;

                int pickIdx = 0;
                if (nextList.Count > 1)
                {
                    // Prefer turning left in Y-up (keeps foreground islands cleanly separated at checkerboard touches)
                    int dxIn = currPt.X - prevPt.X;
                    int dyIn = currPt.Y - prevPt.Y;
                    int leftX = -dyIn;
                    int leftY = dxIn;
                    for (int i = 0; i < nextList.Count; i++)
                    {
                        var cand = Unpack(nextList[i]);
                        if (cand.X - currPt.X == leftX && cand.Y - currPt.Y == leftY)
                        {
                            pickIdx = i;
                            break;
                        }
                    }
                }

                long chosen = nextList[pickIdx];
                nextList.RemoveAt(pickIdx);
                if (nextList.Count == 0) edges.Remove(curr);

                prevPt = currPt;
                curr = chosen;
            }

            if (loop.Count >= 4)
                loops.Add(loop);
        }

        return loops;
    }

    // ==================== HELPER FUNCTIONS ====================

    private static (PointMm Start, List<ContourSegment> Segments) MergeCollinearLineSegments(
        PointMm start, List<ContourSegment> segs, double tolMm)
    {
        if (segs.Count <= 2)
            return (start, segs);

        // Remove zero-length segments
        var clean = new List<ContourSegment>(segs.Count);
        var curr = start;
        foreach (var s in segs)
        {
            if (!s.IsCubic && s.End.DistanceTo(curr) <= 1e-4)
                continue;
            clean.Add(s);
            curr = s.End;
        }
        if (clean.Count <= 2)
            return (start, clean);

        // Merge consecutive collinear forward LineTo segments (never collapsing 180° hairpin spikes)
        var merged = new List<ContourSegment>(clean.Count);
        var runStart = start;

        for (int i = 0; i < clean.Count; i++)
        {
            var s = clean[i];
            if (!s.IsCubic && merged.Count > 0 && !merged[^1].IsCubic)
            {
                var prevStart = merged.Count >= 2 ? merged[^2].End : runStart;
                var mid = merged[^1].End;
                var end = s.End;
                if (IsCollinearForward(prevStart, mid, end, tolMm))
                {
                    merged[^1] = ContourSegment.LineTo(end);
                    continue;
                }
            }
            merged.Add(s);
        }

        // Also check wrap-around between last LineTo and first LineTo
        if (merged.Count >= 3 && !merged[0].IsCubic && !merged[^1].IsCubic)
        {
            var prevStart = merged[^2].End;
            var mid = merged[^1].End; // == runStart
            var firstEnd = merged[0].End;
            if (IsCollinearForward(prevStart, mid, firstEnd, tolMm))
            {
                merged[^1] = ContourSegment.LineTo(firstEnd);
                merged.RemoveAt(0);
                runStart = firstEnd;
            }
        }

        return (runStart, merged);
    }

    private static bool IsCollinearForward(PointMm a, PointMm b, PointMm c, double tolMm)
    {
        if (PerpDist(b, a, c) > tolMm)
            return false;
        double dot = (b.X - a.X) * (c.X - b.X) + (b.Y - a.Y) * (c.Y - b.Y);
        return dot > 0.0;
    }

    private static List<PointMm> RemoveNearDuplicatePts(IReadOnlyList<PointMm> pts, double minDistMm)
    {
        var res = new List<PointMm>(pts.Count) { pts[0] };
        for (int i = 1; i < pts.Count; i++)
        {
            if (pts[i].DistanceTo(res[^1]) >= minDistMm)
                res.Add(pts[i]);
        }
        while (res.Count > 3 && res[^1].DistanceTo(res[0]) < minDistMm)
            res.RemoveAt(res.Count - 1);
        return res;
    }

    private static List<PointMm> SimplifyPreserveCorners(List<PointMm> pts, double epsMm, double sharpAngleDeg)
    {
        int n = pts.Count;
        if (n <= 6)
            return pts;

        // Pin genuine sharp corners using span-aware turning angle so short offset-arc chords stay smooth
        static double TurnAngleDeg(PointMm a, PointMm b, PointMm c)
        {
            double ax = b.X - a.X, ay = b.Y - a.Y;
            double bx = c.X - b.X, by = c.Y - b.Y;
            double la = Math.Sqrt(ax * ax + ay * ay);
            double lb = Math.Sqrt(bx * bx + by * by);
            if (la <= 1e-9 || lb <= 1e-9)
                return 0.0;
            double dot = Math.Clamp((ax * bx + ay * by) / (la * lb), -1.0, 1.0);
            return Math.Acos(dot) * (180.0 / Math.PI);
        }

        var cornerIdx = new List<int>();
        int maxWalk = Math.Min(6, n - 1);
        for (int i = 0; i < n; i++)
        {
            var prev = pts[(i - 1 + n) % n];
            var curr = pts[i];
            var next = pts[(i + 1) % n];
            double localDeg = TurnAngleDeg(prev, curr, next);
            if (localDeg < 22.0)
                continue;

            var prevSpan = prev;
            double backDist = 0.0;
            for (int step = 1; step <= maxWalk; step++)
            {
                var pA = pts[(i - step + 1 + n) % n];
                var pB = pts[(i - step + n) % n];
                backDist += pA.DistanceTo(pB);
                prevSpan = pB;
                if (backDist >= 0.35) break;
            }

            var nextSpan = next;
            double fwdDist = 0.0;
            for (int step = 1; step <= maxWalk; step++)
            {
                var pA = pts[(i + step - 1) % n];
                var pB = pts[(i + step) % n];
                fwdDist += pA.DistanceTo(pB);
                nextSpan = pB;
                if (fwdDist >= 0.35) break;
            }

            double spanDeg = TurnAngleDeg(prevSpan, curr, nextSpan);
            double edgeA = prev.DistanceTo(curr);
            double edgeB = curr.DistanceTo(next);
            if ((localDeg >= sharpAngleDeg && spanDeg >= sharpAngleDeg * 0.85) ||
                (edgeA >= 0.35 && edgeB >= 0.35 && localDeg >= 24.0))
            {
                cornerIdx.Add(i);
            }
        }

        if (cornerIdx.Count == 0)
        {
            // Pure smooth loop (e.g. offset circle or capsule): split at geometrically farthest opposite vertex
            int farIdx = n / 2;
            double bestDistSq = -1.0;
            var anchor = pts[0];
            for (int i = 1; i < n; i++)
            {
                double dx = pts[i].X - anchor.X;
                double dy = pts[i].Y - anchor.Y;
                double dSq = dx * dx + dy * dy;
                if (dSq > bestDistSq)
                {
                    bestDistSq = dSq;
                    farIdx = i;
                }
            }

            var h1 = SliceClosed(pts, 0, farIdx);
            var h2 = SliceClosed(pts, farIdx, 0);
            var s1 = DpOpen(h1, epsMm);
            var s2 = DpOpen(h2, epsMm);
            var merged = new List<PointMm>(s1.Count + s2.Count - 2);
            merged.AddRange(s1);
            for (int i = 1; i < s2.Count - 1; i++)
                merged.Add(s2[i]);
            return merged.Count >= 3 ? merged : pts;
        }

        var result = new List<PointMm>(n);
        for (int k = 0; k < cornerIdx.Count; k++)
        {
            var chain = SliceClosed(pts, cornerIdx[k], cornerIdx[(k + 1) % cornerIdx.Count]);
            var simplified = DpOpen(chain, epsMm);
            for (int i = 0; i < simplified.Count - 1; i++)
                result.Add(simplified[i]);
        }

        return result.Count >= 3 ? result : pts;
    }

    private static List<PointMm> SliceClosed(List<PointMm> pts, int start, int end)
    {
        int n = pts.Count;
        var res = new List<PointMm>();
        int i = start;
        while (true)
        {
            res.Add(pts[i]);
            if (res.Count > 1 && i == end)
                break;
            i = (i + 1) % n;
            if (res.Count > n + 1)
                break;
        }
        return res;
    }

    private static List<PointMm> DpOpen(List<PointMm> pts, double eps)
    {
        if (pts.Count <= 2)
            return new List<PointMm>(pts);

        double maxD = 0;
        int maxIdx = 0;
        var a = pts[0];
        var b = pts[^1];
        for (int i = 1; i < pts.Count - 1; i++)
        {
            double d = PerpDist(pts[i], a, b);
            if (d > maxD)
            {
                maxD = d;
                maxIdx = i;
            }
        }

        if (maxD > eps)
        {
            var left = DpOpen(pts.GetRange(0, maxIdx + 1), eps);
            var right = DpOpen(pts.GetRange(maxIdx, pts.Count - maxIdx), eps);
            var res = new List<PointMm>(left.Count + right.Count - 1);
            res.AddRange(left);
            for (int i = 1; i < right.Count; i++)
                res.Add(right[i]);
            return res;
        }

        return new List<PointMm> { a, b };
    }

    private static double ComputeMaxDeviationMm(IReadOnlyList<PointMm> rawPts, IReadOnlyList<PointMm> fittedPts)
    {
        int rawN = rawPts.Count;
        int fitN = fittedPts.Count;
        if (rawN == 0 || fitN < 2)
            return double.MaxValue;

        double maxDistSq = 0.0;
        int hint = 0;

        for (int i = 0; i < rawN; i++)
        {
            var p = rawPts[i];
            double bestSq = double.MaxValue;
            int bestIdx = hint;

            // Fast local window check around previous closest segment first
            int win = Math.Min(fitN, 18);
            for (int off = -win / 2; off <= win / 2; off++)
            {
                int idx = (hint + off + fitN) % fitN;
                double dSq = DistToSegmentSq(p, fittedPts[idx], fittedPts[(idx + 1) % fitN]);
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    bestIdx = idx;
                }
            }

            // If local match isn't tiny, verify globally across all fitted segments
            if (bestSq > 0.01) // > 0.1 mm
            {
                for (int j = 0; j < fitN; j++)
                {
                    double dSq = DistToSegmentSq(p, fittedPts[j], fittedPts[(j + 1) % fitN]);
                    if (dSq < bestSq)
                    {
                        bestSq = dSq;
                        bestIdx = j;
                    }
                }
            }

            hint = bestIdx;
            if (bestSq > maxDistSq)
                maxDistSq = bestSq;
        }

        return Math.Sqrt(maxDistSq);
    }

    private static double DistToSegmentSq(PointMm p, PointMm a, PointMm b)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double wx = p.X - a.X;
        double wy = p.Y - a.Y;
        double lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-12)
            return wx * wx + wy * wy;
        double t = Math.Clamp((wx * vx + wy * vy) / lenSq, 0.0, 1.0);
        double dx = p.X - (a.X + t * vx);
        double dy = p.Y - (a.Y + t * vy);
        return dx * dx + dy * dy;
    }

    private static void FlattenCubicRecursive(
        PointMm p0, PointMm p1, PointMm p2, PointMm p3, double flatnessMm, int depth, List<PointMm> output)
    {
        double flatSq = flatnessMm * flatnessMm;
        double d1Sq = DistToSegmentSq(p1, p0, p3);
        double d2Sq = DistToSegmentSq(p2, p0, p3);
        if (Math.Max(d1Sq, d2Sq) <= flatSq || depth >= 9)
        {
            if (p3.DistanceTo(output[^1]) > 1e-4)
                output.Add(p3);
            return;
        }

        var p01 = Mid(p0, p1);
        var p12 = Mid(p1, p2);
        var p23 = Mid(p2, p3);
        var p012 = Mid(p01, p12);
        var p123 = Mid(p12, p23);
        var p0123 = Mid(p012, p123);

        FlattenCubicRecursive(p0, p01, p012, p0123, flatnessMm, depth + 1, output);
        FlattenCubicRecursive(p0123, p123, p23, p3, flatnessMm, depth + 1, output);
    }

    private static PointMm Mid(PointMm a, PointMm b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    private static double PerpDist(PointMm p, PointMm a, PointMm b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq <= 1e-12) return p.DistanceTo(a);
        return Math.Abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / Math.Sqrt(lenSq);
    }

    private static double ComputeSignedAreaInt(List<IntPt> pts)
    {
        double sum = 0;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            sum += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        return 0.5 * sum;
    }

    private static int Mod(int a, int n) => a >= n ? a % n : (a >= 0 ? a : n - 1 - (-1 - a) % n);
    private static int FloorDiv(int a, int n) => a >= 0 ? a / n : -1 - (-1 - a) / n;
    private static int Sign(int x) => x > 0 ? 1 : (x < 0 ? -1 : 0);
    private static int Sign(double x) => x > 0 ? 1 : (x < 0 ? -1 : 0);
    private static int XProd(IntPt p1, IntPt p2) => p1.X * p2.Y - p1.Y * p2.X;
    private static bool Cyclic(int a, int b, int c) => a <= c ? (a <= b && b < c) : (a <= b || b < c);

    private static DPt Interval(double lambda, DPt a, DPt b)
        => new(a.X + lambda * (b.X - a.X), a.Y + lambda * (b.Y - a.Y));

    private static double Dist(DPt a, DPt b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DPara(DPt p0, DPt p1, DPt p2)
        => (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);

    private static double CProd(DPt p0, DPt p1, DPt p2, DPt p3)
        => (p1.X - p0.X) * (p3.Y - p2.Y) - (p3.X - p2.X) * (p1.Y - p0.Y);

    private static double IProd(DPt p0, DPt p1, DPt p2)
        => (p1.X - p0.X) * (p2.X - p0.X) + (p1.Y - p0.Y) * (p2.Y - p0.Y);

    private static double IProd1(DPt p0, DPt p1, DPt p2, DPt p3)
        => (p1.X - p0.X) * (p3.X - p2.X) + (p1.Y - p0.Y) * (p3.Y - p2.Y);

    private static double DDenom(DPt p0, DPt p2)
    {
        double rx = -Sign(p2.Y - p0.Y);
        double ry = Sign(p2.X - p0.X);
        return ry * (p2.X - p0.X) - rx * (p2.Y - p0.Y);
    }

    private static DPt EvalBezier(double t, DPt p0, DPt p1, DPt p2, DPt p3)
    {
        double s = 1.0 - t;
        double s2 = s * s, t2 = t * t;
        return new DPt(
            s2 * s * p0.X + 3.0 * s2 * t * p1.X + 3.0 * t2 * s * p2.X + t2 * t * p3.X,
            s2 * s * p0.Y + 3.0 * s2 * t * p1.Y + 3.0 * t2 * s * p2.Y + t2 * t * p3.Y);
    }

    private static double Tangent(DPt p0, DPt p1, DPt p2, DPt p3, DPt q0, DPt q1)
    {
        double A = CProd(p0, p1, q0, q1);
        double B = CProd(p1, p2, q0, q1);
        double C = CProd(p2, p3, q0, q1);

        double a = A - 2.0 * B + C;
        double b = -2.0 * A + 2.0 * B;
        double c = A;

        if (Math.Abs(a) < 1e-12)
        {
            if (Math.Abs(b) < 1e-12)
                return -1.0;
            double r = -c / b;
            return (r >= 0.0 && r <= 1.0) ? r : -1.0;
        }

        double d = b * b - 4.0 * a * c;
        if (d < 0.0)
            return -1.0;

        double s = Math.Sqrt(d);
        double r1 = (-b + s) / (2.0 * a);
        double r2 = (-b - s) / (2.0 * a);

        if (r1 >= 0.0 && r1 <= 1.0) return r1;
        if (r2 >= 0.0 && r2 <= 1.0) return r2;
        return -1.0;
    }
}
