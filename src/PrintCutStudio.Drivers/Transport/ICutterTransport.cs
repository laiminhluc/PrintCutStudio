using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Transport;

public sealed record TransportTestResult(
    bool Success,
    string Message,
    TimeSpan Elapsed);

public sealed record TransportSendResult(
    bool Success,
    int BytesSent,
    byte[] ResponseBytes,
    string Message,
    TimeSpan Elapsed);

public interface ICutterTransport
{
    string TransportType { get; }
    Task<TransportTestResult> TestConnectionAsync(ConnectionProfile config, CancellationToken cancellationToken = default);
    Task<TransportSendResult> SendRawAsync(
        ConnectionProfile config,
        byte[] payload,
        int responseWaitMs = 1200,
        CancellationToken cancellationToken = default);
}

public static class CutterTransportFactory
{
    public static ICutterTransport Create(string? connectionType)
    {
        return connectionType?.Trim().ToUpperInvariant() switch
        {
            "COM" or "SERIAL" or "USB-COM" => new SerialCutterTransport(),
            "RAW_PRINTER" or "RAW" or "PRINTER" or "USB_RAW" => new WindowsRawPrinterTransport(),
            _ => new TcpCutterTransport()
        };
    }
}
