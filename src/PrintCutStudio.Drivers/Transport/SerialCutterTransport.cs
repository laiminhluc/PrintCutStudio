using System.Diagnostics;
using System.IO.Ports;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Transport;

/// <summary>
/// Sends raw byte[] payloads over USB-COM / RS-232 serial ports.
/// </summary>
public sealed class SerialCutterTransport : ICutterTransport
{
    public string TransportType => "COM";

    public static IReadOnlyList<string> GetAvailablePorts()
    {
        try
        {
            return SerialPort.GetPortNames()
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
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
                ValidateConfig(config);
                using var port = CreateSerialPort(config);
                port.Open();
                sw.Stop();
                return new TransportTestResult(
                    true,
                    $"Mở cổng {config.ComPort} (Baud {config.BaudRate}) thành công ({sw.ElapsedMilliseconds} ms).",
                    sw.Elapsed);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new TransportTestResult(false, $"Lỗi mở cổng COM {config.ComPort}: {ex.Message}", sw.Elapsed);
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
            try
            {
                ValidateConfig(config);
                ArgumentNullException.ThrowIfNull(payload);

                using var port = CreateSerialPort(config);
                port.Open();
                port.DiscardInBuffer();
                port.Write(payload, 0, payload.Length);

                var response = ReadResponse(port, responseWaitMs, cancellationToken);
                sw.Stop();

                string msg = response.Length > 0
                    ? $"Đã gửi {payload.Length} bytes qua {config.ComPort}, nhận phản hồi {response.Length} bytes ({sw.ElapsedMilliseconds} ms)."
                    : $"Đã gửi {payload.Length} bytes qua {config.ComPort} (không có phản hồi, {sw.ElapsedMilliseconds} ms).";

                return new TransportSendResult(true, payload.Length, response, msg, sw.Elapsed);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new TransportSendResult(
                    false,
                    0,
                    Array.Empty<byte>(),
                    $"Lỗi gửi qua cổng {config.ComPort}: {ex.Message}",
                    sw.Elapsed);
            }
        }, cancellationToken);
    }

    private static byte[] ReadResponse(SerialPort port, int waitMs, CancellationToken ct)
    {
        if (waitMs <= 0)
            return Array.Empty<byte>();

        using var ms = new MemoryStream();
        var buffer = new byte[1024];
        var deadline = Stopwatch.StartNew();
        int quietWindowMs = waitMs;

        while (!ct.IsCancellationRequested && deadline.ElapsedMilliseconds < quietWindowMs)
        {
            int available = port.BytesToRead;
            if (available > 0)
            {
                int read = port.Read(buffer, 0, Math.Min(available, buffer.Length));
                if (read > 0)
                {
                    ms.Write(buffer, 0, read);
                    deadline.Restart();
                    quietWindowMs = Math.Min(waitMs, 250);
                }
            }
            else
            {
                Thread.Sleep(25);
            }
        }

        return ms.ToArray();
    }

    private static SerialPort CreateSerialPort(ConnectionProfile config) => new(
        config.ComPort.Trim(),
        config.BaudRate > 0 ? config.BaudRate : 9600,
        Parity.None,
        8,
        StopBits.One)
    {
        ReadTimeout = 1000,
        WriteTimeout = 5000,
        Handshake = Handshake.None
    };

    private static void ValidateConfig(ConnectionProfile config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(config.ComPort))
            throw new ArgumentException("Tên cổng COM không được để trống.");
    }
}
