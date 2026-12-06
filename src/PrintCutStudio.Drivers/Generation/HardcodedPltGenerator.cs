using System.Globalization;
using System.Text;

namespace PrintCutStudio.Drivers.Generation;

/// <summary>
/// Final command output produced by either the hardcoded verifier (Step 2) or dynamic profile generator (Step 3).
/// </summary>
public sealed record GeneratedCutPayload(string CommandText, byte[] RawBytes);

/// <summary>
/// Step 2 Hardcoded PLT Generator for direct hardware protocol verification.
/// Scale: 40.0 units = 1 mm. Default A4: 297x210 mm, margin 10 mm, cut area 277x190 mm (11080x7600 units).
/// </summary>
public static class HardcodedPltGenerator
{
    public const double UnitsPerMm = 40.0;
    public const double DefaultPaperWidthMm = 297.0;
    public const double DefaultPaperHeightMm = 210.0;
    public const double DefaultMarginMm = 10.0;
    public const int DefaultCutWidthUnits = 11080;
    public const int DefaultCutHeightUnits = 7600;

    public const string DefaultHeader =
        "IN FSIZE11080,7600 CMD:32,11880,8400,400,400;CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,11080,7600 ";

    public const string DefaultFooter = "U11080,0 @ @ ";

    /// <summary>
    /// Generates a hardcoded 50x50 mm square at (50mm, 50mm) with 0.4 mm overcut.
    /// </summary>
    public static GeneratedCutPayload GenerateSquare50x50WithOvercut(
        double originXMm = 50.0,
        double originYMm = 50.0,
        double sizeMm = 50.0,
        double overcutMm = 0.4)
    {
        static long ToUnits(double mm) => (long)Math.Round(mm * UnitsPerMm, MidpointRounding.AwayFromZero);

        long x0 = ToUnits(originXMm);
        long y0 = ToUnits(originYMm);
        long x1 = ToUnits(originXMm + sizeMm);
        long y1 = ToUnits(originYMm + sizeMm);
        long xOvercut = ToUnits(originXMm + overcutMm);

        var sb = new StringBuilder();
        sb.Append(DefaultHeader);
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"U{x0},{y0} "));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"D{x1},{y0} "));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"D{x1},{y1} "));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"D{x0},{y1} "));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"D{x0},{y0} "));

        if (overcutMm > 0)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"D{xOvercut},{y0} "));
        }

        sb.Append(DefaultFooter);

        string text = sb.ToString();
        return new GeneratedCutPayload(text, Encoding.ASCII.GetBytes(text));
    }
}
