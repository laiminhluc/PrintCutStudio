using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace PrintCutStudio.Drivers.Export;

/// <summary>
/// Real ICC-profile color conversion (sRGB -> DeviceCMYK 32-bit via Windows WIC ColorConvertedBitmap)
/// and CMYK ICC profile loader for PDF/X-4 &amp; PDF/X-1a OutputIntents.
/// Defaults to Windows' built-in U.S. Web Coated (SWOP) v2 profile (RSWOP.icm) or a user-supplied shop .icc/.icm file.
/// </summary>
public static class IccColorConverter
{
    private static readonly string SystemColorDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color");

    public static string? ResolveCmykIccProfilePath(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            return customPath;

        string[] systemCandidates =
        {
            Path.Combine(SystemColorDir, "RSWOP.icm"),
            Path.Combine(SystemColorDir, "USWebCoatedSWOP.icc"),
            Path.Combine(SystemColorDir, "CoatedFOGRA39.icc")
        };

        foreach (string path in systemCandidates)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    public static string GetDisplayProfileName(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            return Path.GetFileNameWithoutExtension(customPath);

        string? resolved = ResolveCmykIccProfilePath(null);
        if (resolved != null && resolved.EndsWith("RSWOP.icm", StringComparison.OrdinalIgnoreCase))
            return "U.S. Web Coated (SWOP) v2";

        return resolved != null ? Path.GetFileNameWithoutExtension(resolved) : "Standard CMYK (SWOP v2)";
    }

    public static byte[]? TryLoadCmykIccBytes(string? customPath, out string outputConditionIdentifier)
    {
        string? path = ResolveCmykIccProfilePath(customPath);
        if (path != null)
        {
            try
            {
                outputConditionIdentifier = path.EndsWith("RSWOP.icm", StringComparison.OrdinalIgnoreCase)
                    ? "CGATS TR 001"
                    : Path.GetFileNameWithoutExtension(path);
                return File.ReadAllBytes(path);
            }
            catch
            {
                // Fall through
            }
        }

        outputConditionIdentifier = "CGATS TR 001";
        return null;
    }

    /// <summary>
    /// Extracts unpremultiplied 3-byte RGB (row-major, top-down) and optional 1-byte Alpha mask (null if 100% opaque).
    /// Transparent pixels (alpha == 0) are zeroed cleanly to pure white (255,255,255) to prevent halo artifacts.
    /// </summary>
    public static (byte[] RgbBytes, byte[]? AlphaBytes) ExtractRgbAndAlpha(SKBitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        int count = w * h;

        using var unpremul = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(unpremul))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(src, 0, 0);
        }

        var bgra = new byte[count * 4];
        Marshal.Copy(unpremul.GetPixels(), bgra, 0, bgra.Length);

        var rgb = new byte[count * 3];
        var alpha = new byte[count];
        bool hasTransparency = false;

        for (int i = 0; i < count; i++)
        {
            int o4 = i * 4;
            int o3 = i * 3;
            byte a = bgra[o4 + 3];
            alpha[i] = a;
            if (a < 255)
                hasTransparency = true;

            if (a == 0)
            {
                rgb[o3] = 255;
                rgb[o3 + 1] = 255;
                rgb[o3 + 2] = 255;
            }
            else
            {
                rgb[o3] = bgra[o4 + 2];     // R
                rgb[o3 + 1] = bgra[o4 + 1]; // G
                rgb[o3 + 2] = bgra[o4];     // B
            }
        }

        return (rgb, hasTransparency ? alpha : null);
    }

    /// <summary>
    /// Converts an SKBitmap to real ICC-profiled 4-byte DeviceCMYK (0..255 per channel, C,M,Y,K) + optional 1-byte Alpha mask.
    /// </summary>
    public static (byte[] CmykBytes, byte[]? AlphaBytes) ConvertBitmapToCmykAndAlpha(SKBitmap src, string? customCmykIccPath = null)
    {
        int w = src.Width;
        int h = src.Height;
        int count = w * h;

        var (rgbBytes, alphaBytes) = ExtractRgbAndAlpha(src);
        string? cmykIccPath = ResolveCmykIccProfilePath(customCmykIccPath);

        if (cmykIccPath != null)
        {
            try
            {
                // WPF ColorConvertedBitmap expects Bgr24 or Rgb24 -> PixelFormats.Cmyk32 using exact ICC profiles
                int rgbStride = w * 3;
                var bmpSource = BitmapSource.Create(w, h, 300, 300, PixelFormats.Rgb24, null, rgbBytes, rgbStride);
                bmpSource.Freeze();

                string srgbPath = Path.Combine(SystemColorDir, "sRGB Color Space Profile.icm");
                var srcContext = File.Exists(srgbPath)
                    ? new ColorContext(new Uri(srgbPath))
                    : new ColorContext(PixelFormats.Rgb24);
                var dstContext = new ColorContext(new Uri(cmykIccPath));

                var converted = new ColorConvertedBitmap(bmpSource, srcContext, dstContext, PixelFormats.Cmyk32);
                converted.Freeze();

                var cmyk = new byte[count * 4];
                converted.CopyPixels(cmyk, w * 4, 0);

                // Ensure pure white & fully transparent pixels stay exact paper white (0,0,0,0) with zero ink residue
                for (int i = 0; i < count; i++)
                {
                    int o3 = i * 3;
                    if ((alphaBytes != null && alphaBytes[i] == 0) ||
                        (rgbBytes[o3] == 255 && rgbBytes[o3 + 1] == 255 && rgbBytes[o3 + 2] == 255))
                    {
                        int o4 = i * 4;
                        cmyk[o4] = 0;
                        cmyk[o4 + 1] = 0;
                        cmyk[o4 + 2] = 0;
                        cmyk[o4 + 3] = 0;
                    }
                }

                return (cmyk, alphaBytes);
            }
            catch
            {
                // Fall back to calibrated analytical GCR conversion if WIC ICC fails on an exotic environment
            }
        }

        return (FallbackAnalyticalRgbToCmyk(rgbBytes, count), alphaBytes);
    }

    /// <summary>
    /// Detects JPEG header component count (3 = RGB, 4 = CMYK) and whether Adobe APP14 marks CMYK as inverted (Photoshop/Corel standard).
    /// </summary>
    public static (bool IsValidJpeg, int Width, int Height, bool IsCmyk, bool AdobeInvertedCmyk) InspectJpegHeader(byte[] jpegBytes)
    {
        if (jpegBytes.Length < 4 || jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8)
            return (false, 0, 0, false, false);

        int width = 0, height = 0, components = 0;
        bool hasAdobeApp14 = false;
        int pos = 2;

        while (pos + 4 <= jpegBytes.Length)
        {
            if (jpegBytes[pos] != 0xFF)
            {
                pos++;
                continue;
            }
            while (pos < jpegBytes.Length && jpegBytes[pos] == 0xFF)
                pos++;
            if (pos >= jpegBytes.Length)
                break;

            byte marker = jpegBytes[pos++];
            if (marker == 0xD9 || marker == 0xDA) // EOI or SOS
                break;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
                continue;
            if (pos + 2 > jpegBytes.Length)
                break;

            int segLen = (jpegBytes[pos] << 8) | jpegBytes[pos + 1];
            if (segLen < 2 || pos + segLen > jpegBytes.Length)
                break;

            // APP14 Adobe marker ("Adobe\0")
            if (marker == 0xEE && segLen >= 14 &&
                jpegBytes[pos + 2] == (byte)'A' && jpegBytes[pos + 3] == (byte)'d' &&
                jpegBytes[pos + 4] == (byte)'o' && jpegBytes[pos + 5] == (byte)'b' &&
                jpegBytes[pos + 6] == (byte)'e')
            {
                hasAdobeApp14 = true;
            }

            // SOF0 / SOF1 / SOF2 frame header
            if (marker is 0xC0 or 0xC1 or 0xC2 && segLen >= 9)
            {
                height = (jpegBytes[pos + 3] << 8) | jpegBytes[pos + 4];
                width = (jpegBytes[pos + 5] << 8) | jpegBytes[pos + 6];
                components = jpegBytes[pos + 7];
            }

            pos += segLen;
        }

        bool valid = width > 0 && height > 0 && (components == 3 || components == 4);
        bool isCmyk = components == 4;
        return (valid, width, height, isCmyk, isCmyk && hasAdobeApp14);
    }

    private static byte[] FallbackAnalyticalRgbToCmyk(byte[] rgb, int count)
    {
        var cmyk = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            int o3 = i * 3;
            int o4 = i * 4;
            double r = rgb[o3] / 255.0;
            double g = rgb[o3 + 1] / 255.0;
            double b = rgb[o3 + 2] / 255.0;

            double k = 1.0 - Math.Max(r, Math.Max(g, b));
            if (k >= 0.9999)
            {
                cmyk[o4] = 0; cmyk[o4 + 1] = 0; cmyk[o4 + 2] = 0; cmyk[o4 + 3] = 255;
            }
            else
            {
                double inv = 1.0 / (1.0 - k);
                cmyk[o4] = (byte)Math.Clamp(Math.Round((1.0 - r - k) * inv * 255.0), 0, 255);
                cmyk[o4 + 1] = (byte)Math.Clamp(Math.Round((1.0 - g - k) * inv * 255.0), 0, 255);
                cmyk[o4 + 2] = (byte)Math.Clamp(Math.Round((1.0 - b - k) * inv * 255.0), 0, 255);
                cmyk[o4 + 3] = (byte)Math.Clamp(Math.Round(k * 255.0), 0, 255);
            }
        }
        return cmyk;
    }
}
