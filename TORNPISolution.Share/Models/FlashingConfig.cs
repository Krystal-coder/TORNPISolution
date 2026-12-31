using System.Text.Json.Serialization;

namespace TORNPISolution.Share.Models
{
    /// <summary>
    /// 烧录工位配置：与测试工位的 InstrumentConnectionConfig 各存一份文件，不共用——这里是一路一台烧录器、一路一个 COM（各通道自己收发指令与进度），测试工位是多台仪器共享槽位。
    /// 清单里有几行就是几路，界面按清单行数排；换成一拖四的设备就把清单删到 4 行。
    /// </summary>
    public class FlashingConfig
    {
        /// <summary>烧录通道清单，顺序就是通道号（第一行是通道 1）</summary>
        public List<FlashChannelSettings> Channels { get; set; } =
            new(Enumerable.Range(1, 8).Select(i => new FlashChannelSettings { Name = $"通道{i}" }));

        /// <summary>是否启用条码校验：启用后没有扫条码的通道不允许开始烧录；不启用则维持原流程</summary>
        public bool RequireBarcode { get; set; } = false;

        /// <summary>
        /// All 档要不要开"时间切换"两段并行：勾上=整批起 Flash 后隔 <see cref="PhaseOverlapSeconds"/> 秒就起主控，两段同时在跑；
        /// 不勾=维持原流程（整批 Flash 全部落定后，再把通过的那几路整批烧主控）。
        /// 能并行的前提是主控 boot 不在本轮新写的 Flash 内容里（现场已确认）；一旦依赖，并行就是在烧上一版，必须关掉这一项。
        /// </summary>
        public bool EnablePhaseOverlap { get; set; } = false;

        /// <summary>时间切换的间隔秒数：从整批发出 Flash 启动算起，到发出主控烧录为止；是固定间隔，Flash 提前烧完也不会让主控提前起</summary>
        public int PhaseOverlapSeconds { get; set; } = 5;

        /// <summary>
        /// 主控复位走哪条路：勾上=每路的烧录工具报 Ready 时，由固高 IO 卡把这一路的 DO 拉低并保持低电平（工装 D000~D007 接 RST1~RST8），下一轮开轮前再置高；
        /// 不勾=人工按这一路的复位键。固高卡初始化不成会自动退回人工，不会因为它坏了就烧不了。
        /// </summary>
        public bool UseGoogolReset { get; set; } = false;

        /// <summary>自动复位拉低后的等待时间（毫秒）：DO 保持低电平，只等待芯片完成复位后再继续握手</summary>
        public int ResetPulseMs { get; set; } = 100;

        /// <summary>SPI Flash 烧录（迈斯威志 WizPro 系列，USB 转 UART 的串口协议）</summary>
        public WizProFlashSettings WizPro { get; set; } = new();

        /// <summary>主控 MCU 烧录（富芮坤命令行工具，走以太网转 TTL 虚拟出的串口）</summary>
        public FreqchipFlashSettings Freqchip { get; set; } = new();
    }

    /// <summary>
    /// 一个烧录通道的参数。两路串口分开填：同一块板上的两颗芯片由两套设备烧，各自的 COM 号互不相干、不保证编号相邻。
    /// </summary>
    public class FlashChannelSettings
    {
        /// <summary>位号（界面与日志显示）</summary>
        public string Name { get; set; } = "通道";

        /// <summary>本通道 WizPro 烧录器的串口号：一路一台、各占一个 COM，可用「自动识别」逐个口发 RDMC 读回设备自报的通道号来建表（USB 枚举顺序不保证与通道一致）。</summary>
        public string WizProPortName { get; set; } = string.Empty;

        /// <summary>本通道主控 MCU 烧录用的串口号（以太网转 TTL 虚拟出的 COM，工具命令行的 -p 参数就带它）；这类虚拟口无自证手段只能人工配准，启动时校验有无重复或已消失的口。</summary>
        public string FreqchipPortName { get; set; } = string.Empty;

        /// <summary>本轮扫入的产品条码（仅运行态，不落盘；启用条码校验时，空值不允许开始烧录，由对应海康相机回填）</summary>
        [JsonIgnore]
        public string Barcode { get; set; } = string.Empty;
    }

    /// <summary>
    /// WizPro 烧录器参数。工程数据可由 WizProXF_PlusX.exe 下载进烧录器内部 Flash；本程序的烧写链路仍只负责启动烧写
    /// （复位自检 → 启动烧写 → 收过程状态）。
    /// </summary>
    public class WizProFlashSettings
    {
        /// <summary>波特率：厂商规定 1M。注意 USB 转串口芯片要支持这个非标速率，不支持会一直收不到帧</summary>
        public int BaudRate { get; set; } = 1_000_000;

        /// <summary>数据位：厂商规定 8</summary>
        public int DataBits { get; set; } = 8;

        /// <summary>停止位：厂商规定 2</summary>
        public int StopBits { get; set; } = 2;

        /// <summary>单条指令等应答的超时（毫秒）</summary>
        public int ResponseTimeoutMs { get; set; } = 5000;

        /// <summary>一轮烧录的总超时（毫秒）：从发出启动烧写指令到收到结束帧；时长与芯片容量、是否空片有关（厂商参考 128K 脱机烧约 10s），留足余量</summary>
        public int ProgramTimeoutMs { get; set; } = 120_000;

        /// <summary>
        /// 启动烧写前要不要先让烧录器做一次复位自检（REST）：勾上=每路开完串口先问一次，确认内部工程数据正常再发 APRG；不勾=直接发 APRG。
        /// 关掉的风险：工程数据由厂商上位机下载，本程序不知道烧录器里现在是哪一版——残留的旧数据会被照样烧完并回成功码，整批看着全 PASS 实则没更新。
        /// 只在现场已经确认过内部数据就是当轮版本时才建议关（省掉每路一次自检的等待）。
        /// </summary>
        public bool SelfCheckBeforeProgram { get; set; } = true;

        /// <summary>WizProXF_PlusX.exe 完整路径：只用于把工程数据下载进烧录器，不参与启动芯片烧写</summary>
        public string ProjectDataToolPath { get; set; } = string.Empty;

        /// <summary>工程数据文件完整路径（命令行 -LF）</summary>
        public string ProjectDataFilePath { get; set; } = string.Empty;

        /// <summary>工程数据对应的芯片型号（命令行 -CP），需与厂商上位机“选择芯片”菜单中的名称一致</summary>
        public string ProjectDataChipName { get; set; } = string.Empty;

        /// <summary>
        /// 启用烧录器内部数据版本一致性检查：勾上后，烧写过程中从状态帧 0x10（状态码2=0x01 为 CRC+ACC、=0x02 为 ACC32）
        /// 取出烧录器内部已下载数据的 4 字节校验和，烧写结束时与本轮基准值 <see cref="VersionBaselineChecksumHex"/> 对比，
        /// 不一致则判定失败，避免“下载显示OK、烧录器自检通过，却烧了旧版残留数据”导致产品校验失败的假合格。
        /// 不勾则维持原流程，只把该校验和记进 Trace 供事后排查。0xE0 是当前 SN，不参与校验和。
        /// </summary>
        public bool EnableVersionConsistencyCheck { get; set; } = false;

        /// <summary>
        /// 本轮工程数据的期望校验和（8位十六进制，如 "1F1DA006"）。留空且启用了一致性检查时，
        /// 只告警放行、不判失败，也不会自动以首帧建立基准；需人工从下载/烧写明细中取得校验和并填到这里。
        /// 可从厂商上位机下载日志中的 ACC32 / CRC32 行获取，或由工艺文件固定下来。
        /// </summary>
        public string VersionBaselineChecksumHex { get; set; } = string.Empty;
    }

    /// <summary>
    /// 富芮坤命令行烧录参数。
    /// 芯片只在"一上电那一刻"用 boot 程序找工具，所以必须先把进程起起来（输出 Ready = 串口已开、等芯片复位），再让芯片复位。
    /// 握手超时就是这个等待窗口，要留给操作人员按复位键的时间。
    /// </summary>
    public class FreqchipFlashSettings
    {
        /// <summary>
        /// 富芮坤主控烧录方式（二选一，启用其中一套）：
        /// <see cref="FreqchipFlashMode.CommandLine"/> 走厂商命令行工具（freqchip_flash_tool）逐路一个 COM、一个进程；
        /// <see cref="FreqchipFlashMode.Burner"/> 走一拖多通道烧录器（slq.exe）单 COM 控多通道。
        /// </summary>
        public FreqchipFlashMode Mode { get; set; } = FreqchipFlashMode.CommandLine;

        /// <summary>多通道烧录器（slq.exe）参数：仅 <see cref="Mode"/> 为 <see cref="FreqchipFlashMode.Burner"/> 时生效</summary>
        public SlqFlashSettings Slq { get; set; } = new();

        /// <summary>烧录工具完整路径（-download 那个 exe）</summary>
        public string ToolPath { get; set; } = string.Empty;

        /// <summary>待烧固件完整路径（-file）</summary>
        public string FirmwarePath { get; set; } = string.Empty;

        /// <summary>芯片系列（-chip）：这个参数必须给，不带时工具会按 801xH 处理</summary>
        public FreqchipChip Chip { get; set; } = FreqchipChip.Series802x;

        /// <summary>握手超时（-t，工具允许 1~30 秒）：进程进入 Ready 到芯片复位握手成功的等待窗口，也就是留给"按下这一路复位键"的时长；逐路手按时别设太小，否则表现为随机握手超时</summary>
        public int HandshakeTimeoutSeconds { get; set; } = 20;

        /// <summary>波特率（-b）：30xx 系列最高只能 460800，再高会握手不上</summary>
        public int BaudRate { get; set; } = 460800;

        /// <summary>擦除范围（-size，十六进制页数）：可选 200000=2M、100000=1M、80000=512K、40000=256K</summary>
        public string EraseSize { get; set; } = "200000";

        /// <summary>单路整轮超时（毫秒）：工具卡住不退出时的兜底，到点杀进程并按失败记</summary>
        public int ProcessTimeoutMs { get; set; } = 180_000;
    }

    /// <summary>
    /// 富芮坤主控烧录方式（二选一，勾选启用其中一套）：
    /// 命令行工具逐路烧，或一拖多通道烧录器单 COM 控多通道。
    /// </summary>
    public enum FreqchipFlashMode
    {
        /// <summary>厂商命令行工具（freqchip_flash_tool）：每路一个 COM、一个独立进程</summary>
        CommandLine = 0,

        /// <summary>一拖多通道烧录器（slq.exe）：一个 COM 控全部通道，一条命令批量烧</summary>
        Burner = 1,
    }

    /// <summary>
    /// 一拖多通道烧录器（slq.exe）参数。与命令行工具完全不同：一个 COM 控全部通道，
    /// 一条 <c>slq.exe burn --ch ... --json</c> 内部完成 握手→导入(CRC 相同自动跳过)→擦除/写入/校验→逐通道结果。
    /// </summary>
    public class SlqFlashSettings
    {
        /// <summary>烧录器命令行工具完整路径（slq.exe）</summary>
        public string ToolPath { get; set; } = string.Empty;

        /// <summary>待烧固件完整路径（burn/import 的 --m3）</summary>
        public string FirmwarePath { get; set; } = string.Empty;

        /// <summary>烧录器串口号（单口控所有通道，burn 的 -p）；USB 虚拟串口，通常 4000000 波特率</summary>
        public string PortName { get; set; } = string.Empty;

        /// <summary>波特率（-b），烧录器默认 4000000</summary>
        public int BaudRate { get; set; } = 4_000_000;

        /// <summary>烧录核（--core）：m3 / dsp / m32</summary>
        public string Core { get; set; } = "m3";

        /// <summary>烧录前先导入固件（--import --m3）：CRC 相同会自动跳过，重复调用无副作用</summary>
        public bool ImportBeforeBurn { get; set; } = true;

        /// <summary>整批烧录超时（秒，--burn-timeout）：工具卡住不退出时的兜底</summary>
        public int BurnTimeoutSeconds { get; set; } = 120;
    }

    /// <summary>富芮坤工具 -chip 参数的取值（对应工具支持的芯片系列）</summary>
    public enum FreqchipChip
    {
        /// <summary>800x 系列</summary>
        Series800x = 2,

        /// <summary>303x 系列</summary>
        Series303x = 3,

        /// <summary>802x 系列</summary>
        Series802x = 4,

        /// <summary>30xx 系列（波特率上限 460800）</summary>
        Series30xx = 5,

        /// <summary>508x 系列</summary>
        Series508x = 6,
    }
}
