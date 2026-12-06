using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Generates standard calibration and hardware-verification cut jobs in millimeter units.
/// </summary>
public static class TestPatternFactory
{
    /// <summary>
    /// Creates a 50x50 mm test square at (50mm, 50mm) inside the A4 (297x210mm, 10mm margin) cut area.
    /// </summary>
    public static CutJob CreateSquare50x50Job(
        PaperSheet? paper = null,
        RegistrationMarkSpec? marks = null,
        double originXMm = 50.0,
        double originYMm = 50.0,
        double sizeMm = 50.0)
    {
        var effectivePaper = paper ?? PaperSheet.CreateDefaultA4();
        var effectiveMarks = marks ?? new RegistrationMarkSpec
        {
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginXMm = effectivePaper.MarginXMm,
            MarginYMm = effectivePaper.MarginYMm
        };

        var square = new CutPolyline
        {
            Name = $"Test Square {sizeMm:0.#}x{sizeMm:0.#}mm",
            LayerName = "CutContour",
            IsClosed = true,
            IsVisible = true,
            Points = new List<PointMm>
            {
                new(originXMm, originYMm),
                new(originXMm + sizeMm, originYMm),
                new(originXMm + sizeMm, originYMm + sizeMm),
                new(originXMm, originYMm + sizeMm)
            }
        };

        return new CutJob
        {
            Name = $"Calibration Square {sizeMm:0.#}x{sizeMm:0.#}mm",
            Paper = effectivePaper,
            RegistrationMarks = effectiveMarks,
            CutPaths = new List<CutPolyline> { square }
        };
    }
}
