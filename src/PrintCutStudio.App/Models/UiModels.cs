using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PrintCutStudio.App.Models;

/// <summary>
/// Represents an imported design item in the Left Column (Danh sách tem &amp; Lớp).
/// </summary>
public partial class StickerLayerItem : ObservableObject
{
    public Guid DesignId { get; init; }

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _sourceType = "PNG";
    [ObservableProperty] private BitmapSource? _thumbnail;
    [ObservableProperty] private bool _lockAspectRatio = true;
    [ObservableProperty] private double _naturalAspectRatio = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeSummary))]
    private int _quantity = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeSummary))]
    private double _widthMm = 50.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeSummary))]
    private double _heightMm = 50.0;

    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private string _layerBadge = "PNG";

    public string SizeSummary => $"{WidthMm:0.#} × {HeightMm:0.#} mm  |  SL: {Quantity}";

    public StickerLayerItem Clone() => new()
    {
        DesignId = DesignId,
        Name = Name,
        SourceType = SourceType,
        Thumbnail = Thumbnail,
        LockAspectRatio = LockAspectRatio,
        NaturalAspectRatio = NaturalAspectRatio,
        Quantity = Quantity,
        WidthMm = WidthMm,
        HeightMm = HeightMm,
        IsVisible = IsVisible,
        LayerBadge = LayerBadge
    };
}
