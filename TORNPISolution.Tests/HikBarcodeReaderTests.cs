using System.Net;
using System.Net.Sockets;
using System.Text;
using TORNPISolution.Service;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;
using Xunit;

namespace TORNPISolution.Tests;

public class HikBarcodeReaderTests
{
    [Fact]
    public async Task FallbackToTriggerPortReadsChannelPrefixedReplies()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int triggerPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        int closedPort = ClosedPort();

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[64];
            await stream.ReadAsync(buffer);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("3#CODE3\r\n4#CODE4\r\n"));
            await Task.Delay(200);
        });

        var settings = new HikBarcodeReaderSettings
        {
            Name = "读码器1",
            IpAddress = "127.0.0.1",
            Port = closedPort,
            TriggerPort = triggerPort,
            ConnectTimeoutMs = 1000,
            ReadTimeoutMs = 1000,
            InteractionRequestText = "hello",
            InteractionReplyText = "world",
        };
        using var reader = new HikBarcodeReader(settings, new LogService("Tests"));
        await reader.OpenAsync();

        Assert.Equal("3#CODE3", await reader.ScanAsync());
        Assert.Equal("4#CODE4", await reader.ReadAsync());

        await reader.CloseAsync();
        listener.Stop();
        await server;
    }

    [Fact]
    public async Task SemicolonResultFormatStillWorksOnTwoPorts()
    {
        var resultListener = new TcpListener(IPAddress.Loopback, 0);
        var triggerListener = new TcpListener(IPAddress.Loopback, 0);
        resultListener.Start();
        triggerListener.Start();
        int resultPort = ((IPEndPoint)resultListener.LocalEndpoint).Port;
        int triggerPort = ((IPEndPoint)triggerListener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            using var resultClient = await resultListener.AcceptTcpClientAsync();
            using var triggerClient = await triggerListener.AcceptTcpClientAsync();
            var buffer = new byte[64];
            await triggerClient.GetStream().ReadAsync(buffer);
            await resultClient.GetStream().WriteAsync(Encoding.ASCII.GetBytes("\r\nCODE-A;\r\nCODE-B;"));
            await Task.Delay(200);
        });

        var settings = new HikBarcodeReaderSettings
        {
            Name = "读码器1",
            IpAddress = "127.0.0.1",
            Port = resultPort,
            TriggerPort = triggerPort,
            ConnectTimeoutMs = 1000,
            ReadTimeoutMs = 1000,
            InteractionRequestText = "",
        };
        using var reader = new HikBarcodeReader(settings, new LogService("Tests"));
        await reader.OpenAsync();

        Assert.Equal("CODE-A", await reader.ScanAsync());
        Assert.Equal("CODE-B", await reader.ReadAsync());

        await reader.CloseAsync();
        resultListener.Stop();
        triggerListener.Stop();
        await server;
    }

    private static int ClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
