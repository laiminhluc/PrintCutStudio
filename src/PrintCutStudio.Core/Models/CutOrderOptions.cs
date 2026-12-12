using System.Text.Json.Serialization;

namespace PrintCutStudio.Core.Models;

public enum CutOrderMode
{
    None,
    ReduceFeed,
    ReduceTravel,
    StripMode
}

public enum CutStartCorner
{
    /// <summary>Physical leading edge entering the cutter first (X = 0), near Home rail (Y = 0).</summary>
    LeadingHome,
    /// <summary>Physical leading edge (X = 0), far carriage side (Y = max).</summary>
    LeadingFar,
    /// <summary>Physical trailing edge (X = max), near Home rail (Y = 0).</summary>
    TrailingHome,
    /// <summary>Physical trailing edge (X = max), far carriage side (Y = max).</summary>
    TrailingFar
}

/// <summary>
/// Persisted cut-order optimization &amp; preview dialog preferences.
/// Applied strictly in machine-axis space after PortraitFeedMode rotation so physical cut coordinates stay 0.00 mm identical.
/// </summary>
public sealed class CutOrderOptions
{
    public CutOrderMode Mode { get; set; } = CutOrderMode.ReduceFeed;
    public CutStartCorner StartCorner { get; set; } = CutStartCorner.LeadingHome;
    public double StripWidthMm { get; set; } = 80.0;
    public bool CutInnerHolesFirst { get; set; } = true;
    public bool OptimizeClosedStartPoint { get; set; } = true;
    public int CutPasses { get; set; } = 1;
    public bool SkipPreviewDialogOnCut { get; set; } = false;

    /// <summary>
    /// Remembers the fleet of cutter profile names checked during the most recent dispatch so multi-cutter shops
    /// keep their active production bank pre-selected across sheets.
    /// </summary>
    public List<string> LastSelectedProfileNames { get; set; } = new();

    /// <summary>
    /// Transient per-cut clockwise feed rotation (0, 90, 180, 270 degrees) applied ONLY at PLT generation time
    /// without mutating Canvas, Print PDF, or .pcs projects. Intentionally JsonIgnore so it always resets to 0° for the next job.
    /// </summary>
    [JsonIgnore]
    public int FeedRotationCwDegrees { get; set; } = 0;

    /// <summary>
    /// Optional concurrency override for cut-order optimization. Null uses <see cref="Services.ComputeConcurrencyPolicy"/>.
    /// </summary>
    [JsonIgnore]
    public int? MaxDegreeOfParallelism { get; set; }

    public CutOrderOptions Clone() => new()
    {
        Mode = Mode,
        StartCorner = StartCorner,
        StripWidthMm = StripWidthMm,
        CutInnerHolesFirst = CutInnerHolesFirst,
        OptimizeClosedStartPoint = OptimizeClosedStartPoint,
        CutPasses = CutPasses,
        SkipPreviewDialogOnCut = SkipPreviewDialogOnCut,
        LastSelectedProfileNames = new List<string>(LastSelectedProfileNames ?? new List<string>()),
        FeedRotationCwDegrees = FeedRotationCwDegrees,
        MaxDegreeOfParallelism = MaxDegreeOfParallelism
    };
}

public sealed record CutOrderMetrics(
    int PathCount,
    int TotalPassSegments,
    double TotalCutLengthMm,
    double TotalPenUpTravelMm,
    double TotalFeedBacktrackMm);

public sealed record CutOrderOptimizationResult(
    List<CutPolyline> OrderedPaths,
    CutOrderMetrics Metrics,
    CutOrderMetrics BaselineNoneMetrics,
    PointMm StartPointMm);
