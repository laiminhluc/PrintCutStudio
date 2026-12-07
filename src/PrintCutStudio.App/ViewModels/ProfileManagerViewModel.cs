using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using PrintCutStudio.Drivers.Transport;

namespace PrintCutStudio.App.ViewModels;

public partial class ProfileManagerViewModel : ObservableObject
{
    private readonly ProfileRepository _repository;
    private string? _originalProfileName;
    private MachineProfile? _workingProfile;

    public ObservableCollection<MachineProfile> Profiles { get; } = new();
    public ObservableCollection<string> AvailableComPorts { get; } = new();
    public ObservableCollection<string> AvailablePrinters { get; } = new();
    public ObservableCollection<string> ExistingGroupOptions { get; } = new();

    public sealed record PortraitFeedModeOption(string Value, string Label);

    public IReadOnlyList<string> ConnectionTypeOptions { get; } = new[] { "TCP", "COM", "RAW_PRINTER" };
    public IReadOnlyList<int> BaudRateOptions { get; } = new[] { 9600, 19200, 38400, 57600, 115200 };
    public IReadOnlyList<PortraitFeedModeOption> PortraitFeedModeOptions { get; } = new[]
    {
        new PortraitFeedModeOption("None", "Không xoay (Giữ nguyên khổ dọc)"),
        new PortraitFeedModeOption("Rotate90CW", "Tự xoay 270° (90° CW) — Mép DƯỚI vào máy trước (Chuẩn khay trên)"),
        new PortraitFeedModeOption("Rotate90CCW", "Tự xoay 90° CCW — Mép TRÊN vào máy trước")
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedProfile))]
    [NotifyPropertyChangedFor(nameof(CanSetDefaultSelected))]
    private MachineProfile? _selectedProfile;

    [ObservableProperty] private string _profileName = string.Empty;
    [ObservableProperty] private string _groupName = string.Empty;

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
    [ObservableProperty] private string _portraitFeedMode = "None";
    [ObservableProperty] private double _maxCarriageWidthMm = 0.0;
    [ObservableProperty] private double _maxFeedLengthMm = 0.0;

    [ObservableProperty] private string _circleMarkStatusText = "Chưa có cấu hình";
    [ObservableProperty] private string _cornerLMarkStatusText = "Chưa có cấu hình";
    [ObservableProperty] private string _connectionTestStatus = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _isTestingConnection;

    public bool HasSelectedProfile => SelectedProfile != null;
    public bool CanSetDefaultSelected => SelectedProfile != null && !SelectedProfile.IsDefault;
    public bool HasBundledDefaults => _repository.HasBundledDefaults;
    public bool IsTcpSelected => string.Equals(ConnectionType, "TCP", StringComparison.OrdinalIgnoreCase);
    public bool IsComSelected => string.Equals(ConnectionType, "COM", StringComparison.OrdinalIgnoreCase);
    public bool IsRawPrinterSelected => string.Equals(ConnectionType, "RAW_PRINTER", StringComparison.OrdinalIgnoreCase);

    public bool HasChangesSaved { get; private set; }
    public string? LastSavedProfileName { get; private set; }

    /// <summary>
    /// Set ONLY when user explicitly chooses 'Chọn máy này' (or double-clicks a machine) to switch the active cutter now.
    /// Setting a startup default alone leaves this null so the current session's active cutter stays unchanged.
    /// </summary>
    public string? AppliedProfileName { get; private set; }

    public event EventHandler? RequestCloseApplied;

    public ProfileManagerViewModel(ProfileRepository repository, string? initialProfileName = null)
    {
        _repository = repository;
        RefreshDevices();
        ReloadProfiles(initialProfileName);
    }

    public void RefreshDevices()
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

    private void ReloadProfiles(string? selectName = null)
    {
        Profiles.Clear();
        ExistingGroupOptions.Clear();
        var loaded = _repository.LoadAll();
        foreach (var p in loaded)
            Profiles.Add(p);

        foreach (var grp in loaded
                     .Select(p => p.GroupName?.Trim())
                     .Where(g => !string.IsNullOrWhiteSpace(g))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g))
        {
            ExistingGroupOptions.Add(grp!);
        }

        SelectedProfile = Profiles.FirstOrDefault(p =>
                              string.Equals(p.ProfileName, selectName, StringComparison.OrdinalIgnoreCase))
                          ?? Profiles.FirstOrDefault();

        if (SelectedProfile == null)
        {
            _originalProfileName = null;
            _workingProfile = null;
            ProfileName = string.Empty;
            ConnectionTestStatus = string.Empty;
            CircleMarkStatusText = "Chưa chọn máy cắt";
            CornerLMarkStatusText = "Chưa chọn máy cắt";
            StatusMessage = "Chưa có Profile nào trong thư mục Profiles.";
        }
    }

    partial void OnSelectedProfileChanged(MachineProfile? value)
    {
        ConnectionTestStatus = string.Empty;
        if (value == null)
            return;

        _originalProfileName = value.ProfileName;
        _workingProfile = value.Clone();

        ProfileName = value.ProfileName;
        GroupName = value.GroupName ?? string.Empty;
        ConnectionType = value.Connection.Type;
        IpAddress = value.Connection.IpAddress;
        Port = value.Connection.Port;
        ComPort = value.Connection.ComPort;
        BaudRate = value.Connection.BaudRate;
        WindowsPrinterName = value.Connection.WindowsPrinterName;
        PortraitFeedMode = string.IsNullOrWhiteSpace(value.PortraitFeedMode) ? "None" : value.PortraitFeedMode;
        MaxCarriageWidthMm = Math.Max(0.0, value.MaxCarriageWidthMm);
        MaxFeedLengthMm = Math.Max(0.0, value.MaxFeedLengthMm);

        RefreshMarkStatusTexts();
        OnPropertyChanged(nameof(CanSetDefaultSelected));
        StatusMessage = value.IsDefault
            ? $"Đang xem máy: {value.ProfileName} (Mặc định khi mở app)"
            : $"Đang xem máy: {value.ProfileName}";
    }

    private bool HasUnsavedEdits()
    {
        if (SelectedProfile == null)
            return false;

        var conn = BuildConnection();
        return !string.Equals(SelectedProfile.ProfileName, ProfileName?.Trim(), StringComparison.Ordinal) ||
               !string.Equals(SelectedProfile.GroupName ?? string.Empty, GroupName?.Trim() ?? string.Empty, StringComparison.Ordinal) ||
               !string.Equals(SelectedProfile.Connection.Type, conn.Type, StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(SelectedProfile.Connection.IpAddress, conn.IpAddress, StringComparison.Ordinal) ||
               SelectedProfile.Connection.Port != conn.Port ||
               !string.Equals(SelectedProfile.Connection.ComPort, conn.ComPort, StringComparison.Ordinal) ||
               SelectedProfile.Connection.BaudRate != conn.BaudRate ||
               !string.Equals(SelectedProfile.Connection.WindowsPrinterName, conn.WindowsPrinterName, StringComparison.Ordinal) ||
               !string.Equals(SelectedProfile.PortraitFeedMode ?? "None", PortraitFeedMode ?? "None", StringComparison.OrdinalIgnoreCase) ||
               Math.Abs(SelectedProfile.MaxCarriageWidthMm - Math.Max(0.0, MaxCarriageWidthMm)) > 0.01 ||
               Math.Abs(SelectedProfile.MaxFeedLengthMm - Math.Max(0.0, MaxFeedLengthMm)) > 0.01;
    }

    [RelayCommand]
    private void SetDefaultSelected()
    {
        if (SelectedProfile == null)
            return;

        string targetName = SelectedProfile.ProfileName;
        if (_repository.SetDefaultProfile(targetName))
        {
            HasChangesSaved = true;
            ReloadProfiles(targetName);
            OnPropertyChanged(nameof(CanSetDefaultSelected));
            StatusMessage = $"Đã đặt '{targetName}' làm máy cắt mặc định khi mở phần mềm.";
        }
    }

    [RelayCommand]
    private void CloneSelectedProfile()
    {
        if (SelectedProfile == null)
            return;

        if (HasUnsavedEdits())
            SaveProfile();

        if (SelectedProfile == null)
            return;

        try
        {
            var cloned = SelectedProfile.CreateIncrementedClone(Profiles.ToList());
            _repository.Save(cloned);
            HasChangesSaved = true;
            LastSavedProfileName = cloned.ProfileName;
            ReloadProfiles(cloned.ProfileName);
            StatusMessage = $"Đã nhân bản sang '{cloned.ProfileName}' ({cloned.EndpointDisplayText}). Có thể đổi IP/Tên rồi bấm Lưu.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể nhân bản máy cắt: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void SelectAndApply()
    {
        if (SelectedProfile == null)
            return;

        if (HasUnsavedEdits())
            SaveProfile();

        if (SelectedProfile == null)
            return;

        AppliedProfileName = SelectedProfile.ProfileName;
        RequestCloseApplied?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshMarkStatusTexts()
    {
        if (_workingProfile == null)
            return;

        CircleMarkStatusText = _workingProfile.HasProtocolForMarkType(RegistrationMarkType.Circle)
            ? $"Đã cấu hình sẵn (Bon tròn Ø{_workingProfile.RegistrationMarks.DiameterMm:0.#}mm)"
            : "Chưa có — cần nạp file .PLT bon tròn";

        CornerLMarkStatusText = _workingProfile.HasProtocolForMarkType(RegistrationMarkType.CornerL)
            ? "Đã cấu hình sẵn (Bon góc chữ L)"
            : "Chưa có — cần nạp file .PLT bon chữ L để bật tùy chọn này";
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
    private void ImportFromPlt()
    {
        var vm = new ImportProfileFromPltViewModel(_repository, IpAddress, Port);
        var window = new Views.ImportProfileFromPltWindow(vm)
        {
            Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow
        };

        if (window.ShowDialog() == true && vm.SavedProfile != null)
        {
            HasChangesSaved = true;
            LastSavedProfileName = vm.SavedProfile.ProfileName;
            ReloadProfiles(vm.SavedProfile.ProfileName);
            StatusMessage = $"Đã thêm máy '{vm.SavedProfile.ProfileName}' từ file .PLT.";
        }
    }

    [RelayCommand]
    private void ImportCircleMarkPlt() => ImportProtocolForMarkType(RegistrationMarkType.Circle, "Bon tròn Ø5mm");

    [RelayCommand]
    private void ImportCornerLMarkPlt() => ImportProtocolForMarkType(RegistrationMarkType.CornerL, "Bon góc chữ L");

    private void ImportProtocolForMarkType(RegistrationMarkType markType, string markLabel)
    {
        if (_workingProfile == null)
            return;

        var dialog = new OpenFileDialog
        {
            Title = $"Chọn file .PLT mẫu được xuất với {markLabel} cho máy '{ProfileName}'",
            Filter = "Plotter / Cut Files (*.plt;*.prn;*.hpgl;*.bin;*.txt)|*.plt;*.prn;*.hpgl;*.bin;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var analyzed = PltProfileAnalyzer.AnalyzeFile(dialog.FileName, ProfileName);
            _workingProfile.SetProtocolForMarkType(markType, analyzed.SuggestedProfile.Protocol);
            _workingProfile.UnitsPerMm = analyzed.SuggestedProfile.UnitsPerMm;

            // Auto-save immediately so switching marks in Tab 2 works right away
            _workingProfile.ProfileName = ProfileName.Trim();
            _workingProfile.GroupName = (GroupName ?? string.Empty).Trim();
            _workingProfile.Connection = BuildConnection();
            _workingProfile.PortraitFeedMode = string.IsNullOrWhiteSpace(PortraitFeedMode) ? "None" : PortraitFeedMode;
            _workingProfile.MaxCarriageWidthMm = Math.Max(0.0, MaxCarriageWidthMm);
            _workingProfile.MaxFeedLengthMm = Math.Max(0.0, MaxFeedLengthMm);
            _repository.Save(_workingProfile);

            HasChangesSaved = true;
            LastSavedProfileName = _workingProfile.ProfileName;
            ReloadProfiles(_workingProfile.ProfileName);
            StatusMessage = $"Đã nạp & lưu thành công cấu hình {markLabel} cho máy '{_workingProfile.ProfileName}'.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể đọc file .PLT {markLabel}: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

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
    private void SaveProfile()
    {
        if (_workingProfile == null)
            return;

        if (string.IsNullOrWhiteSpace(ProfileName))
        {
            MessageBox.Show("Tên máy cắt không được để trống.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var draft = _workingProfile.Clone();
            draft.ProfileName = ProfileName.Trim();
            draft.GroupName = (GroupName ?? string.Empty).Trim();
            draft.Connection = BuildConnection();
            draft.PortraitFeedMode = string.IsNullOrWhiteSpace(PortraitFeedMode) ? "None" : PortraitFeedMode;
            draft.MaxCarriageWidthMm = Math.Max(0.0, MaxCarriageWidthMm);
            draft.MaxFeedLengthMm = Math.Max(0.0, MaxFeedLengthMm);

            if (!string.IsNullOrWhiteSpace(_originalProfileName) &&
                !string.Equals(_originalProfileName, draft.ProfileName, StringComparison.OrdinalIgnoreCase))
            {
                _repository.Delete(_originalProfileName);
            }

            _repository.Save(draft);
            HasChangesSaved = true;
            LastSavedProfileName = draft.ProfileName;
            ReloadProfiles(draft.ProfileName);
            StatusMessage = $"Đã lưu thay đổi cho máy '{draft.ProfileName}'.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể lưu Profile: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void DeleteProfile()
    {
        if (SelectedProfile == null)
            return;

        string name = SelectedProfile.ProfileName;
        var confirm = MessageBox.Show(
            $"Xóa máy cắt '{name}'?",
            "Xác nhận xóa",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        _repository.Delete(name);
        HasChangesSaved = true;
        ReloadProfiles();
        StatusMessage = $"Đã xóa máy '{name}'.";
    }

    [RelayCommand]
    private void RestoreDefaultProfiles()
    {
        if (!_repository.HasBundledDefaults)
        {
            StatusMessage = "Không tìm thấy thư mục máy mẫu đi kèm bộ cài.";
            return;
        }

        try
        {
            var (restored, existing) = _repository.RestoreDefaultProfiles(overwriteExisting: false);
            if (restored > 0)
            {
                HasChangesSaved = true;
                ReloadProfiles(SelectedProfile?.ProfileName);
                StatusMessage = $"Đã khôi phục {restored} máy mẫu (giữ nguyên các máy đang có).";
                return;
            }

            if (existing > 0)
            {
                var confirm = MessageBox.Show(
                    "Tất cả máy cắt mẫu đã có sẵn trong danh sách.\nBạn có muốn ghi đè chúng về cấu hình gốc mặc định không? (IP sẽ đặt lại về 192.168.1.100)",
                    "Khôi phục máy cắt mẫu",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (confirm != MessageBoxResult.Yes)
                    return;

                var (overwritten, _) = _repository.RestoreDefaultProfiles(overwriteExisting: true);
                HasChangesSaved = true;
                ReloadProfiles(SelectedProfile?.ProfileName);
                StatusMessage = $"Đã đặt lại {overwritten} máy mẫu về cấu hình gốc mặc định.";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể khôi phục máy mẫu: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void OpenProfilesFolder()
    {
        _repository.EnsureDirectory();
        Process.Start(new ProcessStartInfo
        {
            FileName = _repository.ProfilesDirectory,
            UseShellExecute = true
        });
    }
}
