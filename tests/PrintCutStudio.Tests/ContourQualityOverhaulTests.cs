using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class ContourQualityOverhaulTests
{
    [Fact]
    public void AutoDustFilter_CircleWithTinyCornerSpeck_DropsSpeckAndAutoDetectsCircle()
    {
        const int sz = 300; // 6 px/mm -> 50x50 mm
        byte[] bgra = new byte[sz * sz * 4];

        // 36 mm circle centered at (25, 25) mm -> radius 108 px
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                if (Math.Sqrt((x - 150.0) * (x - 150.0) + (y - 150.0) * (y - 150.0)) <= 108.0)
                    SetOpaque(bgra, (y * sz + x) * 4, 40, 120, 220);
            }
        }

        // Add a stray 6x6 px (~1 mm^2) dust speck in top-left corner
        FillOpaqueRect(bgra, sz, sz, x0: 8, y0: 8, x1: 14, y1: 14);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            bgra, sz, sz, widthMm: 50.0, heightMm: 50.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, ShapeMode: ContourShapeMode.AutoDetect));

        Assert.Equal(ContourShapeMode.Circle, res.DetectedShape);
        var contour = Assert.Single(res.Contours);
        Assert.Equal(4, contour.VectorNodeCount);
    }

    [Fact]
    public void PostOffsetAutoDetect_BrokenCircleRingBridgedByOffset_SnapsToCircle()
    {
        // Circle ring with 1.2 mm gap and NO inner islands -> 1 loop before offset, bridged into 1 closed loop after +1.5 mm
        const int sz = 300; // 5 px/mm -> 60x60 mm
        byte[] bgra = new byte[sz * sz * 4];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                double r = double.Hypot(x - 150.0, y - 150.0);
                double angDeg = Math.Atan2(-(y - 150.0), x - 150.0) * 180.0 / Math.PI;
                if (r >= 105.0 && r <= 125.0 && Math.Abs(angDeg - 25.0) > 2.0)
                    SetOpaque(bgra, (y * sz + x) * 4, 30, 140, 60);
            }
        }

        var res = AutoContourEngine.GenerateContoursWithInfo(
            bgra, sz, sz, widthMm: 60.0, heightMm: 60.0,
            new AutoContourOptions(OffsetMm: 1.5, Smoothness: 35.0, IncludeInnerHoles: false, ShapeMode: ContourShapeMode.AutoDetect));

        Assert.Equal(ContourShapeMode.Circle, res.DetectedShape);
        Assert.Single(res.Contours);
    }

    [Fact]
    public void PrimitiveShapeFitter_UprightRectangleWithEdgeBlip_StaysUprightAndSnapsToRectangle()
    {
        // Build a 50x40 mm rectangle with a single ~0.7 mm outward compression artifact on one corner/edge
        var pts = new List<PointMm>(240);
        void AddEdge(double x0, double y0, double x1, double y1, int steps, Func<int, double>? extraX = null)
        {
            for (int i = 0; i < steps; i++)
            {
                double t = (double)i / steps;
                double ex = extraX != null ? extraX(i) : 0.0;
                pts.Add(new PointMm(x0 + (x1 - x0) * t + ex, y0 + (y1 - y0) * t));
            }
        }

        AddEdge(5.0, 5.0, 55.0, 5.0, 60);
        // Right edge: 3 points (out of 240 -> 1.25%) protrude +0.7 mm outward near top-right
        AddEdge(55.0, 5.0, 55.0, 45.0, 60, i => i is >= 54 and <= 56 ? 0.70 : 0.0);
        AddEdge(55.0, 45.0, 5.0, 45.0, 60);
        AddEdge(5.0, 45.0, 5.0, 5.0, 60);

        var fit = PrimitiveShapeFitter.TryFit(pts, ContourShapeMode.AutoDetect, offsetMm: 0.0, manualCornerRadiusMm: 0.0, "RectBlip");
        Assert.NotNull(fit);
        Assert.Equal(ContourShapeMode.Rectangle, fit.Shape);
        var (w, h) = fit.Contour.GetBoundingSizeMm();
        Assert.InRange(w, 49.7, 50.3);
        Assert.InRange(h, 39.7, 40.3);
    }

    [Fact]
    public void KeepLargestOuterOnly_DropsSecondaryTextIslands_InBothRasterAndSpotPaths()
    {
        // Raster path: 36x36 mm badge + separated 10x4 mm (40 mm^2) caption block
        const int sz = 300; // 5 px/mm -> 60x60 mm
        byte[] bgra = new byte[sz * sz * 4];
        FillOpaqueRect(bgra, sz, sz, x0: 60, y0: 40, x1: 240, y1: 220);   // 36x36 = 1296 mm^2
        FillOpaqueRect(bgra, sz, sz, x0: 120, y0: 250, x1: 170, y1: 270); // 10x4 = 40 mm^2 (> dust threshold)

        var rasterFiltered = AutoContourEngine.GenerateContoursWithInfo(
            bgra, sz, sz, widthMm: 60.0, heightMm: 60.0,
            new AutoContourOptions(OffsetMm: 1.0, ShapeMode: ContourShapeMode.Freeform, KeepLargestOuterOnly: true));
        var single = Assert.Single(rasterFiltered.Contours);
        var (rw, rh) = single.GetBoundingSizeMm();
        Assert.InRange(rw, 37.5, 38.5);
        Assert.InRange(rh, 37.5, 38.5);

        // Spot vector path: large badge + secondary box at Offset=0 and Offset=1.5
        var big = MakeSquareSpot("Big", 0, 40);
        var small = MakeSquareSpot("Text", 45, 55);
        var r0 = AutoContourEngine.OffsetContoursMm(new[] { big, small }, offsetMm: 0.0, includeInnerHoles: false, keepLargestOuterOnly: true);
        Assert.Single(r0);
        Assert.InRange(r0[0].GetBoundingSizeMm().WidthMm, 39.9, 40.1);

        var rPos = AutoContourEngine.OffsetContoursMm(new[] { big, small }, offsetMm: 1.5, includeInnerHoles: false, keepLargestOuterOnly: true);
        Assert.Single(rPos);
        Assert.InRange(rPos[0].GetBoundingSizeMm().WidthMm, 42.8, 43.2);
    }

    [Theory]
    [InlineData("DuongBe", true)]
    [InlineData("Be", true)]
    [InlineData("Contour", true)]
    [InlineData("LaserCut_Die", true)]
    [InlineData("CutContour", true)]
    [InlineData("Beige", false)]
    [InlineData("Crease", false)]
    [InlineData("Blue", false)]
    public void PdfSpotCutContourExtractor_RecognizesExpandedSpotNames(string rawName, bool expected)
    {
        Assert.Equal(expected, PdfSpotCutContourExtractor.IsSpotCutContourName(rawName));
    }

    private static void FillOpaqueRect(byte[] bgra, int w, int h, int x0, int y0, int x1, int y1)
    {
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                SetOpaque(bgra, (y * w + x) * 4, 20, 140, 220);
        }
    }

    private static void SetOpaque(byte[] bgra, int offset, byte b, byte g, byte r)
    {
        bgra[offset] = b;
        bgra[offset + 1] = g;
        bgra[offset + 2] = r;
        bgra[offset + 3] = 255;
    }

    private static CutPolyline MakeSquareSpot(string name, double min, double max)
    {
        var p0 = new PointMm(min, min);
        var p1 = new PointMm(max, min);
        var p2 = new PointMm(max, max);
        var p3 = new PointMm(min, max);
        return new CutPolyline
        {
            Name = name,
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
        };
    }
}
