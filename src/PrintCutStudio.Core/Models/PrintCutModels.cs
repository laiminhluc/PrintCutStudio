using System.Text.Json.Serialization;

namespace PrintCutStudio.Core.Models;

/// <summary>
/// Built-in (A4, A3) or user-saved custom paper size preset in millimeters.
/// </summary>
public sealed class PaperPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom";
    public double WidthMm { get; set; } = 297.0;
    public double HeightMm { get; set; } = 210.0;
    public bool IsBuiltIn { get; set; }

    /// <summary>
    /// Runtime indicator set by PaperPresetRepository when this preset is configured as the startup default.
    /// </summary>
    [JsonIgnore]
    public bool IsDefault { get; set; }

    // Paper print margins (default 5 mm)
    public double PrintMarginTopMm { get; set; } = 5.0;
    public double PrintMarginBottomMm { get; set; } = 5.0;
    public double PrintMarginLeftMm { get; set; } = 5.0;
    public double PrintMarginRightMm { get; set; } = 5.0;

    // Registration mark offsets (default 10 mm)
    public double MarginTopMm { get; set; } = 10.0;
    public double MarginBottomMm { get; set; } = 10.0;
    public double MarginLeftMm { get; set; } = 10.0;
    public double MarginRightMm { get; set; } = 10.0;

    public PaperSheet ToPaperSheet() => new()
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

    public PaperPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        WidthMm = WidthMm,
        HeightMm = HeightMm,
        IsBuiltIn = IsBuiltIn,
        IsDefault = IsDefault,
        PrintMarginTopMm = PrintMarginTopMm,
        PrintMarginBottomMm = PrintMarginBottomMm,
        PrintMarginLeftMm = PrintMarginLeftMm,
        PrintMarginRightMm = PrintMarginRightMm,
        MarginTopMm = MarginTopMm,
        MarginBottomMm = MarginBottomMm,
        MarginLeftMm = MarginLeftMm,
        MarginRightMm = MarginRightMm
    };

    public override string ToString() => IsDefault
        ? $"★ {Name} ({WidthMm:0.#}×{HeightMm:0.#} mm) [Mặc định]"
        : $"{Name} ({WidthMm:0.#}×{HeightMm:0.#} mm)";
}

public enum ContourShapeMode
{
    AutoDetect,
    Freeform,
    Circle,
    Ellipse,
    Rectangle,
    Triangle,
    Hexagon
}

public enum NestingMode
{
    RectangularMaxRects,
    TrueShapeSaving,
    GridSharedCut,
    SLineContinuous
}

public enum NestingRotationMode
{
    Fixed0,
    Orthogonal0Or90,
    FourWay0_90_180_270
}

public sealed class NestingOptions
{
    public NestingMode Mode { get; set; } = NestingMode.RectangularMaxRects;
    public NestingRotationMode RotationMode { get; set; } = NestingRotationMode.FourWay0_90_180_270;
    public double SpacingMm { get; set; } = 3.0;
    /// <summary>
    /// When true, duplicates designs to fill 1 sheet to maximum capacity.
    /// When false, places exact Quantity of each StickerDesign across 1 or more sheets.
    /// </summary>
    public bool FillSingleSheet { get; set; } = false;
    /// <summary>
    /// When true, protects only the 4 corner registration mark zones (carving/omitting individual items
    /// that would cover a mark without deleting entire rows or columns).
    /// </summary>
    public bool AvoidRegistrationMarks { get; set; } = true;
    /// <summary>
    /// Extra safety clearance (mm) around each of the 4 corner registration marks.
    /// </summary>
    public double MarkAvoidanceClearanceMm { get; set; } = 2.5;
    /// <summary>
    /// Over-extension (mm) added to outer endpoints of straight shared-edge grid cut lines
    /// in legacy <see cref="NestingMode.GridSharedCut"/> mode.
    /// </summary>
    public double GridCutExtendMm { get; set; } = 1.5;

    /// <summary>
    /// Orthogonal cut-toolpath post-processor flag (configured in Tab 1 "Đường bế" or toggled live at cut time).
    /// Generates continuous S-Line toolpaths on top of existing placements without shifting any sticker coordinates.
    /// </summary>
    public bool EnableSLineCut { get; set; } = false;

    /// <summary>
    /// Outer corner over-extension (mm, default 1.5 mm) applied to sharp square/rectangular S-Line serpentines.
    /// </summary>
    public double SLineExtendMm { get; set; } = 1.5;

    /// <summary>
    /// When true (default), automatically clips outer artwork overflow that enters within 0.2 mm of neighboring
    /// cut contours (while never encroaching inside each sticker's own cut contour when Spacing &lt; 0.2 mm).
    /// </summary>
    public bool AutoClipNeighborIntrusion { get; set; } = true;
    /// <summary>
    /// Enables adaptive proxy polygon simplification (with conservative outward padding + morphological closing),
    /// exact final lattice polish, transparent-PNG neighbor skip, and pairwise Voronoi caching.
    /// </summary>
    public bool EnableSpeedOptimization { get; set; } = true;
    /// <summary>
    /// Optional concurrency override for nesting &amp; clipping. Null uses <see cref="Services.ComputeConcurrencyPolicy"/>.
    /// </summary>
    public int? MaxDegreeOfParallelism { get; set; }
    public PaperSheet Paper { get; set; } = PaperSheet.CreateDefaultA4();
    public RegistrationMarkSpec RegistrationMarks { get; set; } = new();
}

/// <summary>
/// A single imported customer design (PNG, JPG, SVG, PDF) with its physical size, quantity,
/// contour settings, and generated cut contours in local sticker mm coordinates (Bottom-Left origin).
/// </summary>
public sealed class StickerDesign
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Sticker";
    public string SourceFilePath { get; set; } = string.Empty;
    public string FileType { get; set; } = "PNG";

    public double WidthMm { get; set; } = 50.0;
    public double HeightMm { get; set; } = 50.0;
    public double NaturalAspectRatio { get; set; } = 1.0;
    public int Quantity { get; set; } = 1;

    // Auto-Contour parameters
    public double ContourOffsetMm { get; set; } = 0.0;
    public double ContourSmoothness { get; set; } = 35.0;
    public int BackgroundThreshold { get; set; } = 240;
    public bool IncludeInnerHoles { get; set; }
    public bool KeepLargestOuterOnly { get; set; } = false;
    public ContourShapeMode ShapeMode { get; set; } = ContourShapeMode.AutoDetect;
    public double CornerRadiusMm { get; set; } = 0.0;
    public ContourShapeMode DetectedShape { get; set; } = ContourShapeMode.Freeform;
    public double DetectedCornerRadiusMm { get; set; } = 0.0;
    public string DetectedShapeLabel { get; set; } = string.Empty;

    /// <summary>
    /// Generated cut contours in local sticker mm space, where artwork occupies [0..WidthMm] x [0..HeightMm]
    /// (Bottom-Left origin). Positive ContourOffsetMm may extend slightly outside [0..WidthMm].
    /// </summary>
    public List<CutPolyline> CutContoursMm { get; set; } = new();

    /// <summary>
    /// Compact downsampled foreground pixel occupancy mask (row-major, Y-down, 1 = visible ink pixel,
    /// 0 = transparent / removed background) used for pixel-accurate corner registration mark avoidance.
    /// </summary>
    public byte[]? OpaquePixelMask { get; set; }
    public int OpaquePixelMaskWidth { get; set; }
    public int OpaquePixelMaskHeight { get; set; }

    /// <summary>
    /// True when the source artwork carries meaningful alpha transparency outside the sticker (PNG / SVG / transparent PDF).
    /// False for fully opaque rectangular bitmaps (e.g. JPG / BMP or opaque-backdrop PDF) whose outer corners render opaque pixels.
    /// </summary>
    public bool HasAlphaTransparency { get; set; } = true;

    public (double MinX, double MinY, double MaxX, double MaxY) GetCutContourBoundsMm()
    {
        bool hasPts = false;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var path in CutContoursMm)
        {
            foreach (var pt in path.Points)
            {
                hasPts = true;
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }
        }

        if (hasPts && maxX > minX && maxY > minY)
            return (minX, minY, maxX, maxY);

        return (0.0, 0.0, Math.Max(0.1, WidthMm), Math.Max(0.1, HeightMm));
    }

    public (double MinX, double MinY, double MaxX, double MaxY) GetCombinedBoundsMm()
    {
        double minX = 0.0, minY = 0.0;
        double maxX = Math.Max(0.1, WidthMm);
        double maxY = Math.Max(0.1, HeightMm);

        foreach (var path in CutContoursMm)
        {
            foreach (var pt in path.Points)
            {
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }
        }

        return (minX, minY, maxX, maxY);
    }

    public StickerDesign Clone() => new()
    {
        Id = Id,
        Name = Name,
        SourceFilePath = SourceFilePath,
        FileType = FileType,
        WidthMm = WidthMm,
        HeightMm = HeightMm,
        NaturalAspectRatio = NaturalAspectRatio,
        Quantity = Quantity,
        ContourOffsetMm = ContourOffsetMm,
        ContourSmoothness = ContourSmoothness,
        BackgroundThreshold = BackgroundThreshold,
        IncludeInnerHoles = IncludeInnerHoles,
        KeepLargestOuterOnly = KeepLargestOuterOnly,
        ShapeMode = ShapeMode,
        CornerRadiusMm = CornerRadiusMm,
        DetectedShape = DetectedShape,
        DetectedCornerRadiusMm = DetectedCornerRadiusMm,
        DetectedShapeLabel = DetectedShapeLabel,
        CutContoursMm = CutContoursMm.Select(c => c.Clone()).ToList(),
        OpaquePixelMask = OpaquePixelMask?.ToArray(),
        OpaquePixelMaskWidth = OpaquePixelMaskWidth,
        OpaquePixelMaskHeight = OpaquePixelMaskHeight,
        HasAlphaTransparency = HasAlphaTransparency
    };
}

/// <summary>
/// One placed instance of a StickerDesign inside a NestedSheet's cut area (mm, Bottom-Left origin).
/// </summary>
public sealed class NestedPlacement
{
    public Guid DesignId { get; init; }
    public string DesignName { get; init; } = string.Empty;

    /// <summary>
    /// Bottom-Left X of the rotated artwork rectangle inside the cut area (mm).
    /// </summary>
    public double ArtworkXMm { get; init; }

    /// <summary>
    /// Bottom-Left Y of the rotated artwork rectangle inside the cut area (mm).
    /// </summary>
    public double ArtworkYMm { get; init; }

    public double ArtworkWidthMm { get; init; }
    public double ArtworkHeightMm { get; init; }

    /// <summary>
    /// Counter-clockwise rotation angle in degrees (0, 90, 180, 270).
    /// </summary>
    public double RotationDegrees { get; init; }

    /// <summary>
    /// Ready-to-cut contours already transformed into cut-area mm coordinates.
    /// </summary>
    public List<CutPolyline> CutPathsMm { get; init; } = new();

    /// <summary>
    /// Optional sheet-space (Cut-Area mm) polygon clip regions computed by AutoNestingEngine
    /// to crop artwork overflow outside the 3 mm non-bleed paper inset, registration mark keep-out zones,
    /// and 0.2 mm safety zones around neighboring cut contours. Null means no clipping needed.
    /// </summary>
    public List<List<PointMm>>? ArtworkClipPathsMm { get; set; }

    /// <summary>
    /// Single canonical transform from sticker-local mm (Bottom-Left origin) to cut-area mm.
    /// Shared identically by AutoNestingEngine, SkiaCanvasControl, and PrintPdfExporter.
    /// </summary>
    public static PointMm TransformLocalToCutArea(
        PointMm localPt,
        double artworkWidthMm,
        double artworkHeightMm,
        double rotationDegrees,
        double artworkOriginXMm,
        double artworkOriginYMm)
    {
        int deg = (((int)Math.Round(rotationDegrees)) % 360 + 360) % 360;
        double rx, ry;
        switch (deg)
        {
            case 90:
                rx = artworkHeightMm - localPt.Y;
                ry = localPt.X;
                break;
            case 180:
                rx = artworkWidthMm - localPt.X;
                ry = artworkHeightMm - localPt.Y;
                break;
            case 270:
                rx = localPt.Y;
                ry = artworkWidthMm - localPt.X;
                break;
            default:
                rx = localPt.X;
                ry = localPt.Y;
                break;
        }

        return new PointMm(artworkOriginXMm + rx, artworkOriginYMm + ry);
    }

    public static (double RotatedW, double RotatedH) GetRotatedBoxSize(double widthMm, double heightMm, double rotationDegrees)
    {
        int deg = (((int)Math.Round(rotationDegrees)) % 360 + 360) % 360;
        return deg is 90 or 270 ? (heightMm, widthMm) : (widthMm, heightMm);
    }

    public (double MinX, double MinY, double MaxX, double MaxY) GetCutBoundsMm()
    {
        bool hasPts = false;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var path in CutPathsMm)
        {
            foreach (var pt in path.Points)
            {
                hasPts = true;
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }
        }

        if (hasPts)
            return (minX, minY, maxX, maxY);

        var (rotW, rotH) = GetRotatedBoxSize(ArtworkWidthMm, ArtworkHeightMm, RotationDegrees);
        return (ArtworkXMm, ArtworkYMm, ArtworkXMm + rotW, ArtworkYMm + rotH);
    }

    public NestedPlacement Clone() => new()
    {
        DesignId = DesignId,
        DesignName = DesignName,
        ArtworkXMm = ArtworkXMm,
        ArtworkYMm = ArtworkYMm,
        ArtworkWidthMm = ArtworkWidthMm,
        ArtworkHeightMm = ArtworkHeightMm,
        RotationDegrees = RotationDegrees,
        CutPathsMm = CutPathsMm.Select(p => p.Clone()).ToList(),
        ArtworkClipPathsMm = ArtworkClipPathsMm?.Select(poly => new List<PointMm>(poly)).ToList()
    };
}

/// <summary>
/// One complete print-and-cut sheet (paper, 4-margin registration marks, artwork placements, and cut paths).
/// </summary>
public sealed class NestedSheet
{
    public int SheetIndex { get; init; } = 1;
    public PaperSheet Paper { get; init; } = PaperSheet.CreateDefaultA4();
    public RegistrationMarkSpec RegistrationMarks { get; init; } = new();
    public List<NestedPlacement> Placements { get; init; } = new();
    public double UtilizationPercent { get; init; }

    /// <summary>
    /// Sheet-level shared/continuous cut lines generated in <see cref="NestingMode.GridSharedCut"/> or <see cref="NestingMode.SLineContinuous"/> mode.
    /// When non-empty, replaces per-placement contours for canvas rendering, PDF export, and cutter output.
    /// </summary>
    public List<CutPolyline>? SharedCutPathsMm { get; set; }

    /// <summary>
    /// Records which nesting mode produced this sheet so UI badges and per-cut override toggles distinguish GridSharedCut vs SLine.
    /// </summary>
    public NestingMode GeneratedMode { get; set; } = NestingMode.RectangularMaxRects;

    /// <summary>
    /// True when <see cref="SharedCutPathsMm"/> currently holds active continuous S-Line toolpaths.
    /// </summary>
    public bool IsSLineEnabled { get; set; }

    /// <summary>
    /// True when at least one placement is packed tighter than its full raster/vector artwork box.
    /// </summary>
    public bool ClipArtworkToCutBounds { get; set; }

    public CutJob ToCutJob(string? jobName = null, bool useSharedPaths = true)
    {
        var cutPaths = new List<CutPolyline>();
        if (useSharedPaths && SharedCutPathsMm is { Count: > 0 })
        {
            foreach (var path in SharedCutPathsMm)
                cutPaths.Add(path.Clone());
        }
        else
        {
            foreach (var placement in Placements)
            {
                foreach (var path in placement.CutPathsMm)
                {
                    cutPaths.Add(path.Clone());
                }
            }
        }

        return new CutJob
        {
            Name = jobName ?? $"Sheet_{SheetIndex}",
            Paper = Paper.Clone(),
            RegistrationMarks = RegistrationMarks.Clone(),
            CutPaths = cutPaths
        };
    }

    public NestedSheet Clone() => new()
    {
        SheetIndex = SheetIndex,
        Paper = Paper.Clone(),
        RegistrationMarks = RegistrationMarks.Clone(),
        Placements = Placements.Select(p => p.Clone()).ToList(),
        UtilizationPercent = UtilizationPercent,
        SharedCutPathsMm = SharedCutPathsMm?.Select(p => p.Clone()).ToList(),
        GeneratedMode = GeneratedMode,
        IsSLineEnabled = IsSLineEnabled,
        ClipArtworkToCutBounds = ClipArtworkToCutBounds
    };
}

public sealed record NestingResult(
    List<NestedSheet> Sheets,
    int TotalRequestedCount,
    int TotalPlacedCount,
    int UnplacedCount,
    double AverageUtilizationPercent,
    string Summary,
    bool HasContourIntrusion = false,
    double MaxContourIntrusionMm = 0.0,
    double RecommendedMinSpacingMm = 0.0,
    string? IntrusionWarning = null,
    int ClippedPageEdgeCount = 0,
    int ClippedMarkZoneCount = 0,
    int ClippedNeighborCount = 0,
    string? AutoClipNotice = null,
    int WorkerThreadsUsed = 1,
    long ElapsedMilliseconds = 0,
    long PrepElapsedMs = 0,
    long LayoutElapsedMs = 0,
    long ClippingElapsedMs = 0,
    bool UsedSpeedOptimization = false);
