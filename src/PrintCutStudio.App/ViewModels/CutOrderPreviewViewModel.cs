using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using PrintCutStudio.Drivers.Transport;

namespace PrintCutStudio.App.ViewModels;

public partial class FleetMachineItem : ObservableObject
{
    private readonly Action<FleetMachineItem> _onCheckChanged;

    public MachineProfile Profile { get; set; }

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty] private string _statusText = "Sẵn sàng";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusReady))]
    [NotifyPropertyChangedFor(nameof(IsStatusWarning))]
    [NotifyPropertyChangedFor(nameof(IsStatusError))]
    [NotifyPropertyChangedFor(nameof(IsStatusSuccess))]
    [NotifyPropertyChangedFor(nameof(IsStatusSending))]
    private string _statusKind = "Ready";

    [ObservableProperty] private bool _canQuickImportMissingMark;

    public FleetMachineItem(MachineProfile profile, bool isChecked, Action<FleetMachineItem> onCheckChanged)
    {
        Profile = profile;
        _isChecked = isChecked;
        _onCheckChanged = onCheckChanged;
    }

    partial void OnIsCheckedChanged(bool value) => _onCheckChanged(this);

    public string DisplayName => Profile.ToolbarDisplayName;
    public string GroupBadgeText => string.IsNullOrWhiteSpace(Profile.GroupName) ? string.Empty : Profile.GroupName.Trim();
    public bool HasGroupBadge => !string.IsNullOrWhiteSpace(Profile.GroupName);
    public string EndpointText => Profile.EndpointDisplayText;

    public string SizeLimitText
    {
        get
        {
            bool hasW = Profile.MaxCarriageWidthMm > 1.0;
            bool hasL = Profile.MaxFeedLengthMm > 1.0;
            if (hasW && hasL) return $"Khổ tối đa: {Profile.MaxCarriageWidthMm:0.#}×{Profile.MaxFeedLengthMm:0.#} mm";
            if (hasW) return $"Ngang tối đa: {Profile.MaxCarriageWidthMm:0.#} mm";
            if (hasL) return $"Dài tối đa: {Profile.MaxFeedLengthMm:0.#} mm";
            return "Khổ: Không giới hạn";
        }
    }

    public bool IsStatusReady => StatusKind == "Ready";
    public bool IsStatusWarning => StatusKind == "Oversized";
    public bool IsStatusError => StatusKind is "MissingMark" or "DuplicateEndpoint" or "Failed";
    public bool IsStatusSuccess => StatusKind == "Succeeded";
    public bool IsStatusSending => StatusKind == "Sending";

    public void RefreshProfileMetadata()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(GroupBadgeText));
        OnPropertyChanged(nameof(HasGroupBadge));
        OnPropertyChanged(nameof(EndpointText));
        OnPropertyChanged(nameof(SizeLimitText));
    }
}

public partial class CutOrderPreviewViewModel : ObservableObject
{
    public const string AllGroupsLabel = "Tất cả nhóm";

    public sealed record ModeOption(CutOrderMode Mode, string Label);
    public sealed record CornerOption(CutStartCorner Corner, string Label);
    public sealed record PassOption(int Passes, string Label);
    public sealed record SpeedOption(double Multiplier, string Label);

    private readonly CutJob _sourceJob;
    private readonly ProfileRepository _profileRepository;
    private readonly ProfileCommandGenerator _generator = new();
    private readonly MultiCutterDispatchService _dispatchService = new();
    private readonly Action<CutOrderOptions>? _onSaveOptions;
    private readonly Action? _onBeforeFirstDispatch;
    private readonly IReadOnlyDictionary<Guid, StickerDesign>? _designLookup;
    private readonly double _sLineExtendMm;
    private readonly double _spacingHintMm;
    private readonly bool _avoidRegistrationMarks;
    private readonly double _markAvoidanceClearanceMm;
    private CutJob? _cachedTransientSLineJob;
    private bool _suppressSelectionCallback;
    private bool _hasTriggeredAutoSave;
    private CancellationTokenSource? _dispatchCts;

    public NestedSheet? SourceSheet { get; }
    public IReadOnlyDictionary<Guid, ArtworkRenderAsset>? ArtworkAssets { get; }
    public PaperSheet SourcePaper => _sourceJob.Paper;
    public RegistrationMarkSpec SourceMarks => _sourceJob.RegistrationMarks;

    public ObservableCollection<FleetMachineItem> AllMachines { get; } = new();
    public ObservableCollection<FleetMachineItem> FilteredMachines { get; } = new();
    public ObservableCollection<string> GroupFilterOptions { get; } = new();

    public IReadOnlyList<ModeOption> ModeOptions { get; } = new[]
    {
        new ModeOption(CutOrderMode.ReduceFeed, "Giảm kéo giấy"),
        new ModeOption(CutOrderMode.StripMode, "Cắt theo dải băng"),
        new ModeOption(CutOrderMode.ReduceTravel, "Giảm chạy không tải"),
        new ModeOption(CutOrderMode.None, "Không sắp xếp")
    };

    public IReadOnlyList<CornerOption> CornerOptions { get; } = new[]
    {
        new CornerOption(CutStartCorner.LeadingHome, "Dưới - Phải (Đầu tờ / Home)"),
        new CornerOption(CutStartCorner.LeadingFar, "Dưới - Trái (Đầu tờ)"),
        new CornerOption(CutStartCorner.TrailingHome, "Trên - Phải (Cuối tờ)"),
        new CornerOption(CutStartCorner.TrailingFar, "Trên - Trái (Cuối tờ)")
    };

    public IReadOnlyList<PassOption> PassOptions { get; } = new[]
    {
        new PassOption(1, "1 lượt"),
        new PassOption(2, "2 lượt"),
        new PassOption(3, "3 lượt")
    };

    public IReadOnlyList<SpeedOption> SpeedOptions { get; } = new[]
    {
        new SpeedOption(0.5, "0.5x"),
        new SpeedOption(1.0, "1x"),
        new SpeedOption(2.0, "2x"),
        new SpeedOption(5.0, "5x"),
        new SpeedOption(10.0, "10x")
    };

    [ObservableProperty] private string _machineHeaderText = "Chưa có máy cắt";
    public string FeedDirectionBanner { get; private set; } = string.Empty;

    [ObservableProperty] private FleetMachineItem? _previewMachine;
    [ObservableProperty] private string _selectedGroupFilter = AllGroupsLabel;
    [ObservableProperty] private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStripModeSelected))]
    private CutOrderMode _selectedMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomStartCorner))]
    [NotifyPropertyChangedFor(nameof(StartCornerShortLabel))]
    private CutStartCorner _selectedStartCorner;
    [ObservableProperty] private double _stripWidthMm;
    [ObservableProperty] private bool _cutInnerHolesFirst;
    [ObservableProperty] private bool _optimizeClosedStartPoint;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCutPass1))]
    [NotifyPropertyChangedFor(nameof(IsCutPass2))]
    [NotifyPropertyChangedFor(nameof(IsCutPass3))]
    [NotifyPropertyChangedFor(nameof(HasCutPassBadge))]
    [NotifyPropertyChangedFor(nameof(CutPassBadgeText))]
    private int _cutPasses;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SLineStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(SLineShortChipText))]
    private bool _useSLineOrSharedForThisCut;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotDispatching))]
    [NotifyPropertyChangedFor(nameof(SendButtonLabel))]
    private bool _isDispatching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetryFailedButtonLabel))]
    private int _failedMachineCount;

    [ObservableProperty] private string _fleetSummaryText = "0 máy được chọn";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterStatusText))]
    private string _lastDispatchSummary = string.Empty;
    [ObservableProperty] private bool _hasCompletedAtLeastOneBatch;

    public bool HasInnerHoles { get; }
    public bool IsCutPass1 => CutPasses == 1;
    public bool IsCutPass2 => CutPasses == 2;
    public bool IsCutPass3 => CutPasses == 3;
    public bool HasCutPassBadge => CutPasses > 1;
    public string CutPassBadgeText => $"Cắt {CutPasses} lượt";
    public bool HasCustomStartCorner => SelectedStartCorner != CutStartCorner.LeadingHome;
    public string StartCornerShortLabel => SelectedStartCorner switch
    {
        CutStartCorner.LeadingFar => "Dưới-Trái",
        CutStartCorner.TrailingHome => "Trên-Phải",
        CutStartCorner.TrailingFar => "Trên-Trái",
        _ => "Dưới-Phải"
    };

    public bool IsNotDispatching => !IsDispatching;
    public bool HasFailedMachines => FailedMachineCount > 0 && !IsDispatching;
    public string RetryFailedButtonLabel => $"↻ Gửi lại ({FailedMachineCount})";
    public string CloseButtonLabel => HasCompletedAtLeastOneBatch ? "Đóng" : "Hủy";
    public bool HasNoMachines => AllMachines.Count == 0;

    public string FooterStatusText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(LastDispatchSummary))
                return LastDispatchSummary;
            int count = AllMachines.Count(m => m.IsChecked);
            return count > 0
                ? $"Sẵn sàng gửi tới {count} máy cắt đã chọn"
                : "Chưa chọn máy cắt nào";
        }
    }

    public string SendButtonLabel
    {
        get
        {
            if (IsDispatching)
                return "Đang gửi...";
            int count = AllMachines.Count(m => m.IsChecked);
            if (count <= 0)
                return "Chọn máy để cắt";
            return $"Gửi lệnh cắt ({count} máy)";
        }
    }

    public bool CanToggleSLineOrShared => SourceSheet != null && SourceSheet.Placements.Count > 0;

    public string SLineToggleShortLabel
        => SourceSheet?.GeneratedMode == NestingMode.GridSharedCut
            ? "Cắt thẳng kẻ ô"
            : "Cắt liên tục S-Line";

    public string SLineShortChipText
    {
        get
        {
            if (!CanToggleSLineOrShared || SourceSheet == null)
                return string.Empty;
            if (!UseSLineOrSharedForThisCut)
                return $"{SourceSheet.Placements.Sum(p => p.CutPathsMm.Count)} vòng kín";
            int activeCount = BuildEffectiveCutJob().CutPaths.Count;
            return SourceSheet.GeneratedMode == NestingMode.GridSharedCut
                ? $"{activeCount} đường thẳng"
                : $"{activeCount} nét liền";
        }
    }

    public string SLineToggleCheckboxLabel
        => SourceSheet?.GeneratedMode == NestingMode.GridSharedCut
            ? "Dùng đường cắt thẳng kẻ ô cho lần cắt này"
            : "⚡ Cắt liên tục S-Line cho lần cắt này (không lệch bản in 0.00 mm)";

    public string SLineStatusBadgeText
    {
        get
        {
            if (!CanToggleSLineOrShared || SourceSheet == null)
                return string.Empty;

            int closedCount = SourceSheet.Placements.Sum(p => p.CutPathsMm.Count);
            bool isStraightGrid = SourceSheet.GeneratedMode == NestingMode.GridSharedCut;

            if (!UseSLineOrSharedForThisCut)
            {
                return isStraightGrid
                    ? $"Đang cắt vòng kín từng tem ({closedCount} vòng kín) — tích bên phải để bật lại cắt thẳng kẻ ô"
                    : $"Đang cắt từng tem rời ({closedCount} vòng kín) — kể cả tờ đã in xong vẫn có thể tích bên phải để nối S-Line ngay";
            }

            int activeCount = BuildEffectiveCutJob().CutPaths.Count;
            return isStraightGrid
                ? $"⚡ Đang dùng Cắt thẳng kẻ ô: {activeCount} đường thẳng (giảm từ {closedCount} vòng kín)"
                : $"⚡ Đang bật Cắt liên tục S-Line: {activeCount} nét liền (từ {closedCount} vòng kín · giữ nguyên tọa độ in 0.00 mm)";
        }
    }

    // Transient per-cut feed rotation (0 / 90 / 180 / 270 CW) — always starts at 0° on dialog open!
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRotation0))]
    [NotifyPropertyChangedFor(nameof(IsRotation90))]
    [NotifyPropertyChangedFor(nameof(IsRotation180))]
    [NotifyPropertyChangedFor(nameof(IsRotation270))]
    [NotifyPropertyChangedFor(nameof(IsCustomRotationActive))]
    [NotifyPropertyChangedFor(nameof(RotationBadgeText))]
    [NotifyPropertyChangedFor(nameof(RotationWarningBannerText))]
    private int _feedRotationCwDegrees;

    [ObservableProperty] private double _selectedSpeedMultiplier = 1.0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseButtonLabel))]
    [NotifyPropertyChangedFor(nameof(PlayPauseShortIcon))]
    private bool _isPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepProgressLabel))]
    private int _currentStep;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepProgressLabel))]
    private int _totalSteps;

    // Stats readout (projected for PreviewMachine)
    [ObservableProperty] private string _pathCountText = "0";
    [ObservableProperty] private string _cutLengthText = "0.00 m";
    [ObservableProperty] private string _penUpTravelText = "0.00 m";
    [ObservableProperty] private string _feedBacktrackText = "0.00 m";
    [ObservableProperty] private string _statusBannerText = string.Empty;

    // Right-pane Placement Guide readout & 2D machine dimension limit warning
    [ObservableProperty] private string _placementEdgeInstruction = string.Empty;
    [ObservableProperty] private string _placementSizeSummary = string.Empty;
    [ObservableProperty] private bool _isExceedingMachineSize;
    [ObservableProperty] private string _machineSizeWarningText = string.Empty;

    // Compact V4 header display properties
    [ObservableProperty] private string _previewMachineName = "Chưa có máy";
    [ObservableProperty] private string _previewSheetSizeText = string.Empty;

    public bool IsStripModeSelected => SelectedMode == CutOrderMode.StripMode;
    public bool IsRotation0 => FeedRotationCwDegrees == 0;
    public bool IsRotation90 => FeedRotationCwDegrees == 90;
    public bool IsRotation180 => FeedRotationCwDegrees == 180;
    public bool IsRotation270 => FeedRotationCwDegrees == 270;
    public bool IsCustomRotationActive => FeedRotationCwDegrees != 0;
    public string RotationBadgeText => FeedRotationCwDegrees == 0 ? string.Empty : $"Xoay {FeedRotationCwDegrees}°";

    public string RotationWarningBannerText => FeedRotationCwDegrees == 0
        ? string.Empty
        : $"⚠ Đang xoay lệnh cắt {FeedRotationCwDegrees}° (chỉ áp dụng lần cắt này, không đổi Canvas) — Đặt tờ in khớp hình bên phải trước khi cắt!";

    public string PlayPauseButtonLabel => IsPlaying ? "⏸ Tạm dừng" : "▶ Phát";
    public string PlayPauseShortIcon => IsPlaying ? "⏸" : "▶";
    public string StepProgressLabel => $"{CurrentStep} / {TotalSteps}";

    public PaperSheet MachinePaper { get; private set; }
    public CutOrderOptimizationResult OptimizationResult { get; private set; }
    public int TotalCcwSteps { get; private set; }
    public int VisualSheetCwDegrees { get; private set; }

    public event EventHandler? SimulationRenderRequested;
    public event EventHandler? PlaybackStateChanged;
    public event EventHandler? RequestCloseSingleSuccess;

    public CutOrderPreviewViewModel(
        CutJob sourceJob,
        ProfileRepository profileRepository,
        CutOrderOptions initialOptions,
        NestedSheet? sourceSheet = null,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset>? artworkAssets = null,
        Action<CutOrderOptions>? onSaveOptions = null,
        Action? onBeforeFirstDispatch = null,
        IReadOnlyDictionary<Guid, StickerDesign>? designLookup = null,
        double sLineExtendMm = 1.5,
        double spacingHintMm = 3.0,
        bool avoidRegistrationMarks = true,
        double markAvoidanceClearanceMm = 2.5)
    {
        _sourceJob = sourceJob ?? throw new ArgumentNullException(nameof(sourceJob));
        _profileRepository = profileRepository ?? throw new ArgumentNullException(nameof(profileRepository));
        SourceSheet = sourceSheet;
        ArtworkAssets = artworkAssets;
        _onSaveOptions = onSaveOptions;
        _onBeforeFirstDispatch = onBeforeFirstDispatch;
        _designLookup = designLookup;
        _sLineExtendMm = sLineExtendMm;
        _spacingHintMm = spacingHintMm;
        _avoidRegistrationMarks = avoidRegistrationMarks;
        _markAvoidanceClearanceMm = markAvoidanceClearanceMm;

        // Sync initial S-Line / Shared-Grid checkbox from the sheet's current state (operator can freely toggle ON or OFF at cut time!)
        _useSLineOrSharedForThisCut = sourceSheet != null &&
            (sourceSheet.IsSLineEnabled || sourceSheet.SharedCutPathsMm is { Count: > 0 });

        var holeCheckPaths = sourceSheet != null && sourceSheet.Placements.Count > 0
            ? sourceSheet.ToCutJob(_sourceJob.Name, useSharedPaths: false).CutPaths
            : _sourceJob.CutPaths;
        HasInnerHoles = DetectHasInnerHoles(holeCheckPaths);

        var opts = (initialOptions ?? new CutOrderOptions()).Clone();

        _selectedMode = opts.Mode;
        _selectedStartCorner = opts.StartCorner;
        _stripWidthMm = Math.Clamp(opts.StripWidthMm, 20.0, 250.0);
        _cutInnerHolesFirst = opts.CutInnerHolesFirst;
        _optimizeClosedStartPoint = opts.OptimizeClosedStartPoint;
        _cutPasses = Math.Clamp(opts.CutPasses, 1, 3);
        _feedRotationCwDegrees = 0;

        MachinePaper = sourceJob.Paper.Clone();
        OptimizationResult = new CutOrderOptimizationResult(
            new List<CutPolyline>(),
            new CutOrderMetrics(0, 0, 0, 0, 0),
            new CutOrderMetrics(0, 0, 0, 0, 0),
            new PointMm(0, 0));

        ReloadFleetProfiles(opts.LastSelectedProfileNames, preferredPreviewName: null);
        RecomputePreview(resetToFullView: true);
    }

    private MachineProfile ActivePreviewProfile
        => PreviewMachine?.Profile
           ?? AllMachines.FirstOrDefault(m => m.IsChecked)?.Profile
           ?? AllMachines.FirstOrDefault()?.Profile
           ?? MachineProfile.CreateDefaultCcdA4Profile();

    public CutJob BuildEffectiveCutJob()
    {
        if (SourceSheet == null || SourceSheet.Placements.Count == 0)
            return _sourceJob;

        if (!UseSLineOrSharedForThisCut)
            return SourceSheet.ToCutJob(_sourceJob.Name, useSharedPaths: false);

        // Sheet already has precomputed S-Line or GridSharedCut paths -> reuse verbatim
        if (SourceSheet.SharedCutPathsMm is { Count: > 0 })
            return SourceSheet.ToCutJob(_sourceJob.Name, useSharedPaths: true);

        // Sheet was printed/saved with separate contours -> synthesize S-Line toolpaths transiently with 0.00 mm shift!
        _cachedTransientSLineJob ??= AutoNestingEngine.BuildTransientSLineCutJob(
            SourceSheet,
            _designLookup,
            _sLineExtendMm,
            _spacingHintMm,
            _avoidRegistrationMarks,
            _markAvoidanceClearanceMm,
            _sourceJob.Name);
        return _cachedTransientSLineJob;
    }

    public CutOrderOptions BuildOptions() => new()
    {
        Mode = SelectedMode,
        StartCorner = SelectedStartCorner,
        StripWidthMm = Math.Clamp(StripWidthMm, 20.0, 250.0),
        CutInnerHolesFirst = CutInnerHolesFirst,
        OptimizeClosedStartPoint = OptimizeClosedStartPoint,
        CutPasses = Math.Clamp(CutPasses, 1, 3),
        SkipPreviewDialogOnCut = false,
        LastSelectedProfileNames = AllMachines.Where(m => m.IsChecked).Select(m => m.Profile.ProfileName).ToList(),
        FeedRotationCwDegrees = FeedRotationCwDegrees
    };

    private void ReloadFleetProfiles(IReadOnlyCollection<string>? checkedNames, string? preferredPreviewName)
    {
        _suppressSelectionCallback = true;
        try
        {
            var profiles = _profileRepository.LoadAll();
            var checkedSet = new HashSet<string>(
                checkedNames ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);

            // If no previous selection matches any existing profile, pre-select the Default machine (or the first available machine)
            if (!profiles.Any(p => checkedSet.Contains(p.ProfileName)))
            {
                var def = profiles.FirstOrDefault(p => p.IsDefault) ?? profiles.FirstOrDefault();
                if (def != null)
                    checkedSet.Add(def.ProfileName);
            }

            AllMachines.Clear();
            foreach (var p in profiles)
            {
                bool check = checkedSet.Contains(p.ProfileName);
                AllMachines.Add(new FleetMachineItem(p, check, OnMachineItemCheckedChanged));
            }

            // Rebuild group filter options
            string prevGroup = SelectedGroupFilter;
            GroupFilterOptions.Clear();
            GroupFilterOptions.Add(AllGroupsLabel);
            foreach (var grp in profiles
                         .Select(p => p.GroupName?.Trim())
                         .Where(g => !string.IsNullOrWhiteSpace(g))
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g))
            {
                GroupFilterOptions.Add(grp!);
            }

            SelectedGroupFilter = GroupFilterOptions.Contains(prevGroup) ? prevGroup : AllGroupsLabel;
            OnPropertyChanged(nameof(HasNoMachines));

            ApplyMachineFilter();

            PreviewMachine = AllMachines.FirstOrDefault(m =>
                                 !string.IsNullOrWhiteSpace(preferredPreviewName) &&
                                 string.Equals(m.Profile.ProfileName, preferredPreviewName, StringComparison.OrdinalIgnoreCase))
                             ?? AllMachines.FirstOrDefault(m => m.IsChecked)
                             ?? AllMachines.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        RefreshFleetPreflightStates();
    }

    private void ApplyMachineFilter()
    {
        string q = (SearchQuery ?? string.Empty).Trim();
        bool filterGroup = !string.IsNullOrWhiteSpace(SelectedGroupFilter) &&
                           !string.Equals(SelectedGroupFilter, AllGroupsLabel, StringComparison.OrdinalIgnoreCase);

        FilteredMachines.Clear();
        foreach (var item in AllMachines)
        {
            if (filterGroup && !string.Equals(item.Profile.GroupName?.Trim(), SelectedGroupFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(q) &&
                !item.Profile.ProfileName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.EndpointText.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(item.Profile.GroupName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredMachines.Add(item);
        }
    }

    private void OnMachineItemCheckedChanged(FleetMachineItem item)
    {
        if (_suppressSelectionCallback)
            return;

        if (item.IsChecked && PreviewMachine == null)
            PreviewMachine = item;

        RefreshFleetPreflightStates();
    }

    private void RefreshFleetPreflightStates()
    {
        var job = BuildEffectiveCutJob();
        var opts = BuildOptions();
        var markType = job.RegistrationMarks.Type;
        string markLabel = markType == RegistrationMarkType.CornerL ? "Bon chữ L" : "Bon tròn Ø5mm";

        var checkedMachines = AllMachines.Where(m => m.IsChecked).ToList();
        var endpointCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in checkedMachines)
        {
            string key = m.Profile.GetNormalizedEndpointKey();
            endpointCounts[key] = endpointCounts.TryGetValue(key, out int c) ? c + 1 : 1;
        }

        int readyChecked = 0;
        int warnChecked = 0;
        int blockedChecked = 0;

        foreach (var item in AllMachines)
        {
            bool hasMarkProto = item.Profile.HasProtocolForMarkType(markType);
            item.CanQuickImportMissingMark = !hasMarkProto;

            if (item.IsChecked && endpointCounts.TryGetValue(item.Profile.GetNormalizedEndpointKey(), out int epCount) && epCount > 1)
            {
                item.StatusKind = "DuplicateEndpoint";
                item.StatusText = "⛔ Trùng IP/Cổng với máy đang chọn!";
                blockedChecked++;
                continue;
            }

            if (!hasMarkProto)
            {
                item.StatusKind = "MissingMark";
                item.StatusText = $"❌ Thiếu cấu hình {markLabel}";
                if (item.IsChecked) blockedChecked++;
                continue;
            }

            var machinePaper = ProfileCommandGenerator.TransformPaperForMachineFeed(
                job.Paper, item.Profile.PortraitFeedMode, opts.FeedRotationCwDegrees);
            var (overW, overL, _, _, limitWarn) = item.Profile.EvaluateMachineSheetLimits(machinePaper);
            if (overW || overL)
            {
                item.StatusKind = "Oversized";
                item.StatusText = $"⚠ {limitWarn}";
                if (item.IsChecked) warnChecked++;
                continue;
            }

            item.StatusKind = "Ready";
            item.StatusText = item.IsChecked ? "● Sẵn sàng" : "Chưa chọn";
            if (item.IsChecked) readyChecked++;
        }

        FailedMachineCount = 0;
        OnPropertyChanged(nameof(HasFailedMachines));
        OnPropertyChanged(nameof(SendButtonLabel));
        OnPropertyChanged(nameof(FooterStatusText));

        if (checkedMachines.Count == 0)
        {
            FleetSummaryText = $"0/{AllMachines.Count} máy";
        }
        else
        {
            string extra = blockedChecked > 0
                ? $" · {blockedChecked} lỗi"
                : (warnChecked > 0 ? $" · {warnChecked} vượt khổ" : string.Empty);
            FleetSummaryText = $"Đã chọn {checkedMachines.Count}/{AllMachines.Count} máy{extra}";
        }
    }

    partial void OnPreviewMachineChanged(FleetMachineItem? value) => RecomputePreview(resetToFullView: false);
    partial void OnSelectedGroupFilterChanged(string value) => ApplyMachineFilter();
    partial void OnSearchQueryChanged(string value) => ApplyMachineFilter();

    partial void OnSelectedModeChanged(CutOrderMode value) => RecomputePreview(resetToFullView: true);
    partial void OnSelectedStartCornerChanged(CutStartCorner value) => RecomputePreview(resetToFullView: true);
    partial void OnCutInnerHolesFirstChanged(bool value) => RecomputePreview(resetToFullView: true);
    partial void OnOptimizeClosedStartPointChanged(bool value) => RecomputePreview(resetToFullView: true);
    partial void OnCutPassesChanged(int value) => RecomputePreview(resetToFullView: true);

    partial void OnUseSLineOrSharedForThisCutChanged(bool value)
    {
        RefreshFleetPreflightStates();
        RecomputePreview(resetToFullView: true);
        OnPropertyChanged(nameof(SLineStatusBadgeText));
    }

    partial void OnFeedRotationCwDegreesChanged(int value)
    {
        RefreshFleetPreflightStates();
        RecomputePreview(resetToFullView: true);
    }

    [RelayCommand]
    private void SetFeedRotation(string? degParam)
    {
        if (int.TryParse(degParam, out int deg))
        {
            int normalized = ((deg % 360) + 360) % 360;
            if (normalized is 0 or 90 or 180 or 270 && FeedRotationCwDegrees != normalized)
                FeedRotationCwDegrees = normalized;
        }
    }

    [RelayCommand]
    private void SetCutPasses(string? passParam)
    {
        if (int.TryParse(passParam, out int passes))
        {
            int clamped = Math.Clamp(passes, 1, 3);
            if (CutPasses != clamped)
                CutPasses = clamped;
        }
    }

    [RelayCommand]
    private void SelectVisibleMachines()
    {
        if (IsDispatching) return;
        _suppressSelectionCallback = true;
        try
        {
            foreach (var item in FilteredMachines)
                item.IsChecked = true;
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
        RefreshFleetPreflightStates();
    }

    [RelayCommand]
    private void ClearVisibleSelection()
    {
        if (IsDispatching) return;
        _suppressSelectionCallback = true;
        try
        {
            foreach (var item in FilteredMachines)
                item.IsChecked = false;
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
        RefreshFleetPreflightStates();
    }

    [RelayCommand]
    private void OpenProfileManagerInDialog()
    {
        if (IsDispatching) return;

        var checkedNames = AllMachines.Where(m => m.IsChecked).Select(m => m.Profile.ProfileName).ToList();
        string? previewName = PreviewMachine?.Profile.ProfileName;

        var vm = new ProfileManagerViewModel(_profileRepository, previewName);
        var window = new Views.ProfileManagerWindow(vm)
        {
            Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow
        };
        window.ShowDialog();

        ReloadFleetProfiles(checkedNames, vm.LastSavedProfileName ?? previewName);
        RecomputePreview(resetToFullView: false);
    }

    [RelayCommand]
    private void AddNewMachineFromPlt()
    {
        if (IsDispatching) return;

        var checkedNames = AllMachines.Where(m => m.IsChecked).Select(m => m.Profile.ProfileName).ToList();
        var vm = new ImportProfileFromPltViewModel(_profileRepository);
        var window = new Views.ImportProfileFromPltWindow(vm)
        {
            Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow
        };

        if (window.ShowDialog() == true && vm.SavedProfile != null)
        {
            checkedNames.Add(vm.SavedProfile.ProfileName);
            ReloadFleetProfiles(checkedNames, vm.SavedProfile.ProfileName);
            RecomputePreview(resetToFullView: false);
        }
    }

    [RelayCommand]
    private void QuickImportMissingMark(FleetMachineItem? item)
    {
        if (item == null || IsDispatching)
            return;

        var markType = _sourceJob.RegistrationMarks.Type;
        string markLabel = markType == RegistrationMarkType.CornerL ? "Bon góc chữ L" : "Bon tròn Ø5mm";

        var dialog = new OpenFileDialog
        {
            Title = $"Chọn file .PLT mẫu được xuất với {markLabel} cho máy '{item.Profile.ProfileName}'",
            Filter = "Plotter / Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var analyzed = PltProfileAnalyzer.AnalyzeFile(dialog.FileName, item.Profile.ProfileName);
            item.Profile.SetProtocolForMarkType(markType, analyzed.SuggestedProfile.Protocol);
            _profileRepository.Save(item.Profile);

            item.RefreshProfileMetadata();
            RefreshFleetPreflightStates();
            LastDispatchSummary = $"✓ Đã nạp cấu hình {markLabel} cho máy '{item.Profile.ProfileName}'!";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể đọc file .PLT {markLabel}: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task StartDispatchAsync()
    {
        if (IsDispatching)
            return;

        var checkedItems = AllMachines.Where(m => m.IsChecked).ToList();
        if (checkedItems.Count == 0)
        {
            MessageBox.Show(
                AllMachines.Count == 0
                    ? "Chưa có máy cắt nào trong danh sách. Hãy bấm '+ Thêm máy' ở cột bên trái để thêm máy cắt từ file .PLT."
                    : "Vui lòng tích chọn ít nhất 1 máy cắt ở cột bên trái trước khi gửi lệnh.",
                "Chưa chọn máy cắt",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var effectiveJob = BuildEffectiveCutJob();
        var opts = BuildOptions();
        var preflight = _dispatchService.ValidateSelection(effectiveJob, checkedItems.Select(i => i.Profile).ToList(), opts);

        // 1. Hard block on duplicate physical IP:Port / COM / Printer among selected machines
        if (preflight.HasDuplicateEndpoints)
        {
            var conflictLines = preflight.DuplicateEndpoints
                .Select(c => $"• {c.EndpointDisplay}: {string.Join(", ", c.ProfileNames)}");
            MessageBox.Show(
                "Phát hiện các máy đang tích chọn dùng trùng địa chỉ kết nối vật lý:\n\n" +
                string.Join("\n", conflictLines) +
                "\n\nVui lòng bỏ tích máy trùng hoặc bấm '⚙ Quản lý máy' để sửa lại IP / Cổng trước khi gửi đồng loạt.",
                "Chặn trùng địa chỉ kết nối",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        // 2. Filter out machines missing current registration mark protocol
        string markLabel = effectiveJob.RegistrationMarks.Type == RegistrationMarkType.CornerL ? "Bon chữ L" : "Bon tròn Ø5mm";
        if (preflight.HasMissingMarkProtocols)
        {
            if (preflight.ProtocolReadyProfiles.Count == 0)
            {
                MessageBox.Show(
                    $"Các máy đang chọn chưa có cấu hình cho {markLabel}.\nHãy bấm nút '+ Nạp .PLT' ngay trên dòng máy ở cột bên trái để nạp cấu hình {markLabel}.",
                    "Thiếu cấu hình kiểu Bon cắt",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string skippedNames = string.Join(", ", preflight.MissingMarkProtocolProfiles.Select(p => p.ProfileName));
            var confirmSkipMark = MessageBox.Show(
                $"Có {preflight.MissingMarkProtocolProfiles.Count} máy chưa có cấu hình {markLabel} ({skippedNames}) sẽ được bỏ qua.\n\n" +
                $"Tiếp tục gửi lệnh cắt cho {preflight.ProtocolReadyProfiles.Count} máy hợp lệ còn lại?",
                "Bỏ qua máy thiếu cấu hình Bon",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirmSkipMark != MessageBoxResult.Yes)
                return;
        }

        // 3. Guard 2D cutting dimension limits (MaxCarriageWidthMm & MaxFeedLengthMm)
        List<MachineProfile> targetProfiles;
        if (preflight.HasOversizedProfiles)
        {
            var overLines = preflight.OversizedProfiles
                .Take(8)
                .Select(o => $"• {o.Profile.ProfileName}: {o.WarningText}");

            if (preflight.StrictlyReadyProfiles.Count > 0)
            {
                var choice = MessageBox.Show(
                    $"Có {preflight.OversizedProfiles.Count} máy bị vượt khổ cắt tối đa đã cài đặt:\n" +
                    string.Join("\n", overLines) +
                    $"\n\n• Bấm [Yes]: Chỉ gửi an toàn cho {preflight.StrictlyReadyProfiles.Count} máy vừa khổ (Khuyên dùng)\n" +
                    $"• Bấm [No]: Vẫn ép gửi cho tất cả {preflight.ProtocolReadyProfiles.Count} máy\n" +
                    "• Bấm [Cancel]: Hủy để kiểm tra lại hướng xoay giấy",
                    "Cảnh báo vượt khổ máy cắt",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (choice == MessageBoxResult.Cancel)
                    return;

                targetProfiles = choice == MessageBoxResult.Yes
                    ? preflight.StrictlyReadyProfiles.ToList()
                    : preflight.ProtocolReadyProfiles.ToList();
            }
            else
            {
                var choice = MessageBox.Show(
                    "Khổ giấy nạp hiện tại vượt quá giới hạn khổ cắt tối đa của máy đã chọn:\n\n" +
                    string.Join("\n", overLines) +
                    "\n\nBạn có chắc chắn vẫn muốn gửi lệnh cắt này không?",
                    "Cảnh báo vượt khổ máy cắt",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (choice != MessageBoxResult.Yes)
                    return;

                targetProfiles = preflight.ProtocolReadyProfiles.ToList();
            }
        }
        else
        {
            targetProfiles = preflight.StrictlyReadyProfiles.ToList();
        }

        if (targetProfiles.Count == 0)
            return;

        // Persist options & auto-save project once before firing fleet dispatch
        _onSaveOptions?.Invoke(opts);
        if (!_hasTriggeredAutoSave)
        {
            _hasTriggeredAutoSave = true;
            _onBeforeFirstDispatch?.Invoke();
        }

        bool isSingleMachineCall = checkedItems.Count == 1 && targetProfiles.Count == 1;
        await ExecuteFleetBatchAsync(effectiveJob, opts, targetProfiles, autoCloseOnSingleSuccess: isSingleMachineCall);
    }

    [RelayCommand]
    private async Task RetryFailedMachinesAsync()
    {
        if (IsDispatching)
            return;

        var failedProfiles = AllMachines
            .Where(m => m.IsChecked && m.StatusKind == "Failed")
            .Select(m => m.Profile)
            .ToList();

        if (failedProfiles.Count == 0)
            return;

        await ExecuteFleetBatchAsync(BuildEffectiveCutJob(), BuildOptions(), failedProfiles, autoCloseOnSingleSuccess: false);
    }

    [RelayCommand]
    private void CancelDispatch()
    {
        _dispatchCts?.Cancel();
    }

    private async Task ExecuteFleetBatchAsync(
        CutJob effectiveJob,
        CutOrderOptions opts,
        IReadOnlyList<MachineProfile> targetProfiles,
        bool autoCloseOnSingleSuccess)
    {
        IsDispatching = true;
        _dispatchCts?.Dispose();
        _dispatchCts = new CancellationTokenSource();

        var itemByName = AllMachines.ToDictionary(m => m.Profile.ProfileName, m => m, StringComparer.OrdinalIgnoreCase);
        LastDispatchSummary = $"⏳ Đang mã hóa & gửi song song tới {targetProfiles.Count} máy cắt...";

        try
        {
            var batchResult = await _dispatchService.DispatchBatchAsync(
                effectiveJob,
                targetProfiles,
                opts,
                onMachineProgress: progress =>
                {
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (!itemByName.TryGetValue(progress.Profile.ProfileName, out var row))
                            return;

                        row.StatusText = progress.StatusText;
                        row.StatusKind = progress.State switch
                        {
                            MachineDispatchState.Succeeded => "Succeeded",
                            MachineDispatchState.Failed => "Failed",
                            MachineDispatchState.Cancelled => "Failed",
                            _ => "Sending"
                        };
                    });
                },
                maxConcurrency: 8,
                cancellationToken: _dispatchCts.Token);

            HasCompletedAtLeastOneBatch = true;
            OnPropertyChanged(nameof(CloseButtonLabel));

            LastDispatchSummary = batchResult.SummaryMessage;
            FailedMachineCount = AllMachines.Count(m => m.IsChecked && m.StatusKind == "Failed");
            OnPropertyChanged(nameof(HasFailedMachines));

            if (autoCloseOnSingleSuccess && batchResult.SucceededCount == 1 && batchResult.FailedCount == 0)
            {
                RequestCloseSingleSuccess?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            IsDispatching = false;
            OnPropertyChanged(nameof(HasFailedMachines));
        }
    }

    partial void OnStripWidthMmChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, 20.0, 250.0), 0);
        if (Math.Abs(clean - value) > 1e-6)
        {
            StripWidthMm = clean;
            return;
        }
        if (SelectedMode == CutOrderMode.StripMode)
            RecomputePreview(resetToFullView: true);
    }

    partial void OnCurrentStepChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, TotalSteps);
        if (clamped != value)
        {
            CurrentStep = clamped;
            return;
        }
        SimulationRenderRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsPlayingChanged(bool value) => PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    partial void OnSelectedSpeedMultiplierChanged(double value) => PlaybackStateChanged?.Invoke(this, EventArgs.Empty);

    private void RecomputePreview(bool resetToFullView)
    {
        IsPlaying = false;
        var profile = ActivePreviewProfile;
        PreviewMachineName = AllMachines.Count == 0 ? "Chưa có máy" : profile.ProfileName;
        MachineHeaderText = AllMachines.Count == 0
            ? "Chưa có máy cắt nào — bấm '+ Thêm máy' ở cột trái"
            : $"Đang xem hệ quy chiếu: {profile.ToolbarDisplayName} · {profile.EndpointDisplayText}";

        var opts = BuildOptions();
        var effectiveJob = BuildEffectiveCutJob();
        var (machinePaper, result, _) = ProfileCommandGenerator.PrepareMachineSpacePreview(effectiveJob, profile, opts);
        MachinePaper = machinePaper;
        PreviewSheetSizeText = $"{machinePaper.HeightMm:0.#} × {machinePaper.WidthMm:0.#} mm";
        OptimizationResult = result;

        TotalCcwSteps = ProfileCommandGenerator.ComputeTotalCcwSteps(_sourceJob.Paper, profile.PortraitFeedMode, opts.FeedRotationCwDegrees);
        VisualSheetCwDegrees = ((3 - TotalCcwSteps) * 90 + 360) % 360;

        PlacementEdgeInstruction = VisualSheetCwDegrees switch
        {
            90 => "Mép PHẢI của bản thiết kế đưa vào máy trước",
            180 => "Mép TRÊN của bản thiết kế đưa vào máy trước (quay ngược đầu)",
            270 => "Mép TRÁI của bản thiết kế đưa vào máy trước",
            _ => "Mép DƯỚI của bản thiết kế đưa vào máy trước (đặt xuôi chiều)"
        };

        PlacementSizeSummary = $"Ngang thanh dao (Y): {machinePaper.HeightMm:0.#} mm  ·  Dài kéo giấy (X): {machinePaper.WidthMm:0.#} mm";

        var (overW, overL, _, _, limitWarn) = profile.EvaluateMachineSheetLimits(machinePaper);
        IsExceedingMachineSize = overW || overL;
        MachineSizeWarningText = IsExceedingMachineSize
            ? $"⛔ Máy '{profile.ProfileName}': {limitWarn}!"
            : string.Empty;

        string rotTag = opts.FeedRotationCwDegrees == 0 ? "Chuẩn 0°" : $"Đã xoay {opts.FeedRotationCwDegrees}°";
        FeedDirectionBanner = $"▼ [{profile.ProfileName}] ({rotTag}): Ngang {machinePaper.HeightMm:0.#} × Dài {machinePaper.WidthMm:0.#} mm · Home: Dưới-Phải (0,0)";
        OnPropertyChanged(nameof(FeedDirectionBanner));

        TotalSteps = result.OrderedPaths.Count;
        CurrentStep = resetToFullView ? TotalSteps : Math.Min(CurrentStep, TotalSteps);

        var m = result.Metrics;
        var baseM = result.BaselineNoneMetrics;

        PathCountText = opts.CutPasses > 1
            ? $"{m.PathCount} nét × {opts.CutPasses} lượt ({m.TotalPassSegments})"
            : $"{m.PathCount} nét";

        CutLengthText = $"{m.TotalCutLengthMm / 1000.0:0.00} m";
        PenUpTravelText = FormatMetricWithDelta(m.TotalPenUpTravelMm, baseM.TotalPenUpTravelMm);
        FeedBacktrackText = FormatMetricWithDelta(m.TotalFeedBacktrackMm, baseM.TotalFeedBacktrackMm);

        StatusBannerText = opts.Mode == CutOrderMode.None
            ? "Chế độ None: cắt từng hàng 1 chiều từ góc đã chọn (không zíc-zắc) · mã hóa riêng đúng Profile từng máy."
            : $"Sẵn sàng cắt từ góc {(opts.StartCorner is CutStartCorner.LeadingHome or CutStartCorner.LeadingFar ? "ĐẦU TỜ (X=0)" : "CUỐI TỜ")} · mã hóa độc lập đúng hệ quy chiếu từng máy.";

        SimulationRenderRequested?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatMetricWithDelta(double currentMm, double baselineMm)
    {
        string meters = $"{currentMm / 1000.0:0.00} m";
        if (baselineMm < 1.0 || Math.Abs(currentMm - baselineMm) < 1.0)
            return meters;

        double pct = (currentMm - baselineMm) / baselineMm * 100.0;
        return pct < 0
            ? $"{meters} (giảm {Math.Abs(pct):0.#}%)"
            : $"{meters} (+{pct:0.#}%)";
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (TotalSteps <= 0)
            return;

        if (!IsPlaying && CurrentStep >= TotalSteps)
            CurrentStep = 0;

        IsPlaying = !IsPlaying;
    }

    [RelayCommand]
    private void StepNext()
    {
        IsPlaying = false;
        if (TotalSteps <= 0)
            return;

        CurrentStep = CurrentStep >= TotalSteps ? 1 : CurrentStep + 1;
    }

    [RelayCommand]
    private void ResetPlayback()
    {
        IsPlaying = false;
        CurrentStep = 0;
    }

    public void AdvanceSimulationTick()
    {
        if (!IsPlaying)
            return;

        if (CurrentStep < TotalSteps)
            CurrentStep++;
        else
            IsPlaying = false;
    }

    [RelayCommand]
    private void SaveOrderedPlt()
    {
        if (AllMachines.Count == 0)
        {
            MessageBox.Show("Hãy thêm ít nhất 1 máy cắt để xuất file .PLT đúng hệ quy chiếu máy.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var profile = ActivePreviewProfile;
        string rotSuffix = FeedRotationCwDegrees == 0 ? string.Empty : $"_Rot{FeedRotationCwDegrees}";
        var dialog = new SaveFileDialog
        {
            Title = $"Lưu file .PLT theo hệ quy chiếu máy '{profile.ProfileName}'",
            Filter = "PLT Plotter File (*.plt)|*.plt|All Files (*.*)|*.*",
            FileName = $"Cut_{ProfileRepository.SanitizeFileName(profile.ProfileName)}_{SelectedMode}{rotSuffix}_{DateTime.Now:HHmmss}.plt"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var payload = _generator.Generate(BuildEffectiveCutJob(), profile, BuildOptions());
            File.WriteAllBytes(dialog.FileName, payload.RawBytes);
            StatusBannerText = $"Đã lưu file .PLT cho máy '{profile.ProfileName}' ({payload.RawBytes.Length:N0} bytes): {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu file .PLT: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Pure read-only UI check matching CutPathOptimizer's inner-hole containment rule so
    /// the "Cắt lỗ rỗng trước" checkbox is only shown when the job actually contains holes.
    /// </summary>
    private static bool DetectHasInnerHoles(IReadOnlyList<CutPolyline> paths)
    {
        const double eps = 0.05;
        var closed = new List<(CutPolyline Poly, double MinX, double MaxX, double MinY, double MaxY, double Area)>();
        for (int i = 0; i < paths.Count; i++)
        {
            var p = paths[i];
            if (!p.IsVisible || !p.IsClosed || p.Points.Count < 3)
                continue;

            double minX = p.Points[0].X, maxX = minX;
            double minY = p.Points[0].Y, maxY = minY;
            double area2 = 0.0;
            for (int k = 0; k < p.Points.Count; k++)
            {
                var a = p.Points[k];
                var b = p.Points[(k + 1) % p.Points.Count];
                if (a.X < minX) minX = a.X;
                if (a.X > maxX) maxX = a.X;
                if (a.Y < minY) minY = a.Y;
                if (a.Y > maxY) maxY = a.Y;
                area2 += a.X * b.Y - b.X * a.Y;
            }
            closed.Add((p, minX, maxX, minY, maxY, Math.Abs(area2) * 0.5));
        }

        for (int outerIdx = 0; outerIdx < closed.Count; outerIdx++)
        {
            var outer = closed[outerIdx];
            if (outer.Area < 1.0)
                continue;

            for (int innerIdx = 0; innerIdx < closed.Count; innerIdx++)
            {
                if (innerIdx == outerIdx)
                    continue;
                var inner = closed[innerIdx];
                if (inner.MinX < outer.MinX - eps || inner.MaxX > outer.MaxX + eps ||
                    inner.MinY < outer.MinY - eps || inner.MaxY > outer.MaxY + eps)
                    continue;
                if (inner.Area >= outer.Area * 0.98)
                    continue;

                if (IsPointInPolygon(inner.Poly.Points[0], outer.Poly.Points))
                    return true;
            }
        }

        return false;
    }

    private static bool IsPointInPolygon(PointMm pt, IReadOnlyList<PointMm> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i];
            var pj = poly[j];
            bool crosses = (pi.Y > pt.Y) != (pj.Y > pt.Y);
            if (crosses && pt.X < (pj.X - pi.X) * (pt.Y - pi.Y) / (pj.Y - pi.Y) + pi.X)
                inside = !inside;
        }
        return inside;
    }
}
