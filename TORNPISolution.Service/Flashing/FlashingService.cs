using System.Collections.Concurrent;
using System.Diagnostics;
using TORNPISolution.Interface;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Flashing
{
    /// <summary>
    /// 状态回调在采集线程上直接调用，与测试执行那边同一套约定：界面自己 marshal 回 UI 线程。
    /// </summary>
    public class FlashingService : IFlashingService
    {
        private readonly IFlashingConfigService _configService;
        private readonly ILogService _log;

        // 每路的取消闸：调用方的 ct 管整轮（页面上的"停止"），每路再各挂一个 linked 的（卡片右键只停这一路）。
        // 键里带上动作：All 开了时间切换时 Flash 段和主控段同时在跑，同一个通道号会各挂一把闸，只按通道号存就会互相覆盖、收尾还会把别人正用的闸拆掉。
        // 闸由发起那一轮自己登记、自己拆，别轮碰不到；界面用 FlashRunState 挡着不会有两轮同动作并行。
        private readonly ConcurrentDictionary<(FlashAction, int), CancellationTokenSource> _channelCts = new();

        /// <summary>主控自动复位（固高 IO 卡的 DO）：卡本身是整机测试共用的单例，这里只是烧录这一侧的用法</summary>
        private readonly GoogolMcuResetter _resetter = new();

        public FlashingService(IFlashingConfigService configService, ILogService? log = null)
        {
            _configService = configService ?? throw new ArgumentNullException(nameof(configService));
            _log = log ?? new LogService(nameof(FlashingService));
        }

        /// <summary>烧主控段前初始化"自动复位"要用的固高 IO 卡：没勾自动复位直接返回 null（人工按复位，什么都不用做）。</summary>
        public async Task<string?> PrepareMcuResetAsync(CancellationToken ct = default)
        {
            var config = _configService.Load();
            // 多通道烧录器按自己的协议逐通道复位，不靠固高 IO 卡；不用为它初始化卡
            if (config.Freqchip.Mode == FreqchipFlashMode.Burner) return null;
            if (!config.UseGoogolReset) return null;
            return await _resetter.PrepareAsync(ct).ConfigureAwait(false);
        }

        /// <summary>停这一路：它在几个段里各挂一把闸就都拉掉（并行时右键停通道 3，不能只停到其中一段）。</summary>
        public void CancelChannel(int channel)
        {
            var gates = _channelCts
                .Where(pair => pair.Key.Item2 == channel)
                .Select(pair => (pair.Key, pair.Value))
                .ToList();

            if (gates.Count == 0)
            {
                _log.Info($"收到停止通道 {channel} 的请求，但本轮没有这一路在跑（已落定或本来没参与）");
                return;
            }

            foreach (var (key, source) in gates)
            {
                try
                {
                    source.Cancel();
                    _log.Warn($"已请求停止通道 {channel} 的{key.Item1.ToDisplayText()}：这一路收尾，其余不受影响");
                }
                catch (ObjectDisposedException)
                {
                    // 正好撞上那一轮收尾把闸拆了：它已经跑完了，不用再停
                }
            }
        }

        public async Task<IReadOnlyList<ChannelFlashReport>> RunRoundAsync(
            FlashAction action,
            IReadOnlyList<int>? channels,
            Action<ChannelFlashReport>? onChannelUpdate,
            CancellationToken ct = default)
        {
            var config = _configService.Load();

            // 主控改走一拖多通道烧录器时是另一个形态：一个 COM 控全部通道、一条命令批量烧，单独一条收口
            if (action == FlashAction.FreqchipMcu && config.Freqchip.Mode == FreqchipFlashMode.Burner)
                return await RunSlqRoundAsync(config, channels, onChannelUpdate, ct).ConfigureAwait(false);

            // 本轮的闸挂在方法自己的局部变量上，不存字段：并行两段会各自进来一次，共用字段会把前一段的令牌换成后一段的
            using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var roundToken = roundCts.Token;
            var gates = new List<(FlashAction, int, CancellationTokenSource)>();
            try
            {
                var works = PlanChannels(config, action, channels);
                if (works.Count == 0)
                {
                    _log.Warn($"本轮{action.ToDisplayText()}没有可烧的通道：通道清单为空、这些通道都没启用、或点的编号不在清单里");
                    return Array.Empty<ChannelFlashReport>();
                }

                var runnable = Precheck(action, config, works, onChannelUpdate);
                if (runnable.Count == 0)
                {
                    _log.Error($"本轮{action.ToDisplayText()}没有任何一路通过预检，逐路原因见各通道明细");
                    return Snapshot(works, action);
                }

                // 一路一个 linked 闸：先给每路配好，再并发开跑，不然右键停第 3 路时会连带把其余七路一起打断
                foreach (var work in runnable)
                {
                    var gate = CancellationTokenSource.CreateLinkedTokenSource(roundToken);
                    gates.Add((action, work.Channel, gate));
                    _channelCts[(action, work.Channel)] = gate;
                }

                await Task.WhenAll(runnable.Zip(gates, (work, gate) =>
                    RunChannelAsync(work, action, config, onChannelUpdate, gate.Item3.Token))).ConfigureAwait(false);

                var reports = Snapshot(works, action);
                _log.Info($"本轮{action.ToDisplayText()}结束：成功 {reports.Count(r => r.Success == true)}/{reports.Count}，" +
                          $"失败 {reports.Count(r => r.Success == false)}");
                return reports;
            }
            finally
            {
                // 闸必须在返回前拆掉：下一轮重建时不留旧令牌，否则上一轮被停的那路会把新一轮一起停掉。只拆自己登记的那几把
                foreach (var (actionKey, channel, source) in gates)
                {
                    _channelCts.TryRemove((actionKey, channel), out _);
                    source.Dispose();
                }
            }
        }

        // ==================== 多通道烧录器（slq.exe）一轮 ====================

        /// <summary>
        /// 一拖多通道烧录器一轮：一个 COM 控全部通道，起一条 slq burn 命令批量烧，
        /// 把工具回报的每通道结果/进度映射成统一快照。单进程，所以取消是整批停（右键停任一路即停整批）。
        /// </summary>
        private async Task<IReadOnlyList<ChannelFlashReport>> RunSlqRoundAsync(
            FlashingConfig config, IReadOnlyList<int>? channels,
            Action<ChannelFlashReport>? notify, CancellationToken ct)
        {
            using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = roundCts.Token;
            var gates = new List<(FlashAction, int, CancellationTokenSource)>();

            var works = PlanChannels(config, FlashAction.FreqchipMcu, channels);
            if (works.Count == 0)
            {
                _log.Warn("本轮烧主控（多通道烧录器）没有可烧的通道：清单为空、这些通道都没启用、或编号不在清单里");
                return Array.Empty<ChannelFlashReport>();
            }

            var want = works.Select(w => w.Channel).ToList();
            var problem = SlqBurner.CheckArguments(config.Freqchip.Slq, want.Count);
            if (problem != null)
            {
                foreach (var work in works)
                {
                    work.State.Trace.Add($"[{Now()}] 预检不通过：{problem}");
                    Finish(work, FlashResult.Fail(problem), notify);
                }
                return Snapshot(works, FlashAction.FreqchipMcu);
            }

            try
            {
                // 单进程烧全部通道：每路登记同一把闸，停任一路即停整批
                foreach (var work in works)
                {
                    _channelCts[(FlashAction.FreqchipMcu, work.Channel)] = roundCts;
                    gates.Add((FlashAction.FreqchipMcu, work.Channel, roundCts));
                    Mark(work, FlashStage.SelfChecking, "启动多通道烧录器（导入/握手）", notify);
                }

                var byChannel = works.ToDictionary(w => w.Channel);
                var wanted = want.ToHashSet();
                var burner = new SlqBurner(config.Freqchip, _log);

                IReadOnlyList<SlqChannelOutcome> outcomes;
                try
                {
                    outcomes = await burner.BurnAsync(
                        want,
                        (channel, stage, percent, detail) =>
                        {
                            if (!wanted.Contains(channel) || !byChannel.TryGetValue(channel, out var work)) return;
                            var changed = work.State.Stage != stage;
                            work.State.Stage = stage;
                            work.State.Percent = percent;
                            work.State.Detail = detail;
                            if (changed) work.State.Trace.Add($"[{Now()}] {detail}");
                            Push(work, notify);
                        },
                        line =>
                        {
                            // 一条命令里的原始输出不分通道，落到每一路的报文里，现场只看某一路时也有全文
                            foreach (var work in works) work.State.RawOutput.Add(line);
                        },
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;   // 取消照常往上抛，由界面统一收尾（mark canceled）
                }
                catch (Exception ex)
                {
                    // 起进程失败等异常不能把整轮当成"取消"：按逐路失败记，现场能看到真因
                    _log.Error($"多通道烧录器异常：{ex.Message}", ex);
                    outcomes = works
                        .Select(w => new SlqChannelOutcome(w.Channel, false, $"多通道烧录器异常：{ex.Message}", 0, FlashStage.Failed))
                        .ToList();
                }

                var outcomeByChannel = outcomes.ToDictionary(o => o.Channel);
                foreach (var work in works)
                {
                    if (!outcomeByChannel.TryGetValue(work.Channel, out var outcome))
                    {
                        Finish(work, FlashResult.Fail("多通道烧录器没有返回这一路的结果",
                            0, FlashStage.Failed, work.State.Trace.ToArray()), notify);
                        continue;
                    }

                    Finish(work, outcome.Success
                        ? FlashResult.Ok(outcome.Message, work.State.Trace.ToArray())
                        : FlashResult.Fail(outcome.Message, outcome.ErrorCode, FlashStage.Failed, work.State.Trace.ToArray()), notify);
                }

                var reports = Snapshot(works, FlashAction.FreqchipMcu);
                _log.Info($"本轮烧主控（多通道烧录器）结束：成功 {reports.Count(r => r.Success == true)}/{reports.Count}，" +
                          $"失败 {reports.Count(r => r.Success == false)}");
                return reports;
            }
            finally
            {
                // roundCts 多路共用，只在这里拆字典引用；令牌本身由 using 释放
                foreach (var (actionKey, channel, _) in gates)
                    _channelCts.TryRemove((actionKey, channel), out _);
            }
        }

        // ==================== 本轮范围与预检 ====================

        /// <summary>按通道号取这一路的参数：清单顺序就是通道号（第一行是通道 1），没点名通道就取清单里的全部行；点名了但清单里没有的编号只记日志、不静默丢掉（界面点的通道号与清单行号对不上时，静默跳过会让人以为软件漏烧）。</summary>
        private List<ChannelWork> PlanChannels(FlashingConfig config, FlashAction action, IReadOnlyList<int>? channels)
        {
            var wanted = channels is { Count: > 0 } ? channels.ToHashSet() : null;
            var works = new List<ChannelWork>();

            for (var index = 0; index < config.Channels.Count; index++)
            {
                var channel = index + 1;
                var settings = config.Channels[index];

                if (wanted != null)
                {
                    if (!wanted.Remove(channel)) continue;
                }

                var work = new ChannelWork(channel, settings.Name, settings, action);
                // 本轮这一路实际用哪个口，建工作项时就定下来：预检不通过的路也要能在记录里查到当时配的是哪个口
                work.State.Port = (action == FlashAction.WizProFlash
                    ? settings.WizProPortName
                    : action == FlashAction.FreqchipMcu && config.Freqchip.Mode == FreqchipFlashMode.Burner
                        ? config.Freqchip.Slq.PortName
                        : settings.FreqchipPortName)?.Trim() ?? string.Empty;
                works.Add(work);
            }

            if (wanted is { Count: > 0 })
                foreach (var missing in wanted)
                    _log.Warn($"通道 {missing} 不在烧录清单里（清单只有 {config.Channels.Count} 行），本轮跳过它");

            return works;
        }

        /// <summary>开烧前逐路检查参数，不通过的直接标失败、不参与后面的烧写：放过去只会得到一句握手超时或打不开串口，配置填错现场查半天。</summary>
        private List<ChannelWork> Precheck(
            FlashAction action, FlashingConfig config, IReadOnlyList<ChannelWork> works, Action<ChannelFlashReport>? notify)
        {
            var runnable = new List<ChannelWork>();
            foreach (var work in works)
            {
                var problem = CheckChannel(action, config, work.Settings);
                if (problem == null)
                {
                    runnable.Add(work);
                    continue;
                }

                work.State.Trace.Add($"[{Now()}] 预检不通过：{problem}");
                Finish(work, FlashResult.Fail(problem), notify);
            }

            return runnable;
        }

        private static string? CheckChannel(FlashAction action, FlashingConfig config, FlashChannelSettings settings)
        {
            if (action == FlashAction.WizProFlash)
                return string.IsNullOrWhiteSpace(settings.WizProPortName)
                    ? "这一路没配烧录器串口（WizProPortName）"
                    : null;

            // 多通道烧录器是单 COM 全局校验，不看每路的 FreqchipPortName（那套校验在 RunSlqRoundAsync 里统一做）
            if (config.Freqchip.Mode == FreqchipFlashMode.Burner) return null;

            if (string.IsNullOrWhiteSpace(settings.FreqchipPortName))
                return "这一路没配主控烧录串口（FreqchipPortName）";

            return FreqchipFlasher.CheckArguments(config.Freqchip, settings.FreqchipPortName);
        }

        // ==================== 每路并发 ====================

        /// <summary>单路的全部异常都收在这里：一条路的失败不能把整轮的 WhenAll 打断。</summary>
        private async Task RunChannelAsync(
            ChannelWork work, FlashAction action, FlashingConfig config, Action<ChannelFlashReport>? notify, CancellationToken ct)
        {
            work.State.Timer = Stopwatch.StartNew();
            try
            {
                var result = action == FlashAction.WizProFlash
                    ? await ProgramWizAsync(work, config.WizPro, notify, ct).ConfigureAwait(false)
                    : await ProgramFreqchipAsync(
                        work, config.Freqchip, ResetActionFor(work, config), notify, ct).ConfigureAwait(false);

                Finish(work, result, notify);
            }
            catch (OperationCanceledException)
            {
                Finish(work, FlashResult.Canceled(work.State.Trace.ToArray()), notify);
            }
            catch (Exception ex)
            {
                _log.Error($"{work.Name} 烧录异常：{ex.Message}");
                Finish(work, FlashResult.Fail(ex.Message), notify);
            }
        }

        private async Task<FlashResult> ProgramWizAsync(
            ChannelWork work, WizProFlashSettings settings, Action<ChannelFlashReport>? notify, CancellationToken ct)
        {
            var port = work.Settings.WizProPortName?.Trim() ?? string.Empty;
            using var programmer = new WizProProgrammer(work.Channel, port, settings, _log);

            await programmer.OpenAsync(ct).ConfigureAwait(false);
            work.State.Trace.Add($"[{Now()}] 串口 {port} 已打开");

            // 工程数据由厂商上位机下载，本程序不参与，烧录器内部是哪一版没人知道：
            // 默认每路先问一次 REST 自检，否则它可能把残留数据烧完并回成功码，等于整批假合格。
            // 不勾自检就直接发 APRG——省掉一次自检等待，代价是内部数据版本得人工保证。
            if (settings.SelfCheckBeforeProgram)
            {
                Mark(work, FlashStage.SelfChecking, "烧录器自检", notify);

                bool passed;
                try
                {
                    passed = await programmer.SelfCheckAsync(ct).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    return FlashResult.Fail($"烧录器自检超时：{ex.Message}", 0, FlashStage.SelfChecking);
                }

                if (!passed)
                    return FlashResult.Fail("烧录器自检不通过：内部工程数据异常，要用厂商上位机重新下载", 0, FlashStage.SelfChecking);
            }
            else
            {
                work.State.Trace.Add($"[{Now()}] 已跳过烧录器自检（SelfCheckBeforeProgram=false）：请确认烧录器内部工程数据就是当轮版本，否则 0xB1 类失败无法区分是数据还是芯片问题");
                _log.Warn($"{work.Name} 已跳过烧录器自检，建议在烧录配置里勾上 SelfCheckBeforeProgram，或启用版本一致性检查并填写版本基准");
            }

            // 版本一致性检查的状态无论自检开不开都要在通道明细里写清楚，现场排查才知道有没有在比对
            var versionCheckEnabled = settings.EnableVersionConsistencyCheck;
            var baseline = settings.VersionBaselineChecksumHex?.Trim() ?? string.Empty;
            if (!versionCheckEnabled)
            {
                work.State.Trace.Add($"[{Now()}] 未启用版本一致性检查：状态帧 0x10 的校验和只记入报文，不影响烧写结论");
            }
            else if (string.IsNullOrWhiteSpace(baseline))
            {
                work.State.Trace.Add($"[{Now()}] 已启用版本一致性检查，但未配置版本基准（VersionBaselineChecksumHex 为空）：烧写结束只告警放行，不自动建立基准");
                _log.Warn($"{work.Name} 已启用版本一致性检查，但未配置版本基准（VersionBaselineChecksumHex 为空），无法对比");
            }
            else
            {
                work.State.Trace.Add($"[{Now()}] 已启用版本一致性检查：基准 {baseline}，烧写结束时与状态帧 0x10 返回的校验和对比");
                _log.Info($"{work.Name} 版本一致性检查已启用，基准 {baseline}");
            }

            var result = await programmer.ProgramAsync(ProgressFor(work, notify), ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(programmer.LastVersionCheckNote))
                work.State.Trace.Add($"[{Now()}] {programmer.LastVersionCheckNote}");
            return result;
        }

        /// <summary>主控段一路：起命令行工具烧这一路。</summary>
        /// <param name="onWaitingReset">工具报 Ready、需要芯片复位那一刻要做的动作（勾了固高自动复位就是把目标 DO 拉低并保持）；为空表示等人工按复位</param>
        private async Task<FlashResult> ProgramFreqchipAsync(
            ChannelWork work, FreqchipFlashSettings settings, Func<string?>? onWaitingReset,
            Action<ChannelFlashReport>? notify, CancellationToken ct)
        {
            var port = work.Settings.FreqchipPortName?.Trim() ?? string.Empty;
            using IFreqchipFlasher flasher = new FreqchipFlasher(work.Channel, port, settings, _log);

            Mark(work, FlashStage.WaitingReset, "启动烧录工具", notify);
            return await flasher.FlashAsync(ProgressFor(work, notify), onWaitingReset, ct,
                line =>
                {
                    work.State.RawOutput.Add(line);
                    Push(work, notify);
                }).ConfigureAwait(false);
        }

        /// <summary>
        /// 这一路的自动复位动作：没勾固高或卡没开成返回 null，工具那边就等人工按复位键。
        /// 包一层的目的是把复位这一下记进明细——现场只看结果分不清这一路是程序拉的 DO 还是人按的，出握手超时时无从下手。
        /// </summary>
        private Func<string?>? ResetActionFor(ChannelWork work, FlashingConfig config)
        {
            var pulse = _resetter.ResetterFor(config, work.Channel);
            if (pulse == null) return null;

            return () =>
            {
                var problem = pulse();
                work.State.Trace.Add(problem == null
                    ? $"[{Now()}] 固高 IO 卡已把这一路 DO 拉低并保持"
                    : $"[{Now()}] 固高复位没成：{problem}，这一路退回人工按复位键");
                _log.Info($"{work.Name} 主控自动复位：{(problem ?? "DO 已拉低并保持")}");
                return problem;
            };
        }

        // ==================== 状态推进与上报 ====================

        private IProgress<FlashProgress> ProgressFor(ChannelWork work, Action<ChannelFlashReport>? notify)
            => new DirectProgress(p =>
            {
                var changed = work.State.Stage != p.Stage;
                work.State.Stage = p.Stage;
                work.State.Percent = p.Percent;
                work.State.Detail = p.Detail;

                // 只在阶段真的换了一步时记时间线：握手倒计时每 200ms 刷一次，全记进去明细就没法看了
                if (changed) work.State.Trace.Add($"[{Now()}] {p.Detail}");
                Push(work, notify);
            });

        private void Mark(ChannelWork work, FlashStage stage, string detail, Action<ChannelFlashReport>? notify)
        {
            work.State.Stage = stage;
            work.State.Detail = detail;
            work.State.Trace.Add($"[{Now()}] {detail}");
            Push(work, notify);
        }

        private void Finish(ChannelWork work, FlashResult result, Action<ChannelFlashReport>? notify)
        {
            work.State.Timer?.Stop();
            work.State.Result = result;
            work.State.Stage = result.Stage;
            work.State.Detail = result.Message;
            if (result.Success) work.State.Percent = 100;

            work.State.Trace.Add($"[{Now()}] {(result.Success ? "成功" : "未通过")}：{result.Message}");
            _log.Info($"{work.Name} {work.Action.ToDisplayText()} {(result.Success ? "PASS" : "FAIL")}，" +
                      $"耗时 {work.State.Elapsed.TotalSeconds:0.#}s");
            Push(work, notify);
        }

        private static void Push(ChannelWork work, Action<ChannelFlashReport>? notify)
            => notify?.Invoke(work.State.ToReport(work.Channel, work.Name, work.Action));

        private static List<ChannelFlashReport> Snapshot(IReadOnlyList<ChannelWork> works, FlashAction action)
            => works.Select(w => w.State.ToReport(w.Channel, w.Name, action)).ToList();

        private static string Now() => DateTime.Now.ToString("HH:mm:ss.fff");

        /// <summary>一路本轮的可变状态：对外只发不可变快照，见 <see cref="ChannelFlashReport"/></summary>
        private sealed class ChannelState
        {
            public FlashStage Stage { get; set; } = FlashStage.Idle;
            public int Percent { get; set; } = -1;
            public string Detail { get; set; } = "等待开始";
            public string Port { get; set; } = string.Empty;
            public FlashResult? Result { get; set; }
            public List<string> Trace { get; } = new();
            public List<string> RawOutput { get; } = new();
            public Stopwatch? Timer { get; set; }

            public TimeSpan Elapsed => Timer?.Elapsed ?? TimeSpan.Zero;

            public ChannelFlashReport ToReport(int channel, string name, FlashAction action) => new(
                channel, name, Port, action, Stage, Percent, Detail, Result, Trace.ToArray(), Elapsed, RawOutput.ToArray());
        }

        private sealed class ChannelWork(int channel, string name, FlashChannelSettings settings, FlashAction action)
        {
            public int Channel { get; } = channel;
            public string Name { get; } = name;
            public FlashChannelSettings Settings { get; } = settings;
            public FlashAction Action { get; } = action;
            public ChannelState State { get; } = new();
        }

        /// <summary>
        /// 同步转发的进度接收器。不用系统的 Progress&lt;T&gt;：它会 post 到创建时捕获的同步上下文，
        /// 八条路并发时更新会乱序、也不保证在通道结束前跑完，界面就可能拿上一条的进度盖掉这一条的结论。
        /// </summary>
        private sealed class DirectProgress(Action<FlashProgress> handler) : IProgress<FlashProgress>
        {
            public void Report(FlashProgress value) => handler(value);
        }
    }
}
