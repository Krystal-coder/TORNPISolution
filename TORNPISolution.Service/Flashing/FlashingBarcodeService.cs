using TORNPISolution.Interface;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Flashing
{
    public class FlashingBarcodeService : IFlashingBarcodeService
    {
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

            var invalid = channels
                .Where(channel => channel is < 1 or > 8)
                .Distinct()
                .Select(channel => new BarcodeScanResult(channel, string.Empty, Error: "通道号超出 1～8"))
                .ToArray();

            // 按每台读码器配置的通道号反查：请求的通道归哪台相机、是该相机的第 1 个还是第 2 个条码
            var targets = new List<(int Channel, int ReaderIndex, int IndexInReader)>();
            var unmapped = new List<BarcodeScanResult>();
            foreach (var channel in channels.Where(channel => channel is >= 1 and <= 8).Distinct().OrderBy(channel => channel))
            {
                var mapped = FindChannel(config, channel);
                if (mapped == null)
                    unmapped.Add(new BarcodeScanResult(channel, string.Empty, Error: "未配置对应的读码器"));
                else
                    targets.Add((channel, mapped.Value.ReaderIndex, mapped.Value.IndexInReader));
            }

            var groups = targets.GroupBy(target => target.ReaderIndex);
            var collected = await Task.WhenAll(groups.Select(group =>
                ReadGroupAsync(group.Key, group.ToArray(), config, ct))).ConfigureAwait(false);

            return invalid.Concat(unmapped)
                .Concat(collected.SelectMany(results => results))
                .OrderBy(result => result.Channel)
                .ToArray();
        }

        /// <summary>按配置找通道归哪台读码器：第 1 个通道对应该相机读到的第 1 个条码（IndexInReader=0），第 2 个对应第 2 个</summary>
        private static (int ReaderIndex, int IndexInReader)? FindChannel(InstrumentConnectionConfig config, int channel)
        {
            for (var readerIndex = 0; readerIndex < config.BarcodeReaders.Count; readerIndex++)
            {
                var (first, second) = config.BarcodeReaders[readerIndex].ResolveChannels(readerIndex);
                if (first == channel) return (readerIndex, 0);
                if (second == channel) return (readerIndex, 1);
            }
            return null;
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
            var wanted = targets.Select(target => target.Channel).ToHashSet();
            IBarcodeReader? reader = null;
            try
            {
                reader = _readerFactory(settings, _log);
                await reader.OpenAsync(ct).ConfigureAwait(false);
                // 两种回包都支持：带「通道号#条码」前缀的按前缀落到通道；不带前缀的按本台第 1/2 条顺序落到配置通道
                Dictionary<int, string>? channelCodes = null;
                List<string>? orderedCodes = null;
                for (var round = 0; round < TriggerRounds; round++)
                {
                    var roundChannels = new Dictionary<int, string>();
                    var roundOrdered = new List<string>();
                    void Collect(string? reply)
                    {
                        if (string.IsNullOrWhiteSpace(reply)) return;
                        if (reply.Contains("NoRead", StringComparison.OrdinalIgnoreCase)) return;
                        if (TryParseChannelReply(reply, out var channel, out var code))
                        {
                            if (wanted.Contains(channel) && !roundChannels.ContainsKey(channel))
                                roundChannels[channel] = code;
                            return;
                        }
                        AddFresh(roundOrdered, reply);
                    }
                    bool Complete()
                        => targets.All(target => roundChannels.ContainsKey(target.Channel))
                           || (roundChannels.Count == 0 && roundOrdered.Count >= expected);

                    var firstCode = await reader.ScanAsync(ct: ct).ConfigureAwait(false);
                    if (firstCode == null) continue;
                    Collect(firstCode);
                    while (!Complete())
                    {
                        var nextCode = await reader.ReadAsync(ct: ct).ConfigureAwait(false);
                        if (nextCode == null) break;
                        Collect(nextCode);
                    }

                    if (Complete())
                    {
                        channelCodes = roundChannels;
                        orderedCodes = roundOrdered;
                        break;
                    }

                    if (round < TriggerRounds - 1)
                        _log.Info($"{readerName} 本轮只收到 {roundChannels.Count + roundOrdered.Count}/{expected} 条，第 {round + 2} 轮重新触发补扫");
                }

                return targets.Select(target =>
                {
                    string? code = null;
                    if (channelCodes != null && channelCodes.TryGetValue(target.Channel, out var mapped))
                        code = mapped;
                    else if (orderedCodes != null && target.IndexInReader < orderedCodes.Count)
                        code = orderedCodes[target.IndexInReader];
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

        /// <summary>解析「通道号#条码」回包（如 3#TOR11A_261212_0460），通道号须在 1～8</summary>
        private static bool TryParseChannelReply(string reply, out int channel, out string code)
        {
            channel = 0;
            code = string.Empty;
            var hash = reply.IndexOf('#');
            if (hash <= 0) return false;
            if (!int.TryParse(reply.AsSpan(0, hash).Trim(), out var parsed) || parsed is < 1 or > 8) return false;
            var value = reply[(hash + 1)..].Trim();
            if (value.Length == 0) return false;
            channel = parsed;
            code = value;
            return true;
        }

        private static void AddFresh(List<string> codes, string? code)
        {
            if (!string.IsNullOrWhiteSpace(code) && !codes.Contains(code, StringComparer.OrdinalIgnoreCase))
                codes.Add(code);
        }
    }
}
