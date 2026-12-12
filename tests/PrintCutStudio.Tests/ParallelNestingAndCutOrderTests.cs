using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class ParallelNestingAndCutOrderTests
{
    [Fact]
    public void ComputeConcurrencyPolicy_AdaptsBalancedWorkerCountAcrossCpuSizes()
    {
        Assert.Equal(1, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 1));
        Assert.Equal(1, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 2));
        Assert.Equal(3, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 4));
        Assert.Equal(5, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 6));
        Assert.Equal(7, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 8));
        Assert.Equal(8, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 10));
        Assert.Equal(10, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 12));
        Assert.Equal(14, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 16));
        Assert.Equal(16, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 24));
        Assert.Equal(16, ComputeConcurrencyPolicy.ResolveWorkerCount(logicalProcessorCountOverride: 32));

        Assert.Equal(1, ComputeConcurrencyPolicy.ResolveWorkerCount(requestedMaxDegree: 1, logicalProcessorCountOverride: 12));
        Assert.Equal(4, ComputeConcurrencyPolicy.ResolveWorkerCount(requestedMaxDegree: 4, logicalProcessorCountOverride: 12));
        Assert.Equal(12, ComputeConcurrencyPolicy.ResolveWorkerCount(requestedMaxDegree: 32, logicalProcessorCountOverride: 12));

        Assert.Equal(2, ComputeConcurrencyPolicy.GetReservedThreadCount(logicalProcessorCountOverride: 12));
        Assert.Equal(1, ComputeConcurrencyPolicy.GetReservedThreadCount(logicalProcessorCountOverride: 2));
    }

    [Fact]
    public void AutoNesting_SingleSheetTrueShapeWithClippingAndSLine_MultiThreadMatchesSingleThreadExactly()
    {
        var lShape = CreateNotchedLDesign("ConcaveL", widthMm: 52.0, heightMm: 52.0, quantity: 1);
        var paper = CreatePaper320x420();

        var single = AutoNestingEngine.Nest(
            new[] { lShape },
            CreateNestOptions(paper, fillSingleSheet: true, enableSLine: true, maxDegreeOfParallelism: 1));

        var parallel = AutoNestingEngine.Nest(
            new[] { lShape },
            CreateNestOptions(paper, fillSingleSheet: true, enableSLine: true, maxDegreeOfParallelism: 4));

        var auto = AutoNestingEngine.Nest(
            new[] { lShape },
            CreateNestOptions(paper, fillSingleSheet: true, enableSLine: true, maxDegreeOfParallelism: null));

        Assert.Equal(1, single.WorkerThreadsUsed);
        Assert.Equal(Math.Min(4, ComputeConcurrencyPolicy.LogicalProcessorCount), parallel.WorkerThreadsUsed);
        Assert.Equal(ComputeConcurrencyPolicy.ResolveWorkerCount(), auto.WorkerThreadsUsed);

        AssertExactNestingParity(single, parallel);
        AssertExactNestingParity(single, auto);
    }

    [Fact]
    public void AutoNesting_MultiDesignTrueShapeMultiSheet_MultiThreadMatchesSingleThreadExactly()
    {
        var lShape = CreateNotchedLDesign("MixL", widthMm: 48.0, heightMm: 48.0, quantity: 60);
        var badge = CreateCircleDesign("MixCircle", diameterMm: 42.0, quantity: 60);
        var paper = CreatePaper320x420();

        var single = AutoNestingEngine.Nest(
            new[] { lShape, badge },
            CreateNestOptions(paper, fillSingleSheet: false, enableSLine: false, maxDegreeOfParallelism: 1));

        var parallel = AutoNestingEngine.Nest(
            new[] { lShape, badge },
            CreateNestOptions(paper, fillSingleSheet: false, enableSLine: false, maxDegreeOfParallelism: 4));

        Assert.True(single.Sheets.Count >= 2);
        AssertExactNestingParity(single, parallel);
    }

    [Fact]
    public void AutoNesting_CancelledToken_ThrowsOperationCanceledException()
    {
        var design = CreateNotchedLDesign("Cancelled", widthMm: 45.0, heightMm: 45.0, quantity: 10);
        var paper = CreatePaper320x420();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            AutoNestingEngine.Nest(
                new[] { design },
                CreateNestOptions(paper, fillSingleSheet: true, enableSLine: false, maxDegreeOfParallelism: 4),
                cts.Token));
    }

    [Fact]
    public void CutPathOptimizer_ReduceTravelWithInnerHoles_MultiThreadMatchesSingleThreadExactly()
    {
        var paths = new List<CutPolyline>(320);
        int idx = 0;
        for (int row = 0; row < 16; row++)
        {
            for (int col = 0; col < 10; col++)
            {
                double cx = 20.0 + col * 30.0;
                double cy = 20.0 + row * 24.0;
                paths.Add(CreateCirclePolyline($"Outer_{idx}", cx, cy, 10.0, segments: 24));
                paths.Add(CreateCirclePolyline($"Inner_{idx}", cx, cy, 4.0, segments: 16));
                idx++;
            }
        }

        var single = CutPathOptimizer.Optimize(paths, 340.0, 420.0, new CutOrderOptions
        {
            Mode = CutOrderMode.ReduceTravel,
            StartCorner = CutStartCorner.LeadingHome,
            CutInnerHolesFirst = true,
            OptimizeClosedStartPoint = true,
            CutPasses = 1,
            MaxDegreeOfParallelism = 1
        });

        var parallel = CutPathOptimizer.Optimize(paths, 340.0, 420.0, new CutOrderOptions
        {
            Mode = CutOrderMode.ReduceTravel,
            StartCorner = CutStartCorner.LeadingHome,
            CutInnerHolesFirst = true,
            OptimizeClosedStartPoint = true,
            CutPasses = 1,
            MaxDegreeOfParallelism = 4
        });

        Assert.Equal(single.OrderedPaths.Count, parallel.OrderedPaths.Count);
        Assert.Equal(single.Metrics, parallel.Metrics);
        Assert.Equal(single.BaselineNoneMetrics, parallel.BaselineNoneMetrics);

        for (int i = 0; i < single.OrderedPaths.Count; i++)
        {
            var a = single.OrderedPaths[i];
            var b = parallel.OrderedPaths[i];
            Assert.Equal(a.Name, b.Name);
            Assert.Equal(a.Points.Count, b.Points.Count);
            for (int p = 0; p < a.Points.Count; p++)
            {
                Assert.Equal(a.Points[p].X, b.Points[p].X, precision: 6);
                Assert.Equal(a.Points[p].Y, b.Points[p].Y, precision: 6);
            }
        }
    }

    private static void AssertExactNestingParity(NestingResult expected, NestingResult actual)
    {
        Assert.Equal(expected.TotalPlacedCount, actual.TotalPlacedCount);
        Assert.Equal(expected.UnplacedCount, actual.UnplacedCount);
        Assert.Equal(expected.ClippedPageEdgeCount, actual.ClippedPageEdgeCount);
        Assert.Equal(expected.ClippedMarkZoneCount, actual.ClippedMarkZoneCount);
        Assert.Equal(expected.ClippedNeighborCount, actual.ClippedNeighborCount);
        Assert.Equal(expected.Sheets.Count, actual.Sheets.Count);

        for (int s = 0; s < expected.Sheets.Count; s++)
        {
            var es = expected.Sheets[s];
            var asheet = actual.Sheets[s];
            Assert.Equal(es.Placements.Count, asheet.Placements.Count);

            for (int i = 0; i < es.Placements.Count; i++)
            {
                var ep = es.Placements[i];
                var ap = asheet.Placements[i];
                Assert.Equal(ep.DesignId, ap.DesignId);
                Assert.Equal(ep.ArtworkXMm, ap.ArtworkXMm, precision: 6);
                Assert.Equal(ep.ArtworkYMm, ap.ArtworkYMm, precision: 6);
                Assert.Equal(ep.RotationDegrees, ap.RotationDegrees, precision: 6);

                if (ep.ArtworkClipPathsMm == null)
                {
                    Assert.Null(ap.ArtworkClipPathsMm);
                }
                else
                {
                    Assert.NotNull(ap.ArtworkClipPathsMm);
                    Assert.Equal(ep.ArtworkClipPathsMm.Count, ap.ArtworkClipPathsMm!.Count);
                    for (int c = 0; c < ep.ArtworkClipPathsMm.Count; c++)
                    {
                        Assert.Equal(ep.ArtworkClipPathsMm[c].Count, ap.ArtworkClipPathsMm[c].Count);
                        for (int k = 0; k < ep.ArtworkClipPathsMm[c].Count; k++)
                        {
                            Assert.Equal(ep.ArtworkClipPathsMm[c][k].X, ap.ArtworkClipPathsMm[c][k].X, precision: 6);
                            Assert.Equal(ep.ArtworkClipPathsMm[c][k].Y, ap.ArtworkClipPathsMm[c][k].Y, precision: 6);
                        }
                    }
                }
            }

            if (es.SharedCutPathsMm == null)
            {
                Assert.Null(asheet.SharedCutPathsMm);
            }
            else
            {
                Assert.NotNull(asheet.SharedCutPathsMm);
                Assert.Equal(es.SharedCutPathsMm.Count, asheet.SharedCutPathsMm!.Count);
                for (int c = 0; c < es.SharedCutPathsMm.Count; c++)
                {
                    Assert.Equal(es.SharedCutPathsMm[c].Points.Count, asheet.SharedCutPathsMm[c].Points.Count);
                    for (int k = 0; k < es.SharedCutPathsMm[c].Points.Count; k++)
                    {
                        Assert.Equal(es.SharedCutPathsMm[c].Points[k].X, asheet.SharedCutPathsMm[c].Points[k].X, precision: 6);
                        Assert.Equal(es.SharedCutPathsMm[c].Points[k].Y, asheet.SharedCutPathsMm[c].Points[k].Y, precision: 6);
                    }
                }
            }
        }
    }

    private static NestingOptions CreateNestOptions(
        PaperSheet paper,
        bool fillSingleSheet,
        bool enableSLine,
        int? maxDegreeOfParallelism) => new()
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.0,
            FillSingleSheet = fillSingleSheet,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            EnableSLineCut = enableSLine,
            SLineExtendMm = 1.5,
            AutoClipNeighborIntrusion = true,
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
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

    private static StickerDesign CreateNotchedLDesign(string name, double widthMm, double heightMm, int quantity)
    {
        // Build an asymmetric concave L-shape with ~120 vertices to exercise polygon contact, clipping, and bitboard paths
        var corners = new (double X, double Y)[]
        {
            (2.0, 2.0),
            (widthMm - 2.0, 2.0),
            (widthMm - 2.0, heightMm * 0.42),
            (widthMm * 0.44, heightMm * 0.42),
            (widthMm * 0.44, heightMm - 2.0),
            (2.0, heightMm - 2.0)
        };

        var pts = new List<PointMm>(120);
        const int subdiv = 20;
        for (int i = 0; i < corners.Length; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Length];
            for (int s = 0; s < subdiv; s++)
            {
                double t = (double)s / subdiv;
                pts.Add(new PointMm(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
            }
        }

        return new StickerDesign
        {
            Name = name,
            FileType = "PNG",
            WidthMm = widthMm,
            HeightMm = heightMm,
            Quantity = quantity,
            HasAlphaTransparency = false,
            ShapeMode = ContourShapeMode.Freeform,
            DetectedShape = ContourShapeMode.Freeform,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = $"{name}_Cut",
                    IsClosed = true,
                    IsVisible = true,
                    Points = pts
                }
            }
        };
    }

    private static StickerDesign CreateCircleDesign(string name, double diameterMm, int quantity)
    {
        double r = diameterMm * 0.5 - 1.5;
        double cx = diameterMm * 0.5;
        double cy = diameterMm * 0.5;
        return new StickerDesign
        {
            Name = name,
            FileType = "PNG",
            WidthMm = diameterMm,
            HeightMm = diameterMm,
            Quantity = quantity,
            HasAlphaTransparency = false,
            ShapeMode = ContourShapeMode.Circle,
            DetectedShape = ContourShapeMode.Circle,
            CutContoursMm = new List<CutPolyline>
            {
                CreateCirclePolyline($"{name}_Cut", cx, cy, r, segments: 64)
            }
        };
    }

    private static CutPolyline CreateCirclePolyline(string name, double cx, double cy, double radius, int segments)
    {
        var pts = new List<PointMm>(segments);
        for (int i = 0; i < segments; i++)
        {
            double angle = 2.0 * Math.PI * i / segments;
            pts.Add(new PointMm(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle)));
        }

        return new CutPolyline
        {
            Name = name,
            IsClosed = true,
            IsVisible = true,
            Points = pts
        };
    }
}
