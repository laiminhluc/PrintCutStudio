using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using PrintCutStudio.Drivers.Transport;

namespace PrintCutStudio.App.ViewModels;

public partial class ImportProfileFromPltViewModel : ObservableObject
{
    private readonly ProfileRepository _repository;
    private MachineProfile? _extractedProfile;

    public ObservableCollection<string> AvailableComPorts { get; } = new();
    public ObservableCollection<string> AvailablePrinters { get; } = new();
    public ObservableCollection<string> ExistingGroupOptions { get; } = new();
    public IReadOnlyList<string> ConnectionTypeOptions { get; } = new[] { "TCP", "COM", "RAW_PRINTER" };
    public IReadOnlyList<int> BaudRateOptions { get; } = new[] { 9600, 19200, 38400, 57600, 115200 };

    // Step 1: Tier 1 Single .PLT
    [ObservableProperty] private string _sourcePltPath = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _hasAnalyzed;

    [ObservableProperty] private string _analysisSummary = "Chọn 1 file .PLT mẫu từ máy cắt để phần mềm tự động nhận diện cấu hình.";

    // Tier 2: Two-File Calibration (shown automatically when an unfamiliar machine is detected)
    [ObservableProperty] private bool _showTwoFileCalibration;
    [ObservableProperty] private string _twoFileGuidanceText =
        "File .PLT này khác cấu trúc các máy quen thuộc (B13 Plus / K8 Pro). " +
        "Vui lòng xuất từ phần mềm hãng 2 file mẫu trên cùng khổ giấy A4: (1) Hình vuông 50×50mm và (2) Hình vuông 100×100mm để phần mềm tự đối chiếu & học cấu hình.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunTwoFileCalibration))]
    private string _square50PltPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunTwoFileCalibration))]
    private string _square100PltPath = string.Empty;

    // Step 2: Machine Name, Group, Max Cutting Dimensions & Connection (IP saved with Profile)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _profileName = string.Empty;

    [ObservableProperty] private string _groupName = string.Empty;
    [ObservableProperty] private double _maxCarriageWidthMm = 0.0;
    [ObservableProperty] private double _maxFeedLengthMm = 0.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTcpSelected))]
    [NotifyPropertyChangedFor(nameof(IsComSelected))]
    [NotifyPropertyChangedFor(nameof(IsRawPrinterSelected))]
    private string _connectionType = "TCP";

    [ObservableProperty] private string _ipAddress = "192.168.1.100";
    [ObservableProperty] private int _port = 9100;
    [ObservableProperty] private string _comPort = "COM3";
    [ObservableProperty] private int _baudRate = 9600;
    [ObservableProperty] private string _windowsPrinterName = string.Empty;
    [ObservableProperty] private string _connectionTestStatus = string.Empty;
    [ObservableProperty] private bool _isTestingConnection;
    [ObservableProperty] private bool _loadPltPreviewToCanvas = true;

    public bool IsTcpSelected => string.Equals(ConnectionType, "TCP", StringComparison.OrdinalIgnoreCase);
    public bool IsComSelected => string.Equals(ConnectionType, "COM", StringComparison.OrdinalIgnoreCase);
    public bool IsRawPrinterSelected => string.Equals(ConnectionType, "RAW_PRINTER", StringComparison.OrdinalIgnoreCase);
    public bool CanRunTwoFileCalibration => !string.IsNullOrWhiteSpace(Square50PltPath) && !string.IsNullOrWhiteSpace(Square100PltPath);
    public bool CanSave => HasAnalyzed && _extractedProfile != null && !string.IsNullOrWhiteSpace(ProfileName);

    public MachineProfile? SavedProfile { get; private set; }
    public CutJob? AnalyzedPreviewJob { get; private set; }
    public event EventHandler? RequestCloseSuccess;

    public ImportProfileFromPltViewModel(ProfileRepository repository, string? defaultIp = null, int? defaultPort = null)
    {
        _repository = repository;
        if (!string.IsNullOrWhiteSpace(defaultIp))
            IpAddress = defaultIp;
        if (defaultPort is >= 1 and <= 65535)
            Port = defaultPort.Value;

        foreach (var p in SerialCutterTransport.GetAvailablePorts())
            AvailableComPorts.Add(p);
        if (AvailableComPorts.Count == 0)
            AvailableComPorts.Add("COM3");

        foreach (var p in WindowsRawPrinterTransport.GetInstalledPrinters())
            AvailablePrinters.Add(p);

        foreach (var grp in _repository.LoadAll()
                     .Select(p => p.GroupName?.Trim())
                     .Where(g => !string.IsNullOrWhiteSpace(g))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g))
        {
            ExistingGroupOptions.Add(grp!);
        }
    }

    [RelayCommand]
    private void BrowsePltFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Chọn file .PLT mẫu của máy cắt",
            Filter = "Plotter / Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            AnalyzeFilePath(dialog.FileName);
        }
    }

    public void AnalyzeFilePath(string filePath)
    {
        try
        {
            SourcePltPath = filePath;
            var result = PltProfileAnalyzer.AnalyzeFile(filePath);
            _extractedProfile = result.SuggestedProfile;
            AnalyzedPreviewJob = result.PreviewCutJob;

            ProfileName = _extractedProfile.ProfileName;
            if (MaxCarriageWidthMm <= 0 && _extractedProfile.MaxCarriageWidthMm > 0)
                MaxCarriageWidthMm = _extractedProfile.MaxCarriageWidthMm;
            if (MaxFeedLengthMm <= 0 && _extractedProfile.MaxFeedLengthMm > 0)
                MaxFeedLengthMm = _extractedProfile.MaxFeedLengthMm;

            HasAnalyzed = true;

            if (result.SuggestTwoFileCalibration)
            {
                ShowTwoFileCalibration = true;
                TwoFileGuidanceText =
                    "Phần mềm đã đọc được đường cắt từ file máy lạ này, nhưng chưa xác định chắc chắn tỷ lệ mm vì Header không ghi khổ giấy. " +
                    "Anh có thể lưu dùng thử ngay, HOẶC nạp thêm 2 file mẫu chuẩn (50×50mm và 100×100mm) bên dưới để tự hiệu chuẩn chính xác 100%.";
                AnalysisSummary =
                    $"Tạm nhận diện ({result.DetectedProtocolFamily}) — {result.CutPathCount} đường cắt. Khuyến nghị đối chiếu 2 file mẫu bên dưới để khóa đúng tỷ lệ mm.";
            }
            else
            {
                ShowTwoFileCalibration = false;
                AnalysisSummary =
                    $"Đã nhận diện cấu hình máy thành công — Khổ mẫu: {result.DetectedPaperLabel} ({result.CutPathCount} đường cắt).";
            }
        }
        catch (UnrecognizedPltException)
        {
            _extractedProfile = null;
            AnalyzedPreviewJob = null;
            HasAnalyzed = false;
            ShowTwoFileCalibration = true;
            if (string.IsNullOrWhiteSpace(ProfileName))
                ProfileName = ProfileRepository.SanitizeFileName(System.IO.Path.GetFileNameWithoutExtension(filePath));

            TwoFileGuidanceText =
                "File .PLT này thuộc dòng máy lạ (khác cấu trúc B13 Plus / K8 Pro) nên chưa thể tự nhận từ 1 file đơn lẻ. " +
                "Vui lòng xuất từ phần mềm hãng 2 file mẫu trên cùng khổ A4: (1) Hình vuông 50×50mm và (2) Hình vuông 100×100mm rồi nạp bên dưới.";
            AnalysisSummary = "Phát hiện cấu trúc máy lạ — cần 2 file mẫu (50×50mm & 100×100mm) ở khung bên dưới để tự học.";
        }
        catch (Exception ex)
        {
            _extractedProfile = null;
            AnalyzedPreviewJob = null;
            HasAnalyzed = false;
            ShowTwoFileCalibration = true;
            AnalysisSummary = $"Không thể đọc file .PLT này: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleTwoFileMode()
    {
        ShowTwoFileCalibration = !ShowTwoFileCalibration;
    }

    [RelayCommand]
    private void BrowseSquare50File()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Chọn file mẫu 1: Hình vuông 50×50 mm",
            Filter = "Plotter / Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
            Square50PltPath = dialog.FileName;
    }

    [RelayCommand]
    private void BrowseSquare100File()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Chọn file mẫu 2: Hình vuông 100×100 mm",
            Filter = "Plotter / Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
            Square100PltPath = dialog.FileName;
    }

    [RelayCommand]
    private void RunTwoFileCalibration()
    {
        if (!CanRunTwoFileCalibration)
            return;

        try
        {
            string preferredName = string.IsNullOrWhiteSpace(ProfileName)
                ? ProfileRepository.SanitizeFileName(System.IO.Path.GetFileNameWithoutExtension(Square50PltPath))
                : ProfileName.Trim();

            var result = TwoFilePltCalibrator.CalibrateFiles(Square50PltPath, Square100PltPath, preferredName);
            _extractedProfile = result.SuggestedProfile;
            AnalyzedPreviewJob = result.PreviewCutJob;
            ProfileName = _extractedProfile.ProfileName;
            HasAnalyzed = true;

            AnalysisSummary =
                $"Học máy mới thành công từ 2 file mẫu! Khổ: {result.DetectedPaperLabel} · Tỷ lệ chuẩn: {_extractedProfile.UnitsPerMm:0.###} u/mm.";
        }
        catch (Exception ex)
        {
            HasAnalyzed = false;
            _extractedProfile = null;
            AnalysisSummary = $"Đối chiếu 2 file chưa thành công: {ex.Message}";
        }
    }

    private ConnectionProfile BuildConnection() => new()
    {
        Type = string.IsNullOrWhiteSpace(ConnectionType) ? "TCP" : ConnectionType,
        IpAddress = IpAddress?.Trim() ?? "192.168.1.100",
        Port = Port is >= 1 and <= 65535 ? Port : 9100,
        ComPort = ComPort?.Trim() ?? "COM3",
        BaudRate = BaudRate > 0 ? BaudRate : 9600,
        WindowsPrinterName = WindowsPrinterName?.Trim() ?? string.Empty
    };

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (IsTestingConnection) return;
        IsTestingConnection = true;
        ConnectionTestStatus = "Đang kiểm tra kết nối...";

        try
        {
            var conn = BuildConnection();
            var transport = CutterTransportFactory.Create(conn.Type);
            var res = await transport.TestConnectionAsync(conn);
            ConnectionTestStatus = res.Message;
        }
        finally
        {
            IsTestingConnection = false;
        }
    }

    [RelayCommand]
    private void SaveAndUseProfile()
    {
        if (!CanSave || _extractedProfile == null)
        {
            MessageBox.Show("Vui lòng hoàn tất nhận diện file .PLT mẫu và nhập Tên máy cắt.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var profile = _extractedProfile.Clone();
            profile.ProfileName = ProfileName.Trim();
            profile.GroupName = (GroupName ?? string.Empty).Trim();
            profile.MaxCarriageWidthMm = Math.Max(0.0, MaxCarriageWidthMm);
            profile.MaxFeedLengthMm = Math.Max(0.0, MaxFeedLengthMm);
            profile.Connection = BuildConnection();

            _repository.Save(profile);
            SavedProfile = profile;
            RequestCloseSuccess?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu Profile máy cắt: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
