using TORNPISolution.Share.Models;

namespace TORNPISolution.Interface
{
    /// <summary>
    /// 烧录编排服务：一轮只做一种动作（先 SPI Flash、后主控），每路独立并发、互不牵连。
    /// 界面在同一时刻只发起一种动作的一轮；All 开了时间切换时两段（两种动作）会同时在跑，所以本服务允许两个不同动作的轮次重叠。
    /// </summary>
    public interface IFlashingService
    {
        /// <summary>
        /// 跑一轮烧录，返回本轮每条路的最终状态；SPI Flash 的工程数据由厂商上位机下载进烧录器，本程序按烧录设置决定每路要不要先复位自检再启动烧写，主控是纯每路独立、各起一个命令行进程。
        /// <param name="action">本轮烧哪一颗</param>
        /// <param name="channels">要烧的通道号；为空表示配置里全部已启用的通道</param>
        /// <param name="onChannelUpdate">任一路状态变化时的回调，在采集线程上直接调用（界面自己回 UI 线程）</param>
        /// </summary>
        Task<IReadOnlyList<ChannelFlashReport>> RunRoundAsync(
            FlashAction action,
            IReadOnlyList<int>? channels,
            Action<ChannelFlashReport>? onChannelUpdate,
            CancellationToken ct = default);

        /// <summary>只停某一路，其余路照常跑完；这一段并行跑着两个动作时，这一路在两段的闸会一起拉掉。不在这一轮里的通道编号静默忽略，不拿它报错。</summary>
        void CancelChannel(int channel);

        /// <summary>
        /// 烧主控段前初始化"自动复位"要用的固高 IO 卡：没勾自动复位直接返回 null（人工按复位，什么都不用做）。
        /// 返回 null 表示可以自动复位；否则是给操作人员看的一句话——卡没开成不拦烧录，这一轮主控复位退回人工按。
        /// </summary>
        Task<string?> PrepareMcuResetAsync(CancellationToken ct = default);
    }

    /// <summary>烧录记录服务</summary>
    public interface IFlashRecordService
    {
        /// <summary>记录所在目录（界面留一个打开文件夹的入口）</summary>
        string StorageDirectory { get; }

        /// <summary>
        /// 追加一轮的记录。写失败只记日志、绝不抛到界面上
        /// <param name="roundId">轮次号，把同一轮的几行关联起来</param>
        /// <param name="reports">本轮各路结果</param>
        /// <param name="barcodes">通道号到条码的映射，没扫码就传 null</param>
        /// </summary>
        void AppendRound(string roundId, IReadOnlyList<ChannelFlashReport> reports, IReadOnlyDictionary<int, string>? barcodes = null);
    }
}
