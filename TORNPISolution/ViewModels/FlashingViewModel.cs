using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Ports;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using TORNPISolution.Common;
using TORNPISolution.Interface;
using TORNPISolution.Service;
using TORNPISolution.Service.Devices;
using TORNPISolution.Service.Flashing;
using TORNPISolution.Share.Models;

namespace TORNPISolution.ViewModels
{
    /// <summary>
    /// 烧录页 VM：八通道并发烧 Flash / 富芮坤 / All，参数在菜单配置页，本页只呈现状态。
    /// 开烧前必须先落盘配置——编排每轮自己读盘，没保存就开烧会把上一份配置的结果记到本轮卡片上。
    /// 结果不逐条 Invoke：每通道只留最新一份。
    /// </summary>
    public class FlashingViewModel : ViewModelBase
    {
        /// <summary>UI 刷新节拍（毫秒）</summary>
        private const int FlushIntervalMs = 80;

        /// <summary>擦除范围（工具 -size 的四个取值，十六进制页数）</summary>
        private static readonly string[] EraseSizeChoices = { "200000", "100000", "80000", "40000" };

        /// <summary>时间切换间隔的合理上限（秒）：配大了多半是敲错，不拿它把整轮挂住</summary>
        private const int MaxOverlapSeconds = 120;

        /// <summary>自动复位脉宽的合理上限（毫秒）：芯片只认那一跳沿，再长就是在一直按着复位</summary>
        private const int MaxResetPulseMs = 1000;

        private readonly IFlashingConfigService _configService;
        private readonly IFlashingService _flashing;
        private readonly IFlashingBarcodeService _barcodeScanner;
        private readonly IFlashRecordService _records;
        private readonly IFlashReportService? _pdfReport;
        private readonly IWizProProjectDataDownloader _projectDataDownloader = new WizProProjectDataDownloader();
        private readonly ILogService _log = new LogService(nameof(FlashingViewModel));

        private readonly DispatcherTimer _flushTimer;
        private readonly Dictionary<int, FlashChannelCardViewModel> _cardsByChannel = new();

        /// <summary>待刷到卡片的最新快照：八条路并发写，键是（这一段烧哪颗，通道号），后到的覆盖先到的。
        /// 键里必须带动作：All 开了时间切换时两段同时在跑，同一个通道号会各来一份快照，只按通道号存就变成两段互相盖</summary>
        private readonly ConcurrentDictionary<(FlashAction, int), ChannelFlashReport> _pending = new();

        private FlashingConfig _config = new();
        private CancellationTokenSource? _roundCts;
        private IReadOnlyDictionary<int, string>? _roundBarcodes;
        private Stopwatch? _roundWatch;
        private DateTime _roundStartedAt;
        // 本轮真正参与烧录的通道号：单路烧录时只含那一张卡，报告不能把别的已勾选但没跑的通道也写进去
        private IReadOnlyList<int> _roundTargets = Array.Empty<int>();

        /// <summary>PDF 报告页脚用的软件版本</summary>
        private static readonly string SoftwareVersion =
            $"TORNPISolution v{typeof(FlashingViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0"}";
                // FinishRound 重入保护：防止同一轮收尾被触发两次而生成重复报告
        private bool _finishingRound;
        // 一轮真正跑完（含写记录与 PDF 报告）后置位，关窗口时靠它等收尾
        private TaskCompletionSource? _roundDone;
        // 已在等收尾：消息泵期间再进来一次（比如又点一次关闭）不能叠消息泵
        private bool _awaitingWrapUp;
        // 后台 PDF 生成任务：逐一登记，关窗口收尾时一并等待，避免进程退出把写了一半的报告截断
        private readonly object _pdfTaskLock = new();
        private readonly List<Task> _pdfTasks = new();
        // 本轮此刻正在跑的段：单独动作一个、All 串行一个（一段跑完换下一个）、All 开时间切换两个同时在跑；没在跑时为空
        private FlashAction[] _phases = Array.Empty<FlashAction>();

        private FlashJob _job = FlashJob.All;
        private bool _isRunning;
        private bool _isDetecting;
        private bool _isDownloading;
        private bool _isScanning;
        private string _scanText = string.Empty;
        private FlashChannelCardViewModel? _selectedCard;
        private string _roundId = string.Empty;
        private string _statusText = string.Empty;
        private string _configIssueText = string.Empty;
        private string _detectText = string.Empty;
        private int _successCount;
        private int _failedCount;
        private int _skippedCount;
        private int _waitingCount;
        private int _runningCount;
        private int _idleCount;

        public FlashingViewModel(IFlashingConfigService configService, IFlashingService flashing,
            IFlashRecordService records, IFlashingBarcodeService barcodeScanner,
            IFlashReportService? pdfReport = null)
        {
            _configService = configService;
            _flashing = flashing;
            _barcodeScanner = barcodeScanner;
            _records = records;
            _pdfReport = pdfReport;

            _flushTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(FlushIntervalMs),
            };
            _flushTimer.Tick += (_, _) => FlushPending();

            LoadConfig();

            StartRoundCommand = new RelayCommand(
                async () => await StartRoundAsync(null),
                () => !IsRunning && !IsScanning && !IsDetecting && !TestRunState.IsRunning && !FlashRunState.IsScanning);
            StopRoundCommand = new RelayCommand(StopRound, () => IsRunning);
            ResetResultsCommand = new RelayCommand(ResetResults, () => !IsRunning);
            SaveConfigCommand = new RelayCommand(SaveConfig, () => !IsRunning);
            RefreshPortsCommand = new RelayCommand(RefreshPorts);
            DetectProgrammersCommand = new RelayCommand(async () => await DetectProgrammersAsync(), () => !IsRunning && !IsDetecting);
            CheckAllChannelsCommand = new RelayCommand(() => SetAllSelected(true), () => !IsRunning);
            UncheckAllChannelsCommand = new RelayCommand(() => SetAllSelected(false), () => !IsRunning);
            StartSelectedChannelCommand = new RelayCommand<FlashChannelCardViewModel?>(
                async card => await StartChannelAsync(card),
                card => !IsRunning && !IsScanning && !IsDetecting && !TestRunState.IsRunning && !FlashRunState.IsScanning && card != null);
            CopyTraceCommand = new RelayCommand(CopyTraceToClipboard, () => SelectedCard != null);
            SelectFlashCommand = new RelayCommand(() => SelectedJob = FlashJob.WizProFlash, () => !IsRunning);
            SelectFreqchipCommand = new RelayCommand(() => SelectedJob = FlashJob.FreqchipMcu, () => !IsRunning);
            SelectAllCommand = new RelayCommand(() => SelectedJob = FlashJob.All, () => !IsRunning);
            DownloadProjectDataCommand = new RelayCommand(
                async () => await DownloadProjectDataAsync(),
                () => !IsRunning && !IsScanning && !IsDetecting && !IsDownloading
                      && !TestRunState.IsRunning && !FlashRunState.IsScanning);
        }

        // ==================== 配置与通道清单 ====================

        /// <summary>正在编辑的配置（XAML 直接绑 Config.WizPro.* / Config.Freqchip.*）</summary>
        public FlashingConfig Config => _config;

        /// <summary>抓一份配置快照供设置窗口未保存关闭时原地回滚（不带走运行态条码/勾选）</summary>
        public FlashingConfig CaptureConfigSnapshot() => CloneConfig(_config);

        /// <summary>
        /// 把快照逐字段写回现行配置对象，保持卡片与绑定持有的对象引用不变；
        /// 未保存关闭配置窗口时调用，保证界面与开轮前的自动落盘都回到打开窗口前的值。
        /// </summary>
        public void RestoreConfigSnapshot(FlashingConfig snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            _config.RequireBarcode = snapshot.RequireBarcode;
            _config.EnablePhaseOverlap = snapshot.EnablePhaseOverlap;
            _config.PhaseOverlapSeconds = snapshot.PhaseOverlapSeconds;
            _config.UseGoogolReset = snapshot.UseGoogolReset;
            _config.ResetPulseMs = snapshot.ResetPulseMs;

            CopyWizPro(snapshot.WizPro, _config.WizPro);

            _config.Freqchip.Mode = snapshot.Freqchip.Mode;
            _config.Freqchip.ToolPath = snapshot.Freqchip.ToolPath;
            _config.Freqchip.FirmwarePath = snapshot.Freqchip.FirmwarePath;
            _config.Freqchip.Chip = snapshot.Freqchip.Chip;
            _config.Freqchip.HandshakeTimeoutSeconds = snapshot.Freqchip.HandshakeTimeoutSeconds;
            _config.Freqchip.BaudRate = snapshot.Freqchip.BaudRate;
            _config.Freqchip.EraseSize = snapshot.Freqchip.EraseSize;
            _config.Freqchip.ProcessTimeoutMs = snapshot.Freqchip.ProcessTimeoutMs;
            CopySlq(snapshot.Freqchip.Slq, _config.Freqchip.Slq);

            var count = Math.Min(_config.Channels.Count, snapshot.Channels.Count);
            for (var i = 0; i < count; i++)
            {
                var source = snapshot.Channels[i];
                var settings = _config.Channels[i];

                var card = Channels.FirstOrDefault(c => c.Channel == i + 1);
                if (card == null)
                {
                    settings.Name = source.Name;
                    settings.WizProPortName = source.WizProPortName;
                    settings.FreqchipPortName = source.FreqchipPortName;
                    continue;
                }

                // 走卡片属性写回：会同步内部设置对象并触发界面绑定刷新，运行态 Barcode 保持不变；
                // 不能先改 settings，否则卡片属性判定“值没变”就不发通知，界面停在旧位号上
                card.Name = source.Name;
                card.WizProPortName = source.WizProPortName;
                card.FreqchipPortName = source.FreqchipPortName;
            }

            OnPropertyChanged(nameof(Config));
            OnPropertyChanged(nameof(RequireBarcode));
            OnPropertyChanged(nameof(UseGoogolReset));
            OnPropertyChanged(nameof(IsFreqchipCommandLineMode));
            OnPropertyChanged(nameof(IsFreqchipBurnerMode));
            foreach (var card in Channels) card.RaiseFreqchipPortChanged();
            ApplyBarcodeVisibility();
            ValidateConfig();
        }

        private static FlashingConfig CloneConfig(FlashingConfig source) => new()
        {
            Channels = source.Channels.Select(c => new FlashChannelSettings
            {
                Name = c.Name,
                WizProPortName = c.WizProPortName,
                FreqchipPortName = c.FreqchipPortName,
            }).ToList(),
            RequireBarcode = source.RequireBarcode,
            EnablePhaseOverlap = source.EnablePhaseOverlap,
            PhaseOverlapSeconds = source.PhaseOverlapSeconds,
            UseGoogolReset = source.UseGoogolReset,
            ResetPulseMs = source.ResetPulseMs,
            WizPro = new WizProFlashSettings
            {
                BaudRate = source.WizPro.BaudRate,
                DataBits = source.WizPro.DataBits,
                StopBits = source.WizPro.StopBits,
                ResponseTimeoutMs = source.WizPro.ResponseTimeoutMs,
                ProgramTimeoutMs = source.WizPro.ProgramTimeoutMs,
                SelfCheckBeforeProgram = source.WizPro.SelfCheckBeforeProgram,
                ProjectDataToolPath = source.WizPro.ProjectDataToolPath,
                ProjectDataFilePath = source.WizPro.ProjectDataFilePath,
                ProjectDataChipName = source.WizPro.ProjectDataChipName,
                EnableVersionConsistencyCheck = source.WizPro.EnableVersionConsistencyCheck,
                VersionBaselineChecksumHex = source.WizPro.VersionBaselineChecksumHex,
            },
            Freqchip = new FreqchipFlashSettings
            {
                Mode = source.Freqchip.Mode,
                ToolPath = source.Freqchip.ToolPath,
                FirmwarePath = source.Freqchip.FirmwarePath,
                Chip = source.Freqchip.Chip,
                HandshakeTimeoutSeconds = source.Freqchip.HandshakeTimeoutSeconds,
                BaudRate = source.Freqchip.BaudRate,
                EraseSize = source.Freqchip.EraseSize,
                ProcessTimeoutMs = source.Freqchip.ProcessTimeoutMs,
                Slq = new SlqFlashSettings
                {
                    ToolPath = source.Freqchip.Slq.ToolPath,
                    FirmwarePath = source.Freqchip.Slq.FirmwarePath,
                    PortName = source.Freqchip.Slq.PortName,
                    BaudRate = source.Freqchip.Slq.BaudRate,
                    Core = source.Freqchip.Slq.Core,
                    ImportBeforeBurn = source.Freqchip.Slq.ImportBeforeBurn,
                    BurnTimeoutSeconds = source.Freqchip.Slq.BurnTimeoutSeconds,
                },
            },
        };

        private static void CopyWizPro(WizProFlashSettings source, WizProFlashSettings target)
        {
            target.BaudRate = source.BaudRate;
            target.DataBits = source.DataBits;
            target.StopBits = source.StopBits;
            target.ResponseTimeoutMs = source.ResponseTimeoutMs;
            target.ProgramTimeoutMs = source.ProgramTimeoutMs;
            target.SelfCheckBeforeProgram = source.SelfCheckBeforeProgram;
            target.ProjectDataToolPath = source.ProjectDataToolPath;
            target.ProjectDataFilePath = source.ProjectDataFilePath;
            target.ProjectDataChipName = source.ProjectDataChipName;
            target.EnableVersionConsistencyCheck = source.EnableVersionConsistencyCheck;
            target.VersionBaselineChecksumHex = source.VersionBaselineChecksumHex;
        }

        private static void CopySlq(SlqFlashSettings source, SlqFlashSettings target)
        {
            target.ToolPath = source.ToolPath;
            target.FirmwarePath = source.FirmwarePath;
            target.PortName = source.PortName;
            target.BaudRate = source.BaudRate;
            target.Core = source.Core;
            target.ImportBeforeBurn = source.ImportBeforeBurn;
            target.BurnTimeoutSeconds = source.BurnTimeoutSeconds;
        }

        /// <summary>是否启用条码校验：勾上后参烧的每一路都必须扫过条码，否则不允许开始（关掉时与原来完全一致）</summary>
        public bool RequireBarcode
        {
            get => _config.RequireBarcode;
            set
            {
                if (_config.RequireBarcode == value) return;
                _config.RequireBarcode = value;
                OnPropertyChanged();
                ApplyBarcodeVisibility();
                RequeryCommands();
            }
        }

        /// <summary>主控复位方式（工具条上那颗切换）：点完立刻落盘——编排每轮从盘上重读配置，只改内存这一份的话开关看着就像没生效。下一轮起生效。</summary>
        public bool UseGoogolReset
        {
            get => _config.UseGoogolReset;
            set
            {
                if (_config.UseGoogolReset == value) return;
                _config.UseGoogolReset = value;
                var saved = SaveConfigCore(quiet: true);
                OnPropertyChanged();
                if (!saved) return;      // 没写进盘就别报"已改用"，失败原因 SaveConfigCore 已经写在状态栏上
                StatusText = value
                    ? "固高复位已开启"
                    : "固高复位已关闭";
            }
        }

        /// <summary>富芮坤烧录方式：命令行工具（freqchip_flash_tool，逐路一个 COM、一个进程）</summary>
        public bool IsFreqchipCommandLineMode
        {
            get => _config.Freqchip.Mode == FreqchipFlashMode.CommandLine;
            set { if (value) SetFreqchipMode(FreqchipFlashMode.CommandLine); }
        }

        /// <summary>富芮坤烧录方式：一拖多通道烧录器（slq.exe，单 COM 控多通道）</summary>
        public bool IsFreqchipBurnerMode
        {
            get => _config.Freqchip.Mode == FreqchipFlashMode.Burner;
            set { if (value) SetFreqchipMode(FreqchipFlashMode.Burner); }
        }

        /// <summary>切换富芮坤烧录方式：改完刷新卡片上的主控串口标签并重算配置问题（配置对象同一份，XAML 直接绑 Config.Freqchip.*）。</summary>
        private void SetFreqchipMode(FreqchipFlashMode mode)
        {
            if (_config.Freqchip.Mode == mode) return;
            _config.Freqchip.Mode = mode;
            OnPropertyChanged(nameof(IsFreqchipCommandLineMode));
            OnPropertyChanged(nameof(IsFreqchipBurnerMode));
            foreach (var card in Channels) card.RaiseFreqchipPortChanged();
            ValidateConfig();
        }

        /// <summary>把“显示条码框”同步到每张卡片：关掉条码校验时卡片上不出现输入框，不占地方</summary>
        private void ApplyBarcodeVisibility()
        {
            foreach (var card in Channels)
                card.BarcodeVisible = _config.RequireBarcode;
        }

        public bool IsScanning
        {
            get => _isScanning;
            private set
            {
                if (!SetProperty(ref _isScanning, value)) return;
                OnPropertyChanged(nameof(IsIdle));
                OnPropertyChanged(nameof(ScanText));
                OnPropertyChanged(nameof(HasScanText));
                foreach (var card in Channels) card.IsBusy = value;
                FlashRunState.SetScanning(value);
                RequeryCommands();
            }
        }

        public string ScanText
        {
            get => _scanText;
            private set => SetProperty(ref _scanText, value);
        }

        public bool HasScanText => !string.IsNullOrWhiteSpace(ScanText);

        private async Task<bool> ScanChannelsAsync(IReadOnlyList<int> channels)
        {
            if (IsRunning || IsScanning || TestRunState.IsRunning || FlashRunState.IsScanning) return false;

            IsScanning = true;
            foreach (var channel in channels)
                if (_cardsByChannel.TryGetValue(channel, out var card))
                    card.Barcode = string.Empty;

            ScanText = $"扫码中：{string.Join("、", channels.Select(channel => $"通道{channel}"))}";
            StatusText = ScanText;
            try
            {
                var results = await _barcodeScanner.ScanAsync(channels);
                foreach (var result in results)
                {
                    if (!_cardsByChannel.TryGetValue(result.Channel, out var card)) continue;
                    card.Barcode = result.Barcode?.Trim() ?? string.Empty;
                    if (result.Error == null)
                        _log.Info($"{card.Title} 条码：{card.Barcode}（{result.ReaderName}）");
                    else
                        _log.Warn($"{card.Title} 扫码失败（{result.ReaderName}）：{result.Error}");
                }

                var successfulChannels = results
                    .Where(result => result.Error == null && !string.IsNullOrWhiteSpace(result.Barcode))
                    .Select(result => result.Channel)
                    .ToHashSet();
                var succeeded = channels.Count(successfulChannels.Contains);
                var failed = channels.Count - succeeded;

                ScanText = failed == 0
                    ? $"扫码完成：成功 {succeeded} 路"
                    : $"扫码失败：成功 {succeeded} 路，失败 {failed} 路";
                StatusText = ScanText;
                return failed == 0;
            }
            catch (Exception ex)
            {
                _log.Error($"烧录扫码异常：{ex.Message}");
                ScanText = $"扫码异常：{ex.Message}";
                StatusText = ScanText;
                return false;
            }
            finally
            {
                IsScanning = false;
            }
        }

        /// <summary>通道卡片清单：行数就是配置里的通道行数，界面按它排</summary>
        public ObservableCollection<FlashChannelCardViewModel> Channels { get; } = new();

        /// <summary>本机可用串口（配置对话框的下拉数据源）</summary>
        public List<string> AvailablePorts { get; private set; } = new();

        public string AvailablePortsText => AvailablePorts.Count == 0
            ? "本机没识别到任何串口（设备管理器里一个 COM 都没有）"
            : string.Join("、", AvailablePorts);

        public string[] EraseSizeOptions => EraseSizeChoices;

        /// <summary>多通道烧录器的烧录核下拉（slq.exe --core）</summary>
        public string[] SlqCoreOptions { get; } = { "m3", "dsp", "m32" };

        public int[] DataBitsOptions { get; } = { 7, 8 };

        public int[] StopBitsOptions { get; } = { 1, 2 };

        /// <summary>芯片系列下拉项：显示中文、存枚举值（工具命令行了 -chip 的数字由驱动自己换算）</summary>
        public ChipOption[] ChipOptions { get; } =
        {
            new(FreqchipChip.Series802x, "802x 系列"),
            new(FreqchipChip.Series800x, "800x 系列"),
            new(FreqchipChip.Series30xx, "30xx 系列（波特率上限 460800）"),
            new(FreqchipChip.Series303x, "303x 系列"),
            new(FreqchipChip.Series508x, "508x 系列"),
        };

        /// <summary>从盘上重读配置并按最新通道清单重建卡片（换治具、或手工改过文件后用）</summary>
        public void LoadConfig()
        {
            _config = _configService.Load();
            OnPropertyChanged(nameof(UseGoogolReset));
            OnPropertyChanged(nameof(IsFreqchipCommandLineMode));
            OnPropertyChanged(nameof(IsFreqchipBurnerMode));
            RefreshPorts();

            Channels.Clear();
            _cardsByChannel.Clear();
            _selectedCard = null;
            for (var i = 0; i < _config.Channels.Count; i++)
            {
                var card = new FlashChannelCardViewModel(i + 1, _config.Channels[i], _config);
                card.SetPhases(JobPhases);
                Channels.Add(card);
                _cardsByChannel[card.Channel] = card;
                card.PropertyChanged += OnCardConfigChanged;
            }

            SelectedCard = Channels.FirstOrDefault();
            ApplyJobToCards();
            ApplyBarcodeVisibility();
            RecomputeSummary();
            OnPropertyChanged(nameof(Config));     // 绑的是 Config.WizPro.* 这条路径：换了一份配置对象就得重走一次
            ValidateConfig();
        }

        /// <summary>刷新串口列表：只保留系统当前枚举到的口，已消失的配置值仍留在输入框里并由校验提示，不再混进下拉选项。</summary>
        private void RefreshPorts()
        {
            AvailablePorts = SerialPort.GetPortNames()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p)
                .ToList();

            OnPropertyChanged(nameof(AvailablePorts));
            OnPropertyChanged(nameof(AvailablePortsText));
            ValidateConfig();
        }

        // ==================== 本轮动作 ====================

        /// <summary>本轮做什么（烧 Flash / 烧富芮坤 / All）</summary>
        public FlashJob SelectedJob
        {
            get => _job;
            private set
            {
                if (!SetProperty(ref _job, value)) return;

                OnPropertyChanged(nameof(IsFlashJob));
                OnPropertyChanged(nameof(IsFreqchipJob));
                OnPropertyChanged(nameof(IsAllJob));
                OnPropertyChanged(nameof(ActionHintText));
                // 卡片显示哪个串口跟着第一阶段的动作走；真跑起来后由 SetPhase 换成当前阶段那个
                ApplyJobToCards();
                // 换动作等于换了一轮：上一轮的结果不属于这一颗芯片，留着会让人拿 Flash 的结论判富芮坤
                ResetResults();
                ValidateConfig();
            }
        }

        /// <summary>本轮只烧 SPI Flash</summary>
        public bool IsFlashJob
        {
            get => _job == FlashJob.WizProFlash;
            set { if (value) SelectedJob = FlashJob.WizProFlash; }
        }

        /// <summary>本轮只烧富芮坤主控</summary>
        public bool IsFreqchipJob
        {
            get => _job == FlashJob.FreqchipMcu;
            set { if (value) SelectedJob = FlashJob.FreqchipMcu; }
        }

        /// <summary>本轮 All：两段连着走，默认选这一档</summary>
        public bool IsAllJob
        {
            get => _job == FlashJob.All;
            set { if (value) SelectedJob = FlashJob.All; }
        }

        /// <summary>本轮这一档要显示哪几段（All 两段、单独动作一段）：卡片上每段各写自己的串口，不再跟着阶段切换显示哪个口</summary>
        public FlashAction[] JobPhases => SelectedJob.ToPhases();

        /// <summary>这一段并行跑起来时界面写"两段并行"，串行时才写"第几段"——并行没有"下一段"可报</summary>
        private bool IsOverlapped => _phases.Length > 1;

        /// <summary>把这一档要显示的段发到卡片上：All 上下两段、单独动作只留那一段</summary>
        private void ApplyJobToCards()
        {
            var phases = JobPhases;
            foreach (var card in Channels) card.SetPhases(phases);
        }

        /// <summary>All 分到第几段了（单独动作永远写“1/1”）</summary>
        public string PhaseText
        {
            get
            {
                var all = JobPhases;
                if (_phases.Length == 0) return $"阶段 1/{all.Length}：待开始";
                if (IsOverlapped) return $"两段并行：{string.Join(" + ", _phases.Select(p => p.ToDisplayText()))}";
                return $"阶段 {Array.IndexOf(all, _phases[0]) + 1}/{all.Length}：{_phases[0].ToDisplayText()}";
            }
        }

        /// <summary>正在跑的那一段（或两段）的中文叫法，汇总行用它</summary>
        private string RunningPhaseText => _phases.Length switch
        {
            0 => JobPhases[0].ToDisplayText(),
            1 => _phases[0].ToDisplayText(),
            _ => string.Join("+", _phases.Select(p => p.ToDisplayText())),
        };

        /// <summary>动作说明</summary>
        public string ActionHintText => SelectedJob switch
        {
            FlashJob.WizProFlash => "只烧 SPI Flash",
            FlashJob.FreqchipMcu => Config.Freqchip.Mode == FreqchipFlashMode.Burner
                ? "只烧富芮坤（多通道烧录器）"
                : "只烧富芮坤；提示时按复位",
            _ => _config.EnablePhaseOverlap
                ? $"All：两段并行，间隔 {Math.Clamp(_config.PhaseOverlapSeconds, 1, MaxOverlapSeconds)} 秒"
                : "All：先整批 Flash，再整批富芮坤",
        };

        // ==================== 轮次状态与汇总 ====================

        /// <summary>是否有烧录轮次在跑（跑起来锁住整页配置）</summary>
        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (!SetProperty(ref _isRunning, value)) return;

                OnPropertyChanged(nameof(IsIdle));
                OnPropertyChanged(nameof(RoundVisual));
                OnPropertyChanged(nameof(VerdictText));
                // 烧录轮收轮也是后台回调落回 UI 线程，没有输入事件：不补这一句开始/清空/保存配置会一直灰着
                RequeryCommands();
            }
        }

        /// <summary>没在跑（配置区与通道清单的可编辑性吃它）</summary>
        public bool IsIdle => !IsRunning && !IsScanning;

        /// <summary>是否正在探测烧录器</summary>
        public bool IsDetecting
        {
            get => _isDetecting;
            private set
            {
                if (!SetProperty(ref _isDetecting, value)) return;

                OnPropertyChanged(nameof(IsDetectingText));
                // 探测完成同样是从后台任务回来，不重问一遍 CanExecute，“探测烧录器”与开始烧录都会停在灰态
                RequeryCommands();
            }
        }

        /// <summary>探测进行中的提示文字</summary>
        public string IsDetectingText => IsDetecting ? "探测中：逐个串口读取自报通道号" : string.Empty;

        /// <summary>是否正在调用 WizProXF_PlusX.exe 下载工程数据。</summary>
        public bool IsDownloading
        {
            get => _isDownloading;
            private set
            {
                if (!SetProperty(ref _isDownloading, value)) return;

                OnPropertyChanged(nameof(IsDownloadingText));
                RequeryCommands();
            }
        }

        /// <summary>工程数据下载进行中的提示文字。</summary>
        public string IsDownloadingText => IsDownloading ? "工程数据下载中..." : string.Empty;

        public bool TryOpenConfig()
        {
            if (!IsRunning && !IsScanning && !IsDetecting && !FlashRunState.IsScanning) return true;

            StatusText = IsRunning
                ? "烧录运行中，不能打开配置"
                : IsScanning || FlashRunState.IsScanning
                    ? "扫码中，不能打开配置"
                    : "探测中，不能打开配置";
            return false;
        }

        /// <summary>本轮轮次号（与记录文件里的轮次列一致，事后按它聚合整批）</summary>
        public string RoundId
        {
            get => _roundId;
            private set => SetProperty(ref _roundId, value);
        }

        public FlashChannelCardViewModel? SelectedCard
        {
            get => _selectedCard;
            set
            {
                if (!SetProperty(ref _selectedCard, value)) return;

                OnPropertyChanged(nameof(HasSelectedCard));
            }
        }

        /// <summary>右侧明细当前选中的页签：0=烧录信息、1=报文，决定「复制明细」复制哪份</summary>
        public int DetailTabIndex
        {
            get => _detailTabIndex;
            set => SetProperty(ref _detailTabIndex, value);
        }

        private int _detailTabIndex;

        public bool HasSelectedCard => SelectedCard != null;

        /// <summary>本轮已通过的通路数</summary>
        public int SuccessCount
        {
            get => _successCount;
            private set => SetProperty(ref _successCount, value);
        }

        /// <summary>本轮未通过的通路数（含失败与取消）</summary>
        public int FailedCount
        {
            get => _failedCount;
            private set => SetProperty(ref _failedCount, value);
        }

        /// <summary>本轮被跳过的通路数（点名了但清单里没有、或这一路没启用）</summary>
        public int SkippedCount
        {
            get => _skippedCount;
            private set => SetProperty(ref _skippedCount, value);
        }

        public int WaitingCount
        {
            get => _waitingCount;
            private set => SetProperty(ref _waitingCount, value);
        }

        /// <summary>正在跑的通路数（不含等人动作的）</summary>
        public int RunningCount
        {
            get => _runningCount;
            private set => SetProperty(ref _runningCount, value);
        }

        /// <summary>本轮没开始的通路数</summary>
        public int IdleCount
        {
            get => _idleCount;
            private set => SetProperty(ref _idleCount, value);
        }

        /// <summary>汇总徽章的颜色语义：有路在等动作时优先用"等人"那档，催操作人员去按复位</summary>
        public ChannelVisual RoundVisual => IsRunning
            ? WaitingCount > 0 ? ChannelVisual.Waiting : ChannelVisual.Running
            : SettledCount == 0 ? ChannelVisual.Idle
            : FailedCount + SkippedCount > 0 ? ChannelVisual.Failed
            : ChannelVisual.Success;

        /// <summary>已落定的通路数</summary>
        private int SettledCount => SuccessCount + FailedCount + SkippedCount;

        /// <summary>汇总徽章文字</summary>
        public string VerdictText => IsRunning
            ? WaitingCount > 0 ? $"等 {WaitingCount} 路按复位" : "进行中"
            : SettledCount == 0 ? "未开始"
            : FailedCount > 0 ? $"{FailedCount} 路未通过"
            : SkippedCount > 0 ? $"有 {SkippedCount} 路没烧"
            : "全部通过";

        /// <summary>本轮一行汇总：动作、通过比、耗时</summary>
        public string RoundSummaryText
        {
            get => _roundSummaryText;
            private set => SetProperty(ref _roundSummaryText, value);
        }

        private string _roundSummaryText = string.Empty;

        /// <summary>本轮整批耗时文字</summary>
        public string RoundElapsedText => _roundWatch?.IsRunning == true
            ? $"已用 {_roundWatch.Elapsed.TotalSeconds:0.#}s"
            : _roundWatch != null ? $"用时 {_roundWatch.Elapsed.TotalSeconds:0.#}s" : string.Empty;

        /// <summary>操作提示一行（保存结果、校验拦下的原因都写这里）</summary>
        public string StatusText
        {
            get => _statusText;
            private set
            {
                if (!SetProperty(ref _statusText, value)) return;

                OnPropertyChanged(nameof(HasStatusText));
            }
        }

        public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

        /// <summary>配置校验出来的问题清单（空表示没问题）</summary>
        public string ConfigIssueText
        {
            get => _configIssueText;
            private set
            {
                if (!SetProperty(ref _configIssueText, value)) return;

                OnPropertyChanged(nameof(HasConfigIssueText));
            }
        }

        public bool HasConfigIssueText => !string.IsNullOrWhiteSpace(ConfigIssueText);

        /// <summary>探测烧录器的结果：只念出"哪个口上挂着几号烧录器"，串口仍由人填</summary>
        public string DetectText
        {
            get => _detectText;
            private set => SetProperty(ref _detectText, value);
        }

        // ==================== 命令 ====================

        public ICommand StartRoundCommand { get; }
        public ICommand StopRoundCommand { get; }
        public ICommand ResetResultsCommand { get; }
        public ICommand SaveConfigCommand { get; }
        public ICommand RefreshPortsCommand { get; }
        public ICommand DetectProgrammersCommand { get; }
        public ICommand CheckAllChannelsCommand { get; }
        public ICommand UncheckAllChannelsCommand { get; }
        public ICommand StartSelectedChannelCommand { get; }
        public ICommand CopyTraceCommand { get; }
        public ICommand SelectFlashCommand { get; }
        public ICommand SelectFreqchipCommand { get; }
        public ICommand SelectAllCommand { get; }
        public ICommand DownloadProjectDataCommand { get; }

        /// <summary>本轮要烧的通道号：只按卡片上唯一一份「本轮执行」选择</summary>
        public List<int> TargetChannels => Channels
            .Where(c => c.Selected)
            .Select(c => c.Channel)
            .ToList();

        private void SetAllSelected(bool value)
        {
            foreach (var card in Channels) card.Selected = value;
        }

        // ==================== 开轮与收轮 ====================

        /// <summary>开一轮：先自动补齐本轮条码，再校验配置并开烧。</summary>
        private Task StartRoundAsync(IReadOnlyList<int>? only) => StartRoundCoreAsync(only);

        /// <summary>明细里的「单路烧录」：只烧这一路并自动纳入本轮。</summary>
        private async Task StartChannelAsync(FlashChannelCardViewModel? card)
        {
            if (card == null) return;

            if (IsRunning)
            {
                StatusText = "本轮还在跑";
                return;
            }

            await StartRoundCoreAsync(new[] { card.Channel });
        }

        /// <summary>卡片右键“停止测试”：只停这一路，其余路照常跑完</summary>
        public void StopChannel(FlashChannelCardViewModel? card)
        {
            if (card == null) return;

            if (!IsRunning)
            {
                StatusText = $"{card.Title} 未在运行";
                return;
            }

            _log.Info($"===== 收到停止{card.Title}的请求（其余路不受影响） =====");
            _flashing.CancelChannel(card.Channel);
            StatusText = $"已请求停止{card.Title}";
        }

        /// <summary>开轮真正入口：启用条码时先扫描本轮 targets，成功后再做配置校验并开烧。</summary>
        private async Task StartRoundCoreAsync(IReadOnlyList<int>? only)
        {
            _log.Info($"{DateTime.Now} Start calling the FlashingViewModel.StartRoundCoreAsync() method . {Environment.NewLine}");
            try
            {
                if (IsRunning || IsScanning || FlashRunState.IsScanning)
                {
                    StatusText = IsScanning || FlashRunState.IsScanning ? "扫码中，请稍候" : "本轮还在跑";
                    return;
                }

                if (TestRunState.IsRunning)
                {
                    StatusText = "测试运行中，不能开烧";
                    _log.Warn("测试方案正在跑，忽略启动烧录轮的请求");
                    return;
                }

                var targets = only?.ToList() ?? TargetChannels;
                if (only != null)
                    foreach (var channel in targets)
                        if (_cardsByChannel.TryGetValue(channel, out var card))
                            card.Selected = true;

                if (targets.Count == 0)
                {
                    StatusText = "未勾选通道";
                    return;
                }

                if (!SaveConfigCore(quiet: true)) return;

                // 开轮前立即重置上一轮结果：扫码期间卡片不再残留旧的红绿状态
                ResetResults();
                _pending.Clear();

                if (Config.RequireBarcode && !await ScanChannelsAsync(targets)) return;

                // 只有本轮真实扫了码才把条码写进记录；关闭条码校验时卡片上保留的是上一颗的旧条码，不能带进本轮
                _roundBarcodes = _config.RequireBarcode
                    ? targets
                        .Where(t => _cardsByChannel.TryGetValue(t, out var card)
                            && !string.IsNullOrWhiteSpace(card.Barcode))
                        .ToDictionary(t => t, t => _cardsByChannel[t].Barcode)
                    : new Dictionary<int, string>();

                var issues = BuildIssues(targets);
                if (issues.Count > 0)
                {
                    StatusText = "配置还有问题：" + issues[0];
                    _log.Warn($"烧录轮次被配置校验拦下：{string.Join("；", issues)}");
                    return;
                }

                _phases = Array.Empty<FlashAction>();
                var startedAt = DateTime.Now;
                _roundStartedAt = startedAt;
                _roundTargets = targets.ToList();
                RoundId = $"{startedAt:yyyyMMdd-HHmmss}-{SelectedJob.ToDisplayText()}";
                IsRunning = true;
                FlashRunState.SetRunning(true);
                _roundWatch = Stopwatch.StartNew();
                _roundCts = new CancellationTokenSource();
                _roundDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                StatusText = SelectedJob switch
                {
                    FlashJob.All when _config.EnablePhaseOverlap => $"本轮 All：{targets.Count} 路并发（两段并行）",
                    FlashJob.All => $"本轮 All：{targets.Count} 路并发",
                    _ => $"本轮{SelectedJob.ToDisplayText()}：{targets.Count} 路并发",
                };
                foreach (var card in Channels) card.IsBusy = true;
                _flushTimer.Start();
                _ = RunJobAsync(targets, _roundCts.Token);
            }
            catch (Exception ex)
            {
                _log.Error($"开烧录轮失败：{ex.Message}", ex);
                StatusText = $"开烧失败：{ex.Message}";
                if (IsRunning) FinishRound();
            }
            finally
            {
                _log.Info($"{DateTime.Now} Ended calling the FlashingViewModel.StartRoundCoreAsync() method . {Environment.NewLine}");
            }
        }

        /// <summary>
        /// 把本轮选的那一档展开成段跑：单独动作就一段；All 默认“整批 Flash → 整批富芮坤”串行两段，开了时间切换则两段并行。
        /// </summary>
        private async Task RunJobAsync(List<int> targets, CancellationToken ct)
        {
            var phases = JobPhases;
            var overlapped = phases.Length > 1 && _config.EnablePhaseOverlap;
            OnUi(() =>
            {
                _phases = overlapped ? phases : new[] { phases[0] };
                OnPropertyChanged(nameof(PhaseText));
                OnPropertyChanged(nameof(RoundSummaryText));
            });

            try
            {
                await EnsureMcuResetReadyAsync(phases, ct).ConfigureAwait(false);
                if (overlapped) await RunOverlappedAsync(phases, targets, ct).ConfigureAwait(false);
                else await RunSequentialAsync(phases, targets, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 整轮被打断时不会再有逐路快照，这里把还挂在“进行中”的段补成已取消（已落定的段与没参与的通道都不动）
                var stuck = targets.ToList();
                OnUi(() =>
                {
                    foreach (var channel in stuck)
                        if (_cardsByChannel.TryGetValue(channel, out var card)) card.MarkCanceled();
                });
            }
            catch (Exception ex)
            {
                _log.Error($"烧录轮异常结束：{ex.Message}", ex);
                var stuck = targets.ToList();
                OnUi(() =>
                {
                    foreach (var channel in stuck)
                        if (_cardsByChannel.TryGetValue(channel, out var card)) card.MarkCanceled();
                    StatusText = $"本轮异常结束：{ex.Message}";
                });
            }

            // 本轮结束刷新一次串口列表（烧录期间拔插过就要重认），再收尾
            OnUi(() =>
            {
                _phases = Array.Empty<FlashAction>();
                RefreshPorts();
                FinishRound();
            });
        }

        /// <summary>
        /// 本轮要烧主控时先打开自动复位用的固高 IO 卡，并把 D000~D007 置高；等工具报 Ready 后再把目标 DO 拉低并保持。
        /// 初始化不成不拦烧录，只提示并退回人工按复位。
        /// </summary>
        private async Task EnsureMcuResetReadyAsync(FlashAction[] phases, CancellationToken ct)
        {
            if (!phases.Contains(FlashAction.FreqchipMcu)) return;

            var problem = await _flashing.PrepareMcuResetAsync(ct).ConfigureAwait(false);
            if (problem == null || ct.IsCancellationRequested) return;   // 初始化途中被停就不弹了，这一轮根本不烧

            _log.Warn($"主控自动复位不可用：{problem}");
            OnUi(() => StatusText = problem);
            // BeginInvoke 而不是在这一层等弹窗：这条链跑在后台线程，同步弹出会把整轮的启动一起钉住
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                MessageBox.Show(problem, "主控自动复位", MessageBoxButton.OK, MessageBoxImage.Warning)));
        }

        /// <summary>
        /// 串行两段：整批 Flash 全部落定后，再把通过的那几路整批烧主控。
        /// 下一段只接上一段烧成功的那几路：上一颗没烧好时烧它多半只会拿到一句握手失败，反而把真因盖住。
        /// </summary>
        private async Task RunSequentialAsync(FlashAction[] phases, List<int> targets, CancellationToken ct)
        {
            var running = targets;
            for (var i = 0; i < phases.Length; i++)
            {
                var phase = phases[i];
                if (running.Count == 0)
                {
                    // i==0 时没有上一段可提：直接报本轮，否则 phases[-1] 越界
                    var last = i == 0 ? "本轮" : phases[i - 1].ToDisplayText();
                    OnUi(() => StatusText = $"{last} 没有一路通过，{phase.ToDisplayText()} 不启动");
                    return;
                }

                if (phases.Length > 1)
                {
                    var set = phase;
                    OnUi(() =>
                    {
                        _phases = new[] { set };
                        OnPropertyChanged(nameof(PhaseText));
                        OnPropertyChanged(nameof(RoundSummaryText));
                    });
                }

                running = await RunPhaseAndRecordAsync(phase, running, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 时间切换两段并行：整批发出 Flash 后隔 <see cref="FlashingConfig.PhaseOverlapSeconds"/> 秒就起主控，两段同时在跑、互不等待。
        /// 起算点是整批开始那一刻的固定间隔，Flash 提前烧完不会让主控提前起；
        /// 主控段拿全部参烧目标、不按 Flash 结果筛——现场确认过主控 boot 不在本轮新写的 Flash 内容里，Flash 完没完跟主控能不能握手是两件事。
        /// </summary>
        private async Task RunOverlappedAsync(FlashAction[] phases, List<int> targets, CancellationToken ct)
        {
            var gap = TimeSpan.FromSeconds(Math.Clamp(_config.PhaseOverlapSeconds, 1, MaxOverlapSeconds));
            var flash = RunPhaseAndRecordAsync(phases[0], targets, ct);
            try
            {
                await Task.Delay(gap, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 间隔里被停：Flash 段自己收尾，主控段不再起
                await flash.ConfigureAwait(false);
                throw;
            }

            var mcu = RunPhaseAndRecordAsync(phases[1], targets, ct);
            await Task.WhenAll(flash, mcu).ConfigureAwait(false);
        }

        /// <summary>跑一段：终值走同一条队列刷到卡片、按段落记录，返回这一段通过、可以进下一段的通道号</summary>
        private async Task<List<int>> RunPhaseAndRecordAsync(
            FlashAction phase, List<int> targets, CancellationToken ct)
        {
            var reports = await RunPhaseAsync(phase, targets, ct).ConfigureAwait(false);
            foreach (var report in reports) _pending[(report.Action, report.Channel)] = report;
            // CSV 落盘改到 FinishRound 统一做：保证烧录完（含取消/异常收尾）都能生成，避免某段抛异常时整份记录丢失

            // 段终值先刷到卡片上：并行时另一段的快照也在往同一张卡片走，抢在这一刻刷才看得见这一段的结论
            OnUi(FlushPending);
            return reports.Where(r => r.Success == true).Select(r => r.Channel).ToList();
        }

        /// <summary>跑一个阶段：单独抽出是为了取消时能分清楚“整轮报错”与“这一路被停”</summary>
        private Task<IReadOnlyList<ChannelFlashReport>> RunPhaseAsync(FlashAction phase, List<int> targets, CancellationToken ct)
            => _flashing.RunRoundAsync(phase, targets, OnChannelReport, ct);

        /// <summary>编排回调来自各通道自己的线程：只留同一动作同一通道的最新一份快照，交给节拍刷新</summary>
        private void OnChannelReport(ChannelFlashReport report) => _pending[(report.Action, report.Channel)] = report;

        /// <summary>把动作排回 UI 线程：已经在 UI 线程就直接执行，不刻意多一次跳转</summary>
        private static void OnUi(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.Invoke(action);
        }

        /// <summary>把待刷的快照摊到卡片上（只跑在 UI 线程）</summary>
        private void FlushPending()
        {
            if (!_flushTimer.Dispatcher.CheckAccess())
            {
                OnUi(FlushPending);
                return;
            }

            if (_pending.IsEmpty) return;

            foreach (var key in _pending.Keys.ToList())
            {
                if (!_pending.TryRemove(key, out var report)) continue;
                // 键上的动作只用来把两段的快照分开；卡片按通道号找，进去后再由卡片自己按动作交给对应那一行
                if (_cardsByChannel.TryGetValue(key.Item2, out var card)) card.Apply(report);
            }

            RecomputeSummary();
            OnPropertyChanged(nameof(RoundElapsedText));
        }

        private void StopRound()
        {
            _log.Info("===== 收到停止烧录请求 =====");
            _roundCts?.Cancel();
            StatusText = "已请求停止本轮";
        }

                private void FinishRound()
        {
            // 防止同一轮收尾被触发两次：重复执行会生成重复的 CSV/PDF
            if (_finishingRound) return;
            _finishingRound = true;
            try
            {
                _flushTimer.Stop();
                FlushPending();
                _roundWatch?.Stop();
                ExportRoundCsv();          // 烧录完立刻生成 CSV（含取消/异常收尾）
                ExportRoundPdf();          // 卡片此刻是落定结果；条码保留在卡片上用于显示
                _roundTargets = Array.Empty<int>();
                _roundCts?.Dispose();
                _roundCts = null;
                _roundBarcodes = null;

                foreach (var card in Channels) card.IsBusy = false;
                IsRunning = false;
                FlashRunState.SetRunning(false);

                RecomputeSummary();
                OnPropertyChanged(nameof(RoundElapsedText));
                OnPropertyChanged(nameof(PhaseText));
            }
            finally
            {
                // 上面收尾全部走完才放行关窗口的等待（中间任何一步抛异常也不能漏这一句）
                _roundDone?.TrySetResult();
                _roundDone = null;
                _finishingRound = false;
            }
        }

        /// <summary>
        /// 关窗口前调用：先请求停止，再泵送 UI 消息等本轮收尾（杀工具进程、关串口、写记录、生成 PDF）跑完；等到超时也放行，不拦住用户。
        /// 不等就退进程，富芮坤工具会作为孤儿进程继续占着那一路的 COM，下一次开软件只看到"打开串口失败"，却查不出是谁占着。
        /// </summary>
        public void StopAndAwaitWrapUp(int timeoutMs = 10_000)
        {
            if (_awaitingWrapUp) return;

            var pending = _roundDone;
            var hasPdf = false;
            lock (_pdfTaskLock) hasPdf = _pdfTasks.Count > 0;
            if (!IsRunning && pending == null && !hasPdf) return;
            _awaitingWrapUp = true;

            try
            {
                if (IsRunning)
                {
                    _log.Info("===== 关闭窗口：先请求停止烧录，等本轮收尾 =====");
                    _roundCts?.Cancel();
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null) return;

                // 两个回调都排回 UI 线程，避开"退出标志比 PushFrame 先生效"的抢时间
                var frame = new DispatcherFrame();
                var waitTask = WaitForRoundAndPdfAsync(pending);
                waitTask.ContinueWith(_ => dispatcher.Invoke(() => frame.Continue = false), TaskScheduler.Default);
                _ = Task.Delay(timeoutMs).ContinueWith(_ => dispatcher.Invoke(() => frame.Continue = false), TaskScheduler.Default);
                Dispatcher.PushFrame(frame);

                if (!waitTask.IsCompleted)
                    _log.Warn($"烧录轮收尾等待 {timeoutMs / 1000}s 仍未完成，不阻拦退出；工具进程可能还占着那几路的串口，PDF 可能还没写完");
            }
            finally
            {
                _awaitingWrapUp = false;
            }
        }

        /// <summary>等本轮任务收尾，再等它启动的全部 PDF 生成任务结束</summary>
        private async Task WaitForRoundAndPdfAsync(TaskCompletionSource? pending)
        {
            if (pending != null) await pending.Task.ConfigureAwait(false);

            while (true)
            {
                Task[] tasks;
                lock (_pdfTaskLock)
                {
                    _pdfTasks.RemoveAll(t => t.IsCompleted);
                    tasks = _pdfTasks.ToArray();
                }
                if (tasks.Length == 0) return;

                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch { /* 每个 PDF 任务内部已记日志，这里只负责等完 */ }
            }
        }

        /// <summary>登记一个后台 PDF 生成任务：退出前会被等待，完成后自动从清单移除</summary>
        private void TrackPdfTask(IFlashReportService reportService, FlashRoundReport report, string subDirectory)
        {
            var task = Task.Run(() =>
            {
                try
                {
                    var path = reportService.ExportRound(report, subDirectory);
                    if (!string.IsNullOrEmpty(path)) _log.Info($"烧录 PDF 已生成（{subDirectory}）：{path}");
                }
                catch (Exception ex)
                {
                    _log.Error($"烧录 PDF 生成失败（{subDirectory}）：{ex.Message}", ex);
                }
            });

            lock (_pdfTaskLock) _pdfTasks.Add(task);
            _ = task.ContinueWith(t =>
            {
                lock (_pdfTaskLock) _pdfTasks.Remove(t);
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// 本轮结束后自动出一份 PDF 报告（工程详细版）：只把本轮实际参与通道的落定结果交给服务，写盘在后台线程，不挡界面收尾。
        /// 取的是卡片上的最新快照（FinishRound 已先 FlushPending），所以与界面看到的结论一致。
        /// </summary>
                private void ExportRoundPdf()
        {
            if (_pdfReport == null)
            {
                _log.Warn("烧录 PDF 未生成：报告服务未注入");
                return;
            }
            if (string.IsNullOrEmpty(RoundId))
            {
                _log.Warn("烧录 PDF 未生成：本轮轮次号为空");
                return;
            }
            // 只写本轮实际参与的通道；_roundTargets 为空说明本轮未正常开跑，不回退到勾选通道，避免把没跑的通道写进报告
            if (_roundTargets.Count == 0)
            {
                _log.Warn("烧录 PDF 未生成：本轮没有参与通道");
                return;
            }

            try
            {
                var allChannels = Channels
                    .Where(c => _roundTargets.Contains(c.Channel))
                    .Select(BuildChannelReport)
                    .OfType<FlashChannelReport>()
                    .ToList();
                if (allChannels.Count == 0)
                {
                    _log.Warn("烧录 PDF 未生成：本轮没有可写入的通道");
                    return;
                }

                var reportService = _pdfReport;

                // 1. 整体报告：全部通道（无论成功失败）
                var allReport = new FlashRoundReport(
                    RoundId, _roundStartedAt, DateTime.Now, BuildRoundModeText(), SoftwareVersion, allChannels);
                TrackPdfTask(reportService, allReport, "All");

                // 2. 仅成功通道报告
                var passChannels = allChannels
                    .Where(c =>
                    {
                        var card = Channels.FirstOrDefault(ch => ch.Channel == c.Channel);
                        return card != null && card.Success == true;
                    })
                    .ToList();
                if (passChannels.Count > 0)
                {
                    var passReport = new FlashRoundReport(
                        RoundId, _roundStartedAt, DateTime.Now, BuildRoundModeText(), SoftwareVersion, passChannels);
                    TrackPdfTask(reportService, passReport, "Pass");
                }

                // 3. 仅明确失败通道报告：跳过/取消/未完成不算失败，只出现在 All 里
                var failChannels = allChannels
                    .Where(c =>
                    {
                        var card = Channels.FirstOrDefault(ch => ch.Channel == c.Channel);
                        return card != null && card.Stage == FlashStage.Failed;
                    })
                    .ToList();
                if (failChannels.Count > 0)
                {
                    var failReport = new FlashRoundReport(
                        RoundId, _roundStartedAt, DateTime.Now, BuildRoundModeText(), SoftwareVersion, failChannels);
                    TrackPdfTask(reportService, failReport, "Fail");
                }

                _log.Info($"烧录 PDF 已提交生成：轮次 {RoundId}，全部 {allChannels.Count} 路，成功 {passChannels.Count} 路，失败 {failChannels.Count} 路");
            }
            catch (Exception ex)
            {
                _log.Error($"组装烧录报告失败，不影响本轮结果：{ex.Message}");
            }
        }

        /// <summary>
        /// 烧录结束后立刻生成当天的 CSV 记录：按本轮实际参与通道与显示的段各写一行，取消/异常收尾也能落盘。
        /// </summary>
                private void ExportRoundCsv()
        {
            if (string.IsNullOrEmpty(RoundId))
            {
                _log.Warn("烧录 CSV 未生成：本轮轮次号为空");
                return;
            }
            // 只写本轮实际参与的通道；不回退到勾选通道，避免把没跑的通道写进记录
            if (_roundTargets.Count == 0)
            {
                _log.Warn("烧录 CSV 未生成：本轮没有参与通道");
                return;
            }

            try
            {
                var reports = new List<ChannelFlashReport>();
                foreach (var card in Channels.Where(c => _roundTargets.Contains(c.Channel)))
                {
                    foreach (var row in card.Rows.Where(r => r.Visible))
                    {
                        var stage = row.Stage == FlashStage.Idle ? FlashStage.Skipped : row.Stage;
                        reports.Add(new ChannelFlashReport(
                            card.Channel, card.Name, row.PortLabel, row.Action, stage, row.Percent,
                            row.Detail, null, row.Trace, TimeSpan.FromSeconds(row.ElapsedSeconds), row.RawLog.ToArray()));
                    }
                }

                if (reports.Count == 0)
                {
                    _log.Warn("烧录 CSV 未生成：本轮没有可写入的通道");
                    return;
                }

                _records.AppendRound(RoundId, reports, _roundBarcodes);
            }
            catch (Exception ex)
            {
                _log.Error($"烧录 CSV 生成失败，不影响本轮结果：{ex.Message}");
            }
        }

        /// <summary>把一张卡片的落定结果转成报告里的一路：本轮没显示的段不写，Idle 段按跳过记并写清原因</summary>
        private FlashChannelReport? BuildChannelReport(FlashChannelCardViewModel card)
        {
            var actions = new List<FlashActionReport>();
            var previousStage = FlashStage.Idle;
            foreach (var row in card.Rows.Where(r => r.Visible))
            {
                var stage = row.Stage;
                var detail = row.Detail;
                // All 串行时后面的段没进：卡片上停在“等待开始”，报告里按跳过写清楚原因
                if (stage == FlashStage.Idle)
                {
                    stage = FlashStage.Skipped;
                    detail = previousStage switch
                    {
                        FlashStage.Failed => "上一段未通过，未进入本段",
                        FlashStage.Canceled => "上一段已取消，未进入本段",
                        _ => "本轮未参与",
                    };
                }
                previousStage = stage;

                // 原文拷一份快照：后台生成报告期间界面再复位/下一轮也不能改到这一份
                actions.Add(new FlashActionReport(row.Action, stage, row.PortLabel, row.ElapsedSeconds, detail,
                    row.RawLog.ToArray()));
            }

            // 报告里的条码取本轮扫码结果：关闭条码校验时卡片上保留的是上一颗的旧条码，不能写进本轮报告
            var barcode = _roundBarcodes != null && _roundBarcodes.TryGetValue(card.Channel, out var code)
                ? code
                : string.Empty;

            return actions.Count == 0
                ? null
                : new FlashChannelReport(card.Channel, card.Name, barcode, actions);
        }

        /// <summary>报告页头的作业模式文案：与界面当前这一档一致</summary>
        private string BuildRoundModeText() => SelectedJob switch
        {
            FlashJob.WizProFlash => "烧 Flash",
            FlashJob.FreqchipMcu => "烧富芮坤",
            _ => _config.EnablePhaseOverlap ? "All（烧 Flash + 烧富芮坤，两段并行）" : "All（先烧 Flash，再烧富芮坤）",
        };

        /// <summary>清成未开始：换动作、或新一轮开始前</summary>
        private void ResetResults()
        {
            foreach (var card in Channels) card.Reset();
            RecomputeSummary();
            OnPropertyChanged(nameof(RoundElapsedText));
        }

        /// <summary>按卡片当前状态重算汇总计数与徽章</summary>
        private void RecomputeSummary()
        {
            var ok = 0;
            var fail = 0;
            var skipped = 0;
            var waiting = 0;
            var running = 0;
            var idle = 0;

            foreach (var card in Channels)
            {
                // 先分"落定了没"，落定的按结论归档（取消也算没通过），没落定的才分到等人/在跑
                if (card.Stage == FlashStage.Idle) idle++;
                else if (card.Stage == FlashStage.Skipped) skipped++;
                else if (card.Success == true) ok++;
                else if (card.Stage is FlashStage.Failed or FlashStage.Canceled) fail++;
                else if (card.Stage == FlashStage.WaitingReset) waiting++;
                else running++;
            }

            SuccessCount = ok;
            FailedCount = fail;
            SkippedCount = skipped;
            WaitingCount = waiting;
            RunningCount = running;
            IdleCount = idle;

            RoundSummaryText = $"本轮{SelectedJob.ToDisplayText()}（{RunningPhaseText}）：通过 {ok}｜未通过 {fail}｜跳过 {skipped}｜" +
                               $"进行中 {running}（等人按复位 {waiting}）｜未开始 {idle}";
            OnPropertyChanged(nameof(RoundVisual));
            OnPropertyChanged(nameof(VerdictText));
            OnPropertyChanged(nameof(TargetChannels));
        }

        // ==================== 配置保存与校验 ====================

        private void SaveConfig() => SaveConfigCore(quiet: false);

        /// <summary>落盘配置。quiet=true 是开轮前的自动保存：成功不吭声，失败必须吭声并让调用方别再往下开烧（配置没写进去，烧的是上一份）。</summary>
        private bool SaveConfigCore(bool quiet)
        {
            _log.Info($"{DateTime.Now} Start calling the FlashingViewModel.SaveConfigCore() method . {Environment.NewLine}");
            try
            {
                _configService.Save(_config);
                OnPropertyChanged(nameof(Config));
                OnPropertyChanged(nameof(UseGoogolReset));
                ValidateConfig();
                if (!quiet) StatusText = $"配置已保存（{_config.Channels.Count} 路）";
                return true;
            }
            catch (Exception ex)
            {
                _log.Error($"保存烧录配置失败：{ex.Message}", ex);
                StatusText = $"保存失败：{ex.Message}";
                return false;
            }
            finally
            {
                _log.Info($"{DateTime.Now} Ended calling the FlashingViewModel.SaveConfigCore() method . {Environment.NewLine}");
            }
        }

        /// <summary>配置对话框（全局参数或通道配置）点确定时走这里：落盘、重拼校验、刷串口列表。</summary>
        public bool SaveConfigFromDialog() => SaveConfigCore(quiet: false);

        /// <summary>某一行的串口或参与开关改了：马上重查一遍配置问题，让「烧录配置 → 通道配置」那页的红字同步更新。卡片实例在轮次之间不变，只在 <see cref="LoadConfig"/> 重建那一次挂上来；旧卡片连着它的委托一起被回收，不用手动摘。</summary>
        private void OnCardConfigChanged(object? sender, PropertyChangedEventArgs e)
        {
            // 勾选某一路（或卡片被点中）→ 它就是扫码目标：接着扫码，条码落到这张卡片上
            if (e.PropertyName == nameof(FlashChannelCardViewModel.Selected)
                && sender is FlashChannelCardViewModel picked && picked.Selected
                && _config.RequireBarcode)
            {
                SelectedCard = picked;
            }

            if (e.PropertyName is nameof(FlashChannelCardViewModel.Selected)
                or nameof(FlashChannelCardViewModel.WizProPortName)
                or nameof(FlashChannelCardViewModel.FreqchipPortName))
                ValidateConfig();
        }

        /// <summary>重算配置问题清单并刷到界面上（只查本轮勾选的路，未参与的不阻塞开烧）</summary>
        private void ValidateConfig()
        {
            var issues = BuildIssues(null);
            ConfigIssueText = issues.Count == 0
                ? string.Empty
                : string.Join(Environment.NewLine, issues.Select((text, i) => $"{i + 1}. {text}"));
        }

        /// <summary>
        /// 开烧前的问题清单：只列"放过去必然整批失败且看不出真因"的那几类。
        /// 工具/固件路径与芯片-波特率搭配由驱动自己的校验函数说，口径与编排那边完全一致，不在界面上另写一套。
        /// </summary>
        /// <param name="targets">只看这几路（明细里单路开烧时传那一路）；为空表示查本轮勾选的路</param>
        private List<string> BuildIssues(IReadOnlyList<int>? targets)
        {
            var issues = new List<string>();
            var livePorts = SerialPort.GetPortNames();
            var rows = Channels
                .Where(c => targets == null ? c.Selected : targets.Contains(c.Channel))
                .ToList();
            var phases = SelectedJob.ToPhases();
            var needWiz = phases.Contains(FlashAction.WizProFlash);
            var needFreq = phases.Contains(FlashAction.FreqchipMcu);
            var burnerMode = Config.Freqchip.Mode == FreqchipFlashMode.Burner;

            // 串口按两颗芯片各查一道：重复占用与配了已经不存在的口，是现场最常见的两种错位
            CheckPortGroup(issues, "烧录器串口", needWiz, rows
                .Select(c => (c.Channel, c.Title, Port: c.WizProPortName)), livePorts);
            CheckPortGroup(issues, "主控烧录串口", needFreq && !burnerMode, rows
                .Select(c => (c.Channel, c.Title, Port: c.FreqchipPortName)), livePorts);

            // WizPro 版本基准校验和若填写，必须是 8 位十六进制；否则版本对比永远不通过、白配置
            if (needWiz && Config.WizPro.EnableVersionConsistencyCheck && !string.IsNullOrWhiteSpace(Config.WizPro.VersionBaselineChecksumHex))
            {
                var hex = Config.WizPro.VersionBaselineChecksumHex.Trim();
                if (hex.Length != 8 || !hex.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f')))
                    issues.Add($"WizPro 版本基准校验和需为 8 位十六进制（如 1F1DA006），当前填了 '{hex}'");
            }

            if (needWiz && needFreq && !burnerMode && Config.EnablePhaseOverlap)
            {
                var overlappedPorts = rows
                    .SelectMany(c => new[]
                    {
                        (c.Channel, Title: $"{c.Title} 烧 Flash", Port: c.WizProPortName?.Trim() ?? string.Empty, Action: FlashAction.WizProFlash),
                        (c.Channel, Title: $"{c.Title} 烧富芮坤", Port: c.FreqchipPortName?.Trim() ?? string.Empty, Action: FlashAction.FreqchipMcu),
                    })
                    .Where(r => r.Port.Length > 0)
                    .GroupBy(r => r.Port, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1
                        && g.Any(r => r.Action == FlashAction.WizProFlash)
                        && g.Any(r => r.Action == FlashAction.FreqchipMcu));

                foreach (var group in overlappedPorts)
                    issues.Add($"{group.Key} 被 Flash 与主控共用");
            }

            // 本轮要跑的几个阶段都查：All 两段都要用，只查第一段会让第二段在卡片上报同一句路径错
            if (needFreq)
            {
                if (burnerMode)
                {
                    // 多通道烧录器是单 COM 全局的：只校验一次工具/固件/串口，不看每路的 FreqchipPortName。
                    // rows 为空（配置对话框里还没勾通道）时不把"没选通道"当配置错误；开烧前 targets 必不为空会再校验。
                    if (rows.Count > 0)
                    {
                        var problem = SlqBurner.CheckArguments(Config.Freqchip.Slq, rows.Count);
                        if (problem != null) issues.Add(problem);
                    }
                }
                else
                {
                    // 逐路查工具与固件参数：只报第一个问题（路径这类全局错会在每路重复一遍，念着像八条路各有毛病）
                    foreach (var card in rows)
                    {
                        var problem = FreqchipFlasher.CheckArguments(Config.Freqchip, card.FreqchipPortName);
                        if (problem == null) continue;

                        issues.Add($"{card.Title}：{problem}");
                        break;
                    }
                }
            }

            if (needWiz && needFreq && Config.EnablePhaseOverlap &&
                (Config.PhaseOverlapSeconds < 1 || Config.PhaseOverlapSeconds > MaxOverlapSeconds))
                issues.Add($"时间切换间隔需 1～{MaxOverlapSeconds} 秒");

            if (needFreq && Config.UseGoogolReset &&
                (Config.ResetPulseMs < 1 || Config.ResetPulseMs > MaxResetPulseMs))
                issues.Add($"复位脉宽需 1～{MaxResetPulseMs} 毫秒");

            return issues;
        }

        /// <summary>同一个动作下的串口逐路查：重复占用、本机已消失的口、本轮要用却没配的口</summary>
        private void CheckPortGroup(
            List<string> issues, string label, bool required,
            IEnumerable<(int Channel, string Title, string Port)> rows, string[] livePorts)
        {
            var filled = rows
                .Select(r => (r.Channel, r.Title, Port: r.Port.Trim()))
                .Where(r => r.Port.Length > 0)
                .ToList();

            foreach (var group in filled.GroupBy(r => r.Port, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                issues.Add($"{label} {group.Key} 重复占用");

            foreach (var row in filled.Where(r => !livePorts.Contains(r.Port, StringComparer.OrdinalIgnoreCase)))
                issues.Add($"{row.Title} {label}不存在");

            // 这一轮用不上的那颗芯片不算问题：只烧富芮坤时没配烧录器口不影响这一轮，反过来也是
            if (!required) return;

            var none = rows.Where(r => string.IsNullOrWhiteSpace(r.Port)).Select(r => r.Title).ToList();
            if (none.Count > 0)
                issues.Add($"{label}未配：{string.Join("、", none)}");
        }

        // ==================== 明细与记录 ====================

        private void CopyTraceToClipboard()
        {
            var card = SelectedCard;
            if (card == null) return;

            try
            {
                var wantRaw = DetailTabIndex == 1;
                // 一张卡片两段：按显示的段各拼一块，每块顶上写清是哪一颗、哪个口，厂商看这份就知道哪一段属于哪一路
                var blocks = card.Rows.Where(r => r.Visible).Select(r =>
                {
                    var lines = wantRaw ? r.RawLog : r.Trace;
                    var head = $"{r.Title}｜{r.PortLabel}｜{r.StageText}｜{r.DetailText}";
                    return lines.Count > 0 ? head + Environment.NewLine + string.Join(Environment.NewLine, lines) : head;
                }).ToList();
                var text = string.Join(Environment.NewLine + Environment.NewLine, blocks);
                Clipboard.SetText(text);
                var what = wantRaw ? "报文" : "明细";
                StatusText = $"已复制{card.Title}的{what}（{blocks.Count} 段）";
            }
            catch (Exception ex)
            {
                // 剪贴板被别的程序占着时只报一句，别让它把界面带崩
                _log.Warn($"复制明细失败：{ex.Message}");
                StatusText = $"复制失败：{ex.Message}";
            }
        }

        // ==================== 工程数据下载 ====================

        /// <summary>手动调用厂商命令行工具，把工程数据下载进烧录器；下载完成后仍由原 APRG 流程启动芯片烧写。</summary>
        private async Task DownloadProjectDataAsync()
        {
            IsDownloading = true;
            try
            {
                var result = await _projectDataDownloader.DownloadAsync(Config.WizPro);
                StatusText = result.Success
                    ? "工程数据下载成功"
                    : $"工程数据下载失败：{result.Message}";
            }
            catch (OperationCanceledException)
            {
                StatusText = "工程数据下载已取消";
            }
            catch (Exception ex)
            {
                _log.Error($"工程数据下载异常：{ex.Message}", ex);
                StatusText = $"工程数据下载异常：{ex.Message}";
            }
            finally
            {
                IsDownloading = false;
            }
        }

        // ==================== 烧录器探测 ====================

        /// <summary>
        /// 逐个串口发 RDMC，把设备自报的通道号念出来给人对着填。只念不填：设备自报编号与治具接线的对应关系只有现场知道，替人填错比让人自己填更糟。
        /// 每个口都要等它回应或超时，口多时耗时长是预期的；进度按行念出来，避免被当成卡住。
        /// </summary>
        private async Task DetectProgrammersAsync()
        {
            IsDetecting = true;
            var lines = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                RefreshPorts();
                var ports = AvailablePorts;
                if (ports.Count == 0)
                {
                    DetectText = "本机没有可用串口";
                    return;
                }

                for (var i = 0; i < ports.Count; i++)
                {
                    var port = ports[i];
                    DetectText = $"探测中（{i + 1}/{ports.Count}）：{port}";
                    lines.Add(await ProbeOneAsync(port, cts.Token).ConfigureAwait(false));
                    DetectText = string.Join(Environment.NewLine, lines);
                }

                DetectText = lines.Count > 0 ? string.Join(Environment.NewLine, lines) : "没探到烧录器";
                StatusText = "探测结束：按自报通道号填写对应通道";
            }
            catch (Exception ex)
            {
                _log.Warn($"探测烧录器中断：{ex.Message}");
                StatusText = $"探测中断：{ex.Message}";
            }
            finally
            {
                IsDetecting = false;
            }
        }

        /// <summary>开一个口读一次自报身份：任何异常都转成一行文字，探测不能因为一个坏口整个停掉</summary>
        private async Task<string> ProbeOneAsync(string port, CancellationToken ct)
        {
            try
            {
                using IWizProProgrammer programmer = new WizProProgrammer(0, port, Config.WizPro, _log);
                await programmer.OpenAsync(ct).ConfigureAwait(false);
                var identity = await programmer.QueryIdentityAsync(ct).ConfigureAwait(false);
                await programmer.CloseAsync().ConfigureAwait(false);

                return identity == null
                    ? $"{port}：连上了但没回 RDMC（不是 WizPro 烧录器，或这块 USB 转串口芯片不支持 1M 波特率）"
                    : $"{port}：烧录器自报通道 {identity.ChannelId}｜{identity.ProductInfo}";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"{port}：打不开（{ex.Message.Split('\n')[0]}）";
            }
        }

        /// <summary>芯片系列下拉项：Value 存进配置，Label 给界面看</summary>
        public sealed record ChipOption(FreqchipChip Value, string Label);
    }
}
