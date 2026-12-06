using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;

namespace PrintCutStudio.App.ViewModels;

public partial class PaperPresetManagerViewModel : ObservableObject
{
    private readonly PaperPresetRepository _repository;

    public ObservableCollection<PaperPreset> Presets { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSelected))]
    [NotifyPropertyChangedFor(nameof(CanDeleteSelected))]
    [NotifyPropertyChangedFor(nameof(CanSetDefaultSelected))]
    [NotifyPropertyChangedFor(nameof(CanSelectAndApply))]
    private PaperPreset? _selectedPreset;

    [ObservableProperty] private string _presetName = string.Empty;
    [ObservableProperty] private double _widthMm = 329.0;
    [ObservableProperty] private double _heightMm = 483.0;
    [ObservableProperty] private double _printMarginTopMm = 5.0;
    [ObservableProperty] private double _printMarginBottomMm = 5.0;
    [ObservableProperty] private double _printMarginLeftMm = 5.0;
    [ObservableProperty] private double _printMarginRightMm = 5.0;
    [ObservableProperty] private double _marginTopMm = 10.0;
    [ObservableProperty] private double _marginBottomMm = 10.0;
    [ObservableProperty] private double _marginLeftMm = 10.0;
    [ObservableProperty] private double _marginRightMm = 10.0;
    [ObservableProperty] private string _statusMessage = "Chọn khổ rồi bấm 'Chọn khổ này' (hoặc double-click) để dùng ngay, hoặc 'Đặt làm mặc định' khi mở phần mềm.";

    public bool CanEditSelected => SelectedPreset != null && !SelectedPreset.IsBuiltIn;
    public bool CanDeleteSelected => SelectedPreset != null && !SelectedPreset.IsBuiltIn;
    public bool CanSetDefaultSelected => SelectedPreset != null && !SelectedPreset.IsDefault;
    public bool CanSelectAndApply => SelectedPreset != null;

    public bool HasChanges { get; private set; }
    public string? LastSavedPresetId { get; private set; }
    public string? AppliedPresetId { get; private set; }

    public event EventHandler? CloseRequested;

    public PaperPresetManagerViewModel(PaperPresetRepository repository, string? initialSelectedId = null)
    {
        _repository = repository;
        Reload(initialSelectedId ?? _repository.GetDefaultPresetId());
    }

    private void Reload(string? selectId = null)
    {
        Presets.Clear();
        foreach (var p in _repository.LoadAll())
            Presets.Add(p);

        SelectedPreset = Presets.FirstOrDefault(p => string.Equals(p.Id, selectId, StringComparison.OrdinalIgnoreCase))
                         ?? Presets.FirstOrDefault(p => p.IsDefault)
                         ?? Presets.FirstOrDefault();

        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanSetDefaultSelected));
        OnPropertyChanged(nameof(CanSelectAndApply));
    }

    partial void OnSelectedPresetChanged(PaperPreset? value)
    {
        if (value == null) return;
        PresetName = value.Name;
        WidthMm = value.WidthMm;
        HeightMm = value.HeightMm;
        PrintMarginTopMm = value.PrintMarginTopMm;
        PrintMarginBottomMm = value.PrintMarginBottomMm;
        PrintMarginLeftMm = value.PrintMarginLeftMm;
        PrintMarginRightMm = value.PrintMarginRightMm;
        MarginTopMm = value.MarginTopMm;
        MarginBottomMm = value.MarginBottomMm;
        MarginLeftMm = value.MarginLeftMm;
        MarginRightMm = value.MarginRightMm;

        string defaultTag = value.IsDefault ? " · Đang là khổ mặc định khi mở app" : string.Empty;
        StatusMessage = value.IsBuiltIn
            ? $"Khổ chuẩn '{value.Name}' ({value.WidthMm:0.#}×{value.HeightMm:0.#} mm){defaultTag}."
            : $"Khổ Custom '{value.Name}' ({value.WidthMm:0.#}×{value.HeightMm:0.#} mm){defaultTag}.";
    }

    [RelayCommand]
    private void SetDefaultSelected()
    {
        if (SelectedPreset == null)
            return;

        // If editing a custom preset, save any edits first so the default preset reflects latest values
        string targetId = SelectedPreset.Id;
        if (!SelectedPreset.IsBuiltIn && !TrySaveCurrentCustom(out targetId, showValidationAlert: true))
            return;

        if (_repository.SetDefaultPreset(targetId))
        {
            HasChanges = true;
            LastSavedPresetId = targetId;
            Reload(targetId);
            StatusMessage = $"Đã đặt '{SelectedPreset?.Name}' làm khổ mặc định — mỗi lần mở phần mềm sẽ tự nạp khổ này lên Canvas.";
        }
    }

    [RelayCommand]
    private void SelectAndApply()
    {
        if (SelectedPreset == null)
            return;

        string targetId = SelectedPreset.Id;
        if (!SelectedPreset.IsBuiltIn && HasUnsavedCustomEdits())
        {
            if (!TrySaveCurrentCustom(out targetId, showValidationAlert: true))
                return;
        }

        AppliedPresetId = targetId;
        HasChanges = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CreateNewCustom()
    {
        var fresh = new PaperPreset
        {
            Name = $"Custom_{Presets.Count + 1}",
            WidthMm = 329.0,
            HeightMm = 483.0,
            PrintMarginTopMm = 5.0,
            PrintMarginBottomMm = 5.0,
            PrintMarginLeftMm = 5.0,
            PrintMarginRightMm = 5.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0,
            IsBuiltIn = false
        };

        var saved = _repository.SaveCustomPreset(fresh);
        HasChanges = true;
        LastSavedPresetId = saved.Id;
        Reload(saved.Id);
        StatusMessage = $"Đã tạo khổ mới '{saved.Name}'. Hãy đặt tên, kích thước & lề rồi bấm Lưu hoặc Chọn khổ này.";
    }

    [RelayCommand]
    private void SaveSelected()
    {
        if (SelectedPreset == null || SelectedPreset.IsBuiltIn)
            return;

        if (TrySaveCurrentCustom(out string savedId, showValidationAlert: true))
        {
            Reload(savedId);
            StatusMessage = $"Đã lưu khổ '{SelectedPreset?.Name}' ({SelectedPreset?.WidthMm:0.#}×{SelectedPreset?.HeightMm:0.#} mm).";
        }
    }

    [RelayCommand]
    private void DeleteSelected()
    {
        if (SelectedPreset == null || SelectedPreset.IsBuiltIn)
            return;

        string name = SelectedPreset.Name;
        bool wasDefault = SelectedPreset.IsDefault;
        if (MessageBox.Show($"Xóa khổ giấy '{name}'?", "Xác nhận xóa", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _repository.DeleteCustomPreset(SelectedPreset.Id);
        HasChanges = true;
        Reload();
        StatusMessage = wasDefault
            ? $"Đã xóa khổ '{name}'. Khổ mặc định đã tự động chuyển về A4."
            : $"Đã xóa khổ '{name}'.";
    }

    private bool HasUnsavedCustomEdits()
    {
        if (SelectedPreset == null || SelectedPreset.IsBuiltIn)
            return false;

        return !string.Equals(SelectedPreset.Name, PresetName.Trim(), StringComparison.Ordinal) ||
               Math.Abs(SelectedPreset.WidthMm - WidthMm) > 0.01 ||
               Math.Abs(SelectedPreset.HeightMm - HeightMm) > 0.01 ||
               Math.Abs(SelectedPreset.PrintMarginTopMm - PrintMarginTopMm) > 0.01 ||
               Math.Abs(SelectedPreset.PrintMarginBottomMm - PrintMarginBottomMm) > 0.01 ||
               Math.Abs(SelectedPreset.PrintMarginLeftMm - PrintMarginLeftMm) > 0.01 ||
               Math.Abs(SelectedPreset.PrintMarginRightMm - PrintMarginRightMm) > 0.01 ||
               Math.Abs(SelectedPreset.MarginTopMm - MarginTopMm) > 0.01 ||
               Math.Abs(SelectedPreset.MarginBottomMm - MarginBottomMm) > 0.01 ||
               Math.Abs(SelectedPreset.MarginLeftMm - MarginLeftMm) > 0.01 ||
               Math.Abs(SelectedPreset.MarginRightMm - MarginRightMm) > 0.01;
    }

    private bool TrySaveCurrentCustom(out string savedId, bool showValidationAlert)
    {
        savedId = SelectedPreset?.Id ?? string.Empty;
        if (SelectedPreset == null || SelectedPreset.IsBuiltIn)
            return false;

        try
        {
            if (string.IsNullOrWhiteSpace(PresetName))
            {
                if (showValidationAlert)
                    MessageBox.Show("Tên khổ giấy không được để trống.", "PrintCutStudio", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var updated = new PaperPreset
            {
                Id = SelectedPreset.Id,
                Name = PresetName.Trim(),
                WidthMm = WidthMm,
                HeightMm = HeightMm,
                PrintMarginTopMm = Math.Max(0, PrintMarginTopMm),
                PrintMarginBottomMm = Math.Max(0, PrintMarginBottomMm),
                PrintMarginLeftMm = Math.Max(0, PrintMarginLeftMm),
                PrintMarginRightMm = Math.Max(0, PrintMarginRightMm),
                MarginTopMm = Math.Max(0, MarginTopMm),
                MarginBottomMm = Math.Max(0, MarginBottomMm),
                MarginLeftMm = Math.Max(0, MarginLeftMm),
                MarginRightMm = Math.Max(0, MarginRightMm),
                IsBuiltIn = false
            };

            var saved = _repository.SaveCustomPreset(updated);
            HasChanges = true;
            LastSavedPresetId = saved.Id;
            savedId = saved.Id;
            return true;
        }
        catch (Exception ex)
        {
            if (showValidationAlert)
                MessageBox.Show($"Không thể lưu khổ giấy: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }
}
