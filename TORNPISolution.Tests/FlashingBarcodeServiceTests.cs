using TORNPISolution.Interface;
using TORNPISolution.Service;
using TORNPISolution.Service.Devices;
using TORNPISolution.Service.Flashing;
using TORNPISolution.Share.Models;
using Xunit;

namespace TORNPISolution.Tests;

public class FlashingBarcodeServiceTests
{
    [Fact]
    public async Task FourReadersMapToFixedChannelPairs()
    {
        var config = Config();
        var service = Service(config, (settings, _) => new Reader(settings,
            $"{settings.Name}-A", $"{settings.Name}-B"));

        var results = await service.ScanAsync(new[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8 }, results.Select(r => r.Channel));
        Assert.Equal(new[]
        {
            "读码器1-A", "读码器1-B", "读码器2-A", "读码器2-B",
            "读码器3-A", "读码器3-B", "读码器4-A", "读码器4-B"
        }, results.Select(r => r.Barcode));
        Assert.All(results, r => Assert.Null(r.Error));
    }

    [Fact]
    public async Task SecondChannelUsesSecondCodeFromItsReader()
    {
        var service = Service(Config(), (settings, _) => new Reader(settings,
            $"{settings.Name}-A", $"{settings.Name}-B"));

        var result = Assert.Single(await service.ScanAsync(new[] { 2 }));

        Assert.Equal(2, result.Channel);
        Assert.Equal("读码器1-B", result.Barcode);
    }

    [Fact]
    public async Task DisabledReaderDoesNotPreventOtherReadersFromScanning()
    {
        var config = Config();
        config.BarcodeReaders[1].Enabled = false;
        var service = Service(config, (settings, _) => new Reader(settings,
            $"{settings.Name}-A", $"{settings.Name}-B"));

        var results = (await service.ScanAsync(new[] { 1, 2, 3, 4, 5, 6 })).ToArray();

        Assert.Equal("读码器1-A", results[0].Barcode);
        Assert.Equal("读码器1-B", results[1].Barcode);
        Assert.Null(results[0].Error);
        Assert.Null(results[1].Error);
        Assert.All(results.Skip(2).Take(2), r =>
        {
            Assert.Null(r.Barcode);
            Assert.Contains("未启用", r.Error);
        });
        Assert.Equal("读码器3-A", results[4].Barcode);
        Assert.Equal("读码器3-B", results[5].Barcode);
    }

    [Fact]
    public async Task CustomSwappedChannelsMapCodesToConfiguredChannels()
    {
        var config = Config();
        config.BarcodeReaders[1].FirstChannel = 4;
        config.BarcodeReaders[1].SecondChannel = 3;
        var service = Service(config, (settings, _) => new Reader(settings,
            $"{settings.Name}-A", $"{settings.Name}-B"));

        var results = (await service.ScanAsync(new[] { 3, 4 })).ToArray();

        Assert.Equal(new[] { 3, 4 }, results.Select(r => r.Channel));
        Assert.Equal("读码器2-B", results[0].Barcode);
        Assert.Equal("读码器2-A", results[1].Barcode);
        Assert.All(results, r => Assert.Null(r.Error));
    }

    [Fact]
    public async Task ChannelPrefixedReplyMapsCodesByReportedChannel()
    {
        var config = Config();
        config.BarcodeReaders[1].FirstChannel = 4;
        config.BarcodeReaders[1].SecondChannel = 3;
        var service = Service(config, (settings, _) => settings.Name == "读码器2"
            ? new Reader(settings, "4#码4", "3#码3")
            : new Reader(settings, "1#码1", "2#码2"));

        var results = (await service.ScanAsync(new[] { 1, 2, 3, 4 })).ToArray();

        Assert.Equal(new[] { "码1", "码2", "码3", "码4" }, results.Select(r => r.Barcode));
        Assert.All(results, r => Assert.Null(r.Error));
    }

    [Fact]
    public async Task ChannelNotAssignedToAnyReaderIsReported()
    {
        var config = Config();
        config.BarcodeReaders.RemoveAt(3);
        var service = Service(config, (settings, _) => new Reader(settings,
            $"{settings.Name}-A", $"{settings.Name}-B"));

        var result = Assert.Single(await service.ScanAsync(new[] { 8 }));

        Assert.Equal(8, result.Channel);
        Assert.Null(result.Barcode);
        Assert.Contains("未配置对应的读码器", result.Error);
    }

    [Fact]
    public async Task ReaderFailureIsReportedOnlyForItsOwnChannels()
    {
        var service = Service(Config(), (settings, _) => settings.Name == "读码器2"
            ? throw new InvalidOperationException("相机离线")
            : new Reader(settings, $"{settings.Name}-A", $"{settings.Name}-B"));

        var results = (await service.ScanAsync(new[] { 1, 2, 3, 4 })).ToArray();

        Assert.Equal("读码器1-A", results[0].Barcode);
        Assert.Equal("读码器1-B", results[1].Barcode);
        Assert.All(results.Skip(2), r =>
        {
            Assert.Null(r.Barcode);
            Assert.Contains("相机离线", r.Error);
        });
    }

    [Fact]
    public async Task IncompleteRetryRoundDoesNotContributeCodesToTheNextRound()
    {
        var service = Service(Config(), (settings, _) => settings.Name == "读码器1"
            ? new Reader(settings, "旧-A", (string?)null, "新-A", "新-B")
            : new Reader(settings, $"{settings.Name}-A", $"{settings.Name}-B"));

        var results = (await service.ScanAsync(new[] { 1, 2 })).ToArray();

        Assert.Equal("新-A", results[0].Barcode);
        Assert.Equal("新-B", results[1].Barcode);
        Assert.All(results, r => Assert.Null(r.Error));
    }

    [Fact]
    public async Task ReaderIsDisposedAfterEachCompletedScan()
    {
        Reader? reader = null;
        var service = Service(Config(), (settings, _) => reader = new Reader(settings,
            $"{settings.Name}-A", $"{settings.Name}-B"));

        var results = await service.ScanAsync(new[] { 1, 2 });

        Assert.Equal(2, results.Count);
        Assert.NotNull(reader);
        Assert.True(reader!.Disposed);
    }

    private static InstrumentConnectionConfig Config() => new()
    {
        BarcodeReaders = new List<HikBarcodeReaderSettings>
        {
            new() { Name = "读码器1", IpAddress = "192.168.1.16", Enabled = true },
            new() { Name = "读码器2", IpAddress = "192.168.1.17", Enabled = true },
            new() { Name = "读码器3", IpAddress = "192.168.1.18", Enabled = true },
            new() { Name = "读码器4", IpAddress = "192.168.1.19", Enabled = true },
        }
    };

    private static FlashingBarcodeService Service(
        InstrumentConnectionConfig config,
        Func<HikBarcodeReaderSettings, ILogService?, IBarcodeReader> factory)
        => new(new ConfigService(config), new LogService("Tests"), factory);

    private sealed class ConfigService(InstrumentConnectionConfig config) : IInstrumentConfigService
    {
        public InstrumentConnectionConfig Load() => config;
        public void Save(InstrumentConnectionConfig value) => throw new NotSupportedException();
    }

    private sealed class Reader(HikBarcodeReaderSettings settings, params string?[] codes) : IBarcodeReader
    {
        private readonly Queue<string?> _codes = new(codes);
        public string Name => settings.Name;
        public bool IsOpen { get; private set; }
        public Task OpenAsync(CancellationToken ct = default)
        {
            IsOpen = true;
            return Task.CompletedTask;
        }
        public Task CloseAsync()
        {
            IsOpen = false;
            return Task.CompletedTask;
        }
        public Task<string?> ScanAsync(int? timeoutMs = null, CancellationToken ct = default) => ReadNext();
        public Task<string?> ReadAsync(int? timeoutMs = null, CancellationToken ct = default) => ReadNext();
        public void DiscardPendingResults() { }
        public bool Disposed { get; private set; }
        public void Dispose()
        {
            Disposed = true;
            IsOpen = false;
        }
        private Task<string?> ReadNext() => Task.FromResult(_codes.Count > 0 ? _codes.Dequeue() : null);
    }
}
