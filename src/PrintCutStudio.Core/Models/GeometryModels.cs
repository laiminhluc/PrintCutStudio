using System.Text.Json.Serialization;

namespace PrintCutStudio.Core.Models;

/// <summary>
/// Represents a 2D point in physical millimeters (mm).
/// </summary>
public readonly record struct PointMm(double X, double Y)
{
    public double DistanceTo(PointMm other)
    {
        var dx = other.X - X;
        var dy = other.Y - Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public bool IsApproximatelyEqual(PointMm other, double epsilon = 1e-6)
        => Math.Abs(X - other.X) <= epsilon && Math.Abs(Y - other.Y) <= epsilon;

    public override string ToString() => $"({X:F2}, {Y:F2}) mm";
}

/// <summary>
/// A single vector segment (straight line or true Cubic Bézier curve) in physical mm coordinates.
/// </summary>
public readonly record struct ContourSegment(
    bool IsCubic,
    PointMm Control1,
    PointMm Control2,
    PointMm End)
{
    public static ContourSegment LineTo(PointMm end) => new(false, end, end, end);
    public static ContourSegment CubicTo(PointMm c1, PointMm c2, PointMm end) => new(true, c1, c2, end);

    public ContourSegment Transform(Func<PointMm, PointMm> transform)
        => IsCubic
            ? new ContourSegment(true, transform(Control1), transform(Control2), transform(End))
            : LineTo(transform(End));
}

/// <summary>
/// A single vector cut path defined strictly in cut-area millimeters (BottomLeft origin).
/// Stores both cutter-ready flattened <see cref="Points"/> AND optional native Cubic Bézier
/// <see cref="BezierSegments"/> for infinitely smooth screen/PDF rendering and minimal vector node counts.
/// </summary>
public sealed class CutPolyline
{
    public string Name { get; set; } = "CutPath";
    public string LayerName { get; set; } = "CutContour";
    public bool IsClosed { get; set; } = true;
    public bool IsVisible { get; set; } = true;
    public List<PointMm> Points { get; set; } = new();

    public PointMm BezierStart { get; set; }
    public List<ContourSegment>? BezierSegments { get; set; }

    public bool HasBezierCurve => BezierSegments != null && BezierSegments.Count > 0;
    public int VectorNodeCount => HasBezierCurve ? BezierSegments!.Count : Points.Count;

    public (double WidthMm, double HeightMm) GetBoundingSizeMm()
    {
        if (Points.Count == 0)
            return (0, 0);

        double minX = Points[0].X, maxX = Points[0].X;
        double minY = Points[0].Y, maxY = Points[0].Y;

        foreach (var pt in Points)
        {
            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.Y > maxY) maxY = pt.Y;
        }

        return (maxX - minX, maxY - minY);
    }

    public CutPolyline Clone() => new()
    {
        Name = Name,
        LayerName = LayerName,
        IsClosed = IsClosed,
        IsVisible = IsVisible,
        Points = new List<PointMm>(Points),
        BezierStart = BezierStart,
        BezierSegments = BezierSegments != null ? new List<ContourSegment>(BezierSegments) : null
    };
}

/// <summary>
/// Physical paper sheet dimensions with SEPARATE:
/// 1) Paper Print Margins (default 5 mm) — defines where stickers can be placed relative to paper edges.
/// 2) Registration Mark Margins (default 10 mm) — defines where the 4 corner marks sit relative to paper edges.
/// </summary>
public sealed class PaperSheet
{
    public string Name { get; set; } = "A4 (297 x 210 mm)";
    public double WidthMm { get; set; } = 297.0;
    public double HeightMm { get; set; } = 210.0;

    // 1. Paper Print / Nesting Margins (default 5 mm)
    public double PrintMarginTopMm { get; set; } = 5.0;
    public double PrintMarginBottomMm { get; set; } = 5.0;
    public double PrintMarginLeftMm { get; set; } = 5.0;
    public double PrintMarginRightMm { get; set; } = 5.0;

    // 2. Registration Mark Offsets from paper edges (default 10 mm)
    public double MarginTopMm { get; set; } = 10.0;
    public double MarginBottomMm { get; set; } = 10.0;
    public double MarginLeftMm { get; set; } = 10.0;
    public double MarginRightMm { get; set; } = 10.0;

    /// <summary>
    /// Symmetric X mark-margin compatibility shim.
    /// </summary>
    [JsonIgnore]
    public double MarginXMm
    {
        get => MarginLeftMm;
        set
        {
            MarginLeftMm = value;
            MarginRightMm = value;
        }
    }

    /// <summary>
    /// Symmetric Y mark-margin compatibility shim.
    /// </summary>
    [JsonIgnore]
    public double MarginYMm
    {
        get => MarginBottomMm;
        set
        {
            MarginTopMm = value;
            MarginBottomMm = value;
        }
    }

    /// <summary>
    /// Printable / nesting width inside Paper Print Margins (mm).
    /// </summary>
    public double PrintableWidthMm => Math.Max(0.0, WidthMm - PrintMarginLeftMm - PrintMarginRightMm);

    /// <summary>
    /// Printable / nesting height inside Paper Print Margins (mm).
    /// </summary>
    public double PrintableHeightMm => Math.Max(0.0, HeightMm - PrintMarginTopMm - PrintMarginBottomMm);

    /// <summary>
    /// Cutter registration mark frame width inside Left and Right mark margins (mm).
    /// </summary>
    public double CutAreaWidthMm => Math.Max(0.0, WidthMm - MarginLeftMm - MarginRightMm);

    /// <summary>
    /// Cutter registration mark frame height inside Top and Bottom mark margins (mm).
    /// </summary>
    public double CutAreaHeightMm => Math.Max(0.0, HeightMm - MarginTopMm - MarginBottomMm);

    public PaperSheet Clone() => new()
    {
        Name = Name,
        WidthMm = WidthMm,
        HeightMm = HeightMm,
        PrintMarginTopMm = PrintMarginTopMm,
        PrintMarginBottomMm = PrintMarginBottomMm,
        PrintMarginLeftMm = PrintMarginLeftMm,
        PrintMarginRightMm = PrintMarginRightMm,
        MarginTopMm = MarginTopMm,
        MarginBottomMm = MarginBottomMm,
        MarginLeftMm = MarginLeftMm,
        MarginRightMm = MarginRightMm
    };

    public static PaperSheet CreateDefaultA4() => new()
    {
        Name = "A4 (297 x 210 mm)",
        WidthMm = 297.0,
        HeightMm = 210.0,
        PrintMarginTopMm = 5.0,
        PrintMarginBottomMm = 5.0,
        PrintMarginLeftMm = 5.0,
        PrintMarginRightMm = 5.0,
        MarginTopMm = 10.0,
        MarginBottomMm = 10.0,
        MarginLeftMm = 10.0,
        MarginRightMm = 10.0
    };

    public static PaperSheet CreateDefaultA3() => new()
    {
        Name = "A3 (420 x 297 mm)",
        WidthMm = 420.0,
        HeightMm = 297.0,
        PrintMarginTopMm = 5.0,
        PrintMarginBottomMm = 5.0,
        PrintMarginLeftMm = 5.0,
        PrintMarginRightMm = 5.0,
        MarginTopMm = 10.0,
        MarginBottomMm = 10.0,
        MarginLeftMm = 10.0,
        MarginRightMm = 10.0
    };
}

/// <summary>
/// Axis-aligned rectangle in physical sheet mm coordinates (Bottom-Left origin).
/// </summary>
public readonly record struct SheetRectMm(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => Math.Max(0.0, MaxX - MinX);
    public double Height => Math.Max(0.0, MaxY - MinY);
}

public enum RegistrationMarkType
{
    Circle,
    Cross,
    CornerL
}

/// <summary>
/// Specification of optical registration marks in millimeters with 4 independent edge distances.
/// </summary>
public sealed class RegistrationMarkSpec
{
    public RegistrationMarkType Type { get; set; } = RegistrationMarkType.Circle;
    public double DiameterMm { get; set; } = 5.0;
    public double CornerLLengthMm { get; set; } = 8.0;
    public double CornerLThicknessMm { get; set; } = 1.0;

    public double MarginTopMm { get; set; } = 10.0;
    public double MarginBottomMm { get; set; } = 10.0;
    public double MarginLeftMm { get; set; } = 10.0;
    public double MarginRightMm { get; set; } = 10.0;

    [JsonIgnore]
    public double MarginXMm
    {
        get => MarginLeftMm;
        set
        {
            MarginLeftMm = value;
            MarginRightMm = value;
        }
    }

    [JsonIgnore]
    public double MarginYMm
    {
        get => MarginBottomMm;
        set
        {
            MarginTopMm = value;
            MarginBottomMm = value;
        }
    }

    public bool IsVisible { get; set; } = true;

    public RegistrationMarkSpec Clone() => new()
    {
        Type = Type,
        DiameterMm = DiameterMm,
        CornerLLengthMm = CornerLLengthMm,
        CornerLThicknessMm = CornerLThicknessMm,
        MarginTopMm = MarginTopMm,
        MarginBottomMm = MarginBottomMm,
        MarginLeftMm = MarginLeftMm,
        MarginRightMm = MarginRightMm,
        IsVisible = IsVisible
    };

    /// <summary>
    /// Returns the 4 corner registration mark centers in physical sheet coordinates (BottomLeft origin, mm).
    /// Order: BottomLeft, BottomRight, TopRight, TopLeft.
    /// </summary>
    public IReadOnlyList<PointMm> GetMarkCentersOnSheet(PaperSheet paper)
    {
        double left = Math.Max(0.0, MarginLeftMm);
        double bottom = Math.Max(0.0, MarginBottomMm);
        double right = Math.Max(left, paper.WidthMm - Math.Max(0.0, MarginRightMm));
        double top = Math.Max(bottom, paper.HeightMm - Math.Max(0.0, MarginTopMm));

        return new[]
        {
            new PointMm(left, bottom),
            new PointMm(right, bottom),
            new PointMm(right, top),
            new PointMm(left, top)
        };
    }

    /// <summary>
    /// Returns the 4 localized keep-out rectangles around the 4 corner registration marks on the physical sheet (mm).
    /// Used by AutoNestingEngine to protect marks without sacrificing entire rows/columns.
    /// </summary>
    public IReadOnlyList<SheetRectMm> GetMarkKeepOutZonesOnSheet(PaperSheet paper, double clearanceMm = 2.5)
    {
        var centers = GetMarkCentersOnSheet(paper);
        double pad = Math.Max(0.0, clearanceMm);
        var zones = new List<SheetRectMm>(4);

        for (int i = 0; i < centers.Count; i++)
        {
            var c = centers[i];
            if (Type == RegistrationMarkType.CornerL)
            {
                // L-mark arm extends inward from each corner (0=BL, 1=BR, 2=TR, 3=TL)
                double arm = Math.Max(3.0, CornerLLengthMm);
                double halfThick = Math.Max(0.5, CornerLThicknessMm * 0.5);
                double x0 = (i == 0 || i == 3) ? c.X - halfThick - pad : c.X - arm - pad;
                double x1 = (i == 0 || i == 3) ? c.X + arm + pad : c.X + halfThick + pad;
                double y0 = (i == 0 || i == 1) ? c.Y - halfThick - pad : c.Y - arm - pad;
                double y1 = (i == 0 || i == 1) ? c.Y + arm + pad : c.Y + halfThick + pad;
                zones.Add(new SheetRectMm(x0, y0, x1, y1));
            }
            else
            {
                double r = Math.Max(1.0, DiameterMm * 0.5) + pad;
                zones.Add(new SheetRectMm(c.X - r, c.Y - r, c.X + r, c.Y + r));
            }
        }

        return zones;
    }
}

/// <summary>
/// Machine-independent cut job defined strictly in physical millimeters (mm).
/// Cut paths use cut-area coordinates (origin at the Bottom-Left mark: MarginLeftMm, MarginBottomMm).
/// </summary>
public sealed class CutJob
{
    public string Name { get; set; } = "Untitled Job";
    public PaperSheet Paper { get; set; } = PaperSheet.CreateDefaultA4();
    public RegistrationMarkSpec RegistrationMarks { get; set; } = new();
    public List<CutPolyline> CutPaths { get; set; } = new();
}
