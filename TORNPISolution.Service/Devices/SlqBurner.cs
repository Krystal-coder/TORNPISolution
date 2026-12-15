using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TORNPISolution.Interface;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Devices
{
    /// <summary>一路多通道烧录器的最终结果（单条 slq 命令里各通道的结果）</summary>
    public sealed record SlqChannelOutcome(int Channel, bool Success, string Message, int ErrorCode, FlashStage Stage);

    /// <summary>
    /// 一拖多通道烧录器（slq.exe）烧录封装。
    /// 与逐路的 <see cref="FreqchipFlasher"/> 不同：烧录器用**一个 COM** 控全部通道，
    /// 所以这里一次起一条命令 <c>slq burn -p COMx --ch 1,2,3 --core m3 --import --m3 "固件" --json</c>，
    /// 由工具内部完成 握手→导入(CRC 相同自动跳过)→擦除/写入/校验，再按通道回结果。
    /// stdout 是 UTF-8 JSON（成功 <c>{"ok":true,"success":[..],"failed":[..]}</c>；致命错误 <c>{"ok":false,"error":".."}</c>），
    /// 退出码 0 成功 / 1 有通道失败 / 2 参数错 / 3 串口错 / 4 超时；stderr 按「通道 N: XX%」刷进度。
    /// 读到标准错误也照样消费，避免管道写满把工具顶死。
    /// </summary>
    public sealed class SlqBurner
    {
        /// <summary>取不到输出时的轮询节拍（毫秒）</summary>
        private const int PollMs = 200;

        /// <summary>通道进度行：形如「通道 1: 76%」，兼容全角冒号。必须带「通道」前缀，避免把「导入 M3: 10%」误读成通道 3</summary>
        private static readonly Regex ProgressLine =
            new(@"通道\s*(\d+)\s*[:：]\s*(\d+)\s*%", RegexOptions.Compiled);

        private readonly SlqFlashSettings _slq;
        private readonly ILogService _log;

        public SlqBurner(FreqchipFlashSettings settings, ILogService? log = null)
        {
            _ = settings ?? throw new ArgumentNullException(nameof(settings));
            _slq = settings.Slq ?? new SlqFlashSettings();
            _log = log ?? new LogService(nameof(SlqBurner));
        }

        /// <summary>开烧前检查多通道烧录器参数：返回 null 表示没问题，否则是可直接展示给操作人员的错因。</summary>
        public static string? CheckArguments(SlqFlashSettings settings, int channelCount)
        {
            if (channelCount <= 0) return "没有选中要烧的通道";
            if (string.IsNullOrWhiteSpace(settings.ToolPath)) return "没配多通道烧录器工具（slq.exe）路径";
            if (!File.Exists(settings.ToolPath)) return $"多通道烧录器工具不存在：{settings.ToolPath}";
            if (settings.ImportBeforeBurn)
            {
                if (string.IsNullOrWhiteSpace(settings.FirmwarePath)) return "没配烧录器固件（--m3）";
                if (!File.Exists(settings.FirmwarePath)) return $"固件文件不存在：{settings.FirmwarePath}";
            }
            if (string.IsNullOrWhiteSpace(settings.PortName)) return "没配多通道烧录器串口";
            if (settings.BurnTimeoutSeconds < 1) return "烧录器整轮超时需大于 0 秒";
            return null;
        }

        /// <summary>拼命令行参数：路径可能带空格，一律加引号；通道用逗号列表（只烧实际接板的通道）。</summary>
        public static string BuildArguments(SlqFlashSettings settings, IReadOnlyList<int> channels)
        {
            var ch = string.Join(",", channels.Distinct().OrderBy(x => x));
            var core = string.IsNullOrWhiteSpace(settings.Core) ? "m3" : settings.Core.Trim();

            var sb = new StringBuilder();
            sb.Append("burn -p ").Append(settings.PortName.Trim());
            if (settings.BaudRate > 0) sb.Append(" -b ").Append(settings.BaudRate);
            sb.Append(" --ch ").Append(ch);
            sb.Append(" --core ").Append(core);
            if (settings.BurnTimeoutSeconds > 0) sb.Append(" --burn-timeout ").Append(settings.BurnTimeoutSeconds);
            if (settings.ImportBeforeBurn && !string.IsNullOrWhiteSpace(settings.FirmwarePath))
                sb.Append(" --import --m3 \"").Append(settings.FirmwarePath.Trim()).Append('"');
            sb.Append(" --json");
            return sb.ToString();
        }

        /// <summary>
        /// 起一条 slq burn 命令批量烧这些通道，返回每通道最终结果。
        /// onProgress(channel, stage, percent, detail) 会被 stderr 的「通道 N: XX%」实时驱动。
        /// 烧录失败不抛异常，统一用返回结果的 Success 表达；取消时进程会被杀掉并往上抛。
        /// </summary>
        public Task<IReadOnlyList<SlqChannelOutcome>> BurnAsync(
            IReadOnlyList<int> channels,
            Action<int, FlashStage, int, string>? onProgress,
            Action<string>? onOutput,
            CancellationToken ct = default)
            => Task.Run<IReadOnlyList<SlqChannelOutcome>>(() =>
            {
                var want = channels.Distinct().OrderBy(x => x).ToList();
                var problem = CheckArguments(_slq, want.Count);
                if (problem != null)
                {
                    _log.Error($"多通道烧录器参数不对，没有起进程：{problem}");
                    return want.Select(ch => new SlqChannelOutcome(ch, false, problem, 0, FlashStage.Failed)).ToList();
                }

                var args = BuildArguments(_slq, want);
                var outQueue = new ConcurrentQueue<string>();
                var errQueue = new ConcurrentQueue<string>();
                var stdoutAll = new List<string>();
                var stderrTail = new List<string>();
                var openStreams = 2;

                var startInfo = new ProcessStartInfo
                {
                    FileName = _slq.ToolPath,
                    Arguments = args,
                    WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(_slq.ToolPath)) ?? string.Empty,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

                // 两个 DataReceived 线程各自只入队，真正的解析统一放到主循环（单线程）里做：
                // 若让两个线程各自回调 onOutput，会并发 List.Add 到同一份 RawOutput/Trace，轻则丢行、重则越界。
                void OnOut(object? sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) { Interlocked.Decrement(ref openStreams); return; }
                    outQueue.Enqueue(e.Data);
                }

                void OnErr(object? sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) { Interlocked.Decrement(ref openStreams); return; }
                    errQueue.Enqueue(e.Data);
                }

                process.OutputDataReceived += OnOut;
                process.ErrorDataReceived += OnErr;

                // 兜底超时：工具自带的 --burn-timeout + 导入/启动余量，避免它卡死时永远不退
                var deadline = Environment.TickCount64 + (_slq.BurnTimeoutSeconds + 60) * 1000L;

                // 把已入队的输出在当前（唯一）线程上逐行消化
                void Drain()
                {
                    while (outQueue.TryDequeue(out var line))
                    {
                        stdoutAll.Add(line);
                        _log.Debug($"多通道烧录器 {line}");
                        onOutput?.Invoke(line);
                    }

                    while (errQueue.TryDequeue(out var line))
                    {
                        _log.Debug($"多通道烧录器 {line}");
                        onOutput?.Invoke(line);

                        var match = ProgressLine.Match(line);
                        if (match.Success
                            && int.TryParse(match.Groups[1].Value, out var channel)
                            && int.TryParse(match.Groups[2].Value, out var percent))
                        {
                            onProgress?.Invoke(channel, FlashStage.Programming, Math.Clamp(percent, 0, 100), line.Trim());
                            continue;
                        }

                        // 其余是日志/报错：只留尾部若干行，供失败时拼提示
                        stderrTail.Add(line);
                        if (stderrTail.Count > 20) stderrTail.RemoveAt(0);
                    }
                }

                try
                {
                    _log.Info($"多通道烧录器起进程：{Path.GetFileName(_slq.ToolPath)} {args}");
                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    var timeoutMsg = $"多通道烧录器卡住不动，已强制结束（超过 {_slq.BurnTimeoutSeconds + 60} 秒）";
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        Drain();

                        var exited = process.HasExited;
                        if (exited && outQueue.IsEmpty && errQueue.IsEmpty && Volatile.Read(ref openStreams) <= 0)
                            break;

                        if (Environment.TickCount64 > deadline)
                        {
                            Drain();
                            KillTree(process);
                            _log.Error($"多通道烧录器超过 {_slq.BurnTimeoutSeconds + 60} 秒仍未结束，已强制结束进程");
                            return want.Select(ch => new SlqChannelOutcome(ch, false, timeoutMsg, 0, FlashStage.Failed)).ToList();
                        }

                        if (!exited) process.WaitForExit(PollMs);
                        else Thread.Sleep(PollMs);
                    }

                    process.WaitForExit();   // 收尾，确保异步读取结束
                    Drain();                 // 再兜一次，取空剩余

                    var exitCode = process.ExitCode;
                    var outcomes = Interpret(exitCode, want, stdoutAll, stderrTail);
                    foreach (var outcome in outcomes)
                        _log.Info($"多通道烧录器通道 {outcome.Channel}：{(outcome.Success ? "PASS" : "FAIL")}（{outcome.Message}）");
                    return outcomes;
                }
                catch (OperationCanceledException)
                {
                    KillTree(process);
                    _log.Warn("多通道烧录器已取消，进程已结束");
                    throw;
                }
                finally
                {
                    process.OutputDataReceived -= OnOut;
                    process.ErrorDataReceived -= OnErr;
                }
            }, ct);

        /// <summary>把退出码与 stdout/stderr 解释成每通道结果：优先用 JSON，取不到再按退出码兜底。</summary>
        private static IReadOnlyList<SlqChannelOutcome> Interpret(
            int exitCode, IReadOnlyList<int> want, IReadOnlyList<string> stdout, IReadOnlyList<string> stderr)
        {
            var json = TryParseObject(string.Join("\n", stdout));
            if (json is { } root)
            {
                var success = ReadIntSet(root, "success");
                var failed = ReadIntSet(root, "failed");
                var error = ReadString(root, "error");

                var outcomes = new List<SlqChannelOutcome>(want.Count);
                foreach (var channel in want)
                {
                    if (success.Contains(channel))
                    {
                        outcomes.Add(new SlqChannelOutcome(channel, true, "烧录成功", 1, FlashStage.Succeeded));
                        continue;
                    }

                    var message = !string.IsNullOrWhiteSpace(error) ? error!
                        : failed.Contains(channel) ? "烧录失败（工具判失败）"
                        : $"未返回该通道结果（退出码 {exitCode}）";
                    outcomes.Add(new SlqChannelOutcome(channel, false, message, 0, FlashStage.Failed));
                }
                return outcomes;
            }

            // 没有 JSON：按退出码整体判定，带最后一行 stderr 作线索
            var okExit = exitCode == 0;
            var reason = stderr.LastOrDefault() ?? $"烧录器退出码 {exitCode}";
            return want.Select(channel => new SlqChannelOutcome(
                channel,
                okExit,
                okExit ? "烧录成功" : $"烧录器失败（退出码 {exitCode}）：{reason}",
                okExit ? 1 : exitCode,
                okExit ? FlashStage.Succeeded : FlashStage.Failed)).ToList();
        }

        /// <summary>从 stdout 里抠出 JSON 对象（--json 只输出一个对象，可能是多行美化过的）。</summary>
        private static JsonElement? TryParseObject(string text)
        {
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start) return null;

            try
            {
                using var doc = JsonDocument.Parse(text.Substring(start, end - start + 1));
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? ReadString(JsonElement root, string name)
            => TryFind(root, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static HashSet<int> ReadIntSet(JsonElement root, string name)
        {
            var set = new HashSet<int>();
            if (!TryFind(root, name, out var value) || value.ValueKind != JsonValueKind.Array) return set;

            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number)) set.Add(number);
                else if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out var parsed)) set.Add(parsed);
            }
            return set;
        }

        private static bool TryFind(JsonElement root, string name, out JsonElement value)
        {
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in root.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        /// <summary>结束进程（连子进程一起）：工具被卡住或取消时不留占着串口的僵尸进程</summary>
        private static void KillTree(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            catch (InvalidOperationException)
            {
                // 已经退出：正是要的结果
            }
            catch (Exception)
            {
                // 杀不掉不往上抛，原始输出已留在日志里
            }
        }
    }
}
