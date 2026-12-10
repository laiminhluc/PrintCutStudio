using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace PrintCutStudio.Drivers.Export;

/// <summary>
/// Decoded raster image payload extracted from the Windows Clipboard (PNG/JPEG stream or BGRA32 DIB fallback).
/// </summary>
public sealed class DecodedClipboardImage : IDisposable
{
    public required SKBitmap Bitmap { get; init; }
    public required string FileType { get; init; }
    public double? SourceDpi { get; init; }
    public byte[]? OriginalJpegBytes { get; init; }
    public bool OriginalJpegIsCmyk { get; init; }

    public void Dispose()
    {
        Bitmap.Dispose();
    }
}

/// <summary>
/// Pure SkiaSharp/byte-level decoder for clipboard image streams (PNG with alpha + pHYs DPI, JPEG passthrough,
/// and 32-bit BGRA fallback with automatic repair of WPF/Win32 CF_DIB all-zero-alpha corruption).
/// </summary>
public static class ClipboardImageDecoder
{
    private const double MinValidDpi = 36.0;
    private const double MaxValidDpi = 2400.0;

    public static DecodedClipboardImage? TryDecodePngBytes(byte[]? pngBytes)
    {
        if (pngBytes == null || pngBytes.Length < 24)
            return null;

        using var decoded = SKBitmap.Decode(pngBytes);
        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            return null;

        double? dpi = TryReadPngDpi(pngBytes);
        var std = ConvertToPremulBgra(decoded);
        return new DecodedClipboardImage
        {
            Bitmap = std,
            FileType = "PNG",
            SourceDpi = dpi
        };
    }

    public static DecodedClipboardImage? TryDecodeJpegBytes(byte[]? jpegBytes)
    {
        if (jpegBytes == null || jpegBytes.Length < 16)
            return null;

        using var decoded = SKBitmap.Decode(jpegBytes);
        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            return null;

        var std = ConvertToPremulBgra(decoded);
        var info = IccColorConverter.InspectJpegHeader(jpegBytes);
        bool keepRawJpeg = info.IsValidJpeg && info.Width == std.Width && info.Height == std.Height;
        double? dpi = TryReadJpegDpi(jpegBytes);

        return new DecodedClipboardImage
        {
            Bitmap = std,
            FileType = "JPG",
            SourceDpi = dpi,
            OriginalJpegBytes = keepRawJpeg ? jpegBytes : null,
            OriginalJpegIsCmyk = keepRawJpeg && info.IsCmyk
        };
    }

    /// <summary>
    /// Converts a raw BGRA32 pixel buffer (e.g. from WPF Clipboard.GetImage()) into a standard premultiplied SKBitmap.
    /// Repairs the classic Win32/WPF CF_DIB bug where opaque 32-bit RGB images arrive with Alpha == 0 on every pixel.
    /// </summary>
    public static DecodedClipboardImage? TryDecodeBgra32Pixels(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        double? sourceDpi = null,
        bool isPremultiplied = false)
    {
        if (bgraPixels == null || width <= 0 || height <= 0 || stride < width * 4)
            return null;
        if (bgraPixels.Length < (long)(height - 1) * stride + width * 4)
            return null;

        bool anyNonZeroAlpha = false;
        bool anyNonZeroRgb = false;
        for (int y = 0; y < height && !anyNonZeroAlpha; y++)
        {
            int rowOff = y * stride;
            for (int x = 0; x < width; x++)
            {
                int i = rowOff + x * 4;
                if (bgraPixels[i + 3] != 0)
                {
                    anyNonZeroAlpha = true;
                    break;
                }
                if (!anyNonZeroRgb && (bgraPixels[i] != 0 || bgraPixels[i + 1] != 0 || bgraPixels[i + 2] != 0))
                    anyNonZeroRgb = true;
            }
        }

        bool repairBrokenZeroAlpha = !anyNonZeroAlpha && anyNonZeroRgb;
        var outPixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + x * 4;
                byte b = bgraPixels[si];
                byte g = bgraPixels[si + 1];
                byte r = bgraPixels[si + 2];
                byte a = repairBrokenZeroAlpha ? (byte)255 : bgraPixels[si + 3];

                if (!isPremultiplied && a < 255)
                {
                    outPixels[di] = (byte)((b * a + 127) / 255);
                    outPixels[di + 1] = (byte)((g * a + 127) / 255);
                    outPixels[di + 2] = (byte)((r * a + 127) / 255);
                    outPixels[di + 3] = a;
                }
                else
                {
                    outPixels[di] = b;
                    outPixels[di + 1] = g;
                    outPixels[di + 2] = r;
                    outPixels[di + 3] = a;
                }
            }
        }

        var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(outPixels, 0, bmp.GetPixels(), outPixels.Length);

        return new DecodedClipboardImage
        {
            Bitmap = bmp,
            FileType = "PNG",
            SourceDpi = NormalizeDpi(sourceDpi)
        };
    }

    /// <summary>
    /// Reads physical DPI from a PNG file's pHYs chunk (unit == 1 -> pixels per meter).
    /// </summary>
    public static double? TryReadPngDpi(ReadOnlySpan<byte> pngBytes)
    {
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        if (pngBytes.Length < 33 ||
            pngBytes[0] != 0x89 || pngBytes[1] != 0x50 || pngBytes[2] != 0x4E || pngBytes[3] != 0x47 ||
            pngBytes[4] != 0x0D || pngBytes[5] != 0x0A || pngBytes[6] != 0x1A || pngBytes[7] != 0x0A)
        {
            return null;
        }

        int pos = 8;
        while (pos + 12 <= pngBytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            ReadOnlySpan<byte> type = pngBytes.Slice(pos + 4, 4);
            long dataStart = pos + 8L;
            long nextPos = dataStart + len + 4L;
            if (nextPos > pngBytes.Length)
                break;

            if (type[0] == (byte)'p' && type[1] == (byte)'H' && type[2] == (byte)'Y' && type[3] == (byte)'s' && len == 9)
            {
                uint ppuX = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice((int)dataStart, 4));
                uint ppuY = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice((int)dataStart + 4, 4));
                byte unit = pngBytes[(int)dataStart + 8];
                if (unit == 1 && ppuX > 0 && ppuY > 0)
                {
                    double avgPpm = (ppuX + ppuY) * 0.5;
                    return NormalizeDpi(avgPpm * 0.0254);
                }
                return null;
            }

            if (type[0] == (byte)'I' && type[1] == (byte)'D' && type[2] == (byte)'A' && type[3] == (byte)'T')
                break; // pHYs always precedes IDAT per PNG spec

            pos = (int)nextPos;
        }

        return null;
    }

    /// <summary>
    /// Reads physical DPI from a JFIF APP0 header if present (units 1 = DPI, units 2 = dots/cm).
    /// </summary>
    public static double? TryReadJpegDpi(ReadOnlySpan<byte> jpegBytes)
    {
        if (jpegBytes.Length < 20 || jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8)
            return null;

        int pos = 2;
        while (pos + 4 <= jpegBytes.Length && jpegBytes[pos] == 0xFF)
        {
            byte marker = jpegBytes[pos + 1];
            if (marker == 0xDA || marker == 0xD9)
                break;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(jpegBytes.Slice(pos + 2, 2));
            if (segLen < 2 || pos + 2 + segLen > jpegBytes.Length)
                break;

            if (marker == 0xE0 && segLen >= 16 &&
                jpegBytes[pos + 4] == (byte)'J' && jpegBytes[pos + 5] == (byte)'F' &&
                jpegBytes[pos + 6] == (byte)'I' && jpegBytes[pos + 7] == (byte)'F' &&
                jpegBytes[pos + 8] == 0)
            {
                byte units = jpegBytes[pos + 11];
                ushort xDen = BinaryPrimitives.ReadUInt16BigEndian(jpegBytes.Slice(pos + 12, 2));
                ushort yDen = BinaryPrimitives.ReadUInt16BigEndian(jpegBytes.Slice(pos + 14, 2));
                if (xDen > 0 && yDen > 0)
                {
                    double avg = (xDen + yDen) * 0.5;
                    if (units == 1) return NormalizeDpi(avg);
                    if (units == 2) return NormalizeDpi(avg * 2.54);
                }
                return null;
            }

            pos += 2 + segLen;
        }

        return null;
    }

    private static double? NormalizeDpi(double? dpi)
        => dpi is >= MinValidDpi and <= MaxValidDpi ? Math.Round(dpi.Value, 2) : null;

    private static SKBitmap ConvertToPremulBgra(SKBitmap src)
    {
        var copy = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(copy);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(src, 0, 0);
        return copy;
    }
}
