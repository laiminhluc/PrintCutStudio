using System.Text.Json.Serialization;

namespace PrintCutStudio.Core.Models;

/// <summary>
/// Self-contained PrintCutStudio project snapshot stored as project.json inside a .pcs ZIP archive.
/// Freezes exact nested sheet placements, cut contours, shared grid lines, paper/mark margins,
/// and all contour/nesting parameters so reopening guarantees 100% identical 0.00 mm cut reproduction.
/// </summary>
public sealed class ProjectDocument
{
    public int FormatVersion { get; set; } = 1;
    public string ProjectId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Untitled";
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;

    // Paper & Registration Marks
    public string? PaperPresetId { get; set; }
    public PaperSheet Paper { get; set; } = PaperSheet.CreateDefaultA4();
    public RegistrationMarkSpec RegistrationMarks { get; set; } = new();

    // Nesting Settings
    public NestingMode NestMode { get; set; } = NestingMode.RectangularMaxRects;
    public NestingRotationMode RotationMode { get; set; } = NestingRotationMode.FourWay0_90_180_270;
    public double SpacingMm { get; set; } = 3.0;
    public double GridCutExtendMm { get; set; } = 1.5;
    public bool EnableSLineCut { get; set; }
    public double SLineExtendMm { get; set; } = 1.5;
    public bool FillSingleSheet { get; set; } = true;
    public bool AvoidRegistrationMarks { get; set; } = true;
    public double MarkAvoidanceClearanceMm { get; set; } = 2.5;

    // Designs with embedded archive asset paths
    public List<ProjectStickerEntry> Stickers { get; set; } = new();

    // Exact frozen sheets (placements + CutPathsMm + SharedCutPathsMm) — restored verbatim without re-nesting!
    public List<NestedSheet> Sheets { get; set; } = new();
    public int ActiveSheetIndex { get; set; }
    public string NestingSummaryText { get; set; } = string.Empty;

    // Production Layout Lock + optional embedded PBKDF2-SHA256 password hash (portable across shop PCs)
    public bool IsLocked { get; set; }
    public DateTime? LockedUtc { get; set; }
    public string? LockPasswordHashBase64 { get; set; }
    public string? LockPasswordSaltBase64 { get; set; }
    public int LockPasswordIterations { get; set; }
}

public sealed class ProjectStickerEntry
{
    public StickerDesign Design { get; set; } = new();
    public bool LockAspectRatio { get; set; } = true;
    public string AssetFileName { get; set; } = string.Empty;
    public int PdfPageIndex { get; set; }
}

/// <summary>
/// Lightweight index record stored as summary.json inside each .pcs archive so the Saved Projects
/// sidebar can list hundreds of jobs instantaneously without unpacking full artwork or cut vectors.
/// </summary>
public sealed class ProjectSummary
{
    public string ProjectId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime SavedUtc { get; set; }
    public string PaperSummary { get; set; } = string.Empty;
    public int DesignCount { get; set; }
    public int TotalPlacedCount { get; set; }
    public int SheetCount { get; set; }
    public string NestModeLabel { get; set; } = string.Empty;
    public bool IsLocked { get; set; }
    public bool HasPasswordProtection { get; set; }

    [JsonIgnore]
    public string FilePath { get; set; } = string.Empty;
}
