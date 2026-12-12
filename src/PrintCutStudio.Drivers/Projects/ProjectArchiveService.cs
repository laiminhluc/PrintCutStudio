using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using SkiaSharp;

namespace PrintCutStudio.Drivers.Projects;

public sealed record SavedProjectHeader(ProjectSummary Summary, byte[]? ThumbnailPngBytes);

public sealed record LoadedProjectArchive(ProjectDocument Document, Dictionary<string, byte[]> AssetsByFileName);

/// <summary>
/// Persists and browses self-contained PrintCutStudio project archives (.pcs ZIP files).
/// Default library lives under Documents\PrintCutStudio\Projects so saved jobs survive app rebuilds/upgrades,
/// with customizable library folder stored in ProjectLibrarySettings.json.
/// </summary>
public sealed class ProjectArchiveService
{
    public const string FileExtension = ".pcs";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private sealed class LibrarySettings
    {
        public string? ProjectsDirectory { get; set; }
    }

    private readonly string _settingsFilePath;

    public ProjectArchiveService(string? settingsFilePath = null)
    {
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? AppDataPaths.ResolveUserFilePath("ProjectLibrarySettings.json")
            : settingsFilePath;
    }

    public static string GetDefaultProjectsDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PrintCutStudio", "Projects");

    public string GetProjectsDirectory()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                var cfg = JsonSerializer.Deserialize<LibrarySettings>(File.ReadAllText(_settingsFilePath), JsonOptions);
                if (!string.IsNullOrWhiteSpace(cfg?.ProjectsDirectory))
                    return cfg.ProjectsDirectory.Trim();
            }
        }
        catch
        {
            // Fall back cleanly to default folder
        }

        return GetDefaultProjectsDirectory();
    }

    public void SetProjectsDirectory(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        string clean = folderPath.Trim();
        Directory.CreateDirectory(clean);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsFilePath) ?? AppContext.BaseDirectory);
        File.WriteAllText(_settingsFilePath, JsonSerializer.Serialize(new LibrarySettings { ProjectsDirectory = clean }, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Atomically saves a self-contained .pcs archive containing summary.json, 1-sticker thumb.png,
    /// full project.json (with exact frozen sheet placements &amp; cut contours), and lossless embedded artwork copies.
    /// </summary>
    public string SaveProject(
        ProjectDocument document,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> assets,
        string? explicitFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(assets);

        string targetPath = !string.IsNullOrWhiteSpace(explicitFilePath)
            ? explicitFilePath
            : BuildLibraryFilePath(document.Name, document.ProjectId);

        string targetDir = Path.GetDirectoryName(targetPath) ?? GetProjectsDirectory();
        Directory.CreateDirectory(targetDir);

        document.SavedUtc = DateTime.UtcNow;

        // Prepare clean document clone (strip transient OpaquePixelMask bytes from JSON while keeping every vector/contour intact)
        var assetEntriesToWrite = new Dictionary<string, (byte[] Bytes, bool AlreadyCompressed)>(StringComparer.OrdinalIgnoreCase);
        var cleanStickers = new List<ProjectStickerEntry>(document.Stickers.Count);
        SKBitmap? representativeBitmap = null;

        foreach (var entry in document.Stickers)
        {
            var d = entry.Design;
            string assetFile = entry.AssetFileName;

            if (assets.TryGetValue(d.Id, out var renderAsset))
            {
                representativeBitmap ??= renderAsset.Bitmap;

                if (renderAsset.OriginalPdfBytes is { Length: > 0 })
                {
                    // Deduplicate multi-page PDF bytes by SHA-256 so importing 10 pages from 1 PDF stores the PDF only once!
                    string hash12 = Convert.ToHexString(SHA256.HashData(renderAsset.OriginalPdfBytes))[..12].ToLowerInvariant();
                    assetFile = $"assets/pdf_{hash12}.pdf";
                    assetEntriesToWrite.TryAdd(assetFile, (renderAsset.OriginalPdfBytes, true));
                }
                else if (renderAsset.OriginalJpegBytes is { Length: > 0 })
                {
                    assetFile = $"assets/{d.Id:N}.jpg";
                    assetEntriesToWrite[assetFile] = (renderAsset.OriginalJpegBytes, true);
                }
                else if (renderAsset.Bitmap != null)
                {
                    assetFile = $"assets/{d.Id:N}.png";
                    using var img = SKImage.FromBitmap(renderAsset.Bitmap);
                    using var png = img.Encode(SKEncodedImageFormat.Png, 100);
                    if (png != null)
                        assetEntriesToWrite[assetFile] = (png.ToArray(), true);
                }
            }

            var cleanDesign = new StickerDesign
            {
                Id = d.Id,
                Name = d.Name,
                SourceFilePath = d.SourceFilePath,
                FileType = d.FileType,
                WidthMm = d.WidthMm,
                HeightMm = d.HeightMm,
                NaturalAspectRatio = d.NaturalAspectRatio,
                Quantity = d.Quantity,
                ContourOffsetMm = d.ContourOffsetMm,
                ContourSmoothness = d.ContourSmoothness,
                BackgroundThreshold = d.BackgroundThreshold,
                IncludeInnerHoles = d.IncludeInnerHoles,
                KeepLargestOuterOnly = d.KeepLargestOuterOnly,
                ShapeMode = d.ShapeMode,
                CornerRadiusMm = d.CornerRadiusMm,
                DetectedShape = d.DetectedShape,
                DetectedCornerRadiusMm = d.DetectedCornerRadiusMm,
                DetectedShapeLabel = d.DetectedShapeLabel,
                CutContoursMm = d.CutContoursMm.Select(c => c.Clone()).ToList(),
                HasAlphaTransparency = d.HasAlphaTransparency,
                OpaquePixelMask = null,
                OpaquePixelMaskWidth = 0,
                OpaquePixelMaskHeight = 0
            };

            cleanStickers.Add(new ProjectStickerEntry
            {
                Design = cleanDesign,
                LockAspectRatio = entry.LockAspectRatio,
                AssetFileName = assetFile,
                PdfPageIndex = renderAsset?.OriginalPdfPageIndex ?? entry.PdfPageIndex
            });
        }

        var cleanDoc = new ProjectDocument
        {
            FormatVersion = document.FormatVersion,
            ProjectId = document.ProjectId,
            Name = document.Name,
            SavedUtc = document.SavedUtc,
            PaperPresetId = document.PaperPresetId,
            Paper = document.Paper.Clone(),
            RegistrationMarks = document.RegistrationMarks.Clone(),
            NestMode = document.NestMode,
            RotationMode = document.RotationMode,
            SpacingMm = document.SpacingMm,
            GridCutExtendMm = document.GridCutExtendMm,
            EnableSLineCut = document.EnableSLineCut,
            SLineExtendMm = document.SLineExtendMm,
            FillSingleSheet = document.FillSingleSheet,
            AvoidRegistrationMarks = document.AvoidRegistrationMarks,
            MarkAvoidanceClearanceMm = document.MarkAvoidanceClearanceMm,
            Stickers = cleanStickers,
            Sheets = document.Sheets,
            ActiveSheetIndex = document.ActiveSheetIndex,
            NestingSummaryText = document.NestingSummaryText,
            IsLocked = document.IsLocked,
            LockedUtc = document.LockedUtc,
            LockPasswordHashBase64 = document.LockPasswordHashBase64,
            LockPasswordSaltBase64 = document.LockPasswordSaltBase64,
            LockPasswordIterations = document.LockPasswordIterations
        };

        string baseNestLabel = cleanDoc.NestMode switch
        {
            NestingMode.GridSharedCut => "Kẻ ô cắt thẳng",
            NestingMode.TrueShapeSaving => "Tiết kiệm giấy",
            _ => "Khung chữ nhật"
        };
        bool hasSLine = (cleanDoc.EnableSLineCut || cleanDoc.NestMode == NestingMode.SLineContinuous) &&
                        cleanDoc.NestMode != NestingMode.GridSharedCut;

        var summary = new ProjectSummary
        {
            ProjectId = cleanDoc.ProjectId,
            Name = cleanDoc.Name,
            SavedUtc = cleanDoc.SavedUtc,
            PaperSummary = $"{cleanDoc.Paper.WidthMm:0.#}×{cleanDoc.Paper.HeightMm:0.#} mm",
            DesignCount = cleanDoc.Stickers.Count,
            TotalPlacedCount = cleanDoc.Sheets.Sum(s => s.Placements.Count),
            SheetCount = cleanDoc.Sheets.Count,
            NestModeLabel = hasSLine ? $"{baseNestLabel} · S-Line" : baseNestLabel,
            IsLocked = cleanDoc.IsLocked,
            HasPasswordProtection = cleanDoc.IsLocked &&
                !string.IsNullOrWhiteSpace(cleanDoc.LockPasswordHashBase64) &&
                !string.IsNullOrWhiteSpace(cleanDoc.LockPasswordSaltBase64)
        };

        byte[]? thumbBytes = EncodeRepresentativeThumbnail(representativeBitmap, maxEdge: 240);
        string tempPath = targetPath + ".tmp";

        try
        {
            using (var fs = File.Create(tempPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteJsonEntry(zip, "summary.json", summary);
                if (thumbBytes is { Length: > 0 })
                    WriteBinaryEntry(zip, "thumb.png", thumbBytes, CompressionLevel.NoCompression);

                WriteJsonEntry(zip, "project.json", cleanDoc);

                foreach (var kv in assetEntriesToWrite)
                {
                    WriteBinaryEntry(
                        zip,
                        kv.Key,
                        kv.Value.Bytes,
                        kv.Value.AlreadyCompressed ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                }
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Lists all .pcs projects in the configured library folder, reading ONLY summary.json + thumb.png for instant startup/browsing.
    /// </summary>
    public List<SavedProjectHeader> ListSavedProjects()
    {
        string dir = GetProjectsDirectory();
        if (!Directory.Exists(dir))
            return new List<SavedProjectHeader>();

        var results = new List<SavedProjectHeader>();
        foreach (var file in Directory.GetFiles(dir, $"*{FileExtension}"))
        {
            try
            {
                using var zip = ZipFile.OpenRead(file);
                var sumEntry = zip.GetEntry("summary.json");
                if (sumEntry == null)
                    continue;

                ProjectSummary? summary;
                using (var s = sumEntry.Open())
                    summary = JsonSerializer.Deserialize<ProjectSummary>(s, JsonOptions);
                if (summary == null)
                    continue;

                summary.FilePath = file;
                if (string.IsNullOrWhiteSpace(summary.Name))
                    summary.Name = Path.GetFileNameWithoutExtension(file);

                byte[]? thumb = null;
                var thumbEntry = zip.GetEntry("thumb.png");
                if (thumbEntry != null)
                {
                    using var ts = thumbEntry.Open();
                    using var ms = new MemoryStream();
                    ts.CopyTo(ms);
                    thumb = ms.ToArray();
                }

                results.Add(new SavedProjectHeader(summary, thumb));
            }
            catch
            {
                // Skip corrupted or partial files cleanly
            }
        }

        results.Sort((a, b) => b.Summary.SavedUtc.CompareTo(a.Summary.SavedUtc));
        return results;
    }

    public LoadedProjectArchive LoadProjectRaw(string pcsFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pcsFilePath);
        if (!File.Exists(pcsFilePath))
            throw new FileNotFoundException("Không tìm thấy file bài cắt (.pcs).", pcsFilePath);

        using var zip = ZipFile.OpenRead(pcsFilePath);
        var docEntry = zip.GetEntry("project.json")
            ?? throw new InvalidDataException("File .pcs không hợp lệ (thiếu project.json).");

        ProjectDocument document;
        using (var s = docEntry.Open())
        {
            document = JsonSerializer.Deserialize<ProjectDocument>(s, JsonOptions)
                ?? throw new InvalidDataException("Không thể đọc dữ liệu project.json trong file .pcs.");
        }

        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || entry.Length == 0)
                continue;

            using var es = entry.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            assets[entry.FullName] = ms.ToArray();
        }

        return new LoadedProjectArchive(document, assets);
    }

    public (bool IsLocked, string? HashBase64, string? SaltBase64, int Iterations) ReadDocumentLockInfo(string pcsFilePath)
    {
        if (string.IsNullOrWhiteSpace(pcsFilePath) || !File.Exists(pcsFilePath))
            return (false, null, null, 0);

        try
        {
            using var zip = ZipFile.OpenRead(pcsFilePath);
            var docEntry = zip.GetEntry("project.json");
            if (docEntry == null)
                return (false, null, null, 0);

            using var s = docEntry.Open();
            var doc = JsonSerializer.Deserialize<ProjectDocument>(s, JsonOptions);
            return doc == null
                ? (false, null, null, 0)
                : (doc.IsLocked, doc.LockPasswordHashBase64, doc.LockPasswordSaltBase64, doc.LockPasswordIterations);
        }
        catch
        {
            return (false, null, null, 0);
        }
    }

    public bool DeleteProject(string pcsFilePath)
    {
        if (string.IsNullOrWhiteSpace(pcsFilePath) || !File.Exists(pcsFilePath))
            return false;

        File.Delete(pcsFilePath);
        return true;
    }

    private string BuildLibraryFilePath(string projectName, string projectId)
    {
        string dir = GetProjectsDirectory();
        string safe = SanitizeFileName(projectName);
        if (safe.Length > 48)
            safe = safe[..48].TrimEnd('_', '-', ' ');
        string shortId = string.IsNullOrWhiteSpace(projectId)
            ? Guid.NewGuid().ToString("N")[..6]
            : projectId[..Math.Min(6, projectId.Length)];
        return Path.Combine(dir, $"{safe}_{shortId}{FileExtension}");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "BaiCat" : cleaned;
    }

    private static void WriteJsonEntry<T>(ZipArchive zip, string entryName, T obj)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var s = entry.Open();
        JsonSerializer.Serialize(s, obj, JsonOptions);
    }

    private static void WriteBinaryEntry(ZipArchive zip, string entryName, byte[] data, CompressionLevel level)
    {
        var entry = zip.CreateEntry(entryName, level);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static byte[]? EncodeRepresentativeThumbnail(SKBitmap? bmp, int maxEdge)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
            return null;

        double scale = Math.Min(1.0, (double)maxEdge / Math.Max(bmp.Width, bmp.Height));
        int tw = Math.Max(12, (int)Math.Round(bmp.Width * scale));
        int th = Math.Max(12, (int)Math.Round(bmp.Height * scale));

        using var resized = bmp.Resize(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
        using var img = SKImage.FromBitmap(resized ?? bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        return data?.ToArray();
    }
}
