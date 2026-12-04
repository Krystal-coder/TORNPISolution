using TORNPISolution.Share.Models;

namespace TORNPISolution.Interface
{
    /// <summary>
    /// WizPro 工程数据下载接口：只调用厂商命令行工具把数据文件下载进烧录器，不参与后续芯片烧写。
    /// </summary>
    public interface IWizProProjectDataDownloader
    {
        /// <summary>执行一次工程数据下载，并以厂商结果文件 ResDW.Txt 与进程退出码共同判定成败。</summary>
        Task<FlashResult> DownloadAsync(WizProFlashSettings settings, CancellationToken ct = default);
    }
}
