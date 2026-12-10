using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PrintCutStudio.Drivers.Export;

namespace PrintCutStudio.App.Services;

public sealed record ClipboardImportPayload(
    IReadOnlyList<string>? FilePaths,
    DecodedClipboardImage? Image,
    bool IsClipboardBusy = false);

/// <summary>
/// Reads supported PrintCutStudio payloads from the Windows Clipboard:
/// 1) Explorer FileDrop (PDF / PNG / JPG / BMP / WEBP / .pcs files)
/// 2) App-copied raster images (PNG stream with alpha + pHYs DPI, JPEG stream, or WPF DIB fallback)
/// </summary>
public static class ClipboardImportService
{
    private const int MaxClipboardRetries = 5;
    private const int RetryDelayMs = 40;

    private static readonly string[] PngClipboardFormats = { "PNG", "image/png" };
    private static readonly string[] JpegClipboardFormats = { "JFIF", "image/jpeg" };

    public static ClipboardImportPayload ReadClipboard()
    {
        IDataObject? dataObj = null;
        bool busy = false;

        for (int attempt = 0; attempt < MaxClipboardRetries; attempt++)
        {
            try
            {
                dataObj = Clipboard.GetDataObject();
                busy = false;
                break;
            }
            catch (COMException)
            {
                busy = true;
                Thread.Sleep(RetryDelayMs);
            }
            catch (ExternalException)
            {
                busy = true;
                Thread.Sleep(RetryDelayMs);
            }
        }

        if (busy)
            return new ClipboardImportPayload(null, null, IsClipboardBusy: true);
        if (dataObj == null)
            return new ClipboardImportPayload(null, null);

        // 1. Explorer FileDrop (PDF files, Bitmap files, .pcs project files)
        try
        {
            if (dataObj.GetDataPresent(DataFormats.FileDrop) &&
                dataObj.GetData(DataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                return new ClipboardImportPayload(files, null);
            }
        }
        catch
        {
            // Continue to image formats
        }

        // 2a. Raw PNG stream (preserves 100% alpha transparency + pHYs physical DPI from Photoshop/Chrome/Firefox/Snipping Tool)
        foreach (string fmt in PngClipboardFormats)
        {
            byte[]? pngBytes = TryReadBytesFormat(dataObj, fmt);
            if (pngBytes is { Length: > 0 })
            {
                var decoded = ClipboardImageDecoder.TryDecodePngBytes(pngBytes);
                if (decoded != null)
                    return new ClipboardImportPayload(null, decoded);
            }
        }

        // 2b. Raw JPEG stream (preserves raw JPEG passthrough & JFIF DPI)
        foreach (string fmt in JpegClipboardFormats)
        {
            byte[]? jpgBytes = TryReadBytesFormat(dataObj, fmt);
            if (jpgBytes is { Length: > 0 })
            {
                var decoded = ClipboardImageDecoder.TryDecodeJpegBytes(jpgBytes);
                if (decoded != null)
                    return new ClipboardImportPayload(null, decoded);
            }
        }

        // 2c. Standard WPF/Win32 CF_DIB / CF_BITMAP fallback (unpremultiplied Bgra32 preserves RGB for all-zero-alpha repair)
        try
        {
            if (Clipboard.ContainsImage())
            {
                BitmapSource? bmpSrc = Clipboard.GetImage();
                if (bmpSrc != null && bmpSrc.PixelWidth > 0 && bmpSrc.PixelHeight > 0)
                {
                    BitmapSource bgra = bmpSrc.Format == PixelFormats.Bgra32
                        ? bmpSrc
                        : new FormatConvertedBitmap(bmpSrc, PixelFormats.Bgra32, null, 0);

                    int w = bgra.PixelWidth;
                    int h = bgra.PixelHeight;
                    int stride = w * 4;
                    var pixels = new byte[stride * h];
                    bgra.CopyPixels(pixels, stride, 0);

                    var decoded = ClipboardImageDecoder.TryDecodeBgra32Pixels(
                        pixels, w, h, stride, sourceDpi: null, isPremultiplied: false);
                    if (decoded != null)
                        return new ClipboardImportPayload(null, decoded);
                }
            }
        }
        catch (COMException)
        {
            return new ClipboardImportPayload(null, null, IsClipboardBusy: true);
        }
        catch
        {
            // Non-fatal: treat as unsupported clipboard content
        }

        return new ClipboardImportPayload(null, null);
    }

    private static byte[]? TryReadBytesFormat(IDataObject dataObj, string format)
    {
        try
        {
            if (!dataObj.GetDataPresent(format, autoConvert: false))
                return null;

            object? raw = dataObj.GetData(format, autoConvert: false);
            if (raw is byte[] arr)
                return arr;
            if (raw is MemoryStream ms)
                return ms.ToArray();
            if (raw is Stream stream)
            {
                if (stream.CanSeek)
                    stream.Position = 0;
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }
        catch
        {
            // Ignore unreadable format and try next fallback
        }

        return null;
    }
}
