using TORNPISolution.Common;
using TORNPISolution.Share.Models;

namespace TORNPISolution.ViewModels
{
    /// <summary>卡片配色语义：界面按它决定底色与角标，VM 不直接碰画笔资源</summary>
    public enum ChannelVisual
    {
        /// <summary>还没开始</summary>
        Idle,

        /// <summary>正在跑（自检、擦除、写入、校验）</summary>
        Running,

        /// <summary>在等人做动作（按复位键），需要提示操作人员</summary>
        Waiting,

        /// <summary>本轮通过</summary>
        Success,

        /// <summary>本轮没通过</summary>
        Failed,

        /// <summary>没参与或被取消</summary>
        Skipped,
    }

    /// <summary>阶段到配色的换算：一段（行）和整张卡片（聚合）共用一份口径，两边只会算出的 Stage 不同</summary>
    internal static class ChannelVisualMapper
    {
        public static ChannelVisual Of(FlashStage stage, bool? success) => stage switch
        {
            FlashStage.Succeeded => success == true ? ChannelVisual.Success : ChannelVisual.Failed,
            FlashStage.Failed => ChannelVisual.Failed,
            FlashStage.WaitingReset => ChannelVisual.Waiting,
            FlashStage.Skipped or FlashStage.Canceled => ChannelVisual.Skipped,
            FlashStage.Idle => ChannelVisual.Idle,
            _ => ChannelVisual.Running,
        };
    }

    /// <summary>
    /// 卡片里的一段（一颗芯片）：All 档一张卡片上下两段，各走各的串口、进度与结论。
    /// 拆段是因为并行时"等芯片复位"和"写入 60%"会在同一行里互相盖掉，两段分开才看得出这一路到底卡在哪一段。
    /// </summary>
    public class FlashChannelRowViewModel : ViewModelBase
    {
        private readonly Func<string> _portGetter;

        private bool _visible = true;
        private FlashStage _stage = FlashStage.Idle;
        private int _percent = -1;
        private string _detail = "等待开始";
        private bool? _success;
        private IReadOnlyList<string> _trace = Array.Empty<string>();
        private IReadOnlyList<string> _rawLog = Array.Empty<string>();
        private string _elapsedText = string.Empty;
        private double _elapsedSeconds;

        public FlashChannelRowViewModel(FlashAction action, Func<string> portGetter)
        {
            Action = action;
            _portGetter = portGetter;
        }

        public FlashAction Action { get; }

        /// <summary>段名（就是这一颗芯片的中文叫法）</summary>
        public string Title => Action.ToDisplayText();

        /// <summary>本轮这一档要不要显示这一段：单独动作只显示自己那一段，All 两段都显示</summary>
        public bool Visible
        {
            get => _visible;
            set => SetProperty(ref _visible, value);
        }

        /// <summary>这一段用的串口（直接从配置对象现取，配置页改完这里跟着变）</summary>
        public string PortLabel => _portGetter() switch
        {
            { Length: > 0 } port => port,
            _ => Action == FlashAction.WizProFlash ? "未配烧录器串口" : "未配主控串口",
        };

        /// <summary>串口改了由卡片叫这一句：段上的口名不是自己的字段，绑定不会自动重算</summary>
        public void RaisePortChanged() => OnPropertyChanged(nameof(PortLabel));

        public FlashStage Stage
        {
            get => _stage;
            private set
            {
                if (!SetProperty(ref _stage, value)) return;

                OnPropertyChanged(nameof(StageText));
                OnPropertyChanged(nameof(ResultText));
                OnPropertyChanged(nameof(DetailText));
                OnPropertyChanged(nameof(HasResult));
                OnPropertyChanged(nameof(Visual));
                OnPropertyChanged(nameof(IsSettled));
                OnPropertyChanged(nameof(ShowPercentText));
            }
        }

        public int Percent
        {
            get => _percent;
            private set
            {
                if (!SetProperty(ref _percent, value)) return;

                OnPropertyChanged(nameof(PercentText));
                OnPropertyChanged(nameof(PercentValue));
                OnPropertyChanged(nameof(ShowProgress));
                OnPropertyChanged(nameof(ShowPercentText));
            }
        }

        public string Detail
        {
            get => _detail;
            private set
            {
                if (!SetProperty(ref _detail, value)) return;

                OnPropertyChanged(nameof(DetailText));
            }
        }

        public bool? Success
        {
            get => _success;
            private set
            {
                if (!SetProperty(ref _success, value)) return;

                OnPropertyChanged(nameof(ResultText));
                OnPropertyChanged(nameof(HasResult));
                OnPropertyChanged(nameof(Visual));
            }
        }

        /// <summary>这一段的明细时间线</summary>
        public IReadOnlyList<string> Trace
        {
            get => _trace;
            private set => SetProperty(ref _trace, value);
        }

        /// <summary>这一段与设备的原始往来报文（烧录器是帧十六进制、富芮坤是控制台 stdout），落定后才填</summary>
        public IReadOnlyList<string> RawLog
        {
            get => _rawLog;
            private set => SetProperty(ref _rawLog, value);
        }

        public string ElapsedText
        {
            get => _elapsedText;
            private set => SetProperty(ref _elapsedText, value);
        }

        /// <summary>这一段实测耗时（秒）：PDF 报告要数值，界面上只看 ElapsedText</summary>
        public double ElapsedSeconds
        {
            get => _elapsedSeconds;
            private set => _elapsedSeconds = value;
        }

        /// <summary>这一段落定了没（卡片聚合整路状态时吃它）</summary>
        public bool IsSettled => Stage is FlashStage.Succeeded or FlashStage.Failed or FlashStage.Skipped or FlashStage.Canceled;

        public string StageText => Stage.ToDisplayText();

        public string PercentText => Percent >= 0 ? $"{Percent}%" : string.Empty;

        /// <summary>进度条用的数值：没给比例时按 0 画，靠 ShowProgress 隐藏整条</summary>
        public double PercentValue => Percent >= 0 ? Math.Clamp(Percent, 0, 100) : 0;

        /// <summary>设备这一步有没有给出可算的比例</summary>
        public bool ShowProgress => Percent >= 0;

        /// <summary>落定后进度条已到 100%，不再重复显示 100% 文字，给耗时和结论留位置</summary>
        public bool ShowPercentText => ShowProgress && !IsSettled;

        /// <summary>结果角标：没结论时显示当前阶段，避免段上一片空白</summary>
        public string ResultText => Success switch
        {
            true => "PASS",
            false => "FAIL",
            _ => StageText,
        };

        /// <summary>是否已有结论：角标只在落定时显示，没落定时阶段文字已经在下面一行写过</summary>
        public bool HasResult => Success != null;

        /// <summary>明细行：与段名同名的那句不重复写，否则开局"等待开始"会在卡片上重复两遍</summary>
        public string DetailText => Detail == StageText ? string.Empty : Detail;

        public ChannelVisual Visual => ChannelVisualMapper.Of(Stage, Success);

        /// <summary>把编排发来的一段快照刷进来</summary>
        public void Apply(ChannelFlashReport report)
        {
            Percent = report.Percent;
            Detail = report.Detail;
            Trace = report.Trace;
            RawLog = report.RawLog;
            ElapsedSeconds = report.Elapsed.TotalSeconds;
            ElapsedText = report.Elapsed.TotalSeconds >= 0.1 ? $"{report.Elapsed.TotalSeconds:0.#}s" : string.Empty;
            Success = report.Success;
            Stage = report.Stage;      // 放最后：它要触发的派生属性依赖上面几项已经就位
        }

        /// <summary>清成未开始（换动作、或新一轮开始前）</summary>
        public void Reset()
        {
            Percent = -1;
            Detail = "等待开始";
            Trace = Array.Empty<string>();
            RawLog = Array.Empty<string>();
            ElapsedSeconds = 0;
            ElapsedText = string.Empty;
            Success = null;
            Stage = FlashStage.Idle;
        }

        /// <summary>界面侧取消收尾：整轮被打断时来不及落定的这一段在这里补上，免得段停在"进行中"</summary>
        public void MarkCanceled()
        {
            if (IsSettled || Stage == FlashStage.Idle) return;

            Success = false;
            Detail = "已取消";
            Stage = FlashStage.Canceled;
        }
    }

    /// <summary>
    /// 烧录页的一张通道卡片：既是配置行（这一路用哪两个串口），也是状态行（两颗芯片各一段进度与结果）。
    /// 配置与状态放同一张卡片、且开烧后锁死串口下拉：现场最容易出的错是盯着通道 3 的结果、实际烧的是配错串口的另一路，挨在一起才能当场看出错位。
    /// 卡片底色与角标是整路的结论：两段里有一段没过，整张卡片就是红的，别让人要看两遍才知道这颗废了。
    /// </summary>
    public class FlashChannelCardViewModel : ViewModelBase
    {
        private readonly FlashChannelSettings _settings;
        private readonly FlashingConfig _config;

        private bool _selected = true;
        private bool _isBusy;
        private string _wizProPortName;
        private string _freqchipPortName;

        public FlashChannelCardViewModel(int channel, FlashChannelSettings settings, FlashingConfig config)
        {
            Channel = channel;
            _settings = settings;
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _wizProPortName = settings.WizProPortName?.Trim() ?? string.Empty;
            _freqchipPortName = settings.FreqchipPortName?.Trim() ?? string.Empty;
            _settings.WizProPortName = _wizProPortName;
            _settings.FreqchipPortName = _freqchipPortName;

            Rows = new[]
            {
                new FlashChannelRowViewModel(FlashAction.WizProFlash, () => WizProPortName),
                new FlashChannelRowViewModel(FlashAction.FreqchipMcu, FreqchipPortDisplay),
            };
        }

        /// <summary>
        /// 富芮坤行显示的端口：多通道烧录器模式下全通道共用一个烧录器串口（不按通道分），
        /// 命令行模式下仍显示本通道自己的主控串口。
        /// </summary>
        private string FreqchipPortDisplay()
            => _config.Freqchip.Mode == FreqchipFlashMode.Burner
                ? _config.Freqchip.Slq.PortName?.Trim() ?? string.Empty
                : FreqchipPortName;

        /// <summary>烧录方式（命令行/烧录器）切换后刷新富芮坤行的端口标签</summary>
        public void RaiseFreqchipPortChanged() => Rows[1].RaisePortChanged();

        /// <summary>通道号，就是清单里的行号（第一行是通道 1）</summary>
        public int Channel { get; }

        public string Title => $"通道 {Channel}";

        /// <summary>两颗芯片各一段：All 档卡片上下两行，单独动作由 <see cref="SetPhases"/> 只留一段</summary>
        public IReadOnlyList<FlashChannelRowViewModel> Rows { get; }

        /// <summary>本轮这一档实际在显示的段（聚合整路状态只看这些，没显示的一段不该把结论拖成"进行中"）</summary>
        private List<FlashChannelRowViewModel> ActiveRows => Rows.Where(r => r.Visible).ToList();

        /// <summary>位号（配置区可直接改，改完随 flashing.json 一起落盘）</summary>
        public string Name
        {
            get => _settings.Name;
            set
            {
                if (_settings.Name == value) return;

                _settings.Name = value;
                OnPropertyChanged();
            }
        }

        /// <summary>本轮要不要烧这一路</summary>
        public bool Selected
        {
            get => _selected;
            set
            {
                if (!SetProperty(ref _selected, value)) return;
                OnPropertyChanged(nameof(StatusBadgeText));
                OnPropertyChanged(nameof(StatusBadgeVisible));
                OnPropertyChanged(nameof(CardBadgeVisible));
            }
        }

        public string StatusBadgeText => Selected ? ResultText : "未参与";

        public bool StatusBadgeVisible => !Selected || HasResult;

        /// <summary>卡片底部只提示未参与；段结果由各芯片行自己显示，避免整路结论重复</summary>
        public bool CardBadgeVisible => !Selected;

        /// <summary>本通道烧录器串口（SPI Flash 用）</summary>
        public string WizProPortName
        {
            get => _wizProPortName;
            set
            {
                value = value?.Trim() ?? string.Empty;
                if (!SetProperty(ref _wizProPortName, value)) return;
                _settings.WizProPortName = value;
                Rows[0].RaisePortChanged();
            }
        }

        /// <summary>本通道主控烧录串口（富芮坤用）</summary>
        public string FreqchipPortName
        {
            get => _freqchipPortName;
            set
            {
                value = value?.Trim() ?? string.Empty;
                if (!SetProperty(ref _freqchipPortName, value)) return;
                _settings.FreqchipPortName = value;
                Rows[1].RaisePortChanged();
            }
        }

        /// <summary>本轮扫入的产品条码（由对应海康相机回填；启用条码校验时为空不允许开烧）</summary>
        public string Barcode
        {
            get => _settings.Barcode;
            set
            {
                if (_settings.Barcode == value) return;
                _settings.Barcode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BarcodeText));
            }
        }

        /// <summary>卡片上显示的条码文本：没扫时显示“未扫码”，与通道/串口同一行文风格，不放输入框</summary>
        public string BarcodeText => string.IsNullOrWhiteSpace(_settings.Barcode) ? "未扫码" : _settings.Barcode;

        private bool _barcodeVisible;

        /// <summary>是否显示条码输入框：跟随配置里的“启用条码校验”，关掉时完全不影响现有流程</summary>
        public bool BarcodeVisible
        {
            get => _barcodeVisible;
            set => SetProperty(ref _barcodeVisible, value);
        }

        /// <summary>开烧中：锁住串口下拉与勾选，避免跑一半改配置</summary>
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value)) OnPropertyChanged(nameof(IsIdle));
            }
        }

        /// <summary>没在跑（界面用它控制可编辑性）</summary>
        public bool IsIdle => !IsBusy;

        // ==================== 整路聚合状态 ====================

        /// <summary>
        /// 这一路本轮的状态：有一段没过就是没过（已经废掉的路要当场发红，不能跟着另一段一起显示"进行中"）；
        /// 都落定了看结论；还没落定的取在跑的那一段，其中"等芯片复位"优先——汇总行按它算等人按复位。
        /// </summary>
        public FlashStage Stage
        {
            get
            {
                var rows = ActiveRows;
                if (rows.Count == 0) return FlashStage.Idle;

                if (rows.Any(r => r.Stage == FlashStage.Failed)) return FlashStage.Failed;
                if (rows.All(r => r.IsSettled))
                {
                    if (rows.All(r => r.Success == true)) return FlashStage.Succeeded;
                    // 整路没烧（两段都是跳过）不能被算成失败，汇总那边按"跳过"归档
                    if (rows.All(r => r.Stage == FlashStage.Skipped)) return FlashStage.Skipped;
                    return rows.Any(r => r.Stage == FlashStage.Canceled) ? FlashStage.Canceled : FlashStage.Failed;
                }

                var pending = rows.Where(r => !r.IsSettled && r.Stage != FlashStage.Idle).ToList();
                if (pending.Count == 0) return FlashStage.Idle;
                return (pending.FirstOrDefault(r => r.Stage == FlashStage.WaitingReset) ?? pending[0]).Stage;
            }
        }

        /// <summary>整路结论：显示出来的每一段都落定且都过才算过；有一段没过就是没过；还有段在跑就是 null</summary>
        public bool? Success
        {
            get
            {
                var rows = ActiveRows;
                if (rows.Count == 0 || rows.Any(r => !r.IsSettled)) return null;
                return rows.All(r => r.Success == true);
            }
        }

        /// <summary>结果角标：没结论时显示当前阶段，避免卡片上一片空白</summary>
        public string ResultText => Success switch
        {
            true => "PASS",
            false => "FAIL",
            _ => Stage.ToDisplayText(),
        };

        /// <summary>是否已有结论：角标只在落定时显示，没落定时段上已经把阶段写过了</summary>
        public bool HasResult => Success != null;

        public ChannelVisual Visual => ChannelVisualMapper.Of(Stage, Success);

        /// <summary>本轮这一档显示哪几段（单独动作一段、All 两段），换动作与开轮前调用</summary>
        public void SetPhases(IReadOnlyList<FlashAction> phases)
        {
            foreach (var row in Rows) row.Visible = phases.Contains(row.Action);

            RaiseAggregate();
        }

        /// <summary>把编排发来的快照按动作分到对应那一段上</summary>
        public void Apply(ChannelFlashReport report)
        {
            var row = Rows.FirstOrDefault(r => r.Action == report.Action);
            if (row == null) return;

            row.Apply(report);
            RaiseAggregate();
        }

        /// <summary>清成未开始（换动作、或新一轮开始前）</summary>
        public void Reset()
        {
            foreach (var row in Rows) row.Reset();
            RaiseAggregate();
        }

        /// <summary>界面侧取消收尾：单路取消由编排发 Canceled 快照，整轮被打断时来不及落定的这几段在这里补上，免得卡片停在"进行中"。</summary>
        public void MarkCanceled()
        {
            foreach (var row in Rows) row.MarkCanceled();

            IsBusy = false;
            RaiseAggregate();
        }

        /// <summary>段上的状态变了，卡片这一路的结论要重算：底色、角标、汇总计数都吃它</summary>
        private void RaiseAggregate()
        {
            OnPropertyChanged(nameof(Stage));
            OnPropertyChanged(nameof(Success));
            OnPropertyChanged(nameof(ResultText));
            OnPropertyChanged(nameof(HasResult));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(StatusBadgeVisible));
            OnPropertyChanged(nameof(Visual));
        }
    }
}
