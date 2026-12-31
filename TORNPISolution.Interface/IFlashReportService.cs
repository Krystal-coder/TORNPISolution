using TORNPISolution.Share.Models;

namespace TORNPISolution.Interface
{
    /// <summary>
    /// 烧录 PDF 报告：一轮结束时按各路结果出一份工程排查报告（含各段结论与设备原文）。
    /// 只读本轮内存快照，不查库；写失败只记日志、不抛到界面。
    /// </summary>
    public interface IFlashReportService
    {
        /// <summary>报告所在目录（Config\FlashRecords\Pdf）</summary>
        string StorageDirectory { get; }

        /// <summary>导出一轮报告，文件名 = flash-轮次号.pdf；subDirectory 为空时保存到根目录，否则保存到子目录；成功返回全路径，失败返回 null</summary>
        string? ExportRound(FlashRoundReport report, string? subDirectory = null);
    }
}
