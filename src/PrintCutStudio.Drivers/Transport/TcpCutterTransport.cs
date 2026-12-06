using System.Diagnostics;
using System.Net.Sockets;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Transport;

/// <summary>
/// Sends raw byte[] payloads to network cutters over LAN/Wi-Fi TCP/IP and reads any response.
/// </summary>
public sealed class TcpCutterTransport : ICutterTransport
{
    public string TransportType => "TCP";

    public async Task<TransportTestResult> TestConnectionAsync(
        ConnectionProfile config,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            ValidateConfig(config);
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            await client.ConnectAsync(config.IpAddress.Trim(), config.Port, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            return new TransportTestResult(
                true,
                $"Kết nối TCP thành công tới {config.IpAddress}:{config.Port} ({sw.ElapsedMilliseconds} ms).",
                sw.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new TransportTestResult(
                false,
                $"Quá thời gian chờ kết nối TCP tới {config.IpAddress}:{config.Port} (timeout 5s).",
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TransportTestResult(false, $"Lỗi kết nối TCP: {ex.Message}", sw.Elapsed);
        }
    }

    public async Task<TransportSendResult> SendRawAsync(
        ConnectionProfile config,
        byte[] payload,
        int responseWaitMs = 1200,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            ValidateConfig(config);
            ArgumentNullException.ThrowIfNull(payload);

            using var client = new TcpClient { NoDelay = true };
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(config.IpAddress.Trim(), config.Port, connectCts.Token).ConfigureAwait(false);
            }

            await using var stream = client.GetStream();
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            // Listen for any response bytes from the cutter within the wait window
            byte[] response = await ReadAvailableResponseAsync(stream, responseWaitMs, cancellationToken).ConfigureAwait(false);

            sw.Stop();
            string msg = response.Length > 0
                ? $"Đã gửi {payload.Length} bytes tới {config.IpAddress}:{config.Port}, nhận phản hồi {response.Length} bytes ({sw.ElapsedMilliseconds} ms)."
                : $"Đã gửi {payload.Length} bytes tới {config.IpAddress}:{config.Port} (không có dữ liệu phản hồi, {sw.ElapsedMilliseconds} ms).";

            return new TransportSendResult(true, payload.Length, response, msg, sw.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new TransportSendResult(
                false,
                0,
                Array.Empty<byte>(),
                $"Quá thời gian kết nối/gửi TCP tới {config.IpAddress}:{config.Port}.",
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TransportSendResult(
                false,
                0,
                Array.Empty<byte>(),
                $"Lỗi gửi TCP: {ex.Message}",
                sw.Elapsed);
        }
    }

    private static async Task<byte[]> ReadAvailableResponseAsync(
        NetworkStream stream,
        int initialWaitMs,
        CancellationToken cancellationToken)
    {
        if (initialWaitMs <= 0)
            return Array.Empty<byte>();

        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int timeoutMs = initialWaitMs;

        while (!cancellationToken.IsCancellationRequested)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(timeoutMs);

            try
            {
                int read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;

                ms.Write(buffer, 0, read);
                // Once we start receiving data, switch to a shorter quiet timeout to drain remaining packets quickly
                timeoutMs = Math.Min(initialWaitMs, 250);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException)
            {
                break;
            }
        }

        return ms.ToArray();
    }

    private static void ValidateConfig(ConnectionProfile config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(config.IpAddress))
            throw new ArgumentException("Địa chỉ IP không được để trống.");
        if (config.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(config), "Port phải nằm trong khoảng 1..65535.");
    }
}
