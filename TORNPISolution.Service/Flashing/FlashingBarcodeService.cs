using TORNPISolution.Interface;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Flashing
{
    public class FlashingBarcodeService : IFlashingBarcodeService
    {
        private const int ChannelsPerReader = 2;
        private const int TriggerRounds = 3;

        private readonly IInstrumentConfigService _configService;
        private readonly ILogService _log;
        private readonly Func<HikBarcodeReaderSettings, ILogService?, IBarcodeReader> _readerFactory;

        public FlashingBarcodeService(
            IInstrumentConfigService configService,
            ILogService? log = null,
            Func<HikBarcodeReaderSettings, ILogService?, IBarcodeReader>? readerFactory = null)
        {
            _configService = configService;
            _log = log ?? new LogService(nameof(FlashingBarcodeService));
            _readerFactory = readerFactory ?? ((settings, logger) => new HikBarcodeReader(settings, logger));
        }

        public async Task<IReadOnlyList<BarcodeScanResult>> ScanAsync(
            IReadOnlyList<int> channels,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var config = _configService.Load();
            var targets = channels
                .Where(channel => channel is >= 1 and <= 8)
                .Distinct()
                .Select(channel => (Channel: channel, ReaderIndex: (channel - 1) / ChannelsPerReader,
                    IndexInReader: (channel - 1) % ChannelsPerReader))
                .OrderBy(target => target.Channel)
                .ToArray();

            var invalid = channels
                .Where(channel => channel is < 1 or > 8)
                .Distinct()
                .Select(channel => new BarcodeScanResult(channel, string.Empty, Error: "通道号超出 1～8"))
                .ToArray();

            var groups = targets.GroupBy(target => target.ReaderIndex);
            var collected = await Task.WhenAll(groups.Select(group =>
                ReadGroupAsync(group.Key, group.ToArray(), config, ct))).ConfigureAwait(false);

            return invalid.Concat(collected.SelectMany(results => results))
                .OrderBy(result => result.Channel)
                .ToArray();
        }

        private async Task<IReadOnlyList<BarcodeScanResult>> ReadGroupAsync(
            int readerIndex,
            IReadOnlyList<(int Channel, int ReaderIndex, int IndexInReader)> targets,
            InstrumentConnectionConfig config,
            CancellationToken ct)
        {
            var settings = readerIndex < config.BarcodeReaders.Count
                ? config.BarcodeReaders[readerIndex]
                : null;
            var readerName = settings?.Name ?? $"读码器{readerIndex + 1}";
            if (settings == null)
                return Failure(targets, readerName, "未配置对应的读码器");
            if (!settings.Enabled)
                return Failure(targets, readerName, "对应的读码器未启用");

            var expected = targets.Max(target => target.IndexInReader) + 1;
            IBarcodeReader? reader = null;
            try
            {
                reader = _readerFactory(settings, _log);
                await reader.OpenAsync(ct).ConfigureAwait(false);
                var codes = new List<string>();
                for (var round = 0; round < TriggerRounds; round++)
                {
                    var roundCodes = new List<string>();
                    var firstCode = await reader.ScanAsync(ct: ct).ConfigureAwait(false);
                    if (firstCode == null) continue;
                    AddFresh(roundCodes, firstCode);
                    while (roundCodes.Count < expected)
                    {
                        var nextCode = await reader.ReadAsync(ct: ct).ConfigureAwait(false);
                        if (nextCode == null) break;
                        AddFresh(roundCodes, nextCode);
                    }

                    if (roundCodes.Count == expected)
                    {
                        codes = roundCodes;
                        break;
                    }

                    if (round < TriggerRounds - 1)
                        _log.Info($"{readerName} 本轮只收到 {roundCodes.Count}/{expected} 条，第 {round + 2} 轮重新触发补扫");
                }

                return targets.Select(target =>
                {
                    var code = target.IndexInReader < codes.Count ? codes[target.IndexInReader] : null;
                    return new BarcodeScanResult(target.Channel, readerName, code,
                        code == null ? $"未读到第 {target.IndexInReader + 1} 个产品条码" : null);
                }).ToArray();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error($"{readerName} 烧录扫码失败：{ex.Message}");
                return Failure(targets, readerName, ex.Message);
            }
            finally
            {
                if (reader != null)
                {
                    try { await reader.CloseAsync().ConfigureAwait(false); }
                    catch (Exception ex) { _log.Warn($"{readerName} 关闭连接异常：{ex.Message}"); }
                    finally { reader.Dispose(); }
                }
            }
        }

        private static IReadOnlyList<BarcodeScanResult> Failure(
            IReadOnlyList<(int Channel, int ReaderIndex, int IndexInReader)> targets,
            string readerName,
            string error)
            => targets.Select(target => new BarcodeScanResult(target.Channel, readerName, Error: error)).ToArray();

        private static void AddFresh(List<string> codes, string? code)
        {
            if (!string.IsNullOrWhiteSpace(code) && !codes.Contains(code, StringComparer.OrdinalIgnoreCase))
                codes.Add(code);
        }
    }
}
