using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Transport;

/// <summary>
/// Sends raw byte[] cutter jobs directly through the Windows Print Spooler (winspool.drv)
/// bypassing GDI rendering for USB-Printer class cutters.
/// </summary>
public sealed class WindowsRawPrinterTransport : ICutterTransport
{
    private const uint PRINTER_ENUM_LOCAL = 0x00000002;
    private const uint PRINTER_ENUM_CONNECTIONS = 0x00000004;

    public string TransportType => "RAW_PRINTER";

    public static IReadOnlyList<string> GetInstalledPrinters()
    {
        uint flags = PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS;
        EnumPrinters(flags, null, 4, IntPtr.Zero, 0, out uint needed, out _);

        if (needed == 0)
            return Array.Empty<string>();

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!EnumPrinters(flags, null, 4, buffer, needed, out _, out uint returned))
                return Array.Empty<string>();

            var printers = new List<string>((int)returned);
            int structSize = Marshal.SizeOf<PRINTER_INFO_4>();
            for (int i = 0; i < returned; i++)
            {
                IntPtr itemPtr = IntPtr.Add(buffer, i * structSize);
                var info = Marshal.PtrToStructure<PRINTER_INFO_4>(itemPtr);
                if (!string.IsNullOrWhiteSpace(info.pPrinterName))
                    printers.Add(info.pPrinterName);
            }

            printers.Sort(StringComparer.OrdinalIgnoreCase);
            return printers;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public Task<TransportTestResult> TestConnectionAsync(
        ConnectionProfile config,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (string.IsNullOrWhiteSpace(config.WindowsPrinterName))
                    throw new ArgumentException("Chưa chọn tên Windows Printer.");

                if (!OpenPrinter(config.WindowsPrinterName.Trim(), out IntPtr hPrinter, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err);
                }

                ClosePrinter(hPrinter);
                sw.Stop();
                return new TransportTestResult(
                    true,
                    $"Máy in RAW '{config.WindowsPrinterName}' sẵn sàng ({sw.ElapsedMilliseconds} ms).",
                    sw.Elapsed);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new TransportTestResult(false, $"Lỗi mở Windows Printer: {ex.Message}", sw.Elapsed);
            }
        }, cancellationToken);
    }

    public Task<TransportSendResult> SendRawAsync(
        ConnectionProfile config,
        byte[] payload,
        int responseWaitMs = 1200,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            IntPtr hPrinter = IntPtr.Zero;
            IntPtr unmanagedBytes = IntPtr.Zero;
            bool docStarted = false;
            bool pageStarted = false;

            try
            {
                if (string.IsNullOrWhiteSpace(config.WindowsPrinterName))
                    throw new ArgumentException("Chưa chọn tên Windows Printer.");
                ArgumentNullException.ThrowIfNull(payload);

                if (!OpenPrinter(config.WindowsPrinterName.Trim(), out hPrinter, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var docInfo = new DOC_INFO_1
                {
                    pDocName = "PrintCutStudio RAW Cut Job",
                    pOutputFile = null,
                    pDataType = "RAW"
                };

                if (StartDocPrinter(hPrinter, 1, ref docInfo) == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                docStarted = true;

                if (!StartPagePrinter(hPrinter))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                pageStarted = true;

                unmanagedBytes = Marshal.AllocCoTaskMem(payload.Length);
                Marshal.Copy(payload, 0, unmanagedBytes, payload.Length);

                if (!WritePrinter(hPrinter, unmanagedBytes, payload.Length, out int written))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                EndPagePrinter(hPrinter);
                pageStarted = false;
                EndDocPrinter(hPrinter);
                docStarted = false;

                sw.Stop();
                return new TransportSendResult(
                    true,
                    written,
                    Array.Empty<byte>(),
                    $"Đã đẩy {written} bytes RAW tới máy in '{config.WindowsPrinterName}' ({sw.ElapsedMilliseconds} ms).",
                    sw.Elapsed);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new TransportSendResult(
                    false,
                    0,
                    Array.Empty<byte>(),
                    $"Lỗi gửi RAW Printer: {ex.Message}",
                    sw.Elapsed);
            }
            finally
            {
                if (unmanagedBytes != IntPtr.Zero) Marshal.FreeCoTaskMem(unmanagedBytes);
                if (pageStarted && hPrinter != IntPtr.Zero) EndPagePrinter(hPrinter);
                if (docStarted && hPrinter != IntPtr.Zero) EndDocPrinter(hPrinter);
                if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter);
            }
        }, cancellationToken);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOC_INFO_1
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pDocName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pOutputFile;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pDataType;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_INFO_4
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pPrinterName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pServerName;
        public uint Attributes;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrinters(
        uint Flags,
        string? Name,
        uint Level,
        IntPtr pPrinterEnum,
        uint cbBuf,
        out uint pcbNeeded,
        out uint pcReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDocPrinter(IntPtr hPrinter, int level, ref DOC_INFO_1 di);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr hPrinter, IntPtr pBytes, int dwCount, out int dwWritten);
}
