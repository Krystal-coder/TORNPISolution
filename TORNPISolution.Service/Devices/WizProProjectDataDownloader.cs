using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TORNPISolution.Interface;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Devices
{
    /// <summary>
    /// 调用迈斯威志 WizProXF_PlusX.exe，把工程数据下载进烧录器。
    /// 新写法只执行下载，结果写入工具工作目录的 ResDW.Txt；本类不打开烧录器串口，也不参与后续 APRG 烧写。
    /// </summary>
    public sealed class WizProProjectDataDownloader : IWizProProjectDataDownloader
    {
        /// <summary>厂商新写法固定使用的结果文件名。</summary>
        public const string ResultFileName = "ResDW.Txt";

        private readonly ILogService _log;

        public WizProProjectDataDownloader(ILogService? log = null)
            => _log = log ?? new LogService(nameof(WizProProjectDataDownloader));

        public static string? CheckArguments(WizProFlashSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.ProjectDataToolPath)) return "没配 WizProXF_PlusX.exe 路径";
            if (!File.Exists(settings.ProjectDataToolPath)) return $"下载工具不存在：{settings.ProjectDataToolPath}";
            if (string.IsNullOrWhiteSpace(settings.ProjectDataChipName)) return "没配工程数据芯片型号（-CP）";
            if (string.IsNullOrWhiteSpace(settings.ProjectDataFilePath)) return "没配工程数据文件（-LF）";
            if (!File.Exists(settings.ProjectDataFilePath)) return $"工程数据文件不存在：{settings.ProjectDataFilePath}";
            return null;
        }

        /// <summary>按厂商确认的命令拼装；文件路径可能含空格，始终加引号。芯片名只在含空格时加引号，避免改变正常型号的命令行形式。</summary>
        public static string BuildArguments(WizProFlashSettings settings)
        {
            var chip = settings.ProjectDataChipName.Trim();
            var chipArgument = chip.Contains(' ', StringComparison.Ordinal) ? $"\"{chip}\"" : chip;

            var parts = new List<string>
            {
                $"-CP={chipArgument}",
                $"-LF=\"{settings.ProjectDataFilePath.Trim()}\"",
                "-V3",
                "-ENBLNK",
                "-ENERAS",
                "-CH=8",
            };

            return string.Join(" ", parts);
        }

        /// <summary>结果文件可能是 UTF-8，也可能是厂商 Delphi 程序按系统 ANSI 写出的中文原因；先按 UTF-8 校验，失败再用系统 ANSI 解。</summary>
        public static string DecodeResultText(byte[] bytes)
        {
            if (bytes.Length == 0) return string.Empty;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

            try
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return DecodeAnsi(bytes);
            }
        }

        public static FlashResult ParseResult(string? resultText, int exitCode, IReadOnlyList<string> output)
        {
            var text = resultText?.Trim() ?? string.Empty;

            if (exitCode == 0 && text.Contains("Download Success", StringComparison.OrdinalIgnoreCase))
                return FlashResult.Ok("厂商工具回读：Download Success", output);

            if (text.Contains("Download Failed", StringComparison.OrdinalIgnoreCase))
                return FlashResult.Fail($"厂商工具回读：{text}", exitCode, FlashStage.Failed, output);

            if (string.IsNullOrWhiteSpace(text))
                return FlashResult.Fail($"下载工具没有写出 {ResultFileName}（退出码 {exitCode}，原始输出见明细）",
                    exitCode, FlashStage.Failed, output);

            return FlashResult.Fail($"厂商工具回读：{text}（退出码 {exitCode}）", exitCode, FlashStage.Failed, output);
        }

        public Task<FlashResult> DownloadAsync(WizProFlashSettings settings, CancellationToken ct = default)
            => Task.Run(async () =>
        {
            var problem = CheckArguments(settings);
            if (problem != null)
            {
                _log.Error($"工程数据下载没有启动：{problem}");
                return FlashResult.Fail(problem);
            }

            var toolPath = settings.ProjectDataToolPath.Trim();
            var workingDirectory = Path.GetDirectoryName(Path.GetFullPath(toolPath)) ?? string.Empty;
            var resultPath = Path.Combine(workingDirectory, ResultFileName);
            var arguments = BuildArguments(settings);

            try
            {
                if (File.Exists(resultPath)) File.Delete(resultPath);
            }
            catch (IOException)
            {
                // 旧结果被占用时不拦下载：厂商程序每次启动也会自行删除。
            }

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = toolPath,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };

            _log.Info($"启动工程数据下载：{Path.GetFileName(toolPath)} {arguments}");
            process.Start();

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(settings.ProgramTimeoutMs, 1000, 600_000));

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                KillTree(process);
                var timeoutMessage = $"工程数据下载超过 {settings.ProgramTimeoutMs / 1000} 秒仍未结束，已强制结束";
                _log.Error(timeoutMessage);
                return FlashResult.Fail(timeoutMessage, 0, FlashStage.Failed);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                _log.Warn("工程数据下载已取消");
                throw;
            }

            var output = new List<string>();
            output.AddRange((await stdoutTask.ConfigureAwait(false)).Split('\n').Select(line => line.TrimEnd('\r')));
            output.AddRange((await stderrTask.ConfigureAwait(false)).Split('\n').Select(line => line.TrimEnd('\r')));
            string? resultText;
            try
            {
                resultText = DecodeResultText(File.ReadAllBytes(resultPath));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                resultText = null;
            }

            var result = ParseResult(resultText, process.ExitCode, output);
            if (result.Success) _log.Info($"工程数据下载成功：{result.Message}");
            else _log.Error($"工程数据下载失败：{result.Message}");
            return result;
        }, ct);

        private static string DecodeAnsi(byte[] bytes)
        {
            const uint CpAcp = 0;
            var wideCount = MultiByteToWideChar(CpAcp, 0, bytes, bytes.Length, null, 0);
            if (wideCount <= 0) return Encoding.UTF8.GetString(bytes);

            var characters = new char[wideCount];
            var written = MultiByteToWideChar(CpAcp, 0, bytes, bytes.Length, characters, characters.Length);
            return written > 0 ? new string(characters, 0, written) : Encoding.UTF8.GetString(bytes);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MultiByteToWideChar(
            uint codePage, uint flags, byte[] inputBytes, int inputCount, char[]? outputChars, int outputCount);

        private static void KillTree(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            catch (InvalidOperationException)
            {
                // 进程已经退出，正是要的结果。
            }
            catch (Exception)
            {
                // 杀不掉时仍把结果与退出码报给界面，不让异常越过手动按钮。
            }
        }
    }
}
