using System.Reflection;
using Clipper2Lib;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class NestingSpeedOptimizationTests
{
    private const double ClipperScale = 1000.0;

    [Fact]
    public void PikachuLikeHighVertex_SpacingZero_OptimizedHasZeroBladeOverlapAndPreservesOriginalCutContours()
    {
        var design = CreatePikachuLikeDesign(hasAlphaTransparency: false, withOpaqueMaskInsideOnly: false, quantity: 1);
        int originalVerts = design.CutContoursMm[0].Points.Count;
        Assert.True(originalVerts >= 800, $"Expected >= 800 vertices, got {originalVerts}");

        var paper = CreatePaper320x420();
        var optimized = AutoNestingEngine.Nest(
            new[] { design },
            CreateOptions(paper, spacingMm: 0.0, fillSingleSheet: true, enableSpeedOptimization: true));

        Assert.True(optimized.UsedSpeedOptimization);
        Assert.True(optimized.TotalPlacedCount >= 20, $"Expected >= 20 stickers on 320x420, got {optimized.TotalPlacedCount}");
        Assert.True(optimized.ElapsedMilliseconds < 10_000,
            $"Optimized 924-vertex Pikachu nesting took {optimized.ElapsedMilliseconds} ms (expected < 10000 ms).");

        var placements = optimized.Sheets[0].Placements;
        foreach (var pl in placements)
            Assert.Equal(originalVerts, pl.CutPathsMm[0].Points.Count);

        // Verify ZERO blade overlap across every pair using full-vertex original cut contours
        AssertZeroBladeOverlapAcrossPlacements(placements);

        // Verify A/B count parity against unoptimized mode on a compact sheet (231 vertices >= 200 threshold, fast unoptimized baseline)
        var abDesign = CreatePikachuLikeDesign(
            hasAlphaTransparency: false,
            withOpaqueMaskInsideOnly: false,
            quantity: 1,
            targetSubdivisionsPerEdge: 7);
        Assert.True(abDesign.CutContoursMm[0].Points.Count >= 200);

        var compactPaper = CreatePaper190x170();
        var unoptimizedOpts = CreateOptions(compactPaper, spacingMm: 0.0, fillSingleSheet: true, enableSpeedOptimization: false);
        unoptimizedOpts.AutoClipNeighborIntrusion = false;
        var optimizedCompactOpts = CreateOptions(compactPaper, spacingMm: 0.0, fillSingleSheet: true, enableSpeedOptimization: true);
        optimizedCompactOpts.AutoClipNeighborIntrusion = false;

        var unoptimizedCompact = AutoNestingEngine.Nest(new[] { abDesign }, unoptimizedOpts);
        var optimizedCompact = AutoNestingEngine.Nest(new[] { abDesign }, optimizedCompactOpts);

        Assert.False(unoptimizedCompact.UsedSpeedOptimization);
        Assert.True(optimizedCompact.UsedSpeedOptimization);
        Assert.Equal(unoptimizedCompact.TotalPlacedCount, optimizedCompact.TotalPlacedCount);
    }

    [Fact]
    public void PikachuLikeHighVertex_SpacingPositive_TrueClearanceWithinTolerance()
    {
        var design = CreatePikachuLikeDesign(hasAlphaTransparency: true, withOpaqueMaskInsideOnly: true, quantity: 1);
        var paper = CreatePaper320x420();
        const double targetSpacing = 1.5;

        var optimized = AutoNestingEngine.Nest(
            new[] { design },
            CreateOptions(paper, spacingMm: targetSpacing, fillSingleSheet: true, enableSpeedOptimization: true));

        var placements = optimized.Sheets[0].Placements;
        Assert.True(placements.Count >= 16);

        double globalMinDist = double.MaxValue;
        for (int i = 0; i < placements.Count; i++)
        {
            var ptsA = placements[i].CutPathsMm[0].Points;
            var (ax0, ay0, ax1, ay1) = placements[i].GetCutBoundsMm();

            for (int j = i + 1; j < placements.Count; j++)
            {
                var (bx0, by0, bx1, by1) = placements[j].GetCutBoundsMm();
                if (bx0 > ax1 + 3.0 || bx1 < ax0 - 3.0 || by0 > ay1 + 3.0 || by1 < ay0 - 3.0)
                    continue;

                var ptsB = placements[j].CutPathsMm[0].Points;
                double d = ComputeMinDistanceBetweenPolygonsMm(ptsA, ptsB);
                if (d < globalMinDist)
                    globalMinDist = d;
            }
        }

        Assert.True(globalMinDist >= targetSpacing - 0.05,
            $"Minimum true contour clearance {globalMinDist:F4} mm violated target {targetSpacing:F2} - 0.05 mm.");
        Assert.True(globalMinDist <= targetSpacing + 0.05,
            $"Expected tight contact clearance <= {targetSpacing + 0.05:F2} mm after exact polish, got {globalMinDist:F4} mm.");
    }

    [Fact]
    public void PikachuLikeTransparentPng_SkipsNeighborVoronoiWhileKeepingPageAndMarkClip()
    {
        var design = CreatePikachuLikeDesign(hasAlphaTransparency: true, withOpaqueMaskInsideOnly: true, quantity: 1);
        var paper = CreatePaper320x420();

        // Mark avoidance OFF so placements reach near the 3 mm page edge / marks to trigger page/mark clipping checks
        var opts = CreateOptions(paper, spacingMm: 0.5, fillSingleSheet: true, enableSpeedOptimization: true);
        opts.AvoidRegistrationMarks = false;

        var optimized = AutoNestingEngine.Nest(new[] { design }, opts);

        Assert.Equal(0, optimized.ClippedNeighborCount);
        Assert.True(optimized.Sheets[0].Placements.Count > 0);
    }

    [Fact]
    public void PikachuLikeOpaqueJpg_CachedVoronoiMatchesUncachedInvariants()
    {
        var design = CreatePikachuLikeDesign(hasAlphaTransparency: false, withOpaqueMaskInsideOnly: false, quantity: 1);

        // Compact sheet for fast uncached vs cached Voronoi A/B comparison (231 vertices >= 200 threshold)
        var abDesign = CreatePikachuLikeDesign(
            hasAlphaTransparency: false,
            withOpaqueMaskInsideOnly: false,
            quantity: 1,
            targetSubdivisionsPerEdge: 7);
        Assert.True(abDesign.CutContoursMm[0].Points.Count >= 200);

        var compactPaper = CreatePaper190x170();
        var uncached = AutoNestingEngine.Nest(
            new[] { abDesign },
            CreateOptions(compactPaper, spacingMm: 1.0, fillSingleSheet: true, enableSpeedOptimization: false));

        var cachedCompact = AutoNestingEngine.Nest(
            new[] { abDesign },
            CreateOptions(compactPaper, spacingMm: 1.0, fillSingleSheet: true, enableSpeedOptimization: true));

        Assert.Equal(uncached.TotalPlacedCount, cachedCompact.TotalPlacedCount);
        Assert.Equal(uncached.ClippedNeighborCount, cachedCompact.ClippedNeighborCount);
        Assert.True(cachedCompact.ClippedNeighborCount > 0, "Expected opaque Pikachu placements to trigger neighbor bleed clipping.");

        // Full 320x420 sheet must also complete rapidly with optimized cached Voronoi & preserve clip invariants
        var fullPaper = CreatePaper320x420();
        var cached = AutoNestingEngine.Nest(
            new[] { design },
            CreateOptions(fullPaper, spacingMm: 1.0, fillSingleSheet: true, enableSpeedOptimization: true));

        Assert.True(cached.ElapsedMilliseconds < 10_000,
            $"Optimized full-sheet opaque Pikachu nesting+clipping took {cached.ElapsedMilliseconds} ms (expected < 10000 ms).");
        Assert.True(cached.ClippedNeighborCount > 0);

        var placements = cached.Sheets[0].Placements;
        const double areaScale2 = ClipperScale * ClipperScale;

        // Verify clipped artwork covers own cut contour AND never intrudes inside any neighbor's cut contour
        var cutPolys = new Paths64[placements.Count];
        var clipPolys = new Paths64[placements.Count];
        for (int i = 0; i < placements.Count; i++)
        {
            cutPolys[i] = ToPaths64(placements[i].CutPathsMm[0].Points);
            var cp = placements[i].ArtworkClipPathsMm;
            if (cp != null && cp.Count > 0)
                clipPolys[i] = ToPaths64(cp);
            else
            {
                var pl = placements[i];
                var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
                clipPolys[i] = new Paths64
                {
                    new Path64(4)
                    {
                        new((long)Math.Round(pl.ArtworkXMm * ClipperScale), (long)Math.Round(pl.ArtworkYMm * ClipperScale)),
                        new((long)Math.Round((pl.ArtworkXMm + rw) * ClipperScale), (long)Math.Round(pl.ArtworkYMm * ClipperScale)),
                        new((long)Math.Round((pl.ArtworkXMm + rw) * ClipperScale), (long)Math.Round((pl.ArtworkYMm + rh) * ClipperScale)),
                        new((long)Math.Round(pl.ArtworkXMm * ClipperScale), (long)Math.Round((pl.ArtworkYMm + rh) * ClipperScale))
                    }
                };
            }

            // Own cut contour inside print safe bounds must not be eaten away
            var missingOwn = Clipper.Difference(cutPolys[i], clipPolys[i], FillRule.NonZero);
            double missingArea = Math.Abs(Clipper.Area(missingOwn)) / areaScale2;
            Assert.True(missingArea < 0.05, $"Placement {i} clip lost {missingArea:F4} mm^2 of its own cut contour.");
        }

        for (int i = 0; i < placements.Count; i++)
        {
            var (ax0, ay0, ax1, ay1) = placements[i].GetCutBoundsMm();
            for (int j = 0; j < placements.Count; j++)
            {
                if (i == j) continue;
                var (bx0, by0, bx1, by1) = placements[j].GetCutBoundsMm();
                if (bx0 > ax1 + 12.0 || bx1 < ax0 - 12.0 || by0 > ay1 + 12.0 || by1 < ay0 - 12.0)
                    continue;

                var intrusion = Clipper.Intersect(clipPolys[i], cutPolys[j], FillRule.NonZero);
                double intrusionArea = Math.Abs(Clipper.Area(intrusion)) / areaScale2;
                Assert.True(intrusionArea < 0.05,
                    $"Placement {i} clipped artwork intruded {intrusionArea:F4} mm^2 into neighbor {j} cut contour.");
            }
        }
    }

    [Fact]
    public void MultiDesignHighVertexBitboard_SpacingZero_OptimizedHasZeroBladeOverlap()
    {
        var pika = CreatePikachuLikeDesign(hasAlphaTransparency: true, withOpaqueMaskInsideOnly: true, quantity: 14);
        var star = CreateStarLikeDesign(vertexMultiplier: 30, widthMm: 46.0, heightMm: 46.0, quantity: 14);
        var paper = CreatePaper320x420();

        var result = AutoNestingEngine.Nest(
            new[] { pika, star },
            CreateOptions(paper, spacingMm: 0.0, fillSingleSheet: false, enableSpeedOptimization: true));

        Assert.Equal(28, result.TotalPlacedCount);
        foreach (var sheet in result.Sheets)
        {
            AssertZeroBladeOverlapAcrossPlacements(sheet.Placements);
        }
    }

    [Fact]
    public void ContactEnvelopes_MatchBruteForceExactly_AcrossConcaveAndMultiPolygonShapes()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var eng = typeof(AutoNestingEngine);
        var buildEnv = eng.GetMethod("BuildPolygonContactEnvelopes", flags)!;
        var minEnv = eng.GetMethod("ComputeMinEnvelopeContactMm", flags)!;
        var minVert = eng.GetMethod("ComputeMinVerticalContactMm", flags)!;
        var minHoriz = eng.GetMethod("ComputeMinHorizontalContactMm", flags)!;

        var curvedA = CreateCurvedConcavePolygonMm(600, 42.0);
        var curvedB = curvedA.Select(p => new PointMm(42.0 - p.X, 42.0 - p.Y)).ToList();
        var star = CreateStarLikeDesign(12, 36.0, 36.0, 1).CutContoursMm[0].Points;
        var shiftedStar = star.Select(p => new PointMm(p.X + 18.0, p.Y + 6.0)).ToList();

        var pairs = new (List<List<PointMm>> A, List<List<PointMm>> B)[]
        {
            (new() { curvedA }, new() { curvedB }),
            (new() { curvedA, shiftedStar }, new() { curvedB, star })
        };

        foreach (var (polysA, polysB) in pairs)
        {
            var envA = buildEnv.Invoke(null, new object[] { polysA })!;
            var envB = buildEnv.Invoke(null, new object[] { polysB })!;
            var envType = envA.GetType();
            var upperA = envType.GetProperty("UpperX")!.GetValue(envA)!;
            var lowerB = envType.GetProperty("LowerX")!.GetValue(envB)!;
            var rightA = envType.GetProperty("RightY")!.GetValue(envA)!;
            var leftB = envType.GetProperty("LeftY")!.GetValue(envB)!;

            for (int k = -15; k <= 15; k++)
            {
                double offset = k * 2.75;
                double eV = (double)minEnv.Invoke(null, new[] { upperA, lowerB, offset })!;
                double bV = (double)minVert.Invoke(null, new object[] { polysA, polysB, offset })!;
                Assert.True(Math.Abs(eV - bV) < 1e-5, $"Vertical mismatch at offset {offset}: env={eV}, brute={bV}");

                double eH = (double)minEnv.Invoke(null, new[] { rightA, leftB, offset })!;
                double bH = (double)minHoriz.Invoke(null, new object[] { polysA, polysB, offset })!;
                Assert.True(Math.Abs(eH - bH) < 1e-5, $"Horizontal mismatch at offset {offset}: env={eH}, brute={bH}");
            }
        }
    }

    [Fact]
    public void ClosedFormSimulateLattice_MatchesIterativeSimulationExactly()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var eng = typeof(AutoNestingEngine);
        var simRow = eng.GetMethod("SimulateRowLatticeRaw", flags)!;
        var simCol = eng.GetMethod("SimulateColLatticeRaw", flags)!;

        static (int Count, double Extent) IterativeRow(
            double wA, double hA, double wB, double hB,
            double stepX, double shiftXB, double stepYAB, double stepYBA,
            bool startRowB, double printW, double printH)
        {
            int total = 0;
            double maxEndX = 0, maxEndY = 0, curY = 0;
            bool isRowB = startRowB;
            int guard = 0;
            while (guard++ < 10000)
            {
                double w = isRowB ? wB : wA;
                double h = isRowB ? hB : hA;
                if (curY + h > printH + 1e-6) break;
                double sx = isRowB ? shiftXB : 0.0;
                if (sx + w <= printW + 1e-6)
                {
                    int cols = (int)Math.Floor((printW - w - sx + 1e-6) / stepX) + 1;
                    if (cols > 0)
                    {
                        total += cols;
                        maxEndX = Math.Max(maxEndX, sx + (cols - 1) * stepX + w);
                        maxEndY = Math.Max(maxEndY, curY + h);
                    }
                }
                double dy = isRowB ? stepYBA : stepYAB;
                if (!isRowB && dy < 1e-6 && stepYBA < 1e-6) break;
                curY += dy;
                isRowB = !isRowB;
            }
            return (total, maxEndX + maxEndY);
        }

        static (int Count, double Extent) IterativeCol(
            double wA, double hA, double wB, double hB,
            double stepY, double shiftYB, double stepXAB, double stepXBA,
            bool startColB, double printW, double printH)
        {
            int total = 0;
            double maxEndX = 0, maxEndY = 0, curX = 0;
            bool isColB = startColB;
            int guard = 0;
            while (guard++ < 10000)
            {
                double w = isColB ? wB : wA;
                double h = isColB ? hB : hA;
                if (curX + w > printW + 1e-6) break;
                double sy = isColB ? shiftYB : 0.0;
                if (sy + h <= printH + 1e-6)
                {
                    int rows = (int)Math.Floor((printH - h - sy + 1e-6) / stepY) + 1;
                    if (rows > 0)
                    {
                        total += rows;
                        maxEndX = Math.Max(maxEndX, curX + w);
                        maxEndY = Math.Max(maxEndY, sy + (rows - 1) * stepY + h);
                    }
                }
                double dx = isColB ? stepXBA : stepXAB;
                if (!isColB && dx < 1e-6 && stepXBA < 1e-6) break;
                curX += dx;
                isColB = !isColB;
            }
            return (total, maxEndX + maxEndY);
        }

        var cases = new (double wA, double hA, double wB, double hB, double step, double shift, double sAB, double sBA, bool startB, double pW, double pH)[]
        {
            (40, 38, 40, 38, 37.5, 18.2, 32.1, 31.4, false, 310, 410),
            (40, 38, 42, 35, 39.0, 12.5, 29.0, 33.5, true,  310, 410),
            (32, 28, 32, 28, 34.0, 17.0, 0.0,  29.5, false, 310, 410),
            (32, 28, 32, 28, 34.0, 17.0, 0.0,  29.5, true,  310, 410),
            (50, 50, 50, 50, 50.0, 60.0, 40.0, 40.0, false, 95,  45)
        };

        foreach (var c in cases)
        {
            var rFast = ((int Count, double Extent))simRow.Invoke(null, new object[] { c.wA, c.hA, c.wB, c.hB, c.step, c.shift, c.sAB, c.sBA, c.startB, c.pW, c.pH })!;
            var rRef = IterativeRow(c.wA, c.hA, c.wB, c.hB, c.step, c.shift, c.sAB, c.sBA, c.startB, c.pW, c.pH);
            Assert.Equal(rRef.Count, rFast.Count);
            Assert.True(Math.Abs(rRef.Extent - rFast.Extent) < 1e-6);

            var cFast = ((int Count, double Extent))simCol.Invoke(null, new object[] { c.wA, c.hA, c.wB, c.hB, c.step, c.shift, c.sAB, c.sBA, c.startB, c.pW, c.pH })!;
            var cRef = IterativeCol(c.wA, c.hA, c.wB, c.hB, c.step, c.shift, c.sAB, c.sBA, c.startB, c.pW, c.pH);
            Assert.Equal(cRef.Count, cFast.Count);
            Assert.True(Math.Abs(cRef.Extent - cFast.Extent) < 1e-6);
        }
    }

    [Fact]
    public void CurvedHighVertex600And1200_FastNestingPreservesAllThreeUserInvariants()
    {
        var paper = CreatePaper320x420();
        var d600Zero = CreateCurvedConcaveDesign(600, 42.0, hasAlpha: true);
        var d600Spaced = CreateCurvedConcaveDesign(600, 42.0, hasAlpha: false);
        var d1200Spaced = CreateCurvedConcaveDesign(1200, 42.0, hasAlpha: false);

        var optZero = CreateOptions(paper, spacingMm: 0.0, fillSingleSheet: true, enableSpeedOptimization: true);
        var optSpaced = CreateOptions(paper, spacingMm: 1.5, fillSingleSheet: true, enableSpeedOptimization: true);
        optSpaced.EnableSLineCut = true;

        // Warmup JIT
        AutoNestingEngine.Nest(new[] { CreateCurvedConcaveDesign(160, 42.0, hasAlpha: true) }, optSpaced);

        var resZero = AutoNestingEngine.Nest(new[] { d600Zero }, optZero);
        Assert.True(resZero.ElapsedMilliseconds < 1_000, $"Curved600 Sp=0 took {resZero.ElapsedMilliseconds} ms (expected < 1000 ms).");
        Assert.Equal(148, resZero.TotalPlacedCount);
        foreach (var pl in resZero.Sheets[0].Placements)
            Assert.Equal(600, pl.CutPathsMm[0].Points.Count);
        AssertZeroBladeOverlapAcrossPlacements(resZero.Sheets[0].Placements);

        var res600 = AutoNestingEngine.Nest(new[] { d600Spaced }, optSpaced);
        Assert.True(res600.ElapsedMilliseconds < 1_000, $"Curved600 Sp=1.5 took {res600.ElapsedMilliseconds} ms (expected < 1000 ms).");
        Assert.Equal(130, res600.TotalPlacedCount);
        Assert.True(res600.ClippedNeighborCount > 0);
        foreach (var pl in res600.Sheets[0].Placements)
        {
            Assert.Equal(600, pl.CutPathsMm[0].Points.Count);
            var (x0, y0, x1, y1) = pl.GetCutBoundsMm();
            Assert.True(x0 >= paper.PrintMarginLeftMm - paper.MarginLeftMm - 0.01);
            Assert.True(y0 >= paper.PrintMarginBottomMm - paper.MarginBottomMm - 0.01);
            Assert.True(x1 <= paper.WidthMm - paper.PrintMarginRightMm - paper.MarginLeftMm + 0.01);
            Assert.True(y1 <= paper.HeightMm - paper.PrintMarginTopMm - paper.MarginBottomMm + 0.01);
        }

        double minClear600 = double.MaxValue;
        var pls600 = res600.Sheets[0].Placements;
        for (int i = 0; i < pls600.Count; i++)
        {
            var (ax0, ay0, ax1, ay1) = pls600[i].GetCutBoundsMm();
            for (int j = i + 1; j < pls600.Count; j++)
            {
                var (bx0, by0, bx1, by1) = pls600[j].GetCutBoundsMm();
                if (bx0 > ax1 + 3.0 || bx1 < ax0 - 3.0 || by0 > ay1 + 3.0 || by1 < ay0 - 3.0)
                    continue;
                double d = ComputeMinDistanceBetweenPolygonsMm(pls600[i].CutPathsMm[0].Points, pls600[j].CutPathsMm[0].Points);
                if (d < minClear600) minClear600 = d;
            }
        }
        Assert.True(minClear600 >= 1.45 && minClear600 <= 1.55, $"Expected ~1.50 mm clearance, got {minClear600:F4} mm.");

        var res1200 = AutoNestingEngine.Nest(new[] { d1200Spaced }, optSpaced);
        Assert.True(res1200.ElapsedMilliseconds < 1_000, $"Curved1200 Sp=1.5 took {res1200.ElapsedMilliseconds} ms (expected < 1000 ms).");
        Assert.Equal(130, res1200.TotalPlacedCount);
        foreach (var pl in res1200.Sheets[0].Placements)
            Assert.Equal(1200, pl.CutPathsMm[0].Points.Count);
    }

    private static List<PointMm> CreateCurvedConcavePolygonMm(int nVerts, double sizeMm)
    {
        var pts = new List<PointMm>(nVerts);
        for (int i = 0; i < nVerts; i++)
        {
            double th = 2.0 * Math.PI * i / nVerts;
            double r = 1.0
                + 0.42 * Math.Exp(-Math.Pow((th - 0.7) / 0.18, 2.0))
                + 0.48 * Math.Exp(-Math.Pow((th - 2.3) / 0.16, 2.0))
                + 0.38 * Math.Exp(-Math.Pow((th - 5.1) / 0.25, 2.0))
                - 0.22 * Math.Exp(-Math.Pow((th - 1.5) / 0.30, 2.0))
                - 0.28 * Math.Exp(-Math.Pow((th - 4.4) / 0.22, 2.0))
                + 0.04 * Math.Sin(th * 19.0) * Math.Exp(-Math.Pow((th - 3.6) / 0.5, 2.0));
            pts.Add(new PointMm(
                sizeMm * 0.34 * r * Math.Cos(th) + sizeMm * 0.5,
                sizeMm * 0.34 * r * Math.Sin(th) + sizeMm * 0.5));
        }
        return pts;
    }

    private static StickerDesign CreateCurvedConcaveDesign(int nVerts, double sizeMm, bool hasAlpha)
    {
        var pts = CreateCurvedConcavePolygonMm(nVerts, sizeMm);
        const int maskW = 120, maskH = 120;
        var mask = hasAlpha ? Enumerable.Repeat((byte)1, maskW * maskH).ToArray() : null;
        return new StickerDesign
        {
            Name = $"Curved_{nVerts}",
            FileType = hasAlpha ? "PNG" : "JPG",
            WidthMm = sizeMm,
            HeightMm = sizeMm,
            Quantity = 1,
            HasAlphaTransparency = hasAlpha,
            OpaquePixelMask = mask,
            OpaquePixelMaskWidth = hasAlpha ? maskW : 0,
            OpaquePixelMaskHeight = hasAlpha ? maskH : 0,
            ShapeMode = ContourShapeMode.Freeform,
            DetectedShape = ContourShapeMode.Freeform,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "Cut",
                    IsClosed = true,
                    IsVisible = true,
                    Points = pts
                }
            }
        };
    }

    private static void AssertZeroBladeOverlapAcrossPlacements(IReadOnlyList<NestedPlacement> placements)
    {
        const double areaScale2 = ClipperScale * ClipperScale;
        var polys = new Paths64[placements.Count];
        var boxes = new (double X0, double Y0, double X1, double Y1)[placements.Count];

        for (int i = 0; i < placements.Count; i++)
        {
            polys[i] = ToPaths64(placements[i].CutPathsMm[0].Points);
            boxes[i] = placements[i].GetCutBoundsMm();
        }

        for (int i = 0; i < placements.Count; i++)
        {
            var a = boxes[i];
            for (int j = i + 1; j < placements.Count; j++)
            {
                var b = boxes[j];
                if (b.X0 > a.X1 || b.X1 < a.X0 || b.Y0 > a.Y1 || b.Y1 < a.Y0)
                    continue;

                var overlap = Clipper.Intersect(polys[i], polys[j], FillRule.NonZero);
                double overlapArea = Math.Abs(Clipper.Area(overlap)) / areaScale2;
                Assert.True(overlapArea < 0.01,
                    $"Original cut contours {i} and {j} overlapped by {overlapArea:F4} mm^2 at Spacing = 0.");
            }
        }
    }

    private static Paths64 ToPaths64(IReadOnlyList<PointMm> pts)
    {
        var p64 = new Path64(pts.Count);
        foreach (var pt in pts)
            p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
        if (Clipper.Area(p64) < 0)
            p64.Reverse();
        return new Paths64 { p64 };
    }

    private static Paths64 ToPaths64(IReadOnlyList<List<PointMm>> polys)
    {
        var res = new Paths64(polys.Count);
        foreach (var poly in polys)
        {
            if (poly.Count < 3) continue;
            var p64 = new Path64(poly.Count);
            foreach (var pt in poly)
                p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
            res.Add(p64);
        }
        return res;
    }

    private static double ComputeMinDistanceBetweenPolygonsMm(List<PointMm> polyA, List<PointMm> polyB)
    {
        static (double X0, double Y0, double X1, double Y1) GetBounds(List<PointMm> pts)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var p in pts)
            {
                if (p.X < x0) x0 = p.X;
                if (p.X > x1) x1 = p.X;
                if (p.Y < y0) y0 = p.Y;
                if (p.Y > y1) y1 = p.Y;
            }
            return (x0, y0, x1, y1);
        }

        var (ax0, ay0, ax1, ay1) = GetBounds(polyA);
        var (bx0, by0, bx1, by1) = GetBounds(polyB);
        double bestSq = double.MaxValue;
        int na = polyA.Count;
        int nb = polyB.Count;

        for (int ia = 0; ia < na; ia++)
        {
            var a = polyA[ia];
            double pad = bestSq < 9.0 ? Math.Sqrt(bestSq) : 3.0;
            if (a.X < bx0 - pad || a.X > bx1 + pad || a.Y < by0 - pad || a.Y > by1 + pad)
                continue;

            for (int ib = 0; ib < nb; ib++)
            {
                var b0 = polyB[ib];
                var b1 = polyB[(ib + 1) % nb];
                if (Math.Min(b0.X, b1.X) > a.X + pad || Math.Max(b0.X, b1.X) < a.X - pad ||
                    Math.Min(b0.Y, b1.Y) > a.Y + pad || Math.Max(b0.Y, b1.Y) < a.Y - pad)
                    continue;

                double dSq = PointToSegmentDistanceSq(a, b0, b1);
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    pad = bestSq < 9.0 ? Math.Sqrt(bestSq) : 3.0;
                }
            }
        }

        for (int ib = 0; ib < nb; ib++)
        {
            var b = polyB[ib];
            double pad = bestSq < 9.0 ? Math.Sqrt(bestSq) : 3.0;
            if (b.X < ax0 - pad || b.X > ax1 + pad || b.Y < ay0 - pad || b.Y > ay1 + pad)
                continue;

            for (int ia = 0; ia < na; ia++)
            {
                var a0 = polyA[ia];
                var a1 = polyA[(ia + 1) % na];
                if (Math.Min(a0.X, a1.X) > b.X + pad || Math.Max(a0.X, a1.X) < b.X - pad ||
                    Math.Min(a0.Y, a1.Y) > b.Y + pad || Math.Max(a0.Y, a1.Y) < b.Y - pad)
                    continue;

                double dSq = PointToSegmentDistanceSq(b, a0, a1);
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    pad = bestSq < 9.0 ? Math.Sqrt(bestSq) : 3.0;
                }
            }
        }

        return Math.Sqrt(bestSq);
    }

    private static double PointToSegmentDistanceSq(PointMm p, PointMm a, PointMm b)
    {
        double abx = b.X - a.X;
        double aby = b.Y - a.Y;
        double lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-12)
        {
            double dx0 = p.X - a.X;
            double dy0 = p.Y - a.Y;
            return dx0 * dx0 + dy0 * dy0;
        }

        double t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
        double px = a.X + t * abx;
        double py = a.Y + t * aby;
        double dx = p.X - px;
        double dy = p.Y - py;
        return dx * dx + dy * dy;
    }

    private static NestingOptions CreateOptions(
        PaperSheet paper,
        double spacingMm,
        bool fillSingleSheet,
        bool enableSpeedOptimization) => new()
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = spacingMm,
            FillSingleSheet = fillSingleSheet,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            AutoClipNeighborIntrusion = true,
            EnableSpeedOptimization = enableSpeedOptimization,
            Paper = paper.Clone(),
            RegistrationMarks = new RegistrationMarkSpec
            {
                IsVisible = true,
                Type = RegistrationMarkType.Circle,
                DiameterMm = 5.0,
                MarginTopMm = 10.0,
                MarginBottomMm = 10.0,
                MarginLeftMm = 10.0,
                MarginRightMm = 10.0
            }
        };

    private static PaperSheet CreatePaper190x170() => new()
    {
        Name = "190x170",
        WidthMm = 190.0,
        HeightMm = 170.0,
        PrintMarginTopMm = 5.0,
        PrintMarginBottomMm = 5.0,
        PrintMarginLeftMm = 5.0,
        PrintMarginRightMm = 5.0,
        MarginTopMm = 10.0,
        MarginBottomMm = 10.0,
        MarginLeftMm = 10.0,
        MarginRightMm = 10.0
    };

    private static PaperSheet CreatePaper320x420() => new()
    {
        Name = "320x420",
        WidthMm = 320.0,
        HeightMm = 420.0,
        PrintMarginTopMm = 5.0,
        PrintMarginBottomMm = 5.0,
        PrintMarginLeftMm = 5.0,
        PrintMarginRightMm = 5.0,
        MarginTopMm = 10.0,
        MarginBottomMm = 10.0,
        MarginLeftMm = 10.0,
        MarginRightMm = 10.0
    };

    private static StickerDesign CreatePikachuLikeDesign(
        bool hasAlphaTransparency,
        bool withOpaqueMaskInsideOnly,
        int quantity,
        int targetSubdivisionsPerEdge = 28)
    {
        // ~68x54 mm concave contour with two long ears, a narrow ~1.0 mm ear-tail dead crevice,
        // jagged ~0.6 mm foot serrations, and a wide concave cheek pocket, densified to ~900 vertices.
        var skeleton = new List<(double X, double Y)>
        {
            (6.0, 14.0),
            (6.5, 16.0), (5.5, 18.0), (6.5, 20.0), (5.5, 22.0), (6.5, 24.0), (5.5, 26.0), (6.5, 28.0),
            (6.0, 32.0),
            (10.0, 36.0),
            (18.0, 39.0),
            (28.0, 41.0),
            (38.0, 42.0),
            (46.0, 51.5), (53.0, 53.0), (49.0, 43.0), (42.5, 34.0),
            (45.0, 26.0),
            (43.0, 19.0),
            (51.5, 9.0), (55.5, 4.0), (49.0, 5.5), (41.0, 15.0),
            // Narrow ~1.0 mm dead crevice between lower ear and jagged lightning tail
            (40.2, 14.5), (45.0, 5.0), (36.5, 4.0), (33.0, 11.5),
            (29.0, 7.5), (25.0, 13.0), (21.0, 8.5), (17.0, 14.0), (13.0, 10.0),
            (9.0, 14.0)
        };

        var dense = DensifyClosedPolygon(skeleton, targetSubdivisionsPerEdge);
        const double widthMm = 62.0;
        const double heightMm = 58.0;

        byte[]? mask = null;
        const int maskW = 124;
        const int maskH = 116;
        if (withOpaqueMaskInsideOnly)
        {
            mask = RasterizeInteriorOnlyMask(dense, widthMm, heightMm, maskW, maskH);
        }

        return new StickerDesign
        {
            Name = "PikachuLike",
            FileType = hasAlphaTransparency ? "PNG" : "JPG",
            WidthMm = widthMm,
            HeightMm = heightMm,
            Quantity = quantity,
            HasAlphaTransparency = hasAlphaTransparency,
            OpaquePixelMask = mask,
            OpaquePixelMaskWidth = withOpaqueMaskInsideOnly ? maskW : 0,
            OpaquePixelMaskHeight = withOpaqueMaskInsideOnly ? maskH : 0,
            ShapeMode = ContourShapeMode.Freeform,
            DetectedShape = ContourShapeMode.Freeform,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "PikachuLike_Cut",
                    IsClosed = true,
                    IsVisible = true,
                    Points = dense
                }
            }
        };
    }

    private static StickerDesign CreateStarLikeDesign(int vertexMultiplier, double widthMm, double heightMm, int quantity)
    {
        var skeleton = new List<(double X, double Y)>(10);
        double cx = widthMm * 0.5;
        double cy = heightMm * 0.5;
        double rOuter = Math.Min(widthMm, heightMm) * 0.45;
        double rInner = rOuter * 0.48;
        for (int i = 0; i < 10; i++)
        {
            double angle = i * Math.PI / 5.0;
            double r = (i % 2 == 0) ? rOuter : rInner;
            skeleton.Add((cx + r * Math.Cos(angle), cy + r * Math.Sin(angle)));
        }

        var dense = DensifyClosedPolygon(skeleton, vertexMultiplier);
        return new StickerDesign
        {
            Name = "StarLike",
            FileType = "PNG",
            WidthMm = widthMm,
            HeightMm = heightMm,
            Quantity = quantity,
            HasAlphaTransparency = true,
            ShapeMode = ContourShapeMode.Freeform,
            DetectedShape = ContourShapeMode.Freeform,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "StarLike_Cut",
                    IsClosed = true,
                    IsVisible = true,
                    Points = dense
                }
            }
        };
    }

    private static List<PointMm> DensifyClosedPolygon(IReadOnlyList<(double X, double Y)> corners, int targetSubdivisionsPerEdge)
    {
        var pts = new List<PointMm>(corners.Count * targetSubdivisionsPerEdge);
        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            for (int s = 0; s < targetSubdivisionsPerEdge; s++)
            {
                double t = (double)s / targetSubdivisionsPerEdge;
                pts.Add(new PointMm(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
            }
        }
        return pts;
    }

    private static byte[] RasterizeInteriorOnlyMask(List<PointMm> poly, double widthMm, double heightMm, int maskW, int maskH)
    {
        var mask = new byte[maskW * maskH];
        int n = poly.Count;
        for (int iy = 0; iy < maskH; iy++)
        {
            double py = (1.0 - (iy + 0.5) / maskH) * heightMm;
            for (int ix = 0; ix < maskW; ix++)
            {
                double px = ((ix + 0.5) / maskW) * widthMm;
                bool inside = false;
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    var a = poly[i];
                    var b = poly[j];
                    if (((a.Y > py) != (b.Y > py)) &&
                        (px < (b.X - a.X) * (py - a.Y) / (b.Y - a.Y) + a.X))
                    {
                        inside = !inside;
                    }
                }
                if (inside)
                    mask[iy * maskW + ix] = 1;
            }
        }
        return mask;
    }
}
