using System.Net;
using System.Net.Sockets;
using System.Text;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Transport;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class TcpLoopbackIntegrationTests
{
    [Fact]
    public async Task TcpTransport_LoopbackServer_PreservesExactPltBytes()
    {
        var payload = HardcodedPltGenerator.GenerateSquare50x50WithOvercut();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        byte[] received = Array.Empty<byte>();
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var ms = new MemoryStream();
            var buf = new byte[4096];
            while (ms.Length < payload.RawBytes.Length)
            {
                int n = await stream.ReadAsync(buf);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }
            received = ms.ToArray();
        });

        try
        {
            var transport = new TcpCutterTransport();
            var config = new ConnectionProfile
            {
                Type = "TCP",
                IpAddress = "127.0.0.1",
                Port = port
            };

            var sendResult = await transport.SendRawAsync(config, payload.RawBytes, responseWaitMs: 150);
            Assert.True(sendResult.Success, sendResult.Message);
            Assert.Equal(payload.RawBytes.Length, sendResult.BytesSent);

            await serverTask;
            Assert.Equal(payload.RawBytes, received);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task TcpTransport_CapturesCutterReplyBytes()
    {
        byte[] expectedReply = Encoding.ASCII.GetBytes("READY\r\n").Concat(new byte[] { 0x06 }).ToArray();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf);
            await stream.WriteAsync(expectedReply);
            await stream.FlushAsync();
        });

        try
        {
            var payload = HardcodedPltGenerator.GenerateSquare50x50WithOvercut();
            var transport = new TcpCutterTransport();
            var config = new ConnectionProfile
            {
                Type = "TCP",
                IpAddress = "127.0.0.1",
                Port = port
            };

            var result = await transport.SendRawAsync(config, payload.RawBytes, responseWaitMs: 1000);
            Assert.True(result.Success, result.Message);
            Assert.Equal(expectedReply, result.ResponseBytes);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }
}
