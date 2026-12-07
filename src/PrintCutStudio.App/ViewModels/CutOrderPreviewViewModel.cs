using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;

namespace PrintCutStudio.App.ViewModels;

public partial class CutOrderPreviewViewModel : ObservableObject
{
    public sealed record ModeOption(CutOrderMode Mode, string Label);
    public sealed record CornerOption(CutStartCorner Corner, string Label);
    public sealed record PassOption(int Passes, string Label);
    public sealed record SpeedOption(double Multiplier, string Label);

    private readonly CutJob _sourceJob;
    private readonly MachineProfile _profile;
    private readonly ProfileCommandGenerator _generator = new();

    public NestedSheet? SourceSheet { get; }
    public IReadOnlyDictionary<Guid, ArtworkRenderAsset>? ArtworkAssets { get; }
    public PaperSheet SourcePaper => _sourceJob.Paper;
    public RegistrationMarkSpec SourceMarks => _sourceJob.RegistrationMarks;

    public IReadOnlyList<ModeOption> ModeOptions { get; } = new[]
    {
        new ModeOption(CutOrderMode.ReduceFeed, "Giảm kéo giấy (Reduce Feed — Khuyên dùng)"),
        new ModeOption(CutOrderMode.StripMode, "Cắt theo dải băng (Strip Mode)"),
        new ModeOption(CutOrderMode.ReduceTravel, "Giảm đường chạy không tải (Reduce Travel)"),
        new ModeOption(CutOrderMode.None, "Không tối ưu (None — Hàng 1 chiều từ đầu tờ)")
    };

    public IReadOnlyList<CornerOption> CornerOptions { get; } = new[]
    {
        new CornerOption(CutStartCorner.LeadingHome, "Dưới - Phải · Đầu tờ / Home (X=0, Y=0)"),
        new CornerOption(CutStartCorner.LeadingFar, "Dưới - Trái · Đầu tờ (X=0, Y=max)"),
        new CornerOption(CutStartCorner.TrailingHome, "Trên - Phải · Cuối tờ (X=max, Y=0)"),
        new CornerOption(CutStartCorner.TrailingFar, "Trên - Trái · Cuối tờ (X=max, Y=max)")
    };

    public IReadOnlyList<PassOption> PassOptions { get; } = new[]
    {
        new PassOption(1, "1 lượt (Decal chuẩn)"),
        new PassOption(2, "2 lượt (Giấy dày / cán màng)"),
        new PassOption(3, "3 lượt (Bìa cứng)")
    };

    public IReadOnlyList<SpeedOption> SpeedOptions { get; } = new[]
    {
        new SpeedOption(0.5, "0.5x"),
        new SpeedOption(1.0, "1x"),
        new SpeedOption(2.0, "2x"),
        new SpeedOption(5.0, "5x"),
        new SpeedOption(10.0, "10x")
    };

    public string MachineHeaderText { get; }
    public string FeedDirectionBanner { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStripModeSelected))]
    private CutOrderMode _selectedMode;

    [ObservableProperty] private CutStartCorner _selectedStartCorner;
    [ObservableProperty] private double _stripWidthMm;
    [ObservableProperty] private bool _cutInnerHolesFirst;
    [ObservableProperty] private bool _optimizeClosedStartPoint;
    [ObservableProperty] private int _cutPasses;
    [ObservableProperty] private bool _skipPreviewDialogOnCut;

    // Transient per-cut feed rotation (0 / 90 / 180 / 270 CW) — always starts at 0° on dialog open!
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRotation0))]
    [NotifyPropertyChangedFor(nameof(IsRotation90))]
    [NotifyPropertyChangedFor(nameof(IsRotation180))]
    [NotifyPropertyChangedFor(nameof(IsRotation270))]
    [NotifyPropertyChangedFor(nameof(IsCustomRotationActive))]
    [NotifyPropertyChangedFor(nameof(RotationWarningBannerText))]
    private int _feedRotationCwDegrees;

    [ObservableProperty] private double _selectedSpeedMultiplier = 1.0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseButtonLabel))]
    private bool _isPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepProgressLabel))]
    private int _currentStep;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepProgressLabel))]
    private int _totalSteps;

    // Stats readout
    [ObservableProperty] private string _pathCountText = "0";
    [ObservableProperty] private string _cutLengthText = "0.00 m";
    [ObservableProperty] private string _penUpTravelText = "0.00 m";
    [ObservableProperty] private string _feedBacktrackText = "0.00 m";
    [ObservableProperty] private string _statusBannerText = string.Empty;

    // Right-pane Placement Guide readout & carriage-width warning
    [ObservableProperty] private string _placementEdgeInstruction = string.Empty;
    [ObservableProperty] private string _placementSizeSummary = string.Empty;
    [ObservableProperty] private bool _isExceedingCarriageWidth;
    [ObservableProperty] private string _carriageWidthWarningText = string.Empty;

    public bool IsStripModeSelected => SelectedMode == CutOrderMode.StripMode;
    public bool IsRotation0 => FeedRotationCwDegrees == 0;
    public bool IsRotation90 => FeedRotationCwDegrees == 90;
    public bool IsRotation180 => FeedRotationCwDegrees == 180;
    public bool IsRotation270 => FeedRotationCwDegrees == 270;
    public bool IsCustomRotationActive => FeedRotationCwDegrees != 0;

    public string RotationWarningBannerText => FeedRotationCwDegrees == 0
        ? string.Empty
        : $"⚠ Đang xoay lệnh cắt {FeedRotationCwDegrees}° (chỉ áp dụng lần cắt này, không đổi Canvas) — Đặt tờ in khớp hình bên phải trước khi cắt!";

    public string PlayPauseButtonLabel => IsPlaying ? "⏸ Tạm dừng" : "▶ Phát";
    public string StepProgressLabel => $"{CurrentStep} / {TotalSteps}";

    public PaperSheet MachinePaper { get; private set; }
    public CutOrderOptimizationResult OptimizationResult { get; private set; }
    public int TotalCcwSteps { get; private set; }
    /// <summary>Clockwise rotation (0 / 90 / 180 / 270) to apply to the original printed sheet artwork so it aligns 1:1 with Physical Feed View.</summary>
    public int VisualSheetCwDegrees { get; private set; }
    public double MaxCarriageWidthMm => _profile.MaxCarriageWidthMm;
    public string ProfileName => _profile.ProfileName;

    public event EventHandler? SimulationRenderRequested;
    public event EventHandler? PlaybackStateChanged;

    public CutOrderPreviewViewModel(
        CutJob sourceJob,
        MachineProfile profile,
        CutOrderOptions initialOptions,
        NestedSheet? sourceSheet = null,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset>? artworkAssets = null)
    {
        _sourceJob = sourceJob ?? throw new ArgumentNullException(nameof(sourceJob));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        SourceSheet = sourceSheet;
        ArtworkAssets = artworkAssets;

        var opts = (initialOptions ?? new CutOrderOptions()).Clone();

        string endpoint = profile.Connection.Type.ToUpperInvariant() switch
        {
            "COM" => $"COM {profile.Connection.ComPort}",
            "RAW_PRINTER" => profile.Connection.WindowsPrinterName,
            _ => $"{profile.Connection.IpAddress}:{profile.Connection.Port}"
        };
        MachineHeaderText = $"{profile.ToolbarDisplayName} · {endpoint}";

        _selectedMode = opts.Mode;
        _selectedStartCorner = opts.StartCorner;
        _stripWidthMm = Math.Clamp(opts.StripWidthMm, 20.0, 250.0);
        _cutInnerHolesFirst = opts.CutInnerHolesFirst;
        _optimizeClosedStartPoint = opts.OptimizeClosedStartPoint;
        _cutPasses = Math.Clamp(opts.CutPasses, 1, 3);
        _skipPreviewDialogOnCut = opts.SkipPreviewDialogOnCut;
        // Always start at 0° on every new preview dialog open so a previous emergency rotation never leaks into the next job!
        _feedRotationCwDegrees = 0;

        MachinePaper = sourceJob.Paper.Clone();
        OptimizationResult = new CutOrderOptimizationResult(
            new List<CutPolyline>(),
            new CutOrderMetrics(0, 0, 0, 0, 0),
            new CutOrderMetrics(0, 0, 0, 0, 0),
            new PointMm(0, 0));

        RecomputePreview(resetToFullView: true);
    }

    public CutOrderOptions BuildOptions() => new()
    {
        Mode = SelectedMode,
        StartCorner = SelectedStartCorner,
        StripWidthMm = Math.Clamp(StripWidthMm, 20.0, 250.0),
        CutInnerHolesFirst = CutInnerHolesFirst,
        OptimizeClosedStartPoint = OptimizeClosedStartPoint,
        CutPasses = Math.Clamp(CutPasses, 1, 3),
        SkipPreviewDialogOnCut = SkipPreviewDialogOnCut,
        FeedRotationCwDegrees = FeedRotationCwDegrees
    };

    [RelayCommand]
    private void SetFeedRotation(string? degreesText)
    {
        if (int.TryParse(degreesText, out int deg))
            FeedRotationCwDegrees = ((deg % 360) + 360) % 360;
    }

    partial void OnSelectedModeChanged(CutOrderMode value) => RecomputePreview(resetToFullView: true);
    partial void OnSelectedStartCornerChanged(CutStartCorner value) => RecomputePreview(resetToFullView: true);
    partial void OnCutInnerHolesFirstChanged(bool value) => RecomputePreview(resetToFullView: true);
    partial void OnOptimizeClosedStartPointChanged(bool value) => RecomputePreview(resetToFullView: true);
    partial void OnCutPassesChanged(int value) => RecomputePreview(resetToFullView: true);
    partial void OnFeedRotationCwDegreesChanged(int value) => RecomputePreview(resetToFullView: true);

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
        var opts = BuildOptions();
        var (machinePaper, result, _) = ProfileCommandGenerator.PrepareMachineSpacePreview(_sourceJob, _profile, opts);
        MachinePaper = machinePaper;
        OptimizationResult = result;

        TotalCcwSteps = ProfileCommandGenerator.ComputeTotalCcwSteps(_sourceJob.Paper, _profile.PortraitFeedMode, opts.FeedRotationCwDegrees);
        // Exact visual CW rotation of original printed artwork so Bottom edge = machine X=0 and Bottom-Right = Home (0,0)
        VisualSheetCwDegrees = ((3 - TotalCcwSteps) * 90 + 360) % 360;

        string leadingEdgeDesc = VisualSheetCwDegrees switch
        {
            90 => "Mép PHẢI của bản thiết kế đưa vào máy trước",
            180 => "Mép TRÊN của bản thiết kế đưa vào máy trước (quay ngược đầu)",
            270 => "Mép TRÁI của bản thiết kế đưa vào máy trước",
            _ => "Mép DƯỚI của bản thiết kế đưa vào máy trước (đặt xuôi chiều)"
        };

        PlacementEdgeInstruction = leadingEdgeDesc;
        PlacementSizeSummary = $"Ngang thanh dao (Y): {machinePaper.HeightMm:0.#} mm  ·  Dài kéo giấy (X): {machinePaper.WidthMm:0.#} mm";

        double limitY = _profile.MaxCarriageWidthMm;
        IsExceedingCarriageWidth = limitY > 1.0 && machinePaper.HeightMm > limitY + 0.5;
        CarriageWidthWarningText = IsExceedingCarriageWidth
            ? $"⛔ Chiều ngang ({machinePaper.HeightMm:0.#} mm) vượt quá khổ thanh dao tối đa của '{_profile.ProfileName}' ({limitY:0.#} mm)! Có thể bị kẹt đầu cắt nếu gửi lệnh này."
            : string.Empty;

        string rotTag = opts.FeedRotationCwDegrees == 0 ? "Chuẩn 0°" : $"Đã xoay {opts.FeedRotationCwDegrees}°";
        FeedDirectionBanner = $"▼ Chiều nạp giấy ({rotTag}): Ngang {machinePaper.HeightMm:0.#} mm × Dài {machinePaper.WidthMm:0.#} mm · Góc Home: Dưới-Phải (0,0)";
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
            ? "Chế độ None: cắt từng hàng 1 chiều từ góc đã chọn (không zíc-zắc, giữ nguyên điểm hạ dao) · tọa độ khớp 100% (0.00 mm)."
            : $"Sẵn sàng cắt từ góc {(opts.StartCorner is CutStartCorner.LeadingHome or CutStartCorner.LeadingFar ? "ĐẦU TỜ (X=0)" : "CUỐI TỜ")} · tọa độ khớp 100% (0.00 mm).";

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
        string rotSuffix = FeedRotationCwDegrees == 0 ? string.Empty : $"_Rot{FeedRotationCwDegrees}";
        var dialog = new SaveFileDialog
        {
            Title = "Lưu file .PLT đã sắp xếp thứ tự cắt",
            Filter = "PLT Plotter File (*.plt)|*.plt|All Files (*.*)|*.*",
            FileName = $"Cut_{ProfileRepository.SanitizeFileName(_profile.ProfileName)}_{SelectedMode}{rotSuffix}_{DateTime.Now:HHmmss}.plt"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var payload = _generator.Generate(_sourceJob, _profile, BuildOptions());
            File.WriteAllBytes(dialog.FileName, payload.RawBytes);
            StatusBannerText = $"Đã lưu file .PLT ({payload.RawBytes.Length:N0} bytes): {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu file .PLT: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
