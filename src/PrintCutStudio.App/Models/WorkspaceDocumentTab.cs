using CommunityToolkit.Mvvm.ComponentModel;
using PrintCutStudio.App.Services;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Export;

namespace PrintCutStudio.App.Models;

/// <summary>
/// Self-contained per-tab workspace document state so multiple print-and-cut jobs can stay open
/// simultaneously on a single SkiaCanvasControl without RAM bloat, cross-tab nesting races, or
/// coordinate drift. Includes first-class IsLocked / LockedUtc hooks for upcoming per-tab Layout Lock.
/// </summary>
public sealed partial class WorkspaceDocumentTab : ObservableObject, IDisposable
{
    public Guid TabId { get; } = Guid.NewGuid();

    // Header & status display
    [ObservableProperty] private string _title = "Bài mới 1";
    [ObservableProperty] private string _tooltipSummary = "Trang trống";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDirty;

    // Per-Tab Production Layout Lock + optional embedded PBKDF2-SHA256 password hash
    [ObservableProperty] private bool _isLocked;
    public DateTime? LockedUtc { get; set; }
    public string? LockPasswordHashBase64 { get; set; }
    public string? LockPasswordSaltBase64 { get; set; }
    public int LockPasswordIterations { get; set; }

    public bool HasPasswordLock =>
        IsLocked &&
        !string.IsNullOrWhiteSpace(LockPasswordHashBase64) &&
        !string.IsNullOrWhiteSpace(LockPasswordSaltBase64);

    // Project identity (links tab to saved .pcs archive to prevent duplicate opens)
    public string? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public string? ProjectFilePath { get; set; }

    // Per-tab owned artwork & frozen sheets (disposed cleanly when tab closes)
    public Dictionary<Guid, ImportedDesignPackage> DesignPackages { get; } = new();
    public Dictionary<Guid, ArtworkRenderAsset> ArtworkLookup { get; } = new();
    public List<StickerLayerItem> StickerItems { get; } = new();
    public Guid? SelectedStickerId { get; set; }

    public List<NestedSheet> NestedSheets { get; set; } = new();
    public int CurrentSheetIndex { get; set; }

    public string NestingSummaryText { get; set; } = "Chưa xếp khổ.";
    public string ContourIntrusionWarningText { get; set; } = string.Empty;
    public string AutoClipNoticeText { get; set; } = string.Empty;
    public string ContourStatusText { get; set; } = "Nhập file ảnh (PNG, JPG, BMP, WEBP) hoặc PDF để tạo đường bế tự động.";

    // Paper, Print Margins, Registration Marks & Nesting Settings owned by this tab
    public string? PaperPresetId { get; set; }
    public double PaperWidthMm { get; set; } = 297.0;
    public double PaperHeightMm { get; set; } = 210.0;
    public double PrintMarginTopMm { get; set; } = 5.0;
    public double PrintMarginBottomMm { get; set; } = 5.0;
    public double PrintMarginLeftMm { get; set; } = 5.0;
    public double PrintMarginRightMm { get; set; } = 5.0;

    public NestingMode NestMode { get; set; } = NestingMode.RectangularMaxRects;
    public double GridCutExtendMm { get; set; } = 1.5;
    public bool EnableSLineCut { get; set; }
    public double SLineExtendMm { get; set; } = 1.5;
    public bool FillSingleSheetMode { get; set; } = true;
    public bool AvoidRegistrationMarks { get; set; } = true;
    public double MarkAvoidanceClearanceMm { get; set; } = 2.5;
    public bool AutoClipNeighborIntrusion { get; set; } = true;
    public double NestingSpacingMm { get; set; } = 3.0;
    public string SelectedRotationMode { get; set; } = "0° / 90° / 180° / 270°";

    public bool UseCircleMarks { get; set; } = true;
    public double MarginTopMm { get; set; } = 10.0;
    public double MarginBottomMm { get; set; } = 10.0;
    public double MarginLeftMm { get; set; } = 10.0;
    public double MarginRightMm { get; set; } = 10.0;
    public double MarkDiameterMm { get; set; } = 5.0;

    // Isolated background nesting lifecycle (prevents tab A nesting from corrupting tab B)
    public CancellationTokenSource? NestingCts { get; set; }
    public int NestingGeneration { get; set; }
    public bool IsDisposed { get; private set; }

    public bool IsBlank =>
        DesignPackages.Count == 0 &&
        NestedSheets.Count == 0 &&
        string.IsNullOrWhiteSpace(ProjectFilePath);

    public void CancelPendingNesting()
    {
        NestingGeneration++;
        try
        {
            NestingCts?.Cancel();
            NestingCts?.Dispose();
        }
        catch
        {
            // Ignore disposal races
        }
        NestingCts = null;
    }

    public void UpdateHeaderMetadata()
    {
        string paperDim = $"{PaperWidthMm:0.#}×{PaperHeightMm:0.#} mm";
        int totalPlaced = NestedSheets.Sum(s => s.Placements.Count);
        string lockNote = IsLocked
            ? (LockedUtc.HasValue ? $" · Đã khóa lúc {LockedUtc.Value.ToLocalTime():HH:mm}" : " · Đã khóa")
            : string.Empty;
        string dirtyNote = IsDirty ? " · Chưa lưu (*)" : string.Empty;

        TooltipSummary = DesignPackages.Count == 0
            ? $"{Title} · Trang trống ({paperDim}){lockNote}{dirtyNote}"
            : $"{Title} · {paperDim} · {totalPlaced} tem ({Math.Max(1, NestedSheets.Count)} tờ){lockNote}{dirtyNote}";
    }

    /// <summary>
    /// Creates a fully independent deep copy of this tab for "Nhân bản tab (Duplicate)".
    /// Detached from source .pcs path and always unlocked so experimenting never mutates or overwrites the original.
    /// </summary>
    public WorkspaceDocumentTab CloneAsNewTab(string duplicatedTitle)
    {
        var clone = new WorkspaceDocumentTab
        {
            Title = duplicatedTitle,
            IsDirty = DesignPackages.Count > 0,
            IsLocked = false,
            LockedUtc = null,
            LockPasswordHashBase64 = null,
            LockPasswordSaltBase64 = null,
            LockPasswordIterations = 0,
            ProjectId = null,
            ProjectName = null,
            ProjectFilePath = null,
            SelectedStickerId = SelectedStickerId,
            CurrentSheetIndex = CurrentSheetIndex,
            NestingSummaryText = NestingSummaryText,
            ContourIntrusionWarningText = ContourIntrusionWarningText,
            AutoClipNoticeText = AutoClipNoticeText,
            ContourStatusText = ContourStatusText,
            PaperPresetId = PaperPresetId,
            PaperWidthMm = PaperWidthMm,
            PaperHeightMm = PaperHeightMm,
            PrintMarginTopMm = PrintMarginTopMm,
            PrintMarginBottomMm = PrintMarginBottomMm,
            PrintMarginLeftMm = PrintMarginLeftMm,
            PrintMarginRightMm = PrintMarginRightMm,
            NestMode = NestMode,
            GridCutExtendMm = GridCutExtendMm,
            EnableSLineCut = EnableSLineCut,
            SLineExtendMm = SLineExtendMm,
            FillSingleSheetMode = FillSingleSheetMode,
            AvoidRegistrationMarks = AvoidRegistrationMarks,
            MarkAvoidanceClearanceMm = MarkAvoidanceClearanceMm,
            AutoClipNeighborIntrusion = AutoClipNeighborIntrusion,
            NestingSpacingMm = NestingSpacingMm,
            SelectedRotationMode = SelectedRotationMode,
            UseCircleMarks = UseCircleMarks,
            MarginTopMm = MarginTopMm,
            MarginBottomMm = MarginBottomMm,
            MarginLeftMm = MarginLeftMm,
            MarginRightMm = MarginRightMm,
            MarkDiameterMm = MarkDiameterMm,
            NestedSheets = NestedSheets.Select(s => s.Clone()).ToList()
        };

        foreach (var kv in DesignPackages)
        {
            var pkgClone = kv.Value.Clone();
            clone.DesignPackages[kv.Key] = pkgClone;
            clone.ArtworkLookup[kv.Key] = pkgClone.RenderAsset;
        }

        foreach (var item in StickerItems)
            clone.StickerItems.Add(item.Clone());

        clone.UpdateHeaderMetadata();
        return clone;
    }

    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        CancelPendingNesting();

        foreach (var pkg in DesignPackages.Values)
            pkg.Dispose();

        DesignPackages.Clear();
        ArtworkLookup.Clear();
        StickerItems.Clear();
        NestedSheets.Clear();
    }
}
