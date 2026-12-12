using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PrintCutStudio.App.Models;
using PrintCutStudio.App.Services;
using PrintCutStudio.App.Views;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using PrintCutStudio.Drivers.Projects;
using PrintCutStudio.Drivers.Transport;

namespace PrintCutStudio.App.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ProfileRepository _profileRepository;
    private readonly PaperPresetRepository _paperPresetRepository;
    private readonly PdfExportSettingsRepository _pdfSettingsRepository = new();
    private readonly CutOrderSettingsRepository _cutOrderSettingsRepository = new();
    private readonly SecuritySettingsRepository _securitySettingsRepository = new();
    private readonly ProjectArchiveService _projectArchiveService = new();
    private readonly ProfileCommandGenerator _profileGenerator = new();
    private SecuritySettings _securitySettings = new();

    private GeneratedCutPayload? _lastGeneratedPayload;
    private List<SavedProjectItem> _allSavedProjects = new();
    private bool _suppressAutoUpdate;
    private int _nextBlankTabNumber;

    // Multi-Tab Document Workspace (single SkiaCanvasControl projects ActiveTab)
    public ObservableCollection<WorkspaceDocumentTab> OpenTabs { get; } = new();

    [ObservableProperty]
    private WorkspaceDocumentTab _activeTab = null!;

    private Dictionary<Guid, ImportedDesignPackage> _designPackages => ActiveTab.DesignPackages;
    private Dictionary<Guid, ArtworkRenderAsset> _artworkLookup => ActiveTab.ArtworkLookup;
    private List<NestedSheet> _nestedSheets { get => ActiveTab.NestedSheets; set => ActiveTab.NestedSheets = value; }
    private int _currentSheetIndex { get => ActiveTab.CurrentSheetIndex; set => ActiveTab.CurrentSheetIndex = value; }
    private string? _currentProjectId { get => ActiveTab.ProjectId; set => ActiveTab.ProjectId = value; }
    private string? _currentProjectName { get => ActiveTab.ProjectName; set => ActiveTab.ProjectName = value; }
    private string? _currentProjectFilePath { get => ActiveTab.ProjectFilePath; set => ActiveTab.ProjectFilePath = value; }

    public ObservableCollection<MachineProfile> Profiles { get; } = new();
    public ObservableCollection<PaperPreset> PaperPresets { get; } = new();
    public ObservableCollection<StickerLayerItem> StickerItems { get; } = new();
    public ObservableCollection<SavedProjectItem> SavedProjects { get; } = new();
    public ObservableCollection<string> AvailableComPorts { get; } = new();
    public ObservableCollection<string> AvailablePrinters { get; } = new();

    public sealed record ContourShapeModeOption(ContourShapeMode Mode, string Label);

    public IReadOnlyList<string> ConnectionTypeOptions { get; } = new[] { "TCP", "COM", "RAW_PRINTER" };
    public IReadOnlyList<int> BaudRateOptions { get; } = new[] { 9600, 19200, 38400, 57600, 115200 };
    public IReadOnlyList<string> RotationOptions { get; } = new[] { "0° (Cố định)", "0° / 90°", "0° / 90° / 180° / 270°" };
    public IReadOnlyList<ContourShapeModeOption> ContourShapeModeOptions { get; } = new[]
    {
        new ContourShapeModeOption(ContourShapeMode.AutoDetect, "Tự động chuẩn hóa hình cơ bản"),
        new ContourShapeModeOption(ContourShapeMode.Freeform, "Bám biên thật (Tự do)"),
        new ContourShapeModeOption(ContourShapeMode.Circle, "Hình tròn (4 node Bézier)"),
        new ContourShapeModeOption(ContourShapeMode.Ellipse, "Hình elip (4 node Bézier)"),
        new ContourShapeModeOption(ContourShapeMode.Rectangle, "Hình chữ nhật / Vuông"),
        new ContourShapeModeOption(ContourShapeMode.Triangle, "Hình tam giác (3 node)"),
        new ContourShapeModeOption(ContourShapeMode.Hexagon, "Hình lục giác (6 node)")
    };

    public IReadOnlyDictionary<Guid, ArtworkRenderAsset> ArtworkAssets => _artworkLookup;

    // UI Shell & Theme (initialized from persisted ThemeManager state restored on startup)
    [ObservableProperty] private bool _isDarkTheme = ThemeManager.IsDark;
    [ObservableProperty] private string _themeButtonLabel = ThemeManager.IsDark ? "☀ Sáng" : "🌙 Tối";
    [ObservableProperty] private int _selectedLeftTabIndex = 0;
    [ObservableProperty] private int _selectedRightTabIndex = 0;

    // Saved Projects Library (Left Sidebar Tab 2)
    [ObservableProperty] private string _savedProjectSearchText = string.Empty;
    [ObservableProperty] private SavedProjectItem? _selectedSavedProject;
    [ObservableProperty] private string _projectsFolderSummary = string.Empty;
    [ObservableProperty] private bool _hasNoSavedProjects = true;

    // Canvas & Sheet State
    [ObservableProperty] private CutJob _activeCutJob = new();
    [ObservableProperty] private NestedSheet? _activeSheet;
    [ObservableProperty] private bool _showArtwork = true;
    [ObservableProperty] private bool _showCutPaths = true;
    [ObservableProperty] private string _cutPathColorHex = "#E5252A";
    [ObservableProperty] private bool _showRegistrationMarks = true;
    [ObservableProperty] private bool _showOvercutHighlight = false;
    [ObservableProperty] private double _activeOvercutMm = 0.4;
    [ObservableProperty] private double _mouseSheetXMm;
    [ObservableProperty] private double _mouseSheetYMm;
    [ObservableProperty] private double _mouseCutXMm;
    [ObservableProperty] private double _mouseCutYMm;
    [ObservableProperty] private double _zoomPercent = 100.0;

    // Multi-sheet pagination
    [ObservableProperty] private string _sheetPaginationLabel = "Tờ 1 / 1";
    [ObservableProperty] private string _nestingTabHeader = "Xếp khổ (0)";
    [ObservableProperty] private bool _hasNestedSheets;
    [ObservableProperty] private bool _canGoPreviousSheet;
    [ObservableProperty] private bool _canGoNextSheet;

    // Left Panel Selected Sticker Editing
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSticker))]
    private StickerLayerItem? _selectedSticker;

    [ObservableProperty] private double _selectedStickerWidthMm = 50.0;
    [ObservableProperty] private double _selectedStickerHeightMm = 50.0;
    [ObservableProperty] private int _selectedStickerQuantity = 1;
    [ObservableProperty] private bool _selectedStickerLockAspect = true;

    // Tab 1: Auto-Contour (100% REAL)
    private readonly Dictionary<Guid, ContourShapeMode> _preForcedShapeMode = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCornerRadiusSliderActive))]
    [NotifyPropertyChangedFor(nameof(CornerRoundingHintText))]
    private ContourShapeMode _contourShapeMode = ContourShapeMode.AutoDetect;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCornerRadiusSliderActive))]
    [NotifyPropertyChangedFor(nameof(CornerRoundingHintText))]
    private bool _enableCornerRounding;

    [ObservableProperty] private double _contourCornerRadiusMm = 0.0;
    [ObservableProperty] private double _contourOffsetMm = 0.0;
    [ObservableProperty] private double _contourSmoothness = 35.0;
    [ObservableProperty] private int _contourBgThreshold = 240;
    [ObservableProperty] private bool _contourIncludeInnerHoles;
    [ObservableProperty] private bool _contourKeepLargestOuterOnly;
    [ObservableProperty] private string _contourStatusText = "Nhập file ảnh (PNG, JPG, BMP, WEBP) hoặc PDF để tạo đường bế tự động.";

    private bool IsSelectedDesignRectangle
    {
        get
        {
            if (SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
                return false;
            return ContourShapeMode == ContourShapeMode.Rectangle ||
                   (ContourShapeMode == ContourShapeMode.AutoDetect && pkg.Design.DetectedShape == ContourShapeMode.Rectangle);
        }
    }

    public bool IsCornerRadiusSliderActive => HasSelectedSticker && EnableCornerRounding;

    public double ContourCornerRadiusMaxMm
    {
        get
        {
            if (SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
                return 30.0;
            var (minX, minY, maxX, maxY) = pkg.Design.GetCutContourBoundsMm();
            double minSide = Math.Min(Math.Max(2.0, maxX - minX), Math.Max(2.0, maxY - minY));
            double maxR = Math.Floor(minSide * 0.5 * 5.0) / 5.0; // snap down to clean 0.2 mm increment
            return Math.Clamp(maxR, 1.0, 50.0);
        }
    }

    public string CornerRoundingHintText
    {
        get
        {
            if (SelectedSticker == null)
                return "Chọn 1 mẫu tem để bật bo tròn 4 góc đường bế.";
            if (EnableCornerRounding)
                return $"Đang bo tròn 4 góc R = {ContourCornerRadiusMm:0.0} mm (bước 0.2 mm · tối đa {ContourCornerRadiusMaxMm:0.0} mm).";
            return IsSelectedDesignRectangle
                ? $"Tick để bo 4 góc khung chữ nhật/vuông (gợi ý R = {GetRecommendedCornerRadiusForSelected():0} mm)."
                : "Tick để tự dựng khung tứ giác vuông quanh vật thể (trừ nền/Alpha) và bo 4 góc.";
        }
    }

    private double GetRecommendedCornerRadiusForSelected()
    {
        if (SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
            return 2.0;
        var (minX, minY, maxX, maxY) = pkg.Design.GetCutContourBoundsMm();
        return PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(maxX - minX, maxY - minY);
    }

    private void NotifyCornerRoundingStateChanged()
    {
        OnPropertyChanged(nameof(IsCornerRadiusSliderActive));
        OnPropertyChanged(nameof(ContourCornerRadiusMaxMm));
        OnPropertyChanged(nameof(CornerRoundingHintText));
    }

    // Tab 2: Paper Presets, Paper Print Margins (5mm), Auto-Nesting & Registration Mark Offsets (10mm)
    [ObservableProperty] private PaperPreset? _selectedPaperPreset;
    [ObservableProperty] private double _paperWidthMm = 297.0;
    [ObservableProperty] private double _paperHeightMm = 210.0;
    [ObservableProperty] private string _customPaperSaveName = string.Empty;

    // Separate Paper Print Margins (default 5 mm)
    [ObservableProperty] private double _printMarginTopMm = 5.0;
    [ObservableProperty] private double _printMarginBottomMm = 5.0;
    [ObservableProperty] private double _printMarginLeftMm = 5.0;
    [ObservableProperty] private double _printMarginRightMm = 5.0;

    // Tab 1 (Đường bế) — Orthogonal Continuous S-Line Toolpath Settings
    [ObservableProperty] private bool _enableSLineCut;
    [ObservableProperty] private double _sLineExtendMm = 1.5;

    [ObservableProperty] private bool _useRectangularNesting = true;
    [ObservableProperty] private bool _useTrueShapeNesting;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGridSharedCutMode))]
    private bool _useGridSharedCutNesting;

    [ObservableProperty] private double _gridCutExtendMm = 1.5;
    [ObservableProperty] private bool _fillSingleSheetMode = true;
    [ObservableProperty] private bool _exactQuantityMode;
    [ObservableProperty] private bool _avoidRegistrationMarks = true;
    [ObservableProperty] private double _markAvoidanceClearanceMm = 2.5;
    [ObservableProperty] private bool _autoClipNeighborIntrusion = true;
    [ObservableProperty] private double _nestingSpacingMm = 3.0;
    [ObservableProperty] private string _selectedRotationMode = "0° / 90° / 180° / 270°";
    [ObservableProperty] private string _nestingSummaryText = "Chưa xếp khổ.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContourIntrusionWarning))]
    private string _contourIntrusionWarningText = string.Empty;

    public bool HasContourIntrusionWarning => !string.IsNullOrWhiteSpace(ContourIntrusionWarningText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutoClipNotice))]
    private string _autoClipNoticeText = string.Empty;

    public bool HasAutoClipNotice => !string.IsNullOrWhiteSpace(AutoClipNoticeText);

    public bool IsGridSharedCutMode => UseGridSharedCutNesting;

    private NestingMode ResolveCurrentNestingMode()
        => UseGridSharedCutNesting
            ? NestingMode.GridSharedCut
            : (UseTrueShapeNesting ? NestingMode.TrueShapeSaving : NestingMode.RectangularMaxRects);

    // Registration Marks per file: Circle vs Corner-L + 4 Independent Mark Offsets (default 10 mm)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveMarkProtocolMissing))]
    [NotifyPropertyChangedFor(nameof(MissingMarkProtocolMessage))]
    private bool _useCircleMarks = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveMarkProtocolMissing))]
    [NotifyPropertyChangedFor(nameof(MissingMarkProtocolMessage))]
    private bool _useCornerLMarks;

    [ObservableProperty] private double _marginTopMm = 10.0;
    [ObservableProperty] private double _marginBottomMm = 10.0;
    [ObservableProperty] private double _marginLeftMm = 10.0;
    [ObservableProperty] private double _marginRightMm = 10.0;
    [ObservableProperty] private double _markDiameterMm = 5.0;

    // Cutter & Connection
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedProfile))]
    [NotifyPropertyChangedFor(nameof(IsActiveMarkProtocolMissing))]
    [NotifyPropertyChangedFor(nameof(MissingMarkProtocolMessage))]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private MachineProfile? _selectedProfile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private string _connectionType = "TCP";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private string _ipAddress = "192.168.1.100";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private int _port = 9100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private string _comPort = "COM3";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private int _baudRate = 9600;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveConnectionSummary))]
    private string _windowsPrinterName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    // Status Bar
    [ObservableProperty] private string _connectionStatusText = "Máy cắt: Chưa kết nối";
    [ObservableProperty] private bool _isConnectionOk;
    [ObservableProperty] private string _lastTrafficSummary = "Sẵn sàng.";
    [ObservableProperty] private string _cpuStatusBadgeText = string.Empty;
    [ObservableProperty] private string _cpuStatusToolTip = string.Empty;
    [ObservableProperty] private string _cpuSettingsMenuHeader = "Thông tin CPU & Hiệu năng...";
    [ObservableProperty] private bool _isNestingRunning;
    [ObservableProperty] private int _currentCpuUsagePercent;
    [ObservableProperty] private bool _enableNestingSpeedOptimization = true;

    private readonly SystemCpuUsageMonitor _cpuUsageMonitor = new();
    private DispatcherTimer? _cpuUsageTimer;
    private int _activeNestingCount;
    private string _cpuModelName = string.Empty;
    private int _logicalThreadCount = 1;
    private int _autoWorkerThreadCount = 1;
    private long? _lastNestingElapsedMs;
    private long _lastPrepElapsedMs;
    private long _lastLayoutElapsedMs;
    private long _lastClippingElapsedMs;
    private bool _lastUsedSpeedOptimization = true;
    private int _lastNestingWorkers;

    public bool IsTcpSelected => string.Equals(ConnectionType, "TCP", StringComparison.OrdinalIgnoreCase);
    public bool IsComSelected => string.Equals(ConnectionType, "COM", StringComparison.OrdinalIgnoreCase);
    public bool IsRawPrinterSelected => string.Equals(ConnectionType, "RAW_PRINTER", StringComparison.OrdinalIgnoreCase);
    public bool HasNoProfiles => Profiles.Count == 0;
    public bool HasSelectedProfile => SelectedProfile != null;
    public bool HasSelectedSticker => SelectedSticker != null && _designPackages.ContainsKey(SelectedSticker.DesignId);
    public bool HasImportedDesigns => _designPackages.Count > 0;
    public bool HasNoImportedDesigns => !HasImportedDesigns;
    public string StickerCountLabel => $"{StickerItems.Count} mẫu tem";

    // Per-Tab Production Layout Lock (mirrors ActiveTab so switching tabs immediately switches lock state)
    public bool IsLayoutLocked => ActiveTab != null && ActiveTab.IsLocked;
    public bool IsLayoutEditable => !IsLayoutLocked;
    public bool CanToggleLayoutLock => HasImportedDesigns || IsLayoutLocked;
    public string LockButtonLabel => IsLayoutLocked ? "Đã khóa" : "Khóa bố cục";
    public string LockButtonTooltip => IsLayoutLocked
        ? (ActiveTab.HasPasswordLock
            ? "Bố cục đang khóa bằng mật khẩu — bấm để nhập mật khẩu mở khóa (Ctrl+L)"
            : "Bố cục đang khóa — bấm để mở khóa (Ctrl+L)")
        : "Khóa cứng vị trí tem, đường bế và 4 bon để chống bấm nhầm sau khi in (Ctrl+L)";
    public string LockBannerText => !IsLayoutLocked
        ? string.Empty
        : (ActiveTab.LockedUtc.HasValue
            ? $"Đã khóa bố cục lúc {ActiveTab.LockedUtc.Value.ToLocalTime():HH:mm}{(ActiveTab.HasPasswordLock ? " (bảo vệ bằng mật khẩu)" : string.Empty)} · Chỉ cho phép Lưu, Xuất PDF và Gửi cắt — tọa độ bảo toàn 0.00 mm."
            : $"Đã khóa bố cục{(ActiveTab.HasPasswordLock ? " (bảo vệ bằng mật khẩu)" : string.Empty)} · Chỉ cho phép Lưu, Xuất PDF và Gửi cắt — tọa độ bảo toàn 0.00 mm.");

    public string ActiveConnectionSummary
    {
        get
        {
            if (SelectedProfile == null)
                return "Chưa chọn máy cắt — bấm 'Cấu hình IP & Quản lý máy' để thêm máy từ file .PLT.";

            string endpoint = ConnectionType.ToUpperInvariant() switch
            {
                "COM" => $"USB-COM {ComPort} ({BaudRate} baud)",
                "RAW_PRINTER" => $"Windows USB Printer ({(string.IsNullOrWhiteSpace(WindowsPrinterName) ? "chưa chọn" : WindowsPrinterName)})",
                _ => $"TCP {IpAddress}:{Port}"
            };
            return $"{SelectedProfile.ProfileName}  ·  {endpoint}";
        }
    }

    public RegistrationMarkType ActiveMarkType => UseCornerLMarks ? RegistrationMarkType.CornerL : RegistrationMarkType.Circle;

    public bool IsActiveMarkProtocolMissing =>
        SelectedProfile != null && !SelectedProfile.HasProtocolForMarkType(ActiveMarkType);

    public string MissingMarkProtocolMessage
    {
        get
        {
            if (SelectedProfile == null)
                return string.Empty;
            string markLabel = UseCornerLMarks ? "Bon chữ L" : "Bon tròn Ø5mm";
            return $"Máy '{SelectedProfile.ProfileName}' chưa có cấu hình cho {markLabel}. Hãy nạp 1 file .PLT mẫu được xuất với {markLabel} để cắt được chế độ này.";
        }
    }

    public event EventHandler? CanvasRefreshRequested;
    public event EventHandler? CanvasFitRequested;

    public MainViewModel() : this(new ProfileRepository(), new PaperPresetRepository())
    {
    }

    public MainViewModel(ProfileRepository profileRepository, PaperPresetRepository paperPresetRepository)
    {
        _profileRepository = profileRepository;
        _paperPresetRepository = paperPresetRepository;
        _securitySettings = _securitySettingsRepository.Load();
        StickerItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoImportedDesigns));
            OnPropertyChanged(nameof(StickerCountLabel));
        };

        // Initialize the first clean blank document tab before loading presets/canvas
        var initialTab = CreateBlankTab(useDefaultPaperFromRepo: false);
        OpenTabs.Add(initialTab);
        _activeTab = initialTab;
        _activeTab.IsActive = true;

        RefreshDevices();
        // Load cutter profiles first, then load the configured Default Paper Preset (dimensions + 4 print margins + 4 mark margins)
        // so the user's chosen startup default paper always takes precedence on the Canvas!
        LoadProfiles();
        LoadPaperPresets(preferredId: _paperPresetRepository.GetDefaultPresetId(), applyMargins: true);
        SaveViewModelStateToTab(_activeTab);
        RebuildEmptyWorkspaceSheet();
        RefreshSavedProjects();

        ConnectionStatusText = Profiles.Count == 0
            ? "0 máy cắt"
            : $"{Profiles.Count} máy sẵn sàng";

        LastTrafficSummary = "Sẵn sàng · Kéo thả ảnh/PDF hoặc bấm Ctrl+I để bắt đầu";
        InitializeCpuPerformanceState();
    }

    private void InitializeCpuPerformanceState()
    {
        _logicalThreadCount = ComputeConcurrencyPolicy.LogicalProcessorCount;
        _autoWorkerThreadCount = ComputeConcurrencyPolicy.ResolveWorkerCount();
        _cpuModelName = DetectCpuModelName(_logicalThreadCount);
        CpuSettingsMenuHeader = "Thông tin CPU & Hiệu năng...";
        UpdateCpuStatusDisplay();

        if (Application.Current?.Dispatcher != null)
        {
            _cpuUsageTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(750),
                DispatcherPriority.Background,
                (_, _) => RefreshRealTimeCpuUsage(),
                Application.Current.Dispatcher);
            _cpuUsageTimer.Start();
        }
    }

    private void RefreshRealTimeCpuUsage()
    {
        CurrentCpuUsagePercent = _cpuUsageMonitor.SamplePercent();
        UpdateCpuStatusDisplay();
    }

    private void UpdateCpuStatusDisplay()
    {
        CpuStatusBadgeText = IsNestingRunning
            ? $"Đang xếp khổ · CPU {CurrentCpuUsagePercent}%"
            : $"CPU {CurrentCpuUsagePercent}%";
        CpuStatusToolTip = BuildCpuToolTip(IsNestingRunning);
    }

    private static string DetectCpuModelName(int logicalThreads)
    {
        try
        {
            var raw = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString",
                null) as string;
            if (!string.IsNullOrWhiteSpace(raw))
                return string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch
        {
            // Fall back cleanly if registry access is restricted.
        }

        return $"CPU {logicalThreads} luồng";
    }

    private string BuildCpuToolTip(bool isRunning)
    {
        int reserved = Math.Max(0, _logicalThreadCount - _autoWorkerThreadCount);
        string usageLine = $"Mức dùng CPU hiện tại: {CurrentCpuUsagePercent}%";
        string modeLine = $"Cân bằng tự động: dùng {_autoWorkerThreadCount}/{_logicalThreadCount} luồng (chừa {reserved} luồng cho Windows/UI/RIP)";
        if (isRunning)
            return $"{_cpuModelName}\n{usageLine}\n{modeLine}\nTrạng thái: Đang xếp khổ...";

        if (_lastNestingElapsedMs.HasValue)
        {
            string durText = FormatElapsed(_lastNestingElapsedMs.Value);
            string optLabel = _lastUsedSpeedOptimization ? "Bật" : "Tắt";
            return $"{_cpuModelName}\n{usageLine}\n{modeLine}\nLần xếp gần nhất: {durText} (Chuẩn bị {_lastPrepElapsedMs} ms · Xếp {_lastLayoutElapsedMs} ms · Cắt giáp mí {_lastClippingElapsedMs} ms) · Tối ưu tốc độ: {optLabel}";
        }

        return $"{_cpuModelName}\n{usageLine}\n{modeLine}";
    }

    partial void OnEnableNestingSpeedOptimizationChanged(bool value)
    {
        UpdateCpuStatusDisplay();
        if (_suppressAutoUpdate)
            return;

        if (HasImportedDesigns)
        {
            if (IsLayoutEditable)
            {
                RunAutoNestingCore(refitCanvas: false);
            }
            else
            {
                LastTrafficSummary = value
                    ? "Đã bật Tối ưu tốc độ xếp (sẽ áp dụng ở tab mới hoặc sau khi mở khóa)."
                    : "Đã tắt Tối ưu tốc độ xếp để đối chiếu (sẽ áp dụng ở tab mới hoặc sau khi mở khóa).";
            }
        }
    }

    private static string FormatElapsed(long elapsedMs)
        => elapsedMs < 1000 ? $"{elapsedMs} ms" : $"{elapsedMs / 1000.0:0.00}s";

    // ==================== MULTI-TAB WORKSPACE MANAGEMENT ====================

    private WorkspaceDocumentTab CreateBlankTab(bool useDefaultPaperFromRepo = true)
    {
        _nextBlankTabNumber++;
        var tab = new WorkspaceDocumentTab
        {
            Title = $"Bài mới {_nextBlankTabNumber}"
        };

        if (useDefaultPaperFromRepo)
        {
            string? defaultId = _paperPresetRepository.GetDefaultPresetId();
            var preset = PaperPresets.FirstOrDefault(p => string.Equals(p.Id, defaultId, StringComparison.OrdinalIgnoreCase))
                         ?? PaperPresets.FirstOrDefault(p => p.IsDefault)
                         ?? PaperPresets.FirstOrDefault();
            if (preset != null)
            {
                tab.PaperPresetId = preset.Id;
                tab.PaperWidthMm = preset.WidthMm;
                tab.PaperHeightMm = preset.HeightMm;
                tab.PrintMarginTopMm = preset.PrintMarginTopMm;
                tab.PrintMarginBottomMm = preset.PrintMarginBottomMm;
                tab.PrintMarginLeftMm = preset.PrintMarginLeftMm;
                tab.PrintMarginRightMm = preset.PrintMarginRightMm;
                tab.MarginTopMm = preset.MarginTopMm;
                tab.MarginBottomMm = preset.MarginBottomMm;
                tab.MarginLeftMm = preset.MarginLeftMm;
                tab.MarginRightMm = preset.MarginRightMm;
            }
        }

        tab.UpdateHeaderMetadata();
        return tab;
    }

    private void SaveViewModelStateToTab(WorkspaceDocumentTab tab)
    {
        tab.PaperPresetId = SelectedPaperPreset?.Id;
        tab.PaperWidthMm = PaperWidthMm;
        tab.PaperHeightMm = PaperHeightMm;
        tab.PrintMarginTopMm = PrintMarginTopMm;
        tab.PrintMarginBottomMm = PrintMarginBottomMm;
        tab.PrintMarginLeftMm = PrintMarginLeftMm;
        tab.PrintMarginRightMm = PrintMarginRightMm;

        tab.NestMode = ResolveCurrentNestingMode();
        tab.GridCutExtendMm = GridCutExtendMm;
        tab.EnableSLineCut = EnableSLineCut;
        tab.SLineExtendMm = SLineExtendMm;
        tab.FillSingleSheetMode = FillSingleSheetMode;
        tab.AvoidRegistrationMarks = AvoidRegistrationMarks;
        tab.MarkAvoidanceClearanceMm = MarkAvoidanceClearanceMm;
        tab.AutoClipNeighborIntrusion = AutoClipNeighborIntrusion;
        tab.NestingSpacingMm = NestingSpacingMm;
        tab.SelectedRotationMode = SelectedRotationMode;

        tab.UseCircleMarks = !UseCornerLMarks;
        tab.MarginTopMm = MarginTopMm;
        tab.MarginBottomMm = MarginBottomMm;
        tab.MarginLeftMm = MarginLeftMm;
        tab.MarginRightMm = MarginRightMm;
        tab.MarkDiameterMm = MarkDiameterMm;

        tab.NestingSummaryText = NestingSummaryText;
        tab.ContourIntrusionWarningText = ContourIntrusionWarningText;
        tab.AutoClipNoticeText = AutoClipNoticeText;
        tab.ContourStatusText = ContourStatusText;
        tab.SelectedStickerId = SelectedSticker?.DesignId;

        tab.StickerItems.Clear();
        tab.StickerItems.AddRange(StickerItems);
        tab.UpdateHeaderMetadata();
    }

    private void RestoreViewModelStateFromTab(WorkspaceDocumentTab tab)
    {
        _suppressAutoUpdate = true;
        try
        {
            SelectedPaperPreset = !string.IsNullOrWhiteSpace(tab.PaperPresetId)
                ? PaperPresets.FirstOrDefault(p => string.Equals(p.Id, tab.PaperPresetId, StringComparison.OrdinalIgnoreCase))
                : null;

            PaperWidthMm = tab.PaperWidthMm;
            PaperHeightMm = tab.PaperHeightMm;
            PrintMarginTopMm = tab.PrintMarginTopMm;
            PrintMarginBottomMm = tab.PrintMarginBottomMm;
            PrintMarginLeftMm = tab.PrintMarginLeftMm;
            PrintMarginRightMm = tab.PrintMarginRightMm;

            UseGridSharedCutNesting = tab.NestMode == NestingMode.GridSharedCut;
            UseTrueShapeNesting = tab.NestMode == NestingMode.TrueShapeSaving;
            UseRectangularNesting = tab.NestMode is NestingMode.RectangularMaxRects or NestingMode.SLineContinuous;
            GridCutExtendMm = tab.GridCutExtendMm;
            EnableSLineCut = tab.EnableSLineCut || tab.NestMode == NestingMode.SLineContinuous;
            SLineExtendMm = tab.SLineExtendMm;
            FillSingleSheetMode = tab.FillSingleSheetMode;
            ExactQuantityMode = !tab.FillSingleSheetMode;
            AvoidRegistrationMarks = tab.AvoidRegistrationMarks;
            MarkAvoidanceClearanceMm = tab.MarkAvoidanceClearanceMm;
            AutoClipNeighborIntrusion = tab.AutoClipNeighborIntrusion;
            NestingSpacingMm = tab.NestingSpacingMm;
            SelectedRotationMode = tab.SelectedRotationMode;

            UseCornerLMarks = !tab.UseCircleMarks;
            UseCircleMarks = tab.UseCircleMarks;
            MarginTopMm = tab.MarginTopMm;
            MarginBottomMm = tab.MarginBottomMm;
            MarginLeftMm = tab.MarginLeftMm;
            MarginRightMm = tab.MarginRightMm;
            MarkDiameterMm = tab.MarkDiameterMm;

            NestingSummaryText = tab.NestingSummaryText;
            ContourIntrusionWarningText = tab.ContourIntrusionWarningText;
            AutoClipNoticeText = tab.AutoClipNoticeText;
            ContourStatusText = tab.ContourStatusText;

            StickerItems.Clear();
            foreach (var item in tab.StickerItems)
                StickerItems.Add(item);

            var sel = tab.SelectedStickerId.HasValue
                ? StickerItems.FirstOrDefault(s => s.DesignId == tab.SelectedStickerId.Value) ?? StickerItems.FirstOrDefault()
                : StickerItems.FirstOrDefault();
            SelectedSticker = sel;

            if (sel != null && tab.DesignPackages.TryGetValue(sel.DesignId, out var pkg))
            {
                SelectedStickerWidthMm = pkg.Design.WidthMm;
                SelectedStickerHeightMm = pkg.Design.HeightMm;
                SelectedStickerQuantity = pkg.Design.Quantity;
                SelectedStickerLockAspect = sel.LockAspectRatio;
                ContourShapeMode = pkg.Design.ShapeMode;
                ContourCornerRadiusMm = pkg.Design.CornerRadiusMm;
                EnableCornerRounding = pkg.Design.CornerRadiusMm > 0.05;
                ContourOffsetMm = pkg.Design.ContourOffsetMm;
                ContourSmoothness = pkg.Design.ContourSmoothness;
                ContourBgThreshold = pkg.Design.BackgroundThreshold;
                ContourIncludeInnerHoles = pkg.Design.IncludeInnerHoles;
                ContourKeepLargestOuterOnly = pkg.Design.KeepLargestOuterOnly;
                ContourStatusText = FormatContourStatusText(pkg.Design);
            }
        }
        finally
        {
            _suppressAutoUpdate = false;
        }

        OnPropertyChanged(nameof(ArtworkAssets));
        OnPropertyChanged(nameof(HasImportedDesigns));
        OnPropertyChanged(nameof(HasSelectedSticker));
        NotifyCornerRoundingStateChanged();
        OnPropertyChanged(nameof(IsActiveMarkProtocolMissing));
        OnPropertyChanged(nameof(MissingMarkProtocolMessage));
        NotifyLayoutLockChanged();
    }

    private void NotifyLayoutLockChanged()
    {
        OnPropertyChanged(nameof(IsLayoutLocked));
        OnPropertyChanged(nameof(IsLayoutEditable));
        OnPropertyChanged(nameof(CanToggleLayoutLock));
        OnPropertyChanged(nameof(LockButtonLabel));
        OnPropertyChanged(nameof(LockButtonTooltip));
        OnPropertyChanged(nameof(LockBannerText));
    }

    private void LockActiveTabCore(bool markDirty)
    {
        if (ActiveTab.DesignPackages.Count == 0)
            return;

        ActiveTab.CancelPendingNesting();
        ActiveTab.IsLocked = true;
        ActiveTab.LockedUtc = DateTime.UtcNow;

        if (_securitySettings.HasPassword)
        {
            ActiveTab.LockPasswordHashBase64 = _securitySettings.PasswordHashBase64;
            ActiveTab.LockPasswordSaltBase64 = _securitySettings.PasswordSaltBase64;
            ActiveTab.LockPasswordIterations = _securitySettings.PasswordIterations;
        }
        else
        {
            ActiveTab.LockPasswordHashBase64 = null;
            ActiveTab.LockPasswordSaltBase64 = null;
            ActiveTab.LockPasswordIterations = 0;
        }

        if (markDirty)
            ActiveTab.IsDirty = true;

        ActiveTab.UpdateHeaderMetadata();
        NotifyLayoutLockChanged();
    }

    [RelayCommand]
    private void ToggleLayoutLock()
    {
        if (!ActiveTab.IsLocked)
        {
            if (_designPackages.Count == 0)
            {
                LastTrafficSummary = "Cần nhập ít nhất 1 tem trước khi khóa bố cục.";
                return;
            }

            LockActiveTabCore(markDirty: true);
            LastTrafficSummary = ActiveTab.HasPasswordLock
                ? $"Đã khóa bố cục tab '{ActiveTab.Title}' (bảo vệ bằng mật khẩu)."
                : $"Đã khóa bố cục tab '{ActiveTab.Title}' — chỉ cho phép Lưu, Xuất PDF và Gửi cắt.";
            return;
        }

        // Unlocking requires password verification if tab or app has a configured lock password
        bool tabHasPwd = ActiveTab.HasPasswordLock;
        bool appHasPwd = _securitySettings.HasPassword;

        if (tabHasPwd || appHasPwd)
        {
            string? expectedHash = tabHasPwd ? ActiveTab.LockPasswordHashBase64 : _securitySettings.PasswordHashBase64;
            string? expectedSalt = tabHasPwd ? ActiveTab.LockPasswordSaltBase64 : _securitySettings.PasswordSaltBase64;
            int expectedIter = tabHasPwd ? ActiveTab.LockPasswordIterations : _securitySettings.PasswordIterations;

            var prompt = new UnlockPasswordPromptWindow(
                "Mở khóa bố cục bài cắt",
                $"Tab '{ActiveTab.Title}' đang được khóa bằng mật khẩu để bảo vệ vị trí in & cắt. Nhập mật khẩu để mở khóa chỉnh sửa.",
                candidate => SecuritySettingsRepository.VerifyPassword(candidate, expectedHash, expectedSalt, expectedIter))
            {
                Owner = Application.Current?.MainWindow
            };

            if (prompt.ShowDialog() != true)
                return;
        }
        else
        {
            var confirm = MessageBox.Show(
                $"Tab '{ActiveTab.Title}' đang được khóa để bảo vệ vị trí in & cắt.\nMở khóa có thể làm lệch đường cắt so với tờ đã in. Bạn có chắc muốn mở khóa không?",
                "Xác nhận mở khóa bố cục",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
                return;
        }

        ActiveTab.IsLocked = false;
        ActiveTab.LockedUtc = null;
        ActiveTab.LockPasswordHashBase64 = null;
        ActiveTab.LockPasswordSaltBase64 = null;
        ActiveTab.LockPasswordIterations = 0;
        ActiveTab.IsDirty = _designPackages.Count > 0;
        ActiveTab.UpdateHeaderMetadata();
        NotifyLayoutLockChanged();
        LastTrafficSummary = $"Đã mở khóa tab '{ActiveTab.Title}' — có thể chỉnh sửa lại đường bế và xếp khổ.";
    }

    [RelayCommand]
    private void OpenSecuritySettings()
    {
        var window = new LockPasswordSettingsWindow(_securitySettingsRepository)
        {
            Owner = Application.Current?.MainWindow
        };

        if (window.ShowDialog() == true)
        {
            _securitySettings = window.UpdatedSettings;
            string pwdState = _securitySettings.HasPassword ? "Đang bật mật khẩu bảo vệ" : "Chưa đặt mật khẩu";
            string autoState = _securitySettings.AutoLockAfterPdfExport ? "Tự khóa sau Xuất PDF: Bật" : "Tự khóa sau Xuất PDF: Tắt";
            LastTrafficSummary = $"Đã lưu cài đặt bảo vệ ({pwdState} · {autoState}).";
        }
    }

    [RelayCommand]
    private void ShowCpuPerformanceInfo()
    {
        int reserved = Math.Max(0, _logicalThreadCount - _autoWorkerThreadCount);
        string currentOptLabel = EnableNestingSpeedOptimization ? "Bật (Proxy + Cache Voronoi)" : "Tắt (Đa giác đầy đủ · không cache)";
        string lastRunLine = _lastNestingElapsedMs.HasValue
            ? $"Lần xếp khổ gần nhất: {FormatElapsed(_lastNestingElapsedMs.Value)} (Chuẩn bị {_lastPrepElapsedMs} ms · Xếp {_lastLayoutElapsedMs} ms · Cắt giáp mí {_lastClippingElapsedMs} ms · dùng {_lastNestingWorkers} luồng · Tối ưu: {(_lastUsedSpeedOptimization ? "Bật" : "Tắt")})\n"
            : "Lần xếp khổ gần nhất: Chưa chạy lần nào trong phiên này.\n";

        MessageBox.Show(
            $"Bộ xử lý: {_cpuModelName}\n" +
            $"Mức dùng CPU hiện tại: {CurrentCpuUsagePercent}%\n" +
            $"Tổng số luồng logic: {_logicalThreadCount}\n" +
            $"Chính sách đa luồng: Tự động cân bằng ({_autoWorkerThreadCount} luồng tính toán, chừa {reserved} luồng cho Windows/UI & phần mềm in)\n" +
            $"Tối ưu tốc độ xếp (A/B): {currentOptLabel}\n" +
            lastRunLine +
            "\nPhạm vi áp dụng: Xếp khổ đa nhân, Proxy bọc ngoài bảo toàn, Phép đóng lấp kẽ chết, Cache cắt giáp mí Voronoi và sắp xếp thứ tự cắt.",
            "Thông tin CPU & Hiệu năng",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    public void SwitchToTab(WorkspaceDocumentTab targetTab, bool refitCanvas = true)
    {
        if (targetTab == null || ReferenceEquals(targetTab, ActiveTab) || targetTab.IsDisposed)
            return;

        SaveViewModelStateToTab(ActiveTab);
        ActiveTab.IsActive = false;

        ActiveTab = targetTab;
        ActiveTab.IsActive = true;

        RestoreViewModelStateFromTab(ActiveTab);

        if (_nestedSheets.Count > 0)
            ApplyActiveSheetToCanvas();
        else
            RebuildEmptyWorkspaceSheet();

        if (refitCanvas)
            CanvasFitRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void NewTab()
    {
        var tab = CreateBlankTab();
        OpenTabs.Add(tab);
        SwitchToTab(tab, refitCanvas: true);
        LastTrafficSummary = $"Đã mở tab mới '{tab.Title}'.";
    }

    [RelayCommand]
    private void SelectTab(WorkspaceDocumentTab? tab)
    {
        if (tab != null)
            SwitchToTab(tab, refitCanvas: true);
    }

    [RelayCommand]
    private void DuplicateTab(WorkspaceDocumentTab? sourceTab)
    {
        var target = sourceTab ?? ActiveTab;
        if (target == null || target.IsDisposed)
            return;

        if (ReferenceEquals(target, ActiveTab))
            SaveViewModelStateToTab(ActiveTab);

        string baseTitle = target.Title.EndsWith(" (Bản sao)", StringComparison.Ordinal)
            ? target.Title[..^" (Bản sao)".Length]
            : target.Title;
        string copyTitle = $"{baseTitle} (Bản sao)";

        var clone = target.CloneAsNewTab(copyTitle);
        int insertIndex = OpenTabs.IndexOf(target);
        if (insertIndex >= 0 && insertIndex + 1 <= OpenTabs.Count)
            OpenTabs.Insert(insertIndex + 1, clone);
        else
            OpenTabs.Add(clone);

        SwitchToTab(clone, refitCanvas: true);
        LastTrafficSummary = $"Đã nhân bản sang tab mới '{clone.Title}' (độc lập với tab gốc).";
    }

    private void MarkActiveTabDirty()
    {
        if (_suppressAutoUpdate || ActiveTab.DesignPackages.Count == 0)
            return;

        if (!ActiveTab.IsDirty)
            ActiveTab.IsDirty = true;
        ActiveTab.UpdateHeaderMetadata();
    }

    private bool ConfirmSaveIfDirty(WorkspaceDocumentTab tab, bool isAppExiting)
    {
        if (!tab.IsDirty || tab.DesignPackages.Count == 0)
            return true;

        if (!ReferenceEquals(tab, ActiveTab))
            SwitchToTab(tab, refitCanvas: true);

        string actionText = isAppExiting ? "thoát chương trình" : "đóng tab";
        var choice = MessageBox.Show(
            $"Tab '{tab.Title}' có thay đổi chưa được lưu.\nBạn có muốn lưu bài này trước khi {actionText} không?",
            "Lưu thay đổi chưa lưu",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (choice == MessageBoxResult.Cancel)
            return false;

        if (choice == MessageBoxResult.Yes)
        {
            try
            {
                string savedPath = SaveCurrentProjectInternal(explicitFilePath: _currentProjectFilePath);
                LastTrafficSummary = $"Đã lưu bài '{_currentProjectName}' ({Path.GetFileName(savedPath)}).";
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không thể lưu bài cắt:\n{ex.Message}", "Lỗi lưu bài", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        // User chose No (discard changes)
        return true;
    }

    public bool ConfirmCloseAllTabs()
    {
        if (IsBusy)
        {
            MessageBox.Show("Đang truyền lệnh tới máy cắt. Vui lòng đợi hoàn tất trước khi thoát.", "Đang cắt", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var dirtyTabs = OpenTabs.Where(t => t.IsDirty && t.DesignPackages.Count > 0).ToList();
        foreach (var tab in dirtyTabs)
        {
            if (!ConfirmSaveIfDirty(tab, isAppExiting: true))
                return false;
        }

        return true;
    }

    [RelayCommand]
    private void CloseTab(WorkspaceDocumentTab? tab)
    {
        if (tab == null || !OpenTabs.Contains(tab))
            return;

        if (IsBusy && ReferenceEquals(tab, ActiveTab))
        {
            LastTrafficSummary = "Không thể đóng tab trong lúc đang gửi lệnh tới máy cắt.";
            return;
        }

        if (!ConfirmSaveIfDirty(tab, isAppExiting: false))
            return;

        int idx = OpenTabs.IndexOf(tab);
        if (ReferenceEquals(tab, ActiveTab))
        {
            if (OpenTabs.Count == 1)
            {
                var fresh = CreateBlankTab();
                OpenTabs.Add(fresh);
                SwitchToTab(fresh, refitCanvas: true);
            }
            else
            {
                var neighbor = OpenTabs[idx > 0 ? idx - 1 : idx + 1];
                SwitchToTab(neighbor, refitCanvas: true);
            }
        }

        OpenTabs.Remove(tab);
        tab.Dispose();
    }

    public void Dispose()
    {
        _cpuUsageTimer?.Stop();
        _cpuUsageTimer = null;
        foreach (var tab in OpenTabs.ToList())
            tab.Dispose();
        OpenTabs.Clear();
    }

    private void LoadPaperPresets(string? preferredId = null, bool applyMargins = false)
    {
        string? targetId = preferredId ?? SelectedPaperPreset?.Id ?? _paperPresetRepository.GetDefaultPresetId();
        PaperPresets.Clear();
        foreach (var preset in _paperPresetRepository.LoadAll())
            PaperPresets.Add(preset);

        _suppressAutoUpdate = true;
        SelectedPaperPreset = PaperPresets.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase))
                              ?? PaperPresets.FirstOrDefault(p => p.IsDefault)
                              ?? PaperPresets.FirstOrDefault();
        if (SelectedPaperPreset != null)
        {
            ApplyPaperPresetValues(SelectedPaperPreset, applyMargins);
        }
        _suppressAutoUpdate = false;
    }

    private void ApplyPaperPresetValues(PaperPreset preset, bool applyMargins)
    {
        PaperWidthMm = preset.WidthMm;
        PaperHeightMm = preset.HeightMm;
        if (applyMargins)
        {
            PrintMarginTopMm = preset.PrintMarginTopMm;
            PrintMarginBottomMm = preset.PrintMarginBottomMm;
            PrintMarginLeftMm = preset.PrintMarginLeftMm;
            PrintMarginRightMm = preset.PrintMarginRightMm;
            MarginTopMm = preset.MarginTopMm;
            MarginBottomMm = preset.MarginBottomMm;
            MarginLeftMm = preset.MarginLeftMm;
            MarginRightMm = preset.MarginRightMm;
        }
    }

    private void LoadProfiles(string? preferredName = null)
    {
        string? target = preferredName ?? SelectedProfile?.ProfileName ?? _profileRepository.GetDefaultProfileName();
        Profiles.Clear();
        foreach (var profile in _profileRepository.LoadAll())
            Profiles.Add(profile);

        SelectedProfile = Profiles.FirstOrDefault(p =>
                              string.Equals(p.ProfileName, target, StringComparison.OrdinalIgnoreCase))
                          ?? Profiles.FirstOrDefault(p => p.IsDefault)
                          ?? Profiles.FirstOrDefault();

        OnPropertyChanged(nameof(HasNoProfiles));
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(IsActiveMarkProtocolMissing));
        OnPropertyChanged(nameof(MissingMarkProtocolMessage));
        ConnectionStatusText = Profiles.Count == 0
            ? "0 máy cắt"
            : $"{Profiles.Count} máy sẵn sàng";
    }

    private PaperSheet BuildCurrentPaperSheet() => new()
    {
        Name = SelectedPaperPreset != null &&
               Math.Abs(SelectedPaperPreset.WidthMm - PaperWidthMm) < 0.2 &&
               Math.Abs(SelectedPaperPreset.HeightMm - PaperHeightMm) < 0.2
            ? SelectedPaperPreset.Name
            : $"Custom ({PaperWidthMm:0.#}×{PaperHeightMm:0.#})",
        WidthMm = Math.Max(20.0, PaperWidthMm),
        HeightMm = Math.Max(20.0, PaperHeightMm),
        PrintMarginTopMm = Math.Max(0.0, PrintMarginTopMm),
        PrintMarginBottomMm = Math.Max(0.0, PrintMarginBottomMm),
        PrintMarginLeftMm = Math.Max(0.0, PrintMarginLeftMm),
        PrintMarginRightMm = Math.Max(0.0, PrintMarginRightMm),
        MarginTopMm = Math.Max(0.0, MarginTopMm),
        MarginBottomMm = Math.Max(0.0, MarginBottomMm),
        MarginLeftMm = Math.Max(0.0, MarginLeftMm),
        MarginRightMm = Math.Max(0.0, MarginRightMm)
    };

    private RegistrationMarkSpec BuildCurrentMarkSpec() => new()
    {
        Type = ActiveMarkType,
        DiameterMm = Math.Max(2.0, MarkDiameterMm),
        CornerLLengthMm = 8.0,
        CornerLThicknessMm = 1.0,
        MarginTopMm = Math.Max(0.0, MarginTopMm),
        MarginBottomMm = Math.Max(0.0, MarginBottomMm),
        MarginLeftMm = Math.Max(0.0, MarginLeftMm),
        MarginRightMm = Math.Max(0.0, MarginRightMm),
        IsVisible = ShowRegistrationMarks
    };

    private void RebuildEmptyWorkspaceSheet()
    {
        var paper = BuildCurrentPaperSheet();
        var marks = BuildCurrentMarkSpec();

        ActiveSheet = null;
        ActiveCutJob = new CutJob
        {
            Name = paper.Name,
            Paper = paper,
            RegistrationMarks = marks,
            CutPaths = new List<CutPolyline>()
        };
        _nestedSheets.Clear();
        ContourIntrusionWarningText = string.Empty;
        ActiveTab.ContourIntrusionWarningText = string.Empty;
        AutoClipNoticeText = string.Empty;
        ActiveTab.AutoClipNoticeText = string.Empty;
        HasNestedSheets = false;
        CanGoPreviousSheet = false;
        CanGoNextSheet = false;
        SheetPaginationLabel = "Tờ 1 / 1";
        NestingTabHeader = "Xếp khổ (0)";
        CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedProfileChanged(MachineProfile? value)
    {
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(HasNoProfiles));
        OnPropertyChanged(nameof(IsActiveMarkProtocolMissing));
        OnPropertyChanged(nameof(MissingMarkProtocolMessage));

        if (value == null)
            return;

        ConnectionType = value.Connection.Type;
        IpAddress = value.Connection.IpAddress;
        Port = value.Connection.Port;
        ComPort = value.Connection.ComPort;
        BaudRate = value.Connection.BaudRate;
        WindowsPrinterName = value.Connection.WindowsPrinterName;
        ActiveOvercutMm = value.OvercutMm;

        // Paper-first architecture: paper preset & sheet settings strictly own all print/mark margins.
        // Switching diagnostic cutter profile NEVER mutates paper/mark margins or re-runs auto-nesting.
        CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedPaperPresetChanged(PaperPreset? value)
    {
        if (value == null || _suppressAutoUpdate || IsLayoutLocked)
            return;

        _suppressAutoUpdate = true;
        ApplyPaperPresetValues(value, applyMargins: true);
        _suppressAutoUpdate = false;

        RefreshLayoutAfterPaperOrMarkChange(refitCanvas: true);
    }

    partial void OnPaperWidthMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: true);
    partial void OnPaperHeightMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: true);
    partial void OnPrintMarginTopMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnPrintMarginBottomMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnPrintMarginLeftMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnPrintMarginRightMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnMarginTopMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnMarginBottomMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnMarginLeftMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnMarginRightMmChanged(double value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnUseCircleMarksChanged(bool value)
    {
        if (!value)
            return;
        // WPF sets the newly checked RadioButton to true BEFORE unchecking its sibling; clear sibling first so ActiveMarkType is accurate immediately.
        if (UseCornerLMarks)
            UseCornerLMarks = false;
        RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    }

    partial void OnUseCornerLMarksChanged(bool value)
    {
        if (!value)
            return;
        if (UseCircleMarks)
            UseCircleMarks = false;
        RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    }

    partial void OnAvoidRegistrationMarksChanged(bool value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnAutoClipNeighborIntrusionChanged(bool value) => RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    partial void OnMarkAvoidanceClearanceMmChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, 0.0, 20.0), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean - value) > 1e-6)
        {
            MarkAvoidanceClearanceMm = clean;
            return;
        }
        RefreshLayoutAfterPaperOrMarkChange(refitCanvas: false);
    }

    partial void OnEnableSLineCutChanged(bool value)
    {
        if (_suppressAutoUpdate || IsLayoutLocked)
            return;

        // If user was in legacy straight-grid mode and turns on S-Line in Tab 1, switch layout mode cleanly to RectangularMaxRects
        if (value && UseGridSharedCutNesting)
        {
            UseRectangularNesting = true;
            return;
        }

        RefreshExistingSheetsSLineInPlace();
    }

    partial void OnSLineExtendMmChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, 0.0, 5.0), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean - value) > 1e-6)
        {
            SLineExtendMm = clean;
            return;
        }

        if (!_suppressAutoUpdate && !IsLayoutLocked && EnableSLineCut)
            RefreshExistingSheetsSLineInPlace();
    }

    private void RefreshExistingSheetsSLineInPlace()
    {
        if (_nestedSheets.Count == 0)
            return;

        var designLookup = _designPackages.ToDictionary(kv => kv.Key, kv => kv.Value.Design);
        int totalSLinePaths = 0;

        foreach (var sheet in _nestedSheets)
        {
            var res = AutoNestingEngine.RebuildSheetSLinePaths(
                sheet,
                designLookup,
                EnableSLineCut,
                SLineExtendMm,
                NestingSpacingMm,
                AvoidRegistrationMarks,
                MarkAvoidanceClearanceMm);

            if (res != null)
                totalSLinePaths += res.Paths.Count;
        }

        if (ActiveSheet != null)
            ActiveCutJob = ActiveSheet.ToCutJob();

        ActiveTab.IsDirty = true;
        ActiveTab.UpdateHeaderMetadata();
        LastTrafficSummary = EnableSLineCut
            ? $"Đã bật đường cắt liên tục S-Line ({totalSLinePaths} nét liền · giữ nguyên 100% vị trí tem)."
            : "Đã tắt S-Line — trở về đường bế vòng kín từng tem.";
        CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnUseRectangularNestingChanged(bool value)
    {
        if (!value)
            return;
        if (UseTrueShapeNesting) UseTrueShapeNesting = false;
        if (UseGridSharedCutNesting) UseGridSharedCutNesting = false;
        if (!_suppressAutoUpdate && !IsLayoutLocked && _designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnUseTrueShapeNestingChanged(bool value)
    {
        if (!value)
            return;
        if (UseRectangularNesting) UseRectangularNesting = false;
        if (UseGridSharedCutNesting) UseGridSharedCutNesting = false;
        if (!_suppressAutoUpdate && !IsLayoutLocked && _designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnUseGridSharedCutNestingChanged(bool value)
    {
        if (!value)
            return;
        if (UseRectangularNesting) UseRectangularNesting = false;
        if (UseTrueShapeNesting) UseTrueShapeNesting = false;
        if (_suppressAutoUpdate || IsLayoutLocked)
            return;

        if (EnableSLineCut)
        {
            _suppressAutoUpdate = true;
            EnableSLineCut = false;
            _suppressAutoUpdate = false;
        }

        // Auto-suggest Spacing = 0 mm for shared-edge straight cuts (user can still enter > 0 mm for bleed gutters)
        if (Math.Abs(NestingSpacingMm) > 1e-6)
        {
            _suppressAutoUpdate = true;
            NestingSpacingMm = 0.0;
            _suppressAutoUpdate = false;
        }

        if (_designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnGridCutExtendMmChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, 0.0, 5.0), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean - value) > 1e-6)
        {
            GridCutExtendMm = clean;
            return;
        }
        if (!_suppressAutoUpdate && !IsLayoutLocked && UseGridSharedCutNesting && _designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnFillSingleSheetModeChanged(bool value)
    {
        if (!value)
            return;
        if (ExactQuantityMode) ExactQuantityMode = false;
        if (!_suppressAutoUpdate && !IsLayoutLocked && _designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnExactQuantityModeChanged(bool value)
    {
        if (!value)
            return;
        if (FillSingleSheetMode) FillSingleSheetMode = false;
        if (!_suppressAutoUpdate && !IsLayoutLocked && _designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }
    partial void OnNestingSpacingMmChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, 0.0, 50.0), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean - value) > 1e-6)
        {
            NestingSpacingMm = clean;
            return;
        }
        if (!_suppressAutoUpdate && !IsLayoutLocked && _designPackages.Count > 0)
            RunAutoNestingCore(refitCanvas: false);
    }
    partial void OnSelectedRotationModeChanged(string value) { if (!_suppressAutoUpdate && !IsLayoutLocked && _designPackages.Count > 0) RunAutoNestingCore(refitCanvas: false); }

    private void RefreshLayoutAfterPaperOrMarkChange(bool refitCanvas)
    {
        if (_suppressAutoUpdate || IsLayoutLocked)
            return;

        if (_designPackages.Count > 0)
        {
            RunAutoNestingCore(refitCanvas);
        }
        else
        {
            var paper = BuildCurrentPaperSheet();
            var marks = BuildCurrentMarkSpec();
            ActiveCutJob.Paper = paper;
            ActiveCutJob.RegistrationMarks = marks;
            CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
            if (refitCanvas)
                CanvasFitRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnSelectedStickerChanged(StickerLayerItem? value)
    {
        OnPropertyChanged(nameof(HasSelectedSticker));
        if (value == null || !_designPackages.TryGetValue(value.DesignId, out var pkg))
        {
            NotifyCornerRoundingStateChanged();
            return;
        }

        _suppressAutoUpdate = true;
        SelectedStickerWidthMm = pkg.Design.WidthMm;
        SelectedStickerHeightMm = pkg.Design.HeightMm;
        SelectedStickerQuantity = pkg.Design.Quantity;
        SelectedStickerLockAspect = value.LockAspectRatio;

        ContourShapeMode = pkg.Design.ShapeMode;
        ContourCornerRadiusMm = pkg.Design.CornerRadiusMm;
        EnableCornerRounding = pkg.Design.CornerRadiusMm > 0.05;
        ContourOffsetMm = pkg.Design.ContourOffsetMm;
        ContourSmoothness = pkg.Design.ContourSmoothness;
        ContourBgThreshold = pkg.Design.BackgroundThreshold;
        ContourIncludeInnerHoles = pkg.Design.IncludeInnerHoles;
        ContourKeepLargestOuterOnly = pkg.Design.KeepLargestOuterOnly;
        ContourStatusText = FormatContourStatusText(pkg.Design);
        _suppressAutoUpdate = false;
        NotifyCornerRoundingStateChanged();
    }

    partial void OnSelectedStickerWidthMmChanged(double value)
    {
        if (_suppressAutoUpdate || IsLayoutLocked || SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
            return;
        if (value < 5.0 || value > 2000.0)
            return;

        _suppressAutoUpdate = true;
        pkg.Design.WidthMm = Math.Round(value, 1);
        SelectedSticker.WidthMm = pkg.Design.WidthMm;

        if (SelectedStickerLockAspect && pkg.Design.NaturalAspectRatio > 0.01)
        {
            double newH = Math.Round(pkg.Design.WidthMm / pkg.Design.NaturalAspectRatio, 1);
            pkg.Design.HeightMm = Math.Max(5.0, newH);
            SelectedSticker.HeightMm = pkg.Design.HeightMm;
            SelectedStickerHeightMm = pkg.Design.HeightMm;
        }
        _suppressAutoUpdate = false;

        DesignImportService.RecomputeContours(pkg);
        NotifyCornerRoundingStateChanged();
        RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnSelectedStickerHeightMmChanged(double value)
    {
        if (_suppressAutoUpdate || IsLayoutLocked || SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
            return;
        if (value < 5.0 || value > 2000.0)
            return;

        _suppressAutoUpdate = true;
        pkg.Design.HeightMm = Math.Round(value, 1);
        SelectedSticker.HeightMm = pkg.Design.HeightMm;

        if (SelectedStickerLockAspect && pkg.Design.NaturalAspectRatio > 0.01)
        {
            double newW = Math.Round(pkg.Design.HeightMm * pkg.Design.NaturalAspectRatio, 1);
            pkg.Design.WidthMm = Math.Max(5.0, newW);
            SelectedSticker.WidthMm = pkg.Design.WidthMm;
            SelectedStickerWidthMm = pkg.Design.WidthMm;
        }
        _suppressAutoUpdate = false;

        DesignImportService.RecomputeContours(pkg);
        NotifyCornerRoundingStateChanged();
        RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnSelectedStickerQuantityChanged(int value)
    {
        if (_suppressAutoUpdate || IsLayoutLocked || SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
            return;

        int clamped = Math.Clamp(value, 1, 2000);
        pkg.Design.Quantity = clamped;
        SelectedSticker.Quantity = clamped;

        // If user explicitly enters Quantity > 1, switch to Exact Quantity mode automatically
        if (clamped > 1 && FillSingleSheetMode)
        {
            _suppressAutoUpdate = true;
            FillSingleSheetMode = false;
            ExactQuantityMode = true;
            _suppressAutoUpdate = false;
        }

        RunAutoNestingCore(refitCanvas: false);
    }

    partial void OnSelectedStickerLockAspectChanged(bool value)
    {
        if (IsLayoutLocked)
            return;

        if (SelectedSticker != null)
        {
            SelectedSticker.LockAspectRatio = value;
            MarkActiveTabDirty();
        }
    }

    // Live Auto-Contour updates when dragging sliders or committing NumericUpDown values
    partial void OnContourOffsetMmChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, -3.0, 10.0), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean) < 1e-9) clean = 0.0;
        if (Math.Abs(clean - value) > 1e-6)
        {
            ContourOffsetMm = clean;
            return;
        }
        ApplyContourToSelectedLive();
    }

    partial void OnContourSmoothnessChanged(double value)
    {
        double clean = Math.Round(Math.Clamp(value, 0.0, 100.0), 0, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean - value) > 1e-6)
        {
            ContourSmoothness = clean;
            return;
        }
        ApplyContourToSelectedLive();
    }

    partial void OnContourShapeModeChanged(ContourShapeMode value)
    {
        if (_suppressAutoUpdate)
            return;

        if (SelectedSticker != null)
            _preForcedShapeMode.Remove(SelectedSticker.DesignId);

        // Manually switching to a non-rectangular shape (Freeform / Circle / Ellipse / Triangle / Hexagon) turns off 4-corner rounding
        if (value != ContourShapeMode.Rectangle && value != ContourShapeMode.AutoDetect && EnableCornerRounding)
        {
            _suppressAutoUpdate = true;
            EnableCornerRounding = false;
            ContourCornerRadiusMm = 0.0;
            _suppressAutoUpdate = false;
        }

        ApplyContourToSelectedLive();
        NotifyCornerRoundingStateChanged();
    }

    partial void OnEnableCornerRoundingChanged(bool value)
    {
        if (_suppressAutoUpdate || IsLayoutLocked || SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
            return;

        if (value)
        {
            // If current sticker is not recognized as a rectangle, automatically strip Alpha/bg and wrap an upright rectangle first
            if (!IsSelectedDesignRectangle)
            {
                _preForcedShapeMode[pkg.Design.Id] = ContourShapeMode;
                _suppressAutoUpdate = true;
                pkg.Design.ShapeMode = ContourShapeMode.Rectangle;
                pkg.Design.CornerRadiusMm = 0.0;
                pkg.Design.ContourOffsetMm = Math.Round(ContourOffsetMm, 2);
                pkg.Design.ContourSmoothness = ContourSmoothness;
                pkg.Design.BackgroundThreshold = ContourBgThreshold;
                pkg.Design.IncludeInnerHoles = ContourIncludeInnerHoles;
                pkg.Design.KeepLargestOuterOnly = ContourKeepLargestOuterOnly;
                DesignImportService.RecomputeContours(pkg);

                var (minX, minY, maxX, maxY) = pkg.Design.GetCutContourBoundsMm();
                double fgW = Math.Max(1.0, maxX - minX);
                double fgH = Math.Max(1.0, maxY - minY);
                double maxR = Math.Clamp(Math.Floor(Math.Min(fgW, fgH) * 0.5 * 5.0) / 5.0, 1.0, 50.0);
                double targetR = ContourCornerRadiusMm > 0.05
                    ? Math.Min(ContourCornerRadiusMm, maxR)
                    : Math.Min(PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(fgW, fgH), maxR);

                ContourShapeMode = ContourShapeMode.Rectangle;
                ContourCornerRadiusMm = Math.Round(targetR, 1);
                _suppressAutoUpdate = false;

                ApplyContourToSelectedLive();
                return;
            }

            if (ContourCornerRadiusMm <= 0.05)
            {
                double rec = Math.Min(GetRecommendedCornerRadiusForSelected(), ContourCornerRadiusMaxMm);
                ContourCornerRadiusMm = rec; // triggers live contour update
                NotifyCornerRoundingStateChanged();
                return;
            }
            ApplyContourToSelectedLive();
        }
        else
        {
            _suppressAutoUpdate = true;
            if (_preForcedShapeMode.Remove(pkg.Design.Id, out var previousMode))
                ContourShapeMode = previousMode;
            ContourCornerRadiusMm = 0.0;
            _suppressAutoUpdate = false;
            ApplyContourToSelectedLive();
        }
        NotifyCornerRoundingStateChanged();
    }

    partial void OnContourCornerRadiusMmChanged(double value)
    {
        double maxR = ContourCornerRadiusMaxMm;
        double clean = Math.Round(Math.Clamp(value, 0.0, maxR), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(clean - value) > 1e-6)
        {
            ContourCornerRadiusMm = clean;
            return;
        }
        if (!_suppressAutoUpdate && clean > 0.05 && !EnableCornerRounding && HasSelectedSticker)
        {
            EnableCornerRounding = true;
            return;
        }
        ApplyContourToSelectedLive();
        OnPropertyChanged(nameof(CornerRoundingHintText));
    }

    partial void OnContourBgThresholdChanged(int value) => ApplyContourToSelectedLive();
    partial void OnContourIncludeInnerHolesChanged(bool value) => ApplyContourToSelectedLive();
    partial void OnContourKeepLargestOuterOnlyChanged(bool value) => ApplyContourToSelectedLive();

    private void ApplyContourToSelectedLive()
    {
        if (_suppressAutoUpdate || IsLayoutLocked || SelectedSticker == null || !_designPackages.TryGetValue(SelectedSticker.DesignId, out var pkg))
            return;

        pkg.Design.ShapeMode = ContourShapeMode;
        pkg.Design.CornerRadiusMm = EnableCornerRounding ? Math.Round(ContourCornerRadiusMm, 1) : 0.0;
        pkg.Design.ContourOffsetMm = Math.Round(ContourOffsetMm, 2);
        pkg.Design.ContourSmoothness = ContourSmoothness;
        pkg.Design.BackgroundThreshold = ContourBgThreshold;
        pkg.Design.IncludeInnerHoles = ContourIncludeInnerHoles;
        pkg.Design.KeepLargestOuterOnly = ContourKeepLargestOuterOnly;

        DesignImportService.RecomputeContours(pkg);
        ContourStatusText = FormatContourStatusText(pkg.Design);
        NotifyCornerRoundingStateChanged();
        RunAutoNestingCore(refitCanvas: false);
    }

    private static string FormatContourStatusText(StickerDesign d)
    {
        var (cMinX, cMinY, cMaxX, cMaxY) = d.GetCutContourBoundsMm();
        double cw = Math.Max(0.1, cMaxX - cMinX);
        double ch = Math.Max(0.1, cMaxY - cMinY);
        string sizeInfo = $"Kích thước bế {cw:0.#}×{ch:0.#} mm";

        if (!string.IsNullOrWhiteSpace(d.DetectedShapeLabel))
            return $"{d.Name}: {d.DetectedShapeLabel} · {sizeInfo} (Offset {d.ContourOffsetMm:0.0} mm).";

        int totalBezierNodes = d.CutContoursMm.Sum(c => c.VectorNodeCount);
        return $"{d.Name}: {d.CutContoursMm.Count} đường · {totalBezierNodes} node Bézier · {sizeInfo} (Offset {d.ContourOffsetMm:0.0} mm).";
    }

    partial void OnConnectionTypeChanged(string value)
    {
        OnPropertyChanged(nameof(IsTcpSelected));
        OnPropertyChanged(nameof(IsComSelected));
        OnPropertyChanged(nameof(IsRawPrinterSelected));
    }

    private ConnectionProfile BuildCurrentConnectionProfile() => new()
    {
        Type = ConnectionType,
        IpAddress = IpAddress?.Trim() ?? "192.168.1.100",
        Port = Port,
        ComPort = ComPort?.Trim() ?? "COM3",
        BaudRate = BaudRate,
        WindowsPrinterName = WindowsPrinterName?.Trim() ?? string.Empty
    };

    [RelayCommand]
    private void SetCutPathColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
            CutPathColorHex = hex;
    }

    // ==================== DESIGN IMPORT (PNG / JPG / BMP / WEBP / PDF) ====================

    private static readonly HashSet<string> SupportedDesignDropExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".pdf", ".bmp", ".webp"
    };

    public static bool IsSupportedDropFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".pcs", StringComparison.OrdinalIgnoreCase) || SupportedDesignDropExtensions.Contains(ext);
    }

    public void HandleDroppedFiles(IEnumerable<string> filePaths)
    {
        var pcsFiles = new List<string>();
        var designFiles = new List<string>();

        foreach (var path in filePaths)
        {
            if (!IsSupportedDropFile(path))
                continue;
            if (Path.GetExtension(path).Equals(".pcs", StringComparison.OrdinalIgnoreCase))
                pcsFiles.Add(path);
            else
                designFiles.Add(path);
        }

        foreach (var pcs in pcsFiles)
            LoadProjectFromPath(pcs);

        if (designFiles.Count > 0)
            ImportDesignFilesFromPaths(designFiles);
    }

    [RelayCommand]
    private void ImportDesignFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Nhập file thiết kế tem (PNG, JPG, BMP, WEBP, PDF)",
            Filter = "Tất cả file thiết kế (*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.pdf)|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.pdf|Ảnh Bitmap (*.png;*.jpg;*.jpeg;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.webp|Tài liệu PDF (*.pdf)|*.pdf|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true)
            return;

        ImportDesignFilesFromPaths(dialog.FileNames);
    }

    private int _clipboardImageCounter;

    [RelayCommand]
    public void PasteFromClipboard()
    {
        var payload = ClipboardImportService.ReadClipboard();
        if (payload.IsClipboardBusy)
        {
            LastTrafficSummary = "Clipboard đang bận bởi ứng dụng khác, vui lòng thử bấm Ctrl+V lại.";
            return;
        }

        if (payload.FilePaths is { Count: > 0 })
        {
            if (!payload.FilePaths.Any(IsSupportedDropFile))
            {
                LastTrafficSummary = "Clipboard không chứa file ảnh (PNG/JPG/BMP/WEBP), PDF hoặc .pcs hợp lệ.";
                return;
            }

            HandleDroppedFiles(payload.FilePaths);
            return;
        }

        if (payload.Image != null)
        {
            using var img = payload.Image;
            try
            {
                string name = $"Clipboard_{++_clipboardImageCounter:D2}";
                var pkg = DesignImportService.ImportDecodedBitmap(
                    img.Bitmap,
                    name,
                    img.FileType,
                    img.SourceDpi,
                    img.OriginalJpegBytes,
                    img.OriginalJpegIsCmyk);

                AddImportedPackages(
                    new[] { pkg },
                    $"Đã dán ảnh '{name}' từ Clipboard ({pkg.Design.WidthMm:F1} × {pkg.Design.HeightMm:F1} mm) và tự động tạo đường bế.");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không thể dán ảnh từ Clipboard:\n{ex.Message}", "Lỗi dán ảnh", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        LastTrafficSummary = "Clipboard không chứa ảnh hoặc file PDF/ảnh hợp lệ để dán.";
    }

    private void ImportDesignFilesFromPaths(IEnumerable<string> filePaths)
    {
        var paths = filePaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
        if (paths.Count == 0)
            return;

        var collected = new List<ImportedDesignPackage>();
        foreach (var path in paths)
        {
            try
            {
                collected.AddRange(DesignImportService.ImportFile(path));
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không thể nhập '{Path.GetFileName(path)}':\n{ex.Message}", "Lỗi nhập file", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        if (collected.Count > 0)
            AddImportedPackages(collected);
    }

    private void AddImportedPackages(IReadOnlyList<ImportedDesignPackage> packages, string? summaryMessage = null)
    {
        if (packages.Count == 0)
            return;

        // Seamless integration with per-tab Layout Lock: if current tab is locked,
        // automatically open a new unlocked tab instead of blocking or mutating the locked sheet.
        if (ActiveTab.IsLocked)
        {
            var freshTab = CreateBlankTab();
            OpenTabs.Add(freshTab);
            SwitchToTab(freshTab, refitCanvas: false);
        }

        bool wasEmpty = _designPackages.Count == 0;
        if (wasEmpty)
        {
            _currentProjectId = null;
            _currentProjectName = null;
            _currentProjectFilePath = null;
        }

        StickerLayerItem? lastAdded = null;
        foreach (var pkg in packages)
        {
            _designPackages[pkg.Design.Id] = pkg;
            _artworkLookup[pkg.Design.Id] = pkg.RenderAsset;

            var item = new StickerLayerItem
            {
                DesignId = pkg.Design.Id,
                Name = pkg.Design.Name,
                SourceType = pkg.Design.FileType,
                Thumbnail = pkg.Thumbnail,
                WidthMm = pkg.Design.WidthMm,
                HeightMm = pkg.Design.HeightMm,
                NaturalAspectRatio = pkg.Design.NaturalAspectRatio,
                LockAspectRatio = true,
                Quantity = pkg.Design.Quantity,
                LayerBadge = pkg.Design.FileType
            };

            StickerItems.Add(item);
            lastAdded = item;
        }

        if (wasEmpty && StickerItems.Count > 0 && ActiveTab.Title.StartsWith("Bài mới ", StringComparison.Ordinal))
            ActiveTab.Title = StickerItems[0].Name;

        ActiveTab.IsDirty = true;
        ActiveTab.UpdateHeaderMetadata();
        OnPropertyChanged(nameof(HasImportedDesigns));
        NotifyLayoutLockChanged();
        SelectedSticker = lastAdded;
        RunAutoNestingCore(refitCanvas: true);
        LastTrafficSummary = summaryMessage ?? $"Đã nhập {packages.Count} mẫu thiết kế và tự động tạo đường bế.";
    }

    [RelayCommand]
    private void RemoveSelectedSticker()
    {
        if (IsLayoutLocked || SelectedSticker == null)
            return;

        var id = SelectedSticker.DesignId;
        StickerItems.Remove(SelectedSticker);
        if (_designPackages.Remove(id, out var pkg))
        {
            _artworkLookup.Remove(id);
            pkg.Dispose();
        }

        OnPropertyChanged(nameof(HasImportedDesigns));
        NotifyLayoutLockChanged();
        SelectedSticker = StickerItems.FirstOrDefault();

        if (_designPackages.Count > 0)
        {
            RunAutoNestingCore(refitCanvas: false);
        }
        else
        {
            ActiveTab.IsDirty = false;
            RebuildEmptyWorkspaceSheet();
        }

        ActiveTab.UpdateHeaderMetadata();
    }

    [RelayCommand]
    private void ClearAllStickers()
    {
        if (IsLayoutLocked)
            return;

        CancelPendingNesting();
        StickerItems.Clear();
        foreach (var pkg in _designPackages.Values)
            pkg.Dispose();
        _designPackages.Clear();
        _artworkLookup.Clear();

        SelectedSticker = null;
        _suppressAutoUpdate = true;
        SelectedSavedProject = null;
        _suppressAutoUpdate = false;
        _currentProjectId = null;
        _currentProjectName = null;
        _currentProjectFilePath = null;
        ActiveTab.IsDirty = false;
        OnPropertyChanged(nameof(HasImportedDesigns));
        NotifyLayoutLockChanged();
        RebuildEmptyWorkspaceSheet();
        ActiveTab.UpdateHeaderMetadata();
        LastTrafficSummary = "Đã xóa toàn bộ danh sách tem.";
    }

    // ==================== SAVED PROJECTS LIBRARY (.pcs) ====================

    partial void OnSavedProjectSearchTextChanged(string value) => ApplySavedProjectsFilter();

    partial void OnSelectedSavedProjectChanged(SavedProjectItem? value)
    {
        if (value == null || _suppressAutoUpdate)
            return;

        string targetPath = value.FilePath;
        LoadProjectFromPath(targetPath);

        // Clear selection so clicking the same saved project again always focuses its open tab
        _suppressAutoUpdate = true;
        SelectedSavedProject = null;
        _suppressAutoUpdate = false;
    }

    [RelayCommand]
    private void RefreshSavedProjects()
    {
        string dir = _projectArchiveService.GetProjectsDirectory();
        ProjectsFolderSummary = dir;

        var headers = _projectArchiveService.ListSavedProjects();
        _allSavedProjects = new List<SavedProjectItem>(headers.Count);
        foreach (var h in headers)
        {
            _allSavedProjects.Add(new SavedProjectItem
            {
                ProjectId = h.Summary.ProjectId,
                Name = h.Summary.Name,
                FilePath = h.Summary.FilePath,
                SavedLocalTime = h.Summary.SavedUtc.ToLocalTime(),
                PaperSummary = h.Summary.PaperSummary,
                TotalPlacedCount = h.Summary.TotalPlacedCount,
                SheetCount = h.Summary.SheetCount,
                NestModeLabel = h.Summary.NestModeLabel,
                IsLocked = h.Summary.IsLocked,
                HasPasswordProtection = h.Summary.HasPasswordProtection,
                Thumbnail = DecodeFrozenWpfBitmap(h.ThumbnailPngBytes)
            });
        }

        ApplySavedProjectsFilter();
    }

    private void ApplySavedProjectsFilter()
    {
        string q = SavedProjectSearchText?.Trim() ?? string.Empty;
        SavedProjects.Clear();
        foreach (var item in _allSavedProjects)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.PaperSummary.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                SavedProjects.Add(item);
            }
        }
        HasNoSavedProjects = SavedProjects.Count == 0;
    }

    [RelayCommand]
    private void SaveProject()
    {
        if (_designPackages.Count == 0)
        {
            MessageBox.Show("Chưa có tem nào trên trang làm việc để lưu.", "Lưu bài cắt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            string savedPath = SaveCurrentProjectInternal(explicitFilePath: _currentProjectFilePath);
            LastTrafficSummary = $"Đã lưu bài '{_currentProjectName}' vào thư viện ({Path.GetFileName(savedPath)}).";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu bài cắt: {ex.Message}", "Lỗi lưu bài", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void SaveProjectAs()
    {
        if (_designPackages.Count == 0)
        {
            MessageBox.Show("Chưa có tem nào trên trang làm việc để lưu.", "Lưu bài cắt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string suggested = BuildDefaultProjectName();
        var dialog = new SaveFileDialog
        {
            Title = "Lưu file bài cắt độc lập (.pcs)",
            Filter = "PrintCutStudio Project (*.pcs)|*.pcs",
            FileName = $"{suggested}.pcs",
            InitialDirectory = Directory.Exists(_projectArchiveService.GetProjectsDirectory())
                ? _projectArchiveService.GetProjectsDirectory()
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            _currentProjectId = Guid.NewGuid().ToString("N");
            _currentProjectName = Path.GetFileNameWithoutExtension(dialog.FileName);
            string savedPath = SaveCurrentProjectInternal(explicitFilePath: dialog.FileName);
            LastTrafficSummary = $"Đã lưu file bài cắt: {Path.GetFileName(savedPath)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu file bài cắt: {ex.Message}", "Lỗi lưu bài", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void OpenProjectFromFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Mở file bài cắt PrintCutStudio (.pcs)",
            Filter = "PrintCutStudio Project (*.pcs)|*.pcs|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_projectArchiveService.GetProjectsDirectory())
                ? _projectArchiveService.GetProjectsDirectory()
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog() == true)
            LoadProjectFromPath(dialog.FileName);
    }

    [RelayCommand]
    private void DeleteSavedProject(SavedProjectItem? item)
    {
        if (item == null)
            return;

        if (item.IsLocked)
        {
            var lockInfo = _projectArchiveService.ReadDocumentLockInfo(item.FilePath);
            bool fileHasPwd = !string.IsNullOrWhiteSpace(lockInfo.HashBase64) && !string.IsNullOrWhiteSpace(lockInfo.SaltBase64);
            bool appHasPwd = _securitySettings.HasPassword;

            if (fileHasPwd || appHasPwd)
            {
                string? expectedHash = fileHasPwd ? lockInfo.HashBase64 : _securitySettings.PasswordHashBase64;
                string? expectedSalt = fileHasPwd ? lockInfo.SaltBase64 : _securitySettings.PasswordSaltBase64;
                int expectedIter = fileHasPwd ? lockInfo.Iterations : _securitySettings.PasswordIterations;

                var prompt = new UnlockPasswordPromptWindow(
                    "Xác nhận xóa bài đang khóa",
                    $"Bài '{item.Name}' đang được khóa bảo vệ in & cắt. Nhập mật khẩu để xóa vĩnh viễn khỏi thư viện.",
                    candidate => SecuritySettingsRepository.VerifyPassword(candidate, expectedHash, expectedSalt, expectedIter))
                {
                    Owner = Application.Current?.MainWindow
                };

                if (prompt.ShowDialog() != true)
                    return;
            }
            else
            {
                var lockedConfirm = MessageBox.Show(
                    $"⚠ Bài '{item.Name}' ĐANG ĐƯỢC KHÓA bảo vệ in & cắt!\n({item.DetailLine})\n\nBạn có chắc chắn muốn XÓA vĩnh viễn bài này khỏi thư viện không?",
                    "Cảnh báo xóa bài đang khóa",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (lockedConfirm != MessageBoxResult.Yes)
                    return;
            }
        }
        else
        {
            var confirm = MessageBox.Show(
                $"Xóa bài đã lưu '{item.Name}' khỏi thư viện?\n({item.DetailLine})",
                "Xác nhận xóa bài",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;
        }

        try
        {
            _projectArchiveService.DeleteProject(item.FilePath);
            foreach (var openTab in OpenTabs)
            {
                if (string.Equals(openTab.ProjectFilePath, item.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    openTab.ProjectFilePath = null;
                    openTab.ProjectId = null;
                    if (openTab.DesignPackages.Count > 0)
                    {
                        openTab.IsDirty = true;
                        openTab.UpdateHeaderMetadata();
                    }
                }
            }
            RefreshSavedProjects();
            LastTrafficSummary = $"Đã xóa bài '{item.Name}' khỏi thư viện.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể xóa file bài cắt: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void ChangeProjectsFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Chọn thư mục lưu Thư viện bài cắt (.pcs)",
            InitialDirectory = Directory.Exists(_projectArchiveService.GetProjectsDirectory())
                ? _projectArchiveService.GetProjectsDirectory()
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return;

        try
        {
            _projectArchiveService.SetProjectsDirectory(dialog.FolderName);
            RefreshSavedProjects();
            LastTrafficSummary = $"Đã đổi thư mục lưu bài cắt sang: {dialog.FolderName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể đổi thư mục lưu: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void OpenProjectsFolder()
    {
        string dir = _projectArchiveService.GetProjectsDirectory();
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }

    private void TryAutoSaveProjectToLibrary(string triggerLabel)
    {
        if (_designPackages.Count == 0 || _nestedSheets.Count == 0)
            return;

        try
        {
            SaveCurrentProjectInternal(explicitFilePath: _currentProjectFilePath);
            LastTrafficSummary = $"{LastTrafficSummary}  ·  Đã tự lưu bài '{_currentProjectName}' ({triggerLabel}).";
        }
        catch
        {
            // Non-fatal: never interrupt PDF export or cutting if library disk is temporarily unavailable
        }
    }

    private string SaveCurrentProjectInternal(string? explicitFilePath)
    {
        _currentProjectId ??= Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(_currentProjectName))
            _currentProjectName = BuildDefaultProjectName();

        var doc = BuildCurrentProjectDocument(_currentProjectId, _currentProjectName);
        string savedPath = _projectArchiveService.SaveProject(doc, _artworkLookup, explicitFilePath);
        _currentProjectFilePath = savedPath;
        ActiveTab.Title = _currentProjectName;
        ActiveTab.IsDirty = false;
        ActiveTab.UpdateHeaderMetadata();
        RefreshSavedProjects();
        return savedPath;
    }

    private string BuildDefaultProjectName()
    {
        string firstName = StickerItems.FirstOrDefault()?.Name ?? "BaiCat";
        if (firstName.Length > 28)
            firstName = firstName[..28].TrimEnd('_', '-', ' ');
        return $"{firstName}_{PaperWidthMm:0.#}x{PaperHeightMm:0.#}";
    }

    private string BuildDefaultPdfExportFileName()
    {
        string? firstSourcePath = null;
        string? firstDesignName = null;
        if (StickerItems.Count > 0)
        {
            firstDesignName = StickerItems[0].Name;
            if (_designPackages.TryGetValue(StickerItems[0].DesignId, out var firstPkg))
            {
                firstSourcePath = firstPkg.Design.SourceFilePath;
                if (string.IsNullOrWhiteSpace(firstDesignName))
                    firstDesignName = firstPkg.Design.Name;
            }
        }

        return ResolveDefaultPdfExportFileName(
            _currentProjectFilePath,
            firstSourcePath,
            firstDesignName,
            ActiveTab.Title);
    }

    public static string ResolveDefaultPdfExportFileName(
        string? projectFilePath,
        string? firstDesignSourcePath,
        string? firstDesignName,
        string? activeTabTitle)
    {
        string? rawBase = null;

        if (!string.IsNullOrWhiteSpace(projectFilePath))
            rawBase = Path.GetFileNameWithoutExtension(projectFilePath);
        else if (!string.IsNullOrWhiteSpace(firstDesignSourcePath))
            rawBase = Path.GetFileNameWithoutExtension(firstDesignSourcePath);
        else if (!string.IsNullOrWhiteSpace(firstDesignName))
            rawBase = firstDesignName;
        else if (!string.IsNullOrWhiteSpace(activeTabTitle) &&
                 !activeTabTitle.StartsWith("Bài mới ", StringComparison.Ordinal))
            rawBase = activeTabTitle;

        if (!string.IsNullOrWhiteSpace(rawBase))
        {
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(rawBase.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim('.', ' ');
            if (cleaned.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned[..^4].TrimEnd('.', ' ');
            if (!string.IsNullOrWhiteSpace(cleaned))
                return $"{cleaned}.pdf";
        }

        return $"PrintCut_{DateTime.Now:yyyyMMdd_HHmm}.pdf";
    }

    private ProjectDocument BuildCurrentProjectDocument(string projectId, string name)
    {
        var nestMode = ResolveCurrentNestingMode();

        var rotMode = SelectedRotationMode switch
        {
            "0° (Cố định)" => NestingRotationMode.Fixed0,
            "0° / 90° / 180° / 270°" => NestingRotationMode.FourWay0_90_180_270,
            _ => NestingRotationMode.Orthogonal0Or90
        };

        var stickerEntries = new List<ProjectStickerEntry>(StickerItems.Count);
        foreach (var item in StickerItems)
        {
            if (!_designPackages.TryGetValue(item.DesignId, out var pkg))
                continue;

            stickerEntries.Add(new ProjectStickerEntry
            {
                Design = pkg.Design,
                LockAspectRatio = item.LockAspectRatio,
                PdfPageIndex = pkg.RenderAsset.OriginalPdfPageIndex
            });
        }

        return new ProjectDocument
        {
            FormatVersion = 1,
            ProjectId = projectId,
            Name = name,
            SavedUtc = DateTime.UtcNow,
            PaperPresetId = SelectedPaperPreset?.Id,
            Paper = BuildCurrentPaperSheet(),
            RegistrationMarks = BuildCurrentMarkSpec(),
            NestMode = nestMode,
            RotationMode = rotMode,
            SpacingMm = NestingSpacingMm,
            GridCutExtendMm = GridCutExtendMm,
            EnableSLineCut = EnableSLineCut,
            SLineExtendMm = SLineExtendMm,
            FillSingleSheet = FillSingleSheetMode,
            AvoidRegistrationMarks = AvoidRegistrationMarks,
            MarkAvoidanceClearanceMm = MarkAvoidanceClearanceMm,
            Stickers = stickerEntries,
            Sheets = _nestedSheets,
            ActiveSheetIndex = _currentSheetIndex,
            NestingSummaryText = NestingSummaryText,
            IsLocked = ActiveTab.IsLocked,
            LockedUtc = ActiveTab.LockedUtc,
            LockPasswordHashBase64 = ActiveTab.LockPasswordHashBase64,
            LockPasswordSaltBase64 = ActiveTab.LockPasswordSaltBase64,
            LockPasswordIterations = ActiveTab.LockPasswordIterations
        };
    }

    public void LoadProjectFromPath(string pcsFilePath)
    {
        try
        {
            string fullPath = Path.GetFullPath(pcsFilePath);

            // 1. Anti-duplicate: if this .pcs is already open in any tab, jump straight to it
            var existingByPath = OpenTabs.FirstOrDefault(t =>
                !string.IsNullOrWhiteSpace(t.ProjectFilePath) &&
                string.Equals(Path.GetFullPath(t.ProjectFilePath), fullPath, StringComparison.OrdinalIgnoreCase));
            if (existingByPath != null)
            {
                SwitchToTab(existingByPath, refitCanvas: true);
                LastTrafficSummary = $"Bài '{existingByPath.Title}' đang mở ở tab này.";
                return;
            }

            var archive = _projectArchiveService.LoadProjectRaw(fullPath);
            var doc = archive.Document;

            if (!string.IsNullOrWhiteSpace(doc.ProjectId))
            {
                var existingById = OpenTabs.FirstOrDefault(t =>
                    string.Equals(t.ProjectId, doc.ProjectId, StringComparison.OrdinalIgnoreCase));
                if (existingById != null)
                {
                    SwitchToTab(existingById, refitCanvas: true);
                    LastTrafficSummary = $"Bài '{existingById.Title}' đang mở ở tab này.";
                    return;
                }
            }

            // 2. Smart blank-tab reuse vs open in a brand-new tab (never overwrite a non-empty tab!)
            SaveViewModelStateToTab(ActiveTab);
            if (!ActiveTab.IsBlank)
            {
                var newTab = CreateBlankTab(useDefaultPaperFromRepo: false);
                OpenTabs.Add(newTab);
                SwitchToTab(newTab, refitCanvas: false);
            }

            CancelPendingNesting();

            // Dispose any previous assets cleanly on the target tab
            foreach (var oldPkg in _designPackages.Values)
                oldPkg.Dispose();
            _designPackages.Clear();
            _artworkLookup.Clear();
            StickerItems.Clear();

            _suppressAutoUpdate = true;
            try
            {
                // 1. Restore exact Paper & Registration Mark settings
                var matchedPreset = !string.IsNullOrWhiteSpace(doc.PaperPresetId)
                    ? PaperPresets.FirstOrDefault(p => string.Equals(p.Id, doc.PaperPresetId, StringComparison.OrdinalIgnoreCase))
                    : null;
                SelectedPaperPreset = matchedPreset;

                PaperWidthMm = doc.Paper.WidthMm;
                PaperHeightMm = doc.Paper.HeightMm;
                PrintMarginTopMm = doc.Paper.PrintMarginTopMm;
                PrintMarginBottomMm = doc.Paper.PrintMarginBottomMm;
                PrintMarginLeftMm = doc.Paper.PrintMarginLeftMm;
                PrintMarginRightMm = doc.Paper.PrintMarginRightMm;
                MarginTopMm = doc.RegistrationMarks.MarginTopMm;
                MarginBottomMm = doc.RegistrationMarks.MarginBottomMm;
                MarginLeftMm = doc.RegistrationMarks.MarginLeftMm;
                MarginRightMm = doc.RegistrationMarks.MarginRightMm;
                MarkDiameterMm = doc.RegistrationMarks.DiameterMm > 0 ? doc.RegistrationMarks.DiameterMm : 5.0;
                UseCornerLMarks = doc.RegistrationMarks.Type == RegistrationMarkType.CornerL;
                UseCircleMarks = !UseCornerLMarks;

                // 2. Restore exact Nesting & S-Line settings (seamlessly upgrading legacy SLineContinuous .pcs files)
                bool legacySLine = doc.NestMode == NestingMode.SLineContinuous;
                UseGridSharedCutNesting = doc.NestMode == NestingMode.GridSharedCut;
                UseTrueShapeNesting = doc.NestMode == NestingMode.TrueShapeSaving;
                UseRectangularNesting = doc.NestMode == NestingMode.RectangularMaxRects || legacySLine;
                GridCutExtendMm = doc.GridCutExtendMm;
                EnableSLineCut = doc.EnableSLineCut || legacySLine;
                SLineExtendMm = legacySLine && !doc.EnableSLineCut ? doc.GridCutExtendMm : doc.SLineExtendMm;
                FillSingleSheetMode = doc.FillSingleSheet;
                ExactQuantityMode = !doc.FillSingleSheet;
                NestingSpacingMm = doc.SpacingMm;
                AvoidRegistrationMarks = doc.AvoidRegistrationMarks;
                MarkAvoidanceClearanceMm = doc.MarkAvoidanceClearanceMm;
                SelectedRotationMode = doc.RotationMode switch
                {
                    NestingRotationMode.Fixed0 => "0° (Cố định)",
                    NestingRotationMode.Orthogonal0Or90 => "0° / 90°",
                    _ => "0° / 90° / 180° / 270°"
                };

                // 3. Reconstruct every design from its embedded lossless copy WITHOUT altering frozen CutContoursMm!
                foreach (var entry in doc.Stickers)
                {
                    if (!archive.AssetsByFileName.TryGetValue(entry.AssetFileName, out var assetBytes) || assetBytes.Length == 0)
                        continue;

                    string ext = Path.GetExtension(entry.AssetFileName);
                    if (string.IsNullOrWhiteSpace(ext))
                        ext = "." + (entry.Design.FileType?.ToLowerInvariant() ?? "png");

                    var pkg = DesignImportService.RestorePackageFromBytes(entry.Design, assetBytes, ext, entry.PdfPageIndex);
                    _designPackages[pkg.Design.Id] = pkg;
                    _artworkLookup[pkg.Design.Id] = pkg.RenderAsset;

                    StickerItems.Add(new StickerLayerItem
                    {
                        DesignId = pkg.Design.Id,
                        Name = pkg.Design.Name,
                        SourceType = pkg.Design.FileType,
                        Thumbnail = pkg.Thumbnail,
                        WidthMm = pkg.Design.WidthMm,
                        HeightMm = pkg.Design.HeightMm,
                        NaturalAspectRatio = pkg.Design.NaturalAspectRatio,
                        LockAspectRatio = entry.LockAspectRatio,
                        Quantity = pkg.Design.Quantity,
                        LayerBadge = pkg.Design.FileType
                    });
                }

                // 4. Restore EXACT frozen NestedSheets verbatim (0.00 mm drift — NO re-nesting!)
                _nestedSheets = doc.Sheets ?? new List<NestedSheet>();
                _currentSheetIndex = _nestedSheets.Count > 0
                    ? Math.Clamp(doc.ActiveSheetIndex, 0, _nestedSheets.Count - 1)
                    : 0;
                NestingSummaryText = string.IsNullOrWhiteSpace(doc.NestingSummaryText)
                    ? $"Đã nạp bài '{doc.Name}' ({_nestedSheets.Sum(s => s.Placements.Count)} tem · {_nestedSheets.Count} tờ)."
                    : doc.NestingSummaryText;
                ContourIntrusionWarningText = string.Empty;

                _currentProjectId = doc.ProjectId;
                _currentProjectName = doc.Name;
                _currentProjectFilePath = fullPath;
                ActiveTab.Title = string.IsNullOrWhiteSpace(doc.Name) ? Path.GetFileNameWithoutExtension(fullPath) : doc.Name;
                ActiveTab.IsLocked = doc.IsLocked;
                ActiveTab.LockedUtc = doc.LockedUtc;
                ActiveTab.LockPasswordHashBase64 = doc.LockPasswordHashBase64;
                ActiveTab.LockPasswordSaltBase64 = doc.LockPasswordSaltBase64;
                ActiveTab.LockPasswordIterations = doc.LockPasswordIterations;

                var firstSticker = StickerItems.FirstOrDefault();
                SelectedSticker = firstSticker;
                if (firstSticker != null && _designPackages.TryGetValue(firstSticker.DesignId, out var firstPkg))
                {
                    SelectedStickerWidthMm = firstPkg.Design.WidthMm;
                    SelectedStickerHeightMm = firstPkg.Design.HeightMm;
                    SelectedStickerQuantity = firstPkg.Design.Quantity;
                    SelectedStickerLockAspect = firstSticker.LockAspectRatio;
                    ContourShapeMode = firstPkg.Design.ShapeMode;
                    ContourCornerRadiusMm = firstPkg.Design.CornerRadiusMm;
                    EnableCornerRounding = firstPkg.Design.CornerRadiusMm > 0.05;
                    ContourOffsetMm = firstPkg.Design.ContourOffsetMm;
                    ContourSmoothness = firstPkg.Design.ContourSmoothness;
                    ContourBgThreshold = firstPkg.Design.BackgroundThreshold;
                    ContourIncludeInnerHoles = firstPkg.Design.IncludeInnerHoles;
                    ContourKeepLargestOuterOnly = firstPkg.Design.KeepLargestOuterOnly;
                    ContourStatusText = FormatContourStatusText(firstPkg.Design);
                }
            }
            finally
            {
                _suppressAutoUpdate = false;
            }

            ActiveTab.IsDirty = false;
            SaveViewModelStateToTab(ActiveTab);
            OnPropertyChanged(nameof(ArtworkAssets));
            OnPropertyChanged(nameof(HasImportedDesigns));
            OnPropertyChanged(nameof(HasSelectedSticker));
            NotifyCornerRoundingStateChanged();
            OnPropertyChanged(nameof(IsActiveMarkProtocolMissing));
            OnPropertyChanged(nameof(MissingMarkProtocolMessage));
            NotifyLayoutLockChanged();

            if (_nestedSheets.Count > 0)
            {
                ApplyActiveSheetToCanvas();
                CanvasFitRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (_designPackages.Count > 0)
            {
                RunAutoNestingCore(refitCanvas: true, markDirty: false);
            }
            else
            {
                RebuildEmptyWorkspaceSheet();
            }

            LastTrafficSummary = $"Đã nạp bài '{doc.Name}' đúng nguyên vị trí & đường cắt ({_nestedSheets.Sum(s => s.Placements.Count)} tem · {_nestedSheets.Count} tờ).";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể mở bài cắt:\n{ex.Message}", "Lỗi mở bài", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static BitmapSource? DecodeFrozenWpfBitmap(byte[]? pngBytes)
    {
        if (pngBytes == null || pngBytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(pngBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    // ==================== TAB 1: AUTO-CONTOUR COMMANDS ====================

    [RelayCommand]
    private void ApplyContourToAll()
    {
        if (IsLayoutLocked)
            return;

        if (_designPackages.Count == 0)
        {
            ContourStatusText = "Chưa có file thiết kế nào. Hãy bấm 'Nhập file' trước.";
            return;
        }

        foreach (var pkg in _designPackages.Values)
        {
            pkg.Design.ShapeMode = ContourShapeMode;
            pkg.Design.CornerRadiusMm = EnableCornerRounding ? Math.Round(ContourCornerRadiusMm, 1) : 0.0;
            pkg.Design.ContourOffsetMm = Math.Round(ContourOffsetMm, 2);
            pkg.Design.ContourSmoothness = ContourSmoothness;
            pkg.Design.BackgroundThreshold = ContourBgThreshold;
            pkg.Design.IncludeInnerHoles = ContourIncludeInnerHoles;
            pkg.Design.KeepLargestOuterOnly = ContourKeepLargestOuterOnly;
            DesignImportService.RecomputeContours(pkg);
        }

        ContourStatusText = $"Đã áp dụng đường bế (Offset {ContourOffsetMm:0.0} mm) cho tất cả {_designPackages.Count} mẫu tem.";
        RunAutoNestingCore(refitCanvas: false);
    }

    // ==================== TAB 2: PAPER PRESETS & AUTO-NESTING ====================

    [RelayCommand]
    private void SwapPaperOrientation()
    {
        if (IsLayoutLocked)
            return;

        _suppressAutoUpdate = true;
        (PaperWidthMm, PaperHeightMm) = (PaperHeightMm, PaperWidthMm);
        _suppressAutoUpdate = false;
        RefreshLayoutAfterPaperOrMarkChange(refitCanvas: true);
    }

    [RelayCommand]
    private void SaveCurrentAsCustomPaper()
    {
        string name = string.IsNullOrWhiteSpace(CustomPaperSaveName)
            ? $"Custom_{PaperWidthMm:0.#}x{PaperHeightMm:0.#}"
            : CustomPaperSaveName.Trim();

        try
        {
            var saved = _paperPresetRepository.SaveCustomPreset(new PaperPreset
            {
                Name = name,
                WidthMm = PaperWidthMm,
                HeightMm = PaperHeightMm,
                PrintMarginTopMm = PrintMarginTopMm,
                PrintMarginBottomMm = PrintMarginBottomMm,
                PrintMarginLeftMm = PrintMarginLeftMm,
                PrintMarginRightMm = PrintMarginRightMm,
                MarginTopMm = MarginTopMm,
                MarginBottomMm = MarginBottomMm,
                MarginLeftMm = MarginLeftMm,
                MarginRightMm = MarginRightMm
            });

            CustomPaperSaveName = string.Empty;
            LoadPaperPresets(saved.Id);
            LastTrafficSummary = $"Đã lưu khổ giấy Custom '{saved.Name}' ({saved.WidthMm:0.#}×{saved.HeightMm:0.#} mm).";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu khổ giấy: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void OpenPaperPresetManager()
    {
        if (IsLayoutLocked)
        {
            LastTrafficSummary = "Tab đang được khóa — hãy mở khóa trước khi thay đổi khổ giấy.";
            return;
        }

        var vm = new PaperPresetManagerViewModel(_paperPresetRepository, SelectedPaperPreset?.Id);
        var win = new PaperPresetManagerWindow(vm)
        {
            Owner = Application.Current?.MainWindow
        };

        win.ShowDialog();
        if (vm.AppliedPresetId != null)
        {
            LoadPaperPresets(preferredId: vm.AppliedPresetId, applyMargins: true);
            RefreshLayoutAfterPaperOrMarkChange(refitCanvas: true);
            if (SelectedPaperPreset != null)
                LastTrafficSummary = $"Đã chuyển sang khổ giấy '{SelectedPaperPreset.Name}' ({SelectedPaperPreset.WidthMm:0.#}×{SelectedPaperPreset.HeightMm:0.#} mm).";
        }
        else if (vm.HasChanges)
        {
            string? keepId = vm.LastSavedPresetId ?? SelectedPaperPreset?.Id;
            LoadPaperPresets(preferredId: keepId, applyMargins: vm.LastSavedPresetId != null);
            RefreshLayoutAfterPaperOrMarkChange(refitCanvas: true);
        }
    }

    private void CancelPendingNesting() => ActiveTab.CancelPendingNesting();

    private void RunAutoNestingCore(bool refitCanvas, bool markDirty = true)
    {
        var targetTab = ActiveTab;
        if (targetTab.DesignPackages.Count == 0)
            return;

        if (markDirty)
            MarkActiveTabDirty();

        // Snapshot designs cleanly on UI thread so background nesting never races with UI edits or tab switches
        var designsSnapshot = targetTab.DesignPackages.Values
            .Select(p => new StickerDesign
            {
                Id = p.Design.Id,
                Name = p.Design.Name,
                SourceFilePath = p.Design.SourceFilePath,
                WidthMm = p.Design.WidthMm,
                HeightMm = p.Design.HeightMm,
                Quantity = p.Design.Quantity,
                ContourOffsetMm = p.Design.ContourOffsetMm,
                ShapeMode = p.Design.ShapeMode,
                CornerRadiusMm = p.Design.CornerRadiusMm,
                DetectedShape = p.Design.DetectedShape,
                DetectedCornerRadiusMm = p.Design.DetectedCornerRadiusMm,
                OpaquePixelMask = p.Design.OpaquePixelMask,
                OpaquePixelMaskWidth = p.Design.OpaquePixelMaskWidth,
                OpaquePixelMaskHeight = p.Design.OpaquePixelMaskHeight,
                HasAlphaTransparency = p.Design.HasAlphaTransparency,
                CutContoursMm = p.Design.CutContoursMm
                    .Select(c => c.Clone())
                    .ToList()
            })
            .ToList();

        var rotationMode = SelectedRotationMode switch
        {
            "0° (Cố định)" => NestingRotationMode.Fixed0,
            "0° / 90° / 180° / 270°" => NestingRotationMode.FourWay0_90_180_270,
            _ => NestingRotationMode.Orthogonal0Or90
        };

        var options = new NestingOptions
        {
            Mode = ResolveCurrentNestingMode(),
            RotationMode = rotationMode,
            SpacingMm = Math.Max(0.0, NestingSpacingMm),
            GridCutExtendMm = Math.Max(0.0, GridCutExtendMm),
            EnableSLineCut = EnableSLineCut,
            SLineExtendMm = Math.Max(0.0, SLineExtendMm),
            FillSingleSheet = FillSingleSheetMode,
            AvoidRegistrationMarks = AvoidRegistrationMarks,
            MarkAvoidanceClearanceMm = Math.Max(0.0, MarkAvoidanceClearanceMm),
            AutoClipNeighborIntrusion = AutoClipNeighborIntrusion,
            EnableSpeedOptimization = EnableNestingSpeedOptimization,
            Paper = BuildCurrentPaperSheet(),
            RegistrationMarks = BuildCurrentMarkSpec()
        };

        targetTab.CancelPendingNesting();
        var cts = new CancellationTokenSource();
        targetTab.NestingCts = cts;
        int generation = targetTab.NestingGeneration;

        targetTab.PaperWidthMm = options.Paper.WidthMm;
        targetTab.PaperHeightMm = options.Paper.HeightMm;
        targetTab.NestingSummaryText = "Đang tính toán xếp khổ tối ưu...";
        NestingSummaryText = targetTab.NestingSummaryText;

        _ = RunAutoNestingBackgroundAsync(targetTab, designsSnapshot, options, refitCanvas, generation, cts.Token);
    }

    private async Task RunAutoNestingBackgroundAsync(
        WorkspaceDocumentTab targetTab,
        List<StickerDesign> designsSnapshot,
        NestingOptions options,
        bool refitCanvas,
        int generation,
        CancellationToken cancellationToken)
    {
        _activeNestingCount++;
        IsNestingRunning = true;
        UpdateCpuStatusDisplay();

        NestingResult result;
        try
        {
            result = await Task.Run(
                () => AutoNestingEngine.Nest(designsSnapshot, options, cancellationToken),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!targetTab.IsDisposed && generation == targetTab.NestingGeneration)
            {
                targetTab.NestingSummaryText = $"Lỗi xếp khổ: {ex.Message}";
                if (ReferenceEquals(ActiveTab, targetTab))
                    NestingSummaryText = targetTab.NestingSummaryText;
            }
            return;
        }
        finally
        {
            _activeNestingCount = Math.Max(0, _activeNestingCount - 1);
            IsNestingRunning = _activeNestingCount > 0;
            UpdateCpuStatusDisplay();
        }

        if (targetTab.IsDisposed || generation != targetTab.NestingGeneration || cancellationToken.IsCancellationRequested)
            return;

        _lastNestingElapsedMs = result.ElapsedMilliseconds;
        _lastPrepElapsedMs = result.PrepElapsedMs;
        _lastLayoutElapsedMs = result.LayoutElapsedMs;
        _lastClippingElapsedMs = result.ClippingElapsedMs;
        _lastUsedSpeedOptimization = result.UsedSpeedOptimization;
        _lastNestingWorkers = result.WorkerThreadsUsed;
        UpdateCpuStatusDisplay();

        // Always commit results strictly to targetTab — NEVER corrupt a different active tab!
        targetTab.NestedSheets = result.Sheets;
        targetTab.NestingSummaryText = result.Summary;
        targetTab.ContourIntrusionWarningText = result.HasContourIntrusion && !string.IsNullOrWhiteSpace(result.IntrusionWarning)
            ? result.IntrusionWarning
            : string.Empty;
        targetTab.AutoClipNoticeText = !string.IsNullOrWhiteSpace(result.AutoClipNotice)
            ? result.AutoClipNotice
            : string.Empty;
        if (targetTab.NestedSheets.Count > 0)
            targetTab.CurrentSheetIndex = Math.Clamp(targetTab.CurrentSheetIndex, 0, targetTab.NestedSheets.Count - 1);
        else
            targetTab.CurrentSheetIndex = 0;
        targetTab.UpdateHeaderMetadata();

        if (!ReferenceEquals(ActiveTab, targetTab))
            return;

        NestingSummaryText = result.Summary;
        ContourIntrusionWarningText = targetTab.ContourIntrusionWarningText;
        AutoClipNoticeText = targetTab.AutoClipNoticeText;
        LastTrafficSummary = result.Summary;

        if (_nestedSheets.Count > 0)
            ApplyActiveSheetToCanvas();
        else
            RebuildEmptyWorkspaceSheet();

        if (refitCanvas)
            CanvasFitRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyActiveSheetToCanvas()
    {
        if (_nestedSheets.Count == 0)
        {
            ActiveSheet = null;
            HasNestedSheets = false;
            NestingTabHeader = "Xếp khổ (0)";
            return;
        }

        var sheet = _nestedSheets[_currentSheetIndex];
        ActiveSheet = sheet;
        ActiveCutJob = sheet.ToCutJob($"Sheet_{sheet.SheetIndex}");
        HasNestedSheets = true;
        CanGoPreviousSheet = _currentSheetIndex > 0;
        CanGoNextSheet = _currentSheetIndex < _nestedSheets.Count - 1;
        SheetPaginationLabel = $"Tờ {sheet.SheetIndex} / {_nestedSheets.Count}  ({sheet.Placements.Count} tem · phủ {sheet.UtilizationPercent:0.#}%)";
        NestingTabHeader = $"Xếp khổ ({_nestedSheets.Sum(s => s.Placements.Count)})";
        CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void PreviousSheet()
    {
        if (_currentSheetIndex <= 0) return;
        _currentSheetIndex--;
        ApplyActiveSheetToCanvas();
    }

    [RelayCommand]
    private void NextSheet()
    {
        if (_currentSheetIndex >= _nestedSheets.Count - 1) return;
        _currentSheetIndex++;
        ApplyActiveSheetToCanvas();
    }

    // ==================== EXPORT 1:1 PRINT PDF ====================

    [RelayCommand]
    private async Task ExportPrintPdfAsync()
    {
        if (IsBusy)
            return;

        var allSheets = _nestedSheets.Count > 0
            ? _nestedSheets
            : new List<NestedSheet>
            {
                new()
                {
                    SheetIndex = 1,
                    Paper = ActiveCutJob.Paper.Clone(),
                    RegistrationMarks = ActiveCutJob.RegistrationMarks.Clone(),
                    Placements = new List<NestedPlacement>()
                }
            };

        int currentIdx = Math.Clamp(_currentSheetIndex, 0, allSheets.Count - 1);
        var savedOptions = _pdfSettingsRepository.Load();
        var exportVm = new ExportPdfViewModel(savedOptions, allSheets.Count, currentIdx + 1);
        var exportDialog = new ExportPdfDialog(exportVm)
        {
            Owner = Application.Current?.MainWindow
        };

        if (exportDialog.ShowDialog() != true)
            return;

        var options = exportVm.BuildOptions();
        try
        {
            _pdfSettingsRepository.Save(options);
        }
        catch
        {
            // Non-fatal: continue exporting even if settings folder is read-only
        }

        var sheetsToExport = options.PageRange == PdfPageRange.CurrentSheetOnly
            ? new List<NestedSheet> { allSheets[currentIdx] }
            : allSheets;

        var saveDialog = new SaveFileDialog
        {
            Title = "Lưu file PDF in chuẩn tỷ lệ 1:1",
            Filter = "PDF Print File (*.pdf)|*.pdf",
            FileName = BuildDefaultPdfExportFileName()
        };

        if (saveDialog.ShowDialog() != true)
            return;

        string targetPath = saveDialog.FileName;
        var artworkSnapshot = new Dictionary<Guid, ArtworkRenderAsset>(_artworkLookup);

        IsBusy = true;
        LastTrafficSummary = $"Đang xuất PDF ({exportVm.SummaryText})...";

        try
        {
            bool usedRasterFallback = false;
            try
            {
                await Task.Run(() => PrintPdfExporter.ExportToFile(targetPath, sheetsToExport, artworkSnapshot, options));
            }
            catch (VectorPdfImpositionException vex)
            {
                var confirm = MessageBox.Show(
                    $"Không thể ghép vector gốc cho file PDF này.\n\n" +
                    $"Chi tiết: {vex.Message}\n\n" +
                    $"Bạn có muốn xuất dự phòng sang ảnh raster {options.Dpi} DPI không?\n" +
                    $"(Chọn 'No' để hủy xuất và kiểm tra lại file PDF nguồn.)",
                    "Cảnh báo ghép vector PDF",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (confirm != MessageBoxResult.Yes)
                {
                    LastTrafficSummary = "Đã hủy xuất PDF do lỗi ghép vector gốc.";
                    return;
                }

                var fallbackOptions = options.Clone();
                fallbackOptions.AllowRasterFallbackOnVectorError = true;
                LastTrafficSummary = $"Đang xuất PDF dự phòng (Raster {fallbackOptions.Dpi} DPI)...";
                await Task.Run(() => PrintPdfExporter.ExportToFile(targetPath, sheetsToExport, artworkSnapshot, fallbackOptions));
                usedRasterFallback = true;
            }

            var fileInfo = new FileInfo(targetPath);
            string sizeLabel = fileInfo.Exists
                ? (fileInfo.Length >= 1024 * 1024 ? $"{fileInfo.Length / (1024.0 * 1024.0):F2} MB" : $"{fileInfo.Length / 1024.0:F0} KB")
                : string.Empty;

            bool didAutoLock = false;
            if (_securitySettings.AutoLockAfterPdfExport && !ActiveTab.IsLocked && _designPackages.Count > 0)
            {
                LockActiveTabCore(markDirty: true);
                didAutoLock = true;
            }

            string fallbackSuffix = usedRasterFallback ? $" · Raster dự phòng {options.Dpi} DPI" : string.Empty;
            string lockSuffix = didAutoLock ? " · Đã tự động khóa bố cục" : string.Empty;
            LastTrafficSummary = $"Đã xuất PDF ({exportVm.SummaryText}{fallbackSuffix} · {sheetsToExport.Count} trang · {sizeLabel}): {Path.GetFileName(targetPath)}{lockSuffix}";
            TryAutoSaveProjectToLibrary("Xuất PDF");
            MessageBox.Show(
                $"Đã xuất thành công file PDF chuẩn 1:1!\n\n" +
                $"• Cấu hình: {exportVm.SummaryText}{(usedRasterFallback ? $" (Raster dự phòng {options.Dpi} DPI)" : string.Empty)}\n" +
                $"• Số trang: {sheetsToExport.Count} trang ({sizeLabel})\n" +
                $"• File: {targetPath}" +
                (didAutoLock ? "\n• Trạng thái: Đã tự động khóa bố cục chống bấm nhầm." : string.Empty) +
                "\n\nLưu ý khi in: chọn 'Actual Size / 100%' để kích thước khớp tuyệt đối với máy cắt.",
                "Xuất PDF in 1:1",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LastTrafficSummary = $"Lỗi xuất PDF: {ex.Message}";
            MessageBox.Show($"Lỗi xuất PDF: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ==================== MACHINE PROFILES & DUAL MARK IMPORT ====================

    [RelayCommand]
    private void ImportMissingMarkProtocol()
    {
        if (SelectedProfile == null)
            return;

        var markType = ActiveMarkType;
        string markLabel = markType == RegistrationMarkType.CornerL ? "Bon góc chữ L" : "Bon tròn Ø5mm";

        var dialog = new OpenFileDialog
        {
            Title = $"Chọn file .PLT mẫu được xuất với {markLabel} cho máy '{SelectedProfile.ProfileName}'",
            Filter = "Plotter / Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var analyzed = PltProfileAnalyzer.AnalyzeFile(dialog.FileName, SelectedProfile.ProfileName);
            SelectedProfile.SetProtocolForMarkType(markType, analyzed.SuggestedProfile.Protocol);
            _profileRepository.Save(SelectedProfile);

            OnPropertyChanged(nameof(IsActiveMarkProtocolMissing));
            OnPropertyChanged(nameof(MissingMarkProtocolMessage));
            LastTrafficSummary = $"Đã nạp thành công cấu hình {markLabel} cho máy '{SelectedProfile.ProfileName}'!";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể đọc file .PLT {markLabel}: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        ThemeManager.ApplyTheme(IsDarkTheme, persist: true);
        ThemeButtonLabel = IsDarkTheme ? "☀ Sáng" : "🌙 Tối";
        CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        AvailableComPorts.Clear();
        foreach (var p in SerialCutterTransport.GetAvailablePorts())
            AvailableComPorts.Add(p);
        if (AvailableComPorts.Count == 0)
            AvailableComPorts.Add("COM3");

        AvailablePrinters.Clear();
        foreach (var p in WindowsRawPrinterTransport.GetInstalledPrinters())
            AvailablePrinters.Add(p);
    }

    [RelayCommand]
    private void ImportProfileFromPlt()
    {
        var vm = new ImportProfileFromPltViewModel(_profileRepository, IpAddress, Port);
        var window = new ImportProfileFromPltWindow(vm)
        {
            Owner = Application.Current?.MainWindow
        };

        if (window.ShowDialog() == true && vm.SavedProfile != null)
        {
            LoadProfiles(vm.SavedProfile.ProfileName);

            if (vm.LoadPltPreviewToCanvas && vm.AnalyzedPreviewJob != null && _designPackages.Count == 0)
            {
                ActiveSheet = null;
                ActiveCutJob = vm.AnalyzedPreviewJob;
                ActiveOvercutMm = vm.SavedProfile.OvercutMm;
                CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
                CanvasFitRequested?.Invoke(this, EventArgs.Empty);
            }

            LastTrafficSummary = $"Đã thêm máy '{vm.SavedProfile.ProfileName}' ({vm.SavedProfile.Connection.IpAddress}:{vm.SavedProfile.Connection.Port}).";
        }
    }

    [RelayCommand]
    private void SaveConnectionToActiveProfile()
    {
        if (SelectedProfile == null)
        {
            MessageBox.Show("Chưa chọn máy cắt nào.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SelectedProfile.Connection = BuildCurrentConnectionProfile();
        _profileRepository.Save(SelectedProfile);

        string endpoint = SelectedProfile.Connection.Type.ToUpperInvariant() switch
        {
            "COM" => $"{SelectedProfile.Connection.ComPort}@{SelectedProfile.Connection.BaudRate}",
            "RAW_PRINTER" => SelectedProfile.Connection.WindowsPrinterName,
            _ => $"{SelectedProfile.Connection.IpAddress}:{SelectedProfile.Connection.Port}"
        };

        LastTrafficSummary = $"Đã lưu kết nối ({endpoint}) vào '{SelectedProfile.ProfileName}'.";
    }

    [RelayCommand]
    private void OpenProfileManager()
    {
        string? currentActive = SelectedProfile?.ProfileName;
        var vm = new ProfileManagerViewModel(_profileRepository, currentActive);
        var window = new ProfileManagerWindow(vm)
        {
            Owner = Application.Current?.MainWindow
        };

        window.ShowDialog();
        if (!string.IsNullOrWhiteSpace(vm.AppliedProfileName))
        {
            LoadProfiles(vm.AppliedProfileName);
            LastTrafficSummary = $"Đã chọn máy cắt: '{SelectedProfile?.ProfileName}'.";
        }
        else if (vm.HasChangesSaved)
        {
            var latestProfiles = _profileRepository.LoadAll();
            string? keepTarget = !string.IsNullOrWhiteSpace(currentActive) &&
                                 latestProfiles.Any(p => string.Equals(p.ProfileName, currentActive, StringComparison.OrdinalIgnoreCase))
                ? currentActive
                : vm.LastSavedProfileName;
            LoadProfiles(keepTarget);
            LastTrafficSummary = $"Đã cập nhật danh sách máy ({Profiles.Count} máy).";
        }
    }

    [RelayCommand]
    private void OpenCutterTools()
    {
        var window = new CutterToolsWindow(this)
        {
            Owner = Application.Current?.MainWindow
        };
        window.ShowDialog();
    }

    // ==================== CUTTER EXECUTION ====================

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (IsBusy) return;
        IsBusy = true;

        try
        {
            var conn = BuildCurrentConnectionProfile();
            var transport = CutterTransportFactory.Create(conn.Type);
            ConnectionStatusText = $"Đang kiểm tra {conn.Type}...";

            var result = await transport.TestConnectionAsync(conn);
            IsConnectionOk = result.Success;
            ConnectionStatusText = result.Success ? $"Kết nối OK ({conn.Type})" : $"Lỗi kết nối ({conn.Type})";
            LastTrafficSummary = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CutActiveSheet()
        => OpenCutDispatchCenter();

    [RelayCommand]
    private void OpenCutOrderPreview()
        => OpenCutDispatchCenter();

    private void OpenCutDispatchCenter()
    {
        if (IsBusy)
            return;

        var job = ActiveSheet != null ? ActiveSheet.ToCutJob() : ActiveCutJob;
        if (job.CutPaths.Count == 0)
        {
            MessageBox.Show("Tờ hiện tại chưa có đường cắt nào. Hãy nhập file thiết kế trước khi mở Trung tâm Gửi lệnh cắt.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cutOrderOptions = _cutOrderSettingsRepository.Load();
        cutOrderOptions.FeedRotationCwDegrees = 0; // Always reset transient per-cut feed rotation to 0° for safety

        var designLookup = _designPackages.ToDictionary(kv => kv.Key, kv => kv.Value.Design);

        var previewVm = new CutOrderPreviewViewModel(
            job,
            _profileRepository,
            cutOrderOptions,
            ActiveSheet,
            ArtworkAssets,
            onSaveOptions: savedOpts =>
            {
                try { _cutOrderSettingsRepository.Save(savedOpts); }
                catch { /* Non-fatal if settings directory is temporarily read-only */ }
            },
            onBeforeFirstDispatch: () => TryAutoSaveProjectToLibrary("Gửi cắt"),
            designLookup: designLookup,
            sLineExtendMm: SLineExtendMm,
            spacingHintMm: NestingSpacingMm,
            avoidRegistrationMarks: AvoidRegistrationMarks,
            markAvoidanceClearanceMm: MarkAvoidanceClearanceMm);

        var previewWindow = new CutOrderPreviewWindow(previewVm)
        {
            Owner = Application.Current?.MainWindow
        };

        previewWindow.ShowDialog();

        // Sync profile list in case user added/cloned/deleted machines inside the Dispatch Center
        LoadProfiles(SelectedProfile?.ProfileName);

        if (!string.IsNullOrWhiteSpace(previewVm.LastDispatchSummary))
        {
            LastTrafficSummary = previewVm.LastDispatchSummary;
            if (previewVm.HasCompletedAtLeastOneBatch)
            {
                ConnectionStatusText = previewVm.FailedMachineCount == 0
                    ? "Gửi cắt: Thành công"
                    : $"Gửi cắt: {previewVm.FailedMachineCount} máy lỗi";
            }
        }
    }

    [RelayCommand]
    private void GenerateSquare50x50Preview()
    {
        if (!EnsureProfileAndMarkProtocolReady())
            return;

        GenerateSquarePreviewCore();
        CanvasFitRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task GenerateAndCutSquare50x50Async()
    {
        if (IsBusy || !EnsureProfileAndMarkProtocolReady())
            return;

        var payload = GenerateSquarePreviewCore();
        CanvasFitRequested?.Invoke(this, EventArgs.Empty);
        await SendBytesToCutterAsync(payload.RawBytes);
    }

    private bool EnsureProfileAndMarkProtocolReady()
    {
        if (SelectedProfile == null)
        {
            MessageBox.Show("Chưa chọn máy cắt. Vui lòng bấm '+ Thêm Profile từ .PLT' để thêm máy cắt trước.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (!SelectedProfile.HasProtocolForMarkType(ActiveMarkType))
        {
            string markLabel = ActiveMarkType == RegistrationMarkType.CornerL ? "Bon chữ L" : "Bon tròn Ø5mm";
            var ask = MessageBox.Show(
                $"Máy '{SelectedProfile.ProfileName}' chưa có cấu hình cho {markLabel}.\n\nAnh có muốn chọn ngay 1 file .PLT mẫu được xuất với {markLabel} để nạp cấu hình không?",
                "Thiếu cấu hình kiểu Bon cắt",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (ask == MessageBoxResult.Yes)
                ImportMissingMarkProtocol();

            return SelectedProfile.HasProtocolForMarkType(ActiveMarkType);
        }

        return true;
    }

    private GeneratedCutPayload GenerateSquarePreviewCore()
    {
        var profile = SelectedProfile!;
        var paper = BuildCurrentPaperSheet();
        var marks = BuildCurrentMarkSpec();

        var job = TestPatternFactory.CreateSquare50x50Job(paper, marks, originXMm: 50.0, originYMm: 50.0, sizeMm: 50.0);
        ActiveSheet = null;
        ActiveOvercutMm = profile.OvercutMm;
        ActiveCutJob = job;

        var payload = _profileGenerator.Generate(job, profile);
        _lastGeneratedPayload = payload;
        CanvasRefreshRequested?.Invoke(this, EventArgs.Empty);
        LastTrafficSummary = $"Đã tạo mẫu test 50×50mm cho máy '{profile.ProfileName}'.";
        return payload;
    }

    [RelayCommand]
    private void SaveGeneratedPlt()
    {
        if (!EnsureProfileAndMarkProtocolReady())
            return;

        var job = ActiveSheet != null ? ActiveSheet.ToCutJob() : ActiveCutJob;
        var cutOrderOptions = _cutOrderSettingsRepository.Load();
        GeneratedCutPayload payload = job.CutPaths.Count > 0
            ? _profileGenerator.Generate(job, SelectedProfile!, cutOrderOptions)
            : (_lastGeneratedPayload ?? GenerateSquarePreviewCore());

        var dialog = new SaveFileDialog
        {
            Title = "Lưu lệnh cắt tờ hiện tại ra file .PLT",
            Filter = "PLT Plotter File (*.plt)|*.plt|All Files (*.*)|*.*",
            FileName = $"Cut_{ProfileRepository.SanitizeFileName(SelectedProfile!.ProfileName)}_{DateTime.Now:HHmmss}.plt"
        };

        if (dialog.ShowDialog() == true)
        {
            File.WriteAllBytes(dialog.FileName, payload.RawBytes);
            LastTrafficSummary = $"Đã lưu {Path.GetFileName(dialog.FileName)} ({payload.RawBytes.Length} bytes).";
        }
    }

    [RelayCommand]
    private async Task SendExistingPltFileAsync()
    {
        if (IsBusy) return;

        var dialog = new OpenFileDialog
        {
            Title = "Chọn file .PLT có sẵn để gửi tới máy cắt",
            Filter = "Plotter / Raw Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        byte[] rawBytes;
        try
        {
            rawBytes = await File.ReadAllBytesAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            LastTrafficSummary = $"Không thể đọc file: {ex.Message}";
            return;
        }

        if (rawBytes.Length == 0)
        {
            LastTrafficSummary = "File đã chọn trống (0 bytes).";
            return;
        }

        await SendBytesToCutterAsync(rawBytes);
    }

    private async Task SendBytesToCutterAsync(byte[] payload)
    {
        IsBusy = true;
        try
        {
            var conn = BuildCurrentConnectionProfile();
            var transport = CutterTransportFactory.Create(conn.Type);
            ConnectionStatusText = $"Đang gửi lệnh ({conn.Type})...";

            var result = await transport.SendRawAsync(conn, payload, responseWaitMs: 1200);
            IsConnectionOk = result.Success;
            ConnectionStatusText = result.Success ? $"Gửi OK ({conn.Type})" : $"Gửi lỗi ({conn.Type})";
            LastTrafficSummary = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
