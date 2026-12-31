using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TORNPISolution.Interface;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Flashing
{
    /// <summary>
    /// 烧录 PDF 报告（工程详细版）：页头整轮判定 + 每个通道一节，每节列出该路各段的结论、串口、耗时、原因与设备原文。
    /// 现场排查靠设备原文，所以原文整段保留、不截断；内容全部来自本轮快照，不查库。
    /// </summary>
    public class FlashReportService : IFlashReportService
    {
        // QuestPDF 社区版（MIT 免费，商用无需付费）：生成 PDF 前必须声明一次，否则抛许可异常
        static FlashReportService()
        {
            QuestPDF.Settings.License = LicenseType.Community;
            RegisterSystemFonts();
        }

        private static readonly string StorageRoot =
            Path.Combine(AppContext.BaseDirectory, "Config", "FlashRecords", "Pdf");

        private readonly ILogService _log;

        public FlashReportService(ILogService? log = null)
            => _log = log ?? new LogService(nameof(FlashReportService));

        public string StorageDirectory => StorageRoot;

        /// <inheritdoc/>
        public string? ExportRound(FlashRoundReport report, string? subDirectory = null)
        {
            if (report == null || report.Channels.Count == 0) return null;

            try
            {
                var targetDir = subDirectory == null
                    ? StorageRoot
                    : Path.Combine(StorageRoot, subDirectory);
                Directory.CreateDirectory(targetDir);
                var path = Path.Combine(targetDir, $"flash-{SanitizeFileName(report.RoundId)}.pdf");
                BuildDocument(report).GeneratePdf(path);
                _log.Info($"烧录报告已生成：{path}");
                return path;
            }
            catch (Exception ex)
            {
                _log.Error($"烧录报告生成失败，不影响本轮结果：{ex.Message}");
                return null;
            }
        }

        /// <summary>报告用微软雅黑与 Consolas（原文用等宽）：PDF 引擎不会自动带回退字体，缺字形会画成方块，这里从系统字体目录显式注册</summary>
        private static void RegisterSystemFonts()
        {
            var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            foreach (var file in new[] { "msyh.ttc", "msyhbd.ttc", "consola.ttf", "consolab.ttf" })
            {
                try
                {
                    var full = Path.Combine(fontsDir, file);
                    if (!File.Exists(full)) continue;
                    using var stream = File.OpenRead(full);
                    FontManager.RegisterFont(stream);
                }
                catch
                {
                    // 某一份字体注册失败只影响对应字形，不拦报告生成
                }
            }
        }

        /// <summary>轮次号含中文与空格：去掉文件名非法字符，保证能落盘</summary>
        private static string SanitizeFileName(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "unknown";
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(text.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
            return cleaned.Length > 80 ? cleaned[..80] : cleaned;
        }

        // ==================== 判定口径 ====================

        private static string VerdictText(FlashStage stage) => stage switch
        {
            FlashStage.Succeeded => "成功",
            FlashStage.Failed => "失败",
            FlashStage.Canceled => "取消",
            FlashStage.Skipped or FlashStage.Idle => "跳过",
            _ => "未完成",
        };

        private static (string bg, string fg) ColorsOf(string verdict) => verdict switch
        {
            "成功" => ("#E8F5E9", "#2E7D32"),
            "失败" => ("#FFEBEE", "#C62828"),
            "跳过" => ("#ECEFF1", "#607D8B"),
            _ => ("#FFF3E0", "#EF6C00"),
        };

        /// <summary>
        /// 整路是否判成功（与界面卡片同一口径）：本轮显示的每一段都落定且都成功才算成功。
        /// 取消、跳过、未完成或任一段失败一律不算成功；PDF 的 Pass/Fail 分档与整路判定共用这一条规则。
        /// </summary>
        public static bool IsChannelSuccess(FlashChannelReport channel)
            => channel.Actions.Count > 0 && channel.Actions.All(a => a.Stage == FlashStage.Succeeded);

        /// <summary>整路判定与界面卡片同一口径：有一段没过就是没过；都跳过才算跳过；取消单列</summary>
        private static string ChannelVerdict(FlashChannelReport channel)
        {
            var actions = channel.Actions;
            if (actions.Count == 0) return "跳过";
            if (actions.Any(a => a.Stage == FlashStage.Failed)) return "失败";
            if (IsChannelSuccess(channel)) return "成功";
            if (actions.All(a => a.Stage is FlashStage.Skipped or FlashStage.Idle)) return "跳过";
            if (actions.Any(a => a.Stage == FlashStage.Canceled)) return "取消";
            return "未完成";
        }

        // ==================== 文档组装 ====================

        private static IDocument BuildDocument(FlashRoundReport report)
        {
            var verdicts = report.Channels.ToDictionary(c => c.Channel, ChannelVerdict);
            var anyFail = verdicts.Values.Any(v => v is "失败" or "取消");
            var anyPending = verdicts.Values.Any(v => v == "未完成");
            var totalSeconds = Math.Max(0, (report.FinishedAt - report.StartedAt).TotalSeconds);

            return Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(30);
                    page.DefaultTextStyle(x => x.FontSize(9f).FontFamily("Microsoft YaHei").FontColor("#333333"));

                    page.Content().Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                PutText(c.Item(), "烧录工程报告", 16f, "#212121", bold: true);
                                PutText(c.Item(),
                                    $"轮次 {report.RoundId} · {report.StartedAt:yyyy-MM-dd HH:mm:ss} · 总用时 {totalSeconds:0.0}s",
                                    8.5f, "#757575");
                                PutText(c.Item(), $"作业模式 {report.ModeText}", 8.5f, "#757575");
                            });
                            var (bg, fg, text) = anyFail ? ("#FFEBEE", "#C62828", "FAIL 未通过")
                                : anyPending ? ("#FFF3E0", "#EF6C00", "未完成")
                                : ("#E8F5E9", "#2E7D32", "PASS 通过");
                            var chip = row.ConstantItem(130).AlignRight().AlignMiddle();
                            PutText(chip.Background(bg).PaddingHorizontal(10).PaddingVertical(5).AlignCenter(), text, 12f, fg, bold: true);
                        });

                        foreach (var channel in report.Channels.OrderBy(c => c.Channel))
                            col.Item().Element(c => ComposeChannel(c, channel, verdicts[channel.Channel]));
                    });

                    page.Footer().Height(20).Row(row =>
                    {
                        row.RelativeItem().Text(t =>
                        {
                            t.DefaultTextStyle(x => x.FontSize(7.5f).FontColor("#9E9E9E"));
                            t.Span($"{report.RoundId} · {report.SoftwareVersion} · 生成于 {DateTime.Now:yyyy-MM-dd HH:mm} · 工程排查用，含设备原文");
                        });
                        row.AutoItem().Text(t =>
                        {
                            t.DefaultTextStyle(x => x.FontSize(7.5f).FontColor("#9E9E9E"));
                            t.Span("第 ");
                            t.CurrentPageNumber();
                            t.Span(" / ");
                            t.TotalPages();
                            t.Span(" 页");
                        });
                    });
                });
            });
        }

        private static void ComposeChannel(IContainer container, FlashChannelReport channel, string verdict)
        {
            container.PaddingTop(12).ShowEntire().Column(sec =>
            {
                // 通道头：通道号 + 位号（与通道号同名时不重复写）+ 条码 + 整路判定
                sec.Item().Row(row =>
                {
                    row.Spacing(6);
                    PutText(row.AutoItem(), $"通道{channel.Channel}", 11f, "#263238", bold: true);

                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(channel.Name)
                        && channel.Name != $"通道{channel.Channel}" && channel.Name != $"通道 {channel.Channel}")
                        parts.Add(channel.Name);
                    parts.Add(string.IsNullOrWhiteSpace(channel.Barcode) ? "未扫码" : channel.Barcode);
                    PutText(row.AutoItem().AlignMiddle(), string.Join(" · ", parts), 8.5f, "#757575");

                    row.AutoItem().AlignMiddle().Element(x => VerdictChip(x, verdict, 8f));
                });
                sec.Item().PaddingTop(2).LineHorizontal(1).LineColor("#CFD8DC");

                foreach (var action in channel.Actions)
                {
                    var actionVerdict = VerdictText(action.Stage);
                    var succeeded = action.Stage == FlashStage.Succeeded;
                    var failed = action.Stage == FlashStage.Failed;

                    sec.Item().PaddingTop(5).Row(row =>
                    {
                        PutText(row.AutoItem().Width(60), action.Action.ToDisplayText(), 8.5f, "#455A64", bold: true);
                        row.AutoItem().AlignMiddle().Element(x => VerdictChip(x, actionVerdict, 7.5f));

                        var info = action.Stage switch
                        {
                            FlashStage.Succeeded or FlashStage.Failed =>
                                $"{action.Port} · {action.ElapsedSeconds:0.0}s · {action.Detail}",
                            _ => action.Detail,
                        };
                        PutText(row.AutoItem().PaddingLeft(5).AlignMiddle(), info, 8f,
                            failed ? "#C62828" : succeeded ? "#757575" : "#90A4AE");
                    });

                    // 设备原文整段保留：现场排查只靠它
                    if (action.RawLog.Count > 0)
                    {
                        sec.Item().PaddingTop(3).PaddingLeft(60).Background("#F5F5F5").Padding(7).Column(log =>
                        {
                            foreach (var line in action.RawLog)
                                log.Item().Text(line).FontFamily("Consolas").FontSize(7.5f).FontColor("#424242");
                        });
                    }
                }
            });
        }

        // ==================== 版式小件（与整机测试报告同一档口径） ====================

        private static void PutText(IContainer cell, string text, float size = 8.5f, string color = "#37474F",
            bool bold = false)
        {
            cell.DefaultTextStyle(x =>
            {
                x.FontSize(size).FontColor(color);
                if (bold) x.Bold();
                return x;
            }).Text(text);
        }

        private static void VerdictChip(IContainer cell, string verdict, float size)
        {
            var (bg, fg) = ColorsOf(verdict);
            PutText(cell.Background(bg).PaddingHorizontal(5).PaddingVertical(1), verdict, size, fg, bold: true);
        }
    }
}
