using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class InnerHoleExclusionTests
{
    [Fact]
    public void GenerateContours_BrokenOuterRingWithInnerIslands_PositiveOffset_ExcludesAllInnerIslandsWhenHolesDisabled()
    {
        const int w = 300, h = 300;
        byte[] bgra = BuildBrokenRingWithInnerIslandsBgra(w, h);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            bgra, w, h, widthMm: 60.0, heightMm: 60.0,
            new AutoContourOptions(OffsetMm: 1.5, Smoothness: 35.0, IncludeInnerHoles: false));

        Assert.Single(res.Contours);
        var (cw, ch) = res.Contours[0].GetBoundingSizeMm();
        Assert.InRange(cw, 50.0, 56.0);
        Assert.InRange(ch, 50.0, 56.0);
    }

    [Fact]
    public void GenerateContours_BrokenOuterRingWithInnerIslands_PositiveOffset_KeepsInnerContoursWhenHolesEnabled()
    {
        const int w = 300, h = 300;
        byte[] bgra = BuildBrokenRingWithInnerIslandsBgra(w, h);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            bgra, w, h, widthMm: 60.0, heightMm: 60.0,
            new AutoContourOptions(OffsetMm: 1.5, Smoothness: 35.0, IncludeInnerHoles: true));

        Assert.True(res.Contours.Count >= 3,
            $"Expected outer ring + hole + inner islands when IncludeInnerHoles=true, got {res.Contours.Count}.");
    }

    [Fact]
    public void OffsetContoursMm_NestedSpotContours_ExcludesAllInnerAtZeroPositiveAndNegativeOffset()
    {
        var outer = BuildSquareContour("Outer", 0.0, 50.0, ccw: true);
        var hole = BuildSquareContour("Hole", 15.0, 35.0, ccw: false);
        var innerIsland = BuildSquareContour("Island", 22.0, 28.0, ccw: true);
        var nested = new[] { outer, hole, innerIsland };

        var r0 = AutoContourEngine.OffsetContoursMm(nested, offsetMm: 0.0, includeInnerHoles: false);
        Assert.Single(r0);
        Assert.True(r0[0].HasBezierCurve);
        var (w0, h0) = r0[0].GetBoundingSizeMm();
        Assert.InRange(w0, 49.9, 50.1);
        Assert.InRange(h0, 49.9, 50.1);

        var rPos = AutoContourEngine.OffsetContoursMm(nested, offsetMm: 1.5, includeInnerHoles: false);
        Assert.Single(rPos);
        var (wPos, hPos) = rPos[0].GetBoundingSizeMm();
        Assert.InRange(wPos, 52.8, 53.2);
        Assert.InRange(hPos, 52.8, 53.2);

        var rNeg = AutoContourEngine.OffsetContoursMm(nested, offsetMm: -1.5, includeInnerHoles: false);
        Assert.Single(rNeg);
        var (wNeg, hNeg) = rNeg[0].GetBoundingSizeMm();
        Assert.InRange(wNeg, 46.8, 47.2);
        Assert.InRange(hNeg, 46.8, 47.2);
    }

    [Fact]
    public void GenerateContours_TwoDisjointNonNestedShapes_PositiveOffset_KeepsBothWhenHolesDisabled()
    {
        const int w = 300, h = 150;
        byte[] bgra = new byte[w * h * 4]; // 5 px/mm -> 60x30 mm

        FillRectBgra(bgra, w, h, x0: 25, y0: 35, x1: 100, y1: 110);  // 15x15 mm at left
        FillRectBgra(bgra, w, h, x0: 150, y0: 35, x1: 225, y1: 110); // 15x15 mm, 10 mm apart

        var res = AutoContourEngine.GenerateContoursWithInfo(
            bgra, w, h, widthMm: 60.0, heightMm: 30.0,
            new AutoContourOptions(OffsetMm: 1.0, Smoothness: 35.0, IncludeInnerHoles: false));

        Assert.Equal(2, res.Contours.Count);
    }

    private static byte[] BuildBrokenRingWithInnerIslandsBgra(int w, int h)
    {
        // 5 px/mm (60x60 mm): outer ring radius ~25 mm with a 6 px (~1.2 mm) gap at upper-right,
        // plus 3 isolated inner islands well inside the cavity (> 6 mm away from ring and each other).
        byte[] bgra = new byte[w * h * 4];
        double cx = 150.0, cy = 150.0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx;
                double dy = y - cy;
                double r = Math.Sqrt(dx * dx + dy * dy);
                double angleDeg = Math.Atan2(-dy, dx) * 180.0 / Math.PI;
                bool inRing = r >= 112.0 && r <= 128.0 && Math.Abs(angleDeg - 30.0) > 2.2;
                if (inRing)
                    SetOpaqueGreen(bgra, (y * w + x) * 4);
            }
        }

        // Three small floating islands far inside the cavity (> 6 mm clearance from ring and neighbors)
        FillCircleBgra(bgra, w, h, cx: 110, cy: 110, radius: 6);
        FillCircleBgra(bgra, w, h, cx: 165, cy: 195, radius: 5);
        FillRectBgra(bgra, w, h, x0: 185, y0: 192, x1: 205, y1: 199);

        return bgra;
    }

    private static void FillCircleBgra(byte[] bgra, int w, int h, int cx, int cy, int radius)
    {
        int r2 = radius * radius;
        for (int y = Math.Max(0, cy - radius); y <= Math.Min(h - 1, cy + radius); y++)
        {
            for (int x = Math.Max(0, cx - radius); x <= Math.Min(w - 1, cx + radius); x++)
            {
                int dx = x - cx, dy = y - cy;
                if (dx * dx + dy * dy <= r2)
                    SetOpaqueGreen(bgra, (y * w + x) * 4);
            }
        }
    }

    private static void FillRectBgra(byte[] bgra, int w, int h, int x0, int y0, int x1, int y1)
    {
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                SetOpaqueGreen(bgra, (y * w + x) * 4);
        }
    }

    private static void SetOpaqueGreen(byte[] bgra, int offset)
    {
        bgra[offset] = 30;
        bgra[offset + 1] = 150;
        bgra[offset + 2] = 40;
        bgra[offset + 3] = 255;
    }

    private static CutPolyline BuildSquareContour(string name, double min, double max, bool ccw)
    {
        var pts = ccw
            ? new List<PointMm> { new(min, min), new(max, min), new(max, max), new(min, max) }
            : new List<PointMm> { new(min, min), new(min, max), new(max, max), new(max, min) };

        return new CutPolyline
        {
            Name = name,
            LayerName = "CutContour",
            IsClosed = true,
            IsVisible = true,
            Points = pts,
            BezierStart = pts[0],
            BezierSegments = new List<ContourSegment>
            {
                ContourSegment.LineTo(pts[1]),
                ContourSegment.LineTo(pts[2]),
                ContourSegment.LineTo(pts[3]),
                ContourSegment.LineTo(pts[0])
            }
        };
    }
}
