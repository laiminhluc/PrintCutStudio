namespace PrintCutStudio.Core.Models;

public enum PdfStandard
{
    Pdf14,
    PdfX4,
    PdfX1a
}

public enum PdfColorSpace
{
    KeepOriginal,
    CmykIcc,
    Srgb
}

public enum PdfImageCompression
{
    LosslessFlate,
    JpegHigh95
}

public enum PdfCutLineMode
{
    None,
    RedProof,
    SpotCutContour
}

public enum PdfPageRange
{
    AllSheets,
    CurrentSheetOnly
}

/// <summary>
/// Commercial print-production PDF export settings persisted between sessions.
/// </summary>
public sealed class PdfExportOptions
{
    public PdfStandard Standard { get; set; } = PdfStandard.PdfX4;
    public PdfColorSpace ColorSpace { get; set; } = PdfColorSpace.KeepOriginal;
    public int Dpi { get; set; } = 300;
    public bool KeepOriginalImageResolution { get; set; } = true;
    public PdfImageCompression ImageCompression { get; set; } = PdfImageCompression.LosslessFlate;
    public PdfPageRange PageRange { get; set; } = PdfPageRange.AllSheets;
    public bool IncludeRegistrationMarks { get; set; } = true;
    public PdfCutLineMode CutLineMode { get; set; } = PdfCutLineMode.None;
    public string? CustomCmykIccProfilePath { get; set; }

    /// <summary>
    /// When false (default), failing to preserve vector Form XObjects from a source PDF raises
    /// VectorPdfImpositionException instead of silently downgrading to a rasterized bitmap PDF.
    /// </summary>
    public bool AllowRasterFallbackOnVectorError { get; set; }

    /// <summary>
    /// Effective color space honoring strict standard constraints (PDF/X-1a strictly mandates CMYK).
    /// </summary>
    public PdfColorSpace EffectiveColorSpace =>
        Standard == PdfStandard.PdfX1a ? PdfColorSpace.CmykIcc : ColorSpace;

    public PdfExportOptions Clone() => new()
    {
        Standard = Standard,
        ColorSpace = ColorSpace,
        Dpi = Dpi,
        KeepOriginalImageResolution = KeepOriginalImageResolution,
        ImageCompression = ImageCompression,
        PageRange = PageRange,
        IncludeRegistrationMarks = IncludeRegistrationMarks,
        CutLineMode = CutLineMode,
        CustomCmykIccProfilePath = CustomCmykIccProfilePath,
        AllowRasterFallbackOnVectorError = AllowRasterFallbackOnVectorError
    };
}
