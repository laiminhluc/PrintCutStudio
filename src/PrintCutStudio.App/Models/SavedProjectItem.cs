using System.Windows.Media.Imaging;

namespace PrintCutStudio.App.Models;

/// <summary>
/// Sidebar list item representing a saved .pcs project with a single representative sticker thumbnail.
/// </summary>
public sealed class SavedProjectItem
{
    public string ProjectId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public DateTime SavedLocalTime { get; init; }
    public string PaperSummary { get; init; } = string.Empty;
    public int TotalPlacedCount { get; init; }
    public int SheetCount { get; init; }
    public string NestModeLabel { get; init; } = string.Empty;
    public BitmapSource? Thumbnail { get; init; }

    public string DetailLine => $"{PaperSummary} · {TotalPlacedCount} tem ({SheetCount} tờ)";
    public string TimestampLine => $"{SavedLocalTime:dd/MM HH:mm} · {NestModeLabel}";
}
