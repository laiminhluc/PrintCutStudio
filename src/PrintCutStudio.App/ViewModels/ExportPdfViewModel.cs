using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Export;

namespace PrintCutStudio.App.ViewModels;

public sealed record ChoiceItem<T>(T Value, string Label);

public partial class ExportPdfViewModel : ObservableObject
{
    public IReadOnlyList<ChoiceItem<PdfStandard>> StandardOptions { get; } = new[]
    {
        new ChoiceItem<PdfStandard>(PdfStandard.PdfX4, "PDF/X-4 — Chuẩn nhà in hiện đại (giữ trong suốt, vector & ICC)"),
        new ChoiceItem<PdfStandard>(PdfStandard.Pdf14, "PDF 1.4 — Chuẩn phổ thông (tương thích mọi máy in & trình xem)"),
        new ChoiceItem<PdfStandard>(PdfStandard.PdfX1a, "PDF/X-1a:2001 — Chuẩn RIP/Offset đời cũ (CMYK thuần, phẳng nền)")
    };

    public IReadOnlyList<ChoiceItem<PdfColorSpace>> ColorSpaceOptions { get; } = new[]
    {
        new ChoiceItem<PdfColorSpace>(PdfColorSpace.KeepOriginal, "Giữ nguyên theo file gốc (PDF/JPG CMYK giữ CMYK, PNG giữ RGB)"),
        new ChoiceItem<PdfColorSpace>(PdfColorSpace.CmykIcc, "CMYK chuẩn in ấn (chuyển bằng ICC Profile)"),
        new ChoiceItem<PdfColorSpace>(PdfColorSpace.Srgb, "sRGB (nhẹ, phù hợp máy in phun văn phòng)")
    };

    public IReadOnlyList<ChoiceItem<int>> DpiOptions { get; } = new[]
    {
        new ChoiceItem<int>(300, "300 DPI (Chuẩn in tem nhanh)"),
        new ChoiceItem<int>(600, "600 DPI (Siêu nét cho chữ nhỏ 3–5 pt)")
    };

    public IReadOnlyList<ChoiceItem<PdfImageCompression>> CompressionOptions { get; } = new[]
    {
        new ChoiceItem<PdfImageCompression>(PdfImageCompression.LosslessFlate, "Không suy hao (Lossless — sắc nét tối đa)"),
        new ChoiceItem<PdfImageCompression>(PdfImageCompression.JpegHigh95, "JPEG chất lượng cao 95% (file nhẹ, RIP nhanh)")
    };

    public int TotalSheets { get; }
    public int CurrentSheetNumber { get; }

    public string AllSheetsLabel => $"Tất cả ({TotalSheets} tờ)";
    public string CurrentSheetLabel => $"Tờ đang xem ({CurrentSheetNumber} / {TotalSheets})";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StandardValue))]
    [NotifyPropertyChangedFor(nameof(IsPdfX1aSelected))]
    [NotifyPropertyChangedFor(nameof(IsColorSpaceSelectable))]
    [NotifyPropertyChangedFor(nameof(ShowIccSelector))]
    [NotifyPropertyChangedFor(nameof(IsCompressionSelectable))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private ChoiceItem<PdfStandard> _selectedStandard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ColorSpaceValue))]
    [NotifyPropertyChangedFor(nameof(ShowIccSelector))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private ChoiceItem<PdfColorSpace> _selectedColorSpace;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DpiValue))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private ChoiceItem<int> _selectedDpi;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private bool _keepOriginalImageResolution;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompressionValue))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private ChoiceItem<PdfImageCompression> _selectedCompression;

    [ObservableProperty] private bool _exportAllSheets = true;
    [ObservableProperty] private bool _exportCurrentSheetOnly;
    [ObservableProperty] private bool _includeRegistrationMarks = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CutLineModeValue))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private bool _includeCutLines;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CutLineModeValue))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private bool _useRedProofCutLine = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CutLineModeValue))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private bool _useSpotCutContour;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IccProfileDisplayLabel))]
    private string? _customCmykIccProfilePath;

    public bool IsPdfX1aSelected => SelectedStandard.Value == PdfStandard.PdfX1a;
    public bool IsColorSpaceSelectable => SelectedStandard.Value != PdfStandard.PdfX1a;
    public bool IsCompressionSelectable => SelectedStandard.Value != PdfStandard.PdfX1a;

    public PdfStandard StandardValue
    {
        get => SelectedStandard.Value;
        set
        {
            var match = StandardOptions.FirstOrDefault(o => o.Value == value);
            if (match != null) SelectedStandard = match;
        }
    }

    public PdfColorSpace ColorSpaceValue
    {
        get => SelectedColorSpace.Value;
        set
        {
            var match = ColorSpaceOptions.FirstOrDefault(o => o.Value == value);
            if (match != null) SelectedColorSpace = match;
        }
    }

    public int DpiValue
    {
        get => SelectedDpi.Value;
        set
        {
            var match = DpiOptions.FirstOrDefault(o => o.Value == value);
            if (match != null) SelectedDpi = match;
        }
    }

    public PdfImageCompression CompressionValue
    {
        get => SelectedCompression.Value;
        set
        {
            var match = CompressionOptions.FirstOrDefault(o => o.Value == value);
            if (match != null) SelectedCompression = match;
        }
    }

    public PdfCutLineMode CutLineModeValue
    {
        get => !IncludeCutLines
            ? PdfCutLineMode.None
            : (UseSpotCutContour ? PdfCutLineMode.SpotCutContour : PdfCutLineMode.RedProof);
        set
        {
            IncludeCutLines = value != PdfCutLineMode.None;
            UseSpotCutContour = value == PdfCutLineMode.SpotCutContour;
            UseRedProofCutLine = value != PdfCutLineMode.SpotCutContour;
        }
    }

    public bool ShowIccSelector =>
        SelectedStandard.Value != PdfStandard.Pdf14 ||
        SelectedColorSpace.Value == PdfColorSpace.CmykIcc;

    public string IccProfileDisplayLabel =>
        !string.IsNullOrWhiteSpace(CustomCmykIccProfilePath) && File.Exists(CustomCmykIccProfilePath)
            ? Path.GetFileName(CustomCmykIccProfilePath)
            : IccColorConverter.GetDisplayProfileName(null);

    public string SummaryText
    {
        get
        {
            string std = SelectedStandard.Value switch
            {
                PdfStandard.PdfX4 => "PDF/X-4",
                PdfStandard.PdfX1a => "PDF/X-1a:2001",
                _ => "PDF 1.4"
            };
            var effCs = SelectedStandard.Value == PdfStandard.PdfX1a ? PdfColorSpace.CmykIcc : SelectedColorSpace.Value;
            string cs = effCs switch
            {
                PdfColorSpace.CmykIcc => "CMYK (ICC)",
                PdfColorSpace.Srgb => "sRGB",
                _ => "Giữ hệ màu gốc"
            };
            string cut = !IncludeCutLines
                ? "Không đường bế"
                : (UseSpotCutContour ? "Spot CutContour" : "Đường đỏ kiểm thử");
            return $"{std} · {cs} · {SelectedDpi.Value} DPI · {cut}";
        }
    }

    public ExportPdfViewModel(PdfExportOptions initialOptions, int totalSheets, int currentSheetNumber)
    {
        TotalSheets = Math.Max(1, totalSheets);
        CurrentSheetNumber = Math.Clamp(currentSheetNumber, 1, TotalSheets);

        _selectedStandard = StandardOptions.FirstOrDefault(o => o.Value == initialOptions.Standard) ?? StandardOptions[0];
        _selectedColorSpace = ColorSpaceOptions.FirstOrDefault(o => o.Value == initialOptions.ColorSpace) ?? ColorSpaceOptions[0];
        _selectedDpi = DpiOptions.FirstOrDefault(o => o.Value == initialOptions.Dpi) ?? DpiOptions[0];
        _keepOriginalImageResolution = initialOptions.KeepOriginalImageResolution;
        _selectedCompression = CompressionOptions.FirstOrDefault(o => o.Value == initialOptions.ImageCompression) ?? CompressionOptions[0];

        _exportAllSheets = initialOptions.PageRange != PdfPageRange.CurrentSheetOnly || TotalSheets == 1;
        _exportCurrentSheetOnly = !_exportAllSheets;
        _includeRegistrationMarks = initialOptions.IncludeRegistrationMarks;
        _includeCutLines = initialOptions.CutLineMode != PdfCutLineMode.None;
        _useSpotCutContour = initialOptions.CutLineMode == PdfCutLineMode.SpotCutContour;
        _useRedProofCutLine = !_useSpotCutContour;
        _customCmykIccProfilePath = initialOptions.CustomCmykIccProfilePath;

        if (_selectedStandard.Value == PdfStandard.PdfX1a)
            _selectedColorSpace = ColorSpaceOptions.First(o => o.Value == PdfColorSpace.CmykIcc);
    }

    partial void OnSelectedStandardChanged(ChoiceItem<PdfStandard> value)
    {
        if (value.Value == PdfStandard.PdfX1a)
        {
            SelectedColorSpace = ColorSpaceOptions.First(o => o.Value == PdfColorSpace.CmykIcc);
        }
    }

    [RelayCommand]
    private void BrowseCustomIcc()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn file cấu hình màu CMYK (.icc / .icm) của máy in",
            Filter = "ICC Color Profile (*.icc;*.icm)|*.icc;*.icm|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
            CustomCmykIccProfilePath = dlg.FileName;
    }

    [RelayCommand]
    private void ResetDefaultIcc()
    {
        CustomCmykIccProfilePath = null;
    }

    public PdfExportOptions BuildOptions() => new()
    {
        Standard = SelectedStandard.Value,
        ColorSpace = SelectedStandard.Value == PdfStandard.PdfX1a ? PdfColorSpace.CmykIcc : SelectedColorSpace.Value,
        Dpi = SelectedDpi.Value,
        KeepOriginalImageResolution = KeepOriginalImageResolution,
        ImageCompression = SelectedCompression.Value,
        PageRange = ExportCurrentSheetOnly ? PdfPageRange.CurrentSheetOnly : PdfPageRange.AllSheets,
        IncludeRegistrationMarks = IncludeRegistrationMarks,
        CutLineMode = !IncludeCutLines
            ? PdfCutLineMode.None
            : (UseSpotCutContour ? PdfCutLineMode.SpotCutContour : PdfCutLineMode.RedProof),
        CustomCmykIccProfilePath = CustomCmykIccProfilePath
    };
}
