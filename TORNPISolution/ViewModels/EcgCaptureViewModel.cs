using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SkiaSharp;
using TORNPISolution.Common;
using TORNPISolution.Data;
using TORNPISolution.Interface;
using TORNPISolution.Models;
using TORNPISolution.Service;
using TORNPISolution.Service.Communication;
using TORNPISolution.Share.Models;

namespace TORNPISolution.ViewModels
{
    /// <summary>
    /// ECG 波形采集页（按参考 xuanwu_pc_tools_v1.1.7 最新固件口径移植）：
    /// 07/13 读协议信息与模式 → 07/11 进入/退出 ECG 500 Hz → 05/73 开始/停止 → 05/93 TLV 解析 ADC 原值 + Goodix 处理值。
    /// 支持 40 Hz 波形检测（丢前 5 s）、导出稳定窗口、自动存盘、CSV 导出、报文记录与定位。压力测试 / MECG 自动化 / MIT 导出未移植。
    /// </summary>
    public class EcgCaptureViewModel : ViewModelBase
    {
        private const double RetentionSeconds = 10 * 60;
        private const double TrimChunkSeconds = 60;
        private const int MaxDisplayPoints = 3000;
        private const int MaxPendingWavePoints = 30000;

        private readonly EcgCaptureService _service;
        private readonly ILogService _log = new LogService(nameof(EcgCaptureViewModel));
        private readonly DispatcherTimer _uiTimer;
        private readonly EcgWaveformRecorder _recorder = new();

        // ==================== 串口/协议状态（RX 线程写，UI 读）====================
        private readonly object _rxLock = new();
        private EcgDeviceIdentity? _identity;
        private volatile bool _protocolConfirmed;
        private volatile byte _lastMode = 0xFF;
        private byte? _modeSwitchTarget;
        private bool _controlFlowActive;
        private bool _waitingForStart;
        private bool _isStoppingCapture;
        private int _latestHeartRate = -1;
        private int _connectionId;
        private int _lastSegId = -1;
        private long _expectedNextIndex = -1;
        private long _displaySkipUntilIndex = -1;
        private TaskCompletionSource<bool>? _stopCompletion;
        private bool _gotTailFrame;
        private DateTime? _tailWatchUntil;
        private ushort _snapshotReqId;
        private byte _statMeasurementResultCode = 0xFF;
        private int _statSegmentId = -1;
        private byte _statSegmentOrigin;
        private byte _statSensorState;
        private byte _statQualityState = 0xFF;
        private byte _statCaptureState = 0xFF;
        private bool _statHasSample;
        private bool _statFinal;
        private long _statDeliveredIndex = -1;
        private long _statDeviceLatestIndex = -1;
        private long _segPoints;
        private long _segValid;
        private long _segAdcSat;
        private long _segAdcMin = long.MaxValue;
        private long _segAdcMax = long.MinValue;
        private bool _statSaturationLogged;
        private DateTime? _acquisitionStartTime;
        private int _parseErrorLogged;

        // ==================== 数据缓冲（_rawLock 保护）====================
        private readonly ConcurrentQueue<EcgSample> _pointQueue = new();
        private readonly ConcurrentQueue<EcgSample> _mvPointQueue = new();
        private readonly List<EcgSample> _rawData = new();
        private readonly List<EcgSample> _mvRawData = new();
        private readonly object _rawLock = new();
        private readonly ConcurrentQueue<string> _logQueue = new();
        private readonly List<EcgPacketRecord> _packetRecords = new();
        private readonly object _pktLock = new();
        private int _pktSeq;
        private long _hostDroppedPoints;
        private int _pointIndex;
        private bool _hasAdcChannelSeen;
        private double _sampleRateHz = 500.0;
        private double _recordingRate = 500;
        private string? _sessionCsvPath;
        private double _savedThrough = double.NegativeInfinity;
        private long _lastSaveAt;
        private bool _recordWaveform;
        private DateTime _rateT0;
        private double _rateX0;
        private DateTime _statusUiUpdatedAt = DateTime.MinValue;
        private long _lastReportedDropCount;

        // 稳定窗口
        private long _dropBaseline;
        private double _captureTargetSeconds;
        private double _captureStopSeconds;
        private bool _pendingStableExport;
        private bool _pendingStableFileExport;
        private int _captureGeneration;
        private bool _hasFinalStableWindow;
        private StableWindow? _finalStableWindow;
        private List<EcgSample>? _untrimmedAdc;
        private List<EcgSample>? _untrimmedWave;

        private bool _isPaused;
        private string _hintText = "先「连接」产品串口，再「读取模式／版本」；产品 250 Hz 或台架 500 Hz 均可采集。";
        private string _packetLogText = string.Empty;
        private bool _packetLogDirty;
        private DateTime _packetLogRenderedAt;
        private readonly Queue<string> _logLines = new();
        private readonly StringBuilder _packetLogBuilder = new();

        public EcgCaptureViewModel(EcgCaptureService service)
        {
            _service = service;
            _service.FrameReceived += OnFrameReceived;

            Adc = new EcgTraceChannel(this, new EcgTraceStyle("ADC 原值", "码值", "F0", "F0",
                                      new SKColor(255, 0, 0), 8_200_000, 8_600_000, 1), s => s.Y);
            Millivolts = new EcgTraceChannel(this, new EcgTraceStyle("Goodix 处理值", "mV", "F2", "F1",
                                      new SKColor(0, 0, 255), -5, 5, 0.01), s => s.Y);
            Channels = new[] { Adc, Millivolts };

            ConnectCommand = new RelayCommand(async () => await ConnectAsync(), () => !_service.IsConnected && !_controlFlowActive && CanUsePort());
            DisconnectCommand = new RelayCommand(async () => await DisconnectAsync(), () => _service.IsConnected && !IsEcgTesting && !_controlFlowActive && !_service.IsDisconnecting);
            ReadDeviceModeCommand = new RelayCommand(async () => await QueryModeAsync(1500), () => _service.IsConnected && !_controlFlowActive);
            EnterEcgModeCommand = new RelayCommand(async () => await SwitchEcgModeAsync(1), () => CanEnterEcgMode);
            ExitEcgModeCommand = new RelayCommand(async () => await SwitchEcgModeAsync(0), () => CanExitEcgMode);
            StartEcgTestCommand = new RelayCommand(async () => await StartCaptureAsync(), () => CanStartEcgTest);
            StopEcgTestCommand = new RelayCommand(async () => await StopCaptureAsync("手动点击停止采集"), () => CanStopEcgTest);
            TogglePauseCommand = new RelayCommand(TogglePause, () => !_controlFlowActive);
            ExportCsvCommand = new RelayCommand(ExportCsv, () => CanOperateNormal);
            ClearDataCommand = new RelayCommand(ClearAllData, () => CanOperateNormal);
            ClearPacketsCommand = new RelayCommand(ClearPackets);
            ExportPacketCsvCommand = new RelayCommand(ExportPacketCsv);

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            _uiTimer.Tick += (_, _) => UiTimer_Tick();
            _uiTimer.Start();

            RefreshUiState();
        }

        // ==================== 界面绑定 ====================
        public EcgTraceChannel Adc { get; }
        public EcgTraceChannel Millivolts { get; }
        public EcgTraceChannel[] Channels { get; }

        public double SampleRateHz => _sampleRateHz;
        public string SampleRateText => $"{_sampleRateHz:F0} Hz";
        public bool IsPortOpen => _service.IsConnected;
        public string PortText => _service.PortSummary;
        public bool IsEcgTesting { get; private set; }
        public bool IsReplayMode => false;
        public bool IsPaused => _isPaused;
        public string PauseButtonText => _isPaused ? "继续波形/报文刷新" : "暂停波形/报文刷新";
        public string StopEcgTestButtonText => _isStoppingCapture ? "正在停止…" : "停止采集";
        public bool IsPortBusy => _service.IsPortBusy;

        public string DeviceModeText => _modeSwitchTarget switch
        {
            1 => "正在进入 ECG 500 Hz…",
            0 => "正在退出 ECG 模式…",
            _ when !IsPortOpen => "串口未连接",
            _ => _lastMode switch
            {
                0 => "当前模式：正常应用",
                1 => "当前模式：ECG 500 Hz",
                _ => "当前模式：待确认"
            }
        };

        private string _windowBpmText = "-- bpm";
        public string WindowBpmText
        {
            get => _windowBpmText;
            private set => SetProperty(ref _windowBpmText, value);
        }

        private string _measurementResultText = "--";
        public string MeasurementResultText
        {
            get => _measurementResultText;
            private set => SetProperty(ref _measurementResultText, value);
        }

        private double _acquisitionSeconds = 30.0;
        public double AcquisitionSeconds
        {
            get => _acquisitionSeconds;
            set
            {
                if (!double.IsFinite(value) || value < 0) value = 30.0;
                SetProperty(ref _acquisitionSeconds, value);
            }
        }

        private bool _skipStartWaveform = true;
        public bool SkipStartWaveform
        {
            get => _skipStartWaveform;
            set => SetProperty(ref _skipStartWaveform, value);
        }

        private bool _autoCropStableWindow = true;
        public bool AutoCropStableWindow
        {
            get => _autoCropStableWindow;
            set => SetProperty(ref _autoCropStableWindow, value);
        }

        private int _adcChannelMode;
        public int AdcChannelMode
        {
            get => _adcChannelMode;
            set
            {
                if (!SetProperty(ref _adcChannelMode, value)) return;
                ApplyAdcChannelMode();
            }
        }

        private bool _hasAdcChannel;
        public bool HasAdcChannel
        {
            get => _hasAdcChannel;
            private set => SetProperty(ref _hasAdcChannel, value);
        }

        private string _recordingStatus = "";
        public string RecordingStatus
        {
            get => _recordingStatus;
            private set => SetProperty(ref _recordingStatus, value);
        }

        public string HintText
        {
            get => _hintText;
            private set => SetProperty(ref _hintText, value);
        }

        public string PacketLogText
        {
            get => _packetLogText;
            private set => SetProperty(ref _packetLogText, value);
        }

        private string _segmentStatusText = "段：--";
        public string SegmentStatusText { get => _segmentStatusText; private set => SetProperty(ref _segmentStatusText, value); }
        private string _linkStateText = "采集状态：--";
        public string LinkStateText { get => _linkStateText; private set => SetProperty(ref _linkStateText, value); }
        private string _validRatioText = "有效点：--";
        public string ValidRatioText { get => _validRatioText; private set => SetProperty(ref _validRatioText, value); }
        private string _adcSaturationText = "ADC 饱和：--";
        public string AdcSaturationText { get => _adcSaturationText; private set => SetProperty(ref _adcSaturationText, value); }
        private string _adcRangeText = "ADC 峰峰：--";
        public string AdcRangeText { get => _adcRangeText; private set => SetProperty(ref _adcRangeText, value); }
        private string _indexLagText = "索引滞后：--";
        public string IndexLagText { get => _indexLagText; private set => SetProperty(ref _indexLagText, value); }
        private string _measuredRateText = "实测速率 -- Hz";
        public string MeasuredRateText { get => _measuredRateText; private set => SetProperty(ref _measuredRateText, value); }
        private string _followHintText = "";
        public string FollowHintText { get => _followHintText; private set => SetProperty(ref _followHintText, value); }

        public bool CanTogglePort => !_controlFlowActive && CanUsePort();
        public bool CanSelectPort => !IsPortOpen && !_controlFlowActive;
        public bool CanReadDeviceMode => IsPortOpen && !IsReplayMode && !_controlFlowActive;
        public bool CanEnterEcgMode => IsPortOpen && _lastMode == 0 && !IsEcgTesting && !_controlFlowActive;
        public bool CanExitEcgMode => IsPortOpen && _lastMode == 1 && !_controlFlowActive;
        public bool CanStartEcgTest => IsPortOpen && _lastMode != 0xFF && _protocolConfirmed && !IsReplayMode && !_controlFlowActive && !IsEcgTesting;
        public bool CanStopEcgTest => IsPortOpen && IsEcgTesting && !_controlFlowActive;
        public bool CanOperateNormal => !_controlFlowActive && !IsEcgTesting;
        public bool CanChangeAcquisitionTime => !IsEcgTesting && !_controlFlowActive;

        public ICommand ConnectCommand { get; }
        public ICommand DisconnectCommand { get; }
        public ICommand ReadDeviceModeCommand { get; }
        public ICommand EnterEcgModeCommand { get; }
        public ICommand ExitEcgModeCommand { get; }
        public ICommand StartEcgTestCommand { get; }
        public ICommand StopEcgTestCommand { get; }
        public ICommand TogglePauseCommand { get; }
        public ICommand ExportCsvCommand { get; }
        public ICommand ClearDataCommand { get; }
        public ICommand ClearPacketsCommand { get; }
        public ICommand ExportPacketCsvCommand { get; }

        private bool CanUsePort() => !TestRunState.IsRunning && !_service.IsPortBusy;

        // ==================== 连接与模式 ====================

        private async Task ConnectAsync()
        {
            if (!CanUsePort())
            {
                HintText = "整机那一轮或加速度充电检查还在用这个串口（或这一路正在收尾），先等它把口交出来再连";
                return;
            }

            try
            {
                var receipt = await _service.ConnectAsync();
                if (!string.IsNullOrEmpty(receipt)) HintText = receipt;
                if (_service.IsConnected)
                {
                    lock (_rxLock)
                    {
                        _connectionId++;
                        _protocolConfirmed = false;
                        _lastMode = 0xFF;
                        _identity = null;
                        _lastSegId = -1;
                        _expectedNextIndex = -1;
                        ResetLinkStatsLocked();
                    }
                    _recordWaveform = true;
                    ResetSessionRecording();
                    await QueryModeAsync(1500);
                }
            }
            catch (UnauthorizedAccessException)
            {
                HintText = "这个 COM 口正被别处占着（多半是「加速度充电检查」那一页连了还没点「断开」）：回那一页交出口再连";
            }
            catch (Exception ex)
            {
                _log.Error($"ECG 连接失败：{ex}", ex);
                HintText = $"连接失败：{ex.Message}";
            }
            finally
            {
                RefreshUiState();
            }
        }

        private async Task DisconnectAsync()
        {
            try
            {
                if (IsEcgTesting) await StopCaptureAsync("断开前停采");
                FlushRecording(force: true);
                _recordWaveform = false;
                await _service.DisconnectAsync();
                HintText = "已断开产品串口";
            }
            catch (Exception ex)
            {
                _log.Warn($"ECG 断开异常：{ex.Message}");
            }
            finally
            {
                RefreshUiState();
            }
        }

        private async Task QueryModeAsync(int timeoutMs)
        {
            if (!_service.IsConnected) return;
            try
            {
                var frame = await _service.RequestAsync(EcgWaveProtocol.FuncDevice, EcgWaveProtocol.CmdProtocolInfo,
                    Array.Empty<byte>(), timeoutMs);
                ApplyIdentity(frame?.Payload);
                HintText = _identity == null
                    ? "设备未应答 07/13：请检查串口参数、固件是否为最新协议"
                    : _identity.CanStreamEcg
                        ? "协议已确认：" + DeviceModeText
                        : $"协议或模式不匹配（mode={_identity.Mode} hz={_identity.Hz} format={_identity.Format}）";
            }
            catch (Exception ex)
            {
                _log.Warn($"读取模式失败：{ex.Message}");
            }
            finally
            {
                RefreshUiState();
            }
        }

        private async Task SwitchEcgModeAsync(byte targetMode)
        {
            if (!_service.IsConnected) return;
            _controlFlowActive = true;
            _modeSwitchTarget = targetMode;
            RefreshUiState();
            string action = targetMode == 1 ? "进入 ECG 500 Hz" : "退出 ECG 模式";
            try
            {
                var frame = await _service.RequestAsync(EcgWaveProtocol.FuncDevice, EcgWaveProtocol.CmdModeSwitch,
                    new[] { targetMode }, 5000);
                byte? ack = frame != null && frame.Payload.Length > 0 ? frame.Payload[0] : null;
                if (ack == 0xFF)
                {
                    const string reason = "设备返回 FF：请确认设备空闲后重试。";
                    AddLog($"[系统] {action}失败：{reason}");
                    MessageBox.Show(reason, "切换失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (ack == 0xFE)
                {
                    const string reason = "当前设备是 ECG 专用镜像，固定运行 500 Hz，无法切回产品模式。";
                    AddLog($"[系统] {action}被拒绝：{reason}");
                    MessageBox.Show(reason, "不支持切换", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                _lastMode = 0xFF;
                string status = ack == 0 ? "设备已确认收到切换指令。" : "未收到 07/11 ACK，可能已随 USB 断开。";
                const string reconnect = "请等设备重启完成，重新点「连接」并「读取模式／版本」。";
                await _service.DisconnectAsync();
                AddLog($"[系统] {status}{reconnect}");
                MessageBox.Show($"{status}\n{reconnect}", "手动重连", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AddLog($"[系统] {action}异常：{ex.Message}");
            }
            finally
            {
                _modeSwitchTarget = null;
                _controlFlowActive = false;
                RefreshUiState();
            }
        }

        // ==================== 开始/停止采集 ====================

        private async Task StartCaptureAsync()
        {
            if (!CanStartEcgTest) return;
            _controlFlowActive = true;
            RefreshUiState();
            try
            {
                var live = await QueryModeWithResultAsync(1500);
                if (live == null || !live.Value.identity.CanStreamEcg || live.Value.mode == 0xFF)
                {
                    MessageBox.Show("设备当前不在支持的 ECG 模式（需要最新固件 07/13 确认 07/13 + 05/93 协议）。\n请先点「读取模式／版本」，必要时「进入 ECG 500 Hz」。",
                        "模式不符", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                foreach (var channel in Channels) channel.LockAxisFromInputs();

                lock (_rxLock)
                {
                    _tailWatchUntil = null;
                    _gotTailFrame = false;
                    _waitingForStart = true;
                    _displaySkipUntilIndex = SkipStartWaveform ? -2 : -1;
                }

                ResetTimeOrigin();

                var frame = await _service.RequestAsync(EcgWaveProtocol.FuncMeasure, EcgWaveProtocol.CmdEcgTest,
                    new byte[] { 5, 0 }, 2500);
                byte? ack = frame != null && frame.Payload.Length > 0 ? frame.Payload[0] : null;
                bool started = ack == 0 || (ack == null && await QueryCaptureStateAsync() == 0);
                if (!started)
                {
                    MessageBox.Show("设备未确认开始采集，请检查报文记录和采集状态。", "开始失败",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                IsEcgTesting = true;
                bool trimWindow = SkipStartWaveform || AutoCropStableWindow;
                _captureTargetSeconds = AcquisitionSeconds > 0 ? AcquisitionSeconds : 0;
                _captureStopSeconds = ComputeCaptureStopSeconds(AcquisitionSeconds, SkipStartWaveform, AutoCropStableWindow);
                _dropBaseline = Interlocked.Read(ref _hostDroppedPoints);
                _pendingStableExport = trimWindow;
                _pendingStableFileExport = AutoCropStableWindow;
                AddLog(_captureStopSeconds > 0
                    ? $"[系统] 开始采集：自动停止阈值 {_captureStopSeconds:F1} s（显示目标 {_captureTargetSeconds:F1} s）"
                    : "[系统] 开始采集：不限时，需手动停止");
            }
            catch (Exception ex)
            {
                AddLog($"[系统] 开始采集异常：{ex.Message}");
            }
            finally
            {
                lock (_rxLock) { _waitingForStart = false; }
                _controlFlowActive = false;
                RefreshUiState();
            }
        }

        private async Task<(EcgDeviceIdentity identity, byte mode)?> QueryModeWithResultAsync(int timeoutMs)
        {
            try
            {
                var frame = await _service.RequestAsync(EcgWaveProtocol.FuncDevice, EcgWaveProtocol.CmdProtocolInfo,
                    Array.Empty<byte>(), timeoutMs);
                if (frame == null) return null;
                var identity = EcgWaveProtocol.ParseIdentity(frame.Payload);
                if (identity == null || !identity.CanStreamEcg) return null;
                return (identity, identity.Mode);
            }
            catch
            {
                return null;
            }
        }

        private async Task<byte?> QueryCaptureStateAsync()
        {
            try
            {
                var frame = await _service.RequestAsync(EcgWaveProtocol.FuncMeasure, EcgWaveProtocol.CmdCaptureState,
                    Array.Empty<byte>(), 500);
                return frame != null && frame.Payload.Length > 0 ? frame.Payload[0] : null;
            }
            catch
            {
                return null;
            }
        }

        private async Task StopCaptureAsync(string reason)
        {
            if (!IsEcgTesting || _controlFlowActive) return;
            AddLog($"[系统] 发起停采：{reason}");
            _controlFlowActive = true;
            _isStoppingCapture = true;
            RefreshUiState();
            try
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_rxLock)
                {
                    _gotTailFrame = false;
                    _stopCompletion = completion;
                }

                var watch = Stopwatch.StartNew();
                var frame = await _service.RequestAsync(EcgWaveProtocol.FuncMeasure, EcgWaveProtocol.CmdEcgTest,
                    new byte[] { 5, 1 }, 1500);
                byte? ack = frame != null && frame.Payload.Length > 0 ? frame.Payload[0] : null;
                bool stopped = ack == 0;
                if (!stopped)
                {
                    while (watch.ElapsedMilliseconds < 5000 && _service.IsConnected)
                    {
                        if (await Task.WhenAny(completion.Task, Task.Delay(400)) == completion.Task) { stopped = true; break; }
                        byte? state = await QueryCaptureStateAsync();
                        if (state == 1 || state == 2) { stopped = true; break; }
                    }
                }

                if (!stopped)
                {
                    MessageBox.Show("等待超时，尚未确认设备已停止。请检查报文记录后重试。", "停采未确认",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                IsEcgTesting = false;
                AddLog($"[系统] 已确认设备结束采集（{watch.ElapsedMilliseconds} ms）");
                lock (_rxLock)
                {
                    _acquisitionStartTime = null;
                    if (!_gotTailFrame) _tailWatchUntil = DateTime.Now.AddMilliseconds(500);
                }
                _captureStopSeconds = 0;

                if (_pendingStableExport)
                {
                    _pendingStableExport = false;
                    bool exportFile = _pendingStableFileExport;
                    _pendingStableFileExport = false;
                    double target = _captureTargetSeconds > 0 ? _captureTargetSeconds : StableWindowSelector.DefaultWindowSeconds;
                    await FinalizeStableWindowAsync(_captureGeneration, target, _dropBaseline, exportFile);
                }
                else
                {
                    FlushRecording(force: true);
                }
            }
            catch (Exception ex)
            {
                AddLog($"[系统] 停采异常：{ex.Message}");
            }
            finally
            {
                lock (_rxLock) { _stopCompletion = null; }
                _isStoppingCapture = false;
                _controlFlowActive = false;
                RefreshUiState();
            }
        }

        internal static double ComputeCaptureStopSeconds(double acquisitionSeconds, bool skipStart, bool cropStable)
        {
            if (!(acquisitionSeconds > 0)) return 0;
            double skip = skipStart ? EcgWaveProtocol.SkipStartWaveformSeconds : 0.0;
            double guard = skipStart || cropStable ? StableWindowSelector.StopGuardSeconds : 0.0;
            return acquisitionSeconds + skip + guard;
        }

        private void ResetTimeOrigin()
        {
            FlushRecording(force: true);
            lock (_rxLock)
            {
                while (_pointQueue.TryDequeue(out _)) { }
                while (_mvPointQueue.TryDequeue(out _)) { }
                lock (_rawLock)
                {
                    _rawData.Clear();
                    _mvRawData.Clear();
                }
                _pointIndex = 0;
                _lastSegId = -1;
                _expectedNextIndex = -1;
                _latestHeartRate = -1;
                _connectionId++;
                _recordingRate = _sampleRateHz;
                _hasAdcChannelSeen = false;
                _rateT0 = default;
                _acquisitionStartTime = null;
                _gotTailFrame = false;
                _tailWatchUntil = null;
                _stopCompletion = null;
                ResetLinkStatsLocked();
            }
            _captureGeneration++;
            _dropBaseline = Interlocked.Read(ref _hostDroppedPoints);
            _hasFinalStableWindow = false;
            _finalStableWindow = null;
            _untrimmedAdc = null;
            _untrimmedWave = null;
            _savedThrough = double.NegativeInfinity;
            _sessionCsvPath = null;
            MeasuredRateText = "实测速率 -- Hz";
            MeasurementResultText = "--";
            WindowBpmText = "-- bpm";
            foreach (var channel in Channels) channel.ResetView();
            RefreshUiState();
        }

        private async Task FinalizeStableWindowAsync(int generation, double targetSeconds, long dropBaseline, bool exportFile)
        {
            try
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(800);
                while (true)
                {
                    if (generation != _captureGeneration) return;
                    bool tail;
                    lock (_rxLock) { tail = _gotTailFrame; }
                    if (tail || DateTime.UtcNow >= deadline) break;
                    await Task.Delay(20);
                }
                if (generation != _captureGeneration) return;
                await Task.Delay(60);

                FlushRecording(force: true);
                DrainPendingSamples();

                List<EcgSample> adcSnapshot, mvSnapshot;
                lock (_rawLock)
                {
                    adcSnapshot = new List<EcgSample>(_rawData);
                    mvSnapshot = new List<EcgSample>(_mvRawData);
                }
                string rawName = _sessionCsvPath is string rawPath ? Path.GetFileName(rawPath) : "（无）";
                long dropped = Interlocked.Read(ref _hostDroppedPoints) - dropBaseline;
                if (dropped > 0)
                {
                    ClearDisplayAfterInsufficientWindow($"本次采集期间上位机丢弃了 {dropped} 个采样点（接收队列满）", rawName);
                    return;
                }

                double rate = _sampleRateHz;
                if (!StableWindowSelector.TryBuildExport(adcSnapshot, mvSnapshot, rate, targetSeconds,
                        out var window, out var adcSlice, out var waveSlice, out string error, trimIncompleteCycles: false))
                {
                    ClearDisplayAfterInsufficientWindow(error, rawName);
                    return;
                }

                string name = "";
                if (exportFile)
                {
                    bool hasAdc = adcSlice.Count > 0, hasMv = waveSlice.Count > 0;
                    int layout = hasAdc && hasMv ? 5 : hasMv ? 2 : 1;
                    bool processed = hasMv && waveSlice[0].IsProcessed;
                    string dir = TestDataPaths.EcgCaptureDirectory;
                    string path = Path.Combine(dir,
                        $"ECG波形数据_稳定{targetSeconds:0.###}s_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.csv");
                    try
                    {
                        Directory.CreateDirectory(dir);
                        EcgCaptureCsvWriter.WriteWaveformCsv(path, layout, processed, rate, adcSlice, waveSlice);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ClearDisplayAfterInsufficientWindow($"写入文件失败：{ex.Message}", rawName);
                        return;
                    }
                    name = Path.GetFileName(path);
                }

                ApplyFinalizedStableWindow(window, adcSlice, waveSlice, adcSnapshot, mvSnapshot);
                int expectedPoints = (int)Math.Ceiling(rate * targetSeconds - 1e-9) + 1;
                string cycleNote = window.Count < expectedPoints ? "，已剔除首尾不完整周期" : "";
                string range = $"{window.StartSeconds:F3}→{window.EndSeconds:F3} s，{window.DurationSeconds:F3} s{cycleNote}";
                if (exportFile)
                {
                    AddLog($"[系统] 稳定窗口已自动导出：目标 {targetSeconds:F1} s，完整周期 {window.Count} 点（{range}），文件：{name}；完整原始数据保留在 {rawName}");
                    RecordingStatus = $"稳定窗口已导出 · {name}";
                }
                else
                {
                    AddLog($"[系统] 已裁剪显示窗口：目标 {targetSeconds:F1} s，完整周期 {window.Count} 点（{range}）");
                }
                HintText = $"停采完成，已裁剪稳定窗口 {targetSeconds:F1} s";
            }
            catch (Exception ex)
            {
                AddLog($"[系统] 稳定窗口收尾失败：{ex.Message}");
            }
        }

        private void ApplyFinalizedStableWindow(StableWindow window,
            List<EcgSample> adcSlice, List<EcgSample> waveSlice,
            List<EcgSample> adcRaw, List<EcgSample> waveRaw)
        {
            lock (_rawLock)
            {
                _untrimmedAdc = adcRaw;
                _untrimmedWave = waveRaw;
                _rawData.Clear();
                _rawData.AddRange(adcSlice);
                _mvRawData.Clear();
                _mvRawData.AddRange(waveSlice);
            }
            _finalStableWindow = window;
            _hasFinalStableWindow = true;
            double firstX = waveSlice.Count > 0 ? waveSlice[0].X : adcSlice[0].X;
            double lastX = waveSlice.Count > 0 ? waveSlice[^1].X : adcSlice[^1].X;
            if (double.IsFinite(lastX) && lastX >= 0 && lastX <= int.MaxValue)
            {
                lock (_rxLock) { _pointIndex = (int)Math.Floor(lastX); }
            }

            foreach (var channel in Channels)
            {
                channel.IsFollowing = false;
                channel.ApplyFollowWindow(firstX, lastX);
            }
            PumpViews();
        }

        private void ClearDisplayAfterInsufficientWindow(string reason, string rawName)
        {
            ClearAllDataInternal();
            AddLog($"[系统] 稳定窗口校验失败：{reason}；已清空显示，请重新采集（完整原始数据保留在 {rawName}）");
            RecordingStatus = $"数据不足已清空 · {reason}";
            HintText = $"稳定窗口不足：{reason}";
        }

        // ==================== 手动导出 / 清空 ====================

        private void ExportCsv()
        {
            List<EcgSample> adcSnapshot, mvSnapshot;
            bool exportUntrimmed = !AutoCropStableWindow && _hasFinalStableWindow;
            lock (_rawLock)
            {
                var adcSource = exportUntrimmed ? _untrimmedAdc ?? _rawData : _rawData;
                var mvSource = exportUntrimmed ? _untrimmedWave ?? _mvRawData : _mvRawData;
                if (adcSource.Count == 0 && mvSource.Count == 0)
                {
                    MessageBox.Show("当前没有波形数据可以保存！");
                    return;
                }
                adcSnapshot = new List<EcgSample>(adcSource);
                mvSnapshot = new List<EcgSample>(mvSource);
            }
            double rate = _sampleRateHz;
            bool hasAdc = adcSnapshot.Count > 0, hasMv = mvSnapshot.Count > 0;
            int layout = hasAdc && hasMv ? 5 : hasMv ? 2 : 1;
            bool processed = hasMv && mvSnapshot[0].IsProcessed;

            string saveDir = TestDataPaths.EcgCaptureDirectory;
            Directory.CreateDirectory(saveDir);
            var dialog = new SaveFileDialog
            {
                Title = "导出波形CSV",
                FileName = $"ECG波形数据_手动_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                DefaultExt = ".csv",
                Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = Directory.Exists(saveDir) ? saveDir : AppDomain.CurrentDomain.BaseDirectory
            };
            if (dialog.ShowDialog() != true) return;
            string fullPath = dialog.FileName;
            double durationSeconds = mvSnapshot.Count > 0 ? mvSnapshot[^1].X / rate : adcSnapshot[^1].X / rate;
            string title = exportUntrimmed ? "已导出裁剪前的完整原始数据" : _hasFinalStableWindow ? "已使用稳定窗口" : "已导出当前数据";

            Task.Run(() =>
            {
                try
                {
                    EcgCaptureCsvWriter.WriteWaveformCsv(fullPath, layout, processed, rate, adcSnapshot, mvSnapshot);
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        HintText = $"数据已保存：{fullPath}（{durationSeconds:F1} s，{title}）";
                        MessageBox.Show($"数据已成功保存至:\n{fullPath}\n{title}");
                    }));
                }
                catch (Exception ex)
                {
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                        MessageBox.Show($"保存失败: {ex.Message}")));
                }
            });
        }

        private void ClearAllData()
        {
            if (IsEcgTesting) return;
            FlushRecording(force: true);
            _sessionCsvPath = null;
            ClearAllDataInternal();
            foreach (var channel in Channels)
            {
                channel.ResetView();
                channel.ResetAxis();
            }
            HintText = "已清空所有数据";
            RefreshUiState();
        }

        private void ClearAllDataInternal()
        {
            _captureTargetSeconds = 0;
            _captureStopSeconds = 0;
            _pendingStableExport = false;
            _pendingStableFileExport = false;
            _captureGeneration++;
            _hasFinalStableWindow = false;
            _finalStableWindow = null;
            _untrimmedAdc = null;
            _untrimmedWave = null;
            MeasurementResultText = "--";
            WindowBpmText = "-- bpm";
            lock (_rxLock)
            {
                while (_pointQueue.TryDequeue(out _)) { }
                while (_mvPointQueue.TryDequeue(out _)) { }
                lock (_rawLock)
                {
                    _rawData.Clear();
                    _mvRawData.Clear();
                }
                _pointIndex = 0;
                _latestHeartRate = -1;
                _connectionId++;
                _hasAdcChannelSeen = false;
                _displaySkipUntilIndex = -1;
                _lastSegId = -1;
                _expectedNextIndex = -1;
                _rateT0 = default;
                _gotTailFrame = false;
                _tailWatchUntil = null;
                ResetLinkStatsLocked();
            }
            HasAdcChannel = false;
            MeasuredRateText = "实测速率 -- Hz";
            foreach (var channel in Channels) channel.ResetView();
        }

        private void TogglePause()
        {
            _isPaused = !_isPaused;
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(PauseButtonText));
        }

        private void ClearPackets()
        {
            lock (_pktLock) _packetRecords.Clear();
            while (_logQueue.TryDequeue(out _)) { }
            _logLines.Clear();
            _packetLogDirty = true;
        }

        private void ExportPacketCsv()
        {
            List<EcgPacketRecord> records;
            lock (_pktLock) records = new List<EcgPacketRecord>(_packetRecords);
            if (records.Count == 0)
            {
                MessageBox.Show("当前没有报文记录可以保存！");
                return;
            }
            Directory.CreateDirectory(TestDataPaths.EcgCaptureDirectory);
            var dialog = new SaveFileDialog
            {
                Title = "导出原始数据",
                FileName = $"ECG报文_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                DefaultExt = ".csv",
                Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                InitialDirectory = TestDataPaths.EcgCaptureDirectory
            };
            if (dialog.ShowDialog() != true) return;
            string path = dialog.FileName;
            Task.Run(() =>
            {
                try
                {
                    using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
                    writer.WriteLine("序号,时间,方向,类型,CRC,采集段号,首索引,点数,起始X,结束X,报文");
                    foreach (var r in records)
                    {
                        writer.WriteLine($"{r.Seq},{r.Time:yyyy-MM-dd HH:mm:ss.fff},{r.Dir},{r.Kind},{r.CrcOk},{r.SegmentId},{r.FirstIndex},{r.PointCount},{r.StartX},{r.EndX},\"{r.Hex}\"");
                    }
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() => HintText = $"报文已导出：{path}"));
                }
                catch (Exception ex)
                {
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() => MessageBox.Show($"保存失败: {ex.Message}")));
                }
            });
        }

        // ==================== 报文定位 ====================

        public bool TryLocatePacket(int seq, out string error)
        {
            error = "";
            EcgPacketRecord? record;
            lock (_pktLock) record = _packetRecords.FirstOrDefault(r => r.Seq == seq);
            if (record == null) { error = $"找不到序号 #{seq} 的报文"; return false; }
            if (record.StartX < 0 || record.EndX < 0) { error = "该报文不是波形帧，没有可定位的采样点"; return false; }

            double x1 = record.StartX - 1, x2 = record.EndX + 1;
            foreach (var channel in Channels)
            {
                channel.IsFollowing = false;
                channel.ApplyFollowWindow(x1, x2);
            }
            PumpViews();

            MarkPacket(channel: Adc, _rawData, record.StartX);
            MarkPacket(channel: Millivolts, _mvRawData, record.StartX);
            return true;
        }

        private void MarkPacket(EcgTraceChannel channel, IReadOnlyList<EcgSample> data, double x)
        {
            int idx = LowerBoundX(data, x);
            if (idx >= data.Count) idx = data.Count - 1;
            if (idx < 0)
            {
                channel.SetMark(null, 0);
                return;
            }
            channel.SetMark(data[idx].X, channel.Value(data[idx]));
        }

        // ==================== RX 线程：帧入口 ====================

        private void OnFrameReceived(ProductProtocol.ParsedFrame frame)
        {
            lock (_rxLock)
            {
                try
                {
                    HandleFrameLocked(frame);
                }
                catch (Exception ex)
                {
                    if (_parseErrorLogged++ < 10)
                    {
                        _log.Warn($"ECG 帧解析异常：{ex.Message}");
                        QueueLog($"[系统] 帧解析异常，已跳过：{ex.Message}");
                    }
                }
            }
        }

        private void HandleFrameLocked(ProductProtocol.ParsedFrame frame)
        {
            string hex = frame.RawFrame != null
                ? BitConverter.ToString(frame.RawFrame).Replace("-", " ")
                : BitConverter.ToString(frame.Payload).Replace("-", " ");
            byte func = frame.FunctionCode, ctrl = frame.ControlCode;

            if (func == EcgWaveProtocol.FuncDevice && ctrl == EcgWaveProtocol.CmdProtocolInfo)
            {
                var identity = EcgWaveProtocol.ParseIdentity(frame.Payload);
                if (identity != null)
                {
                    _identity = identity;
                    _protocolConfirmed = identity.CanStreamEcg;
                    _lastMode = identity.CanStreamEcg ? identity.Mode : (byte)0xFF;
                    if (identity.Hz is 250 or 500)
                        _sampleRateHz = identity.Hz;
                    else if (identity.Mode == 1)
                        _sampleRateHz = 500;
                    _recordingRate = _sampleRateHz;
                    AddPacketLocked("收", "版本回包", hex, 1, -1, -1, 0, -1, -1);
                    QueueLog($"[设备] 协议 {identity.Major}.{identity.Minor} 模式={(identity.Mode == 1 ? "ECG500Hz测试" : "正常应用")} 格式={identity.Format:X2} 能力=0x{identity.Caps:X4} 标称{identity.PointsPerFrame}点/帧 固件[{identity.Firmware}] → {(_protocolConfirmed ? "已确认" : "协议或模式不匹配")}");
                    PostRefresh();
                }
                return;
            }

            if (func == EcgWaveProtocol.FuncMeasure && ctrl == EcgWaveProtocol.CmdUnified)
            {
                if (!_protocolConfirmed || _lastMode is not (0 or 1) || _pointQueue.Count > 50000 || _mvPointQueue.Count > 50000)
                {
                    AddPacketLocked("收", "05/93 未确认 ECG 模式或积压", hex, 1, -1, -1, 0, -1, -1);
                    return;
                }
                ParseUnifiedLocked(frame.Payload, hex);
                return;
            }

            if (func == EcgWaveProtocol.FuncMeasure && ctrl == EcgWaveProtocol.CmdHeartRate && frame.Payload.Length >= 1)
            {
                AddPacketLocked("收", "心率", hex, 1, -1, -1, 0, -1, -1);
                QueueLog($"[{DateTime.Now:HH:mm:ss.fff}] 原始收← {hex}");
                if (_protocolConfirmed && _lastMode == 0) _latestHeartRate = frame.Payload[0];
                return;
            }

            if (func == EcgWaveProtocol.FuncMeasure && ctrl == EcgWaveProtocol.CmdEcgTest)
            {
                AddPacketLocked("收", "命令回包", hex, 1, -1, -1, 0, -1, -1);
                QueueLog($"[{DateTime.Now:HH:mm:ss.fff}] 原始收← {hex}");
                return;
            }

            AddPacketLocked("收", "命令回包", hex, 1, -1, -1, 0, -1, -1);
            QueueLog($"[{DateTime.Now:HH:mm:ss.fff}] 原始收← {hex}");
        }

        private void ParseUnifiedLocked(byte[] payload, string hexStr)
        {
            var f = EcgWaveProtocol.ParseUnified(payload);
            if (f == null)
            {
                AddPacketLocked("收", "05/93 坏帧", hexStr, 1, -1, -1, 0, -1, -1);
                QueueLog("[系统] 93 帧头或数据块长度错误，丢弃本帧");
                return;
            }

            if (f.FrameHz is int frameHz && Math.Abs(_sampleRateHz - frameHz) > 0.1)
            {
                _sampleRateHz = frameHz;
                _recordingRate = frameHz;
            }

            if (f.SegmentId != _statSegmentId)
            {
                if (_statSegmentId >= 0)
                    QueueLog($"[系统] 采集段切换: {_statSegmentId}→{f.SegmentId}（{(f.SegmentOrigin == 1 ? "FIFO 恢复" : "开始")}）");
                _statSegmentId = f.SegmentId;
                _segPoints = 0;
                _segValid = 0;
                _segAdcSat = 0;
                _segAdcMin = long.MaxValue;
                _segAdcMax = long.MinValue;
                _statDeliveredIndex = -1;
                _statSaturationLogged = false;
                _rateT0 = default;
            }
            _statSegmentOrigin = f.SegmentOrigin;
            _statCaptureState = f.CaptureState;
            _statSensorState = f.SensorState;
            _statHasSample = f.HasSample;
            _statFinal = f.Final;

            if (f.Final && f.FrameType <= 2)
            {
                if (_statMeasurementResultCode == 0xFF)
                {
                    _statMeasurementResultCode = f.ResultCode;
                    QueueLog($"[设备] 测量结束帧结果码 {f.ResultCode}（{EcgWaveProtocol.DescribeMeasurementResult(f.ResultCode)}）");
                }
            }
            if (f.DeviceLatestIndex != uint.MaxValue) _statDeviceLatestIndex = f.DeviceLatestIndex;
            if (f.QualityState != _statQualityState)
            {
                if (_statQualityState != 0xFF && f.QualityState != 0)
                    QueueLog($"[设备] 质量状态 {EcgWaveProtocol.DescribeQualityState(_statQualityState)} → {EcgWaveProtocol.DescribeQualityState(f.QualityState)}（段 {f.SegmentId}）");
                _statQualityState = f.QualityState;
            }

            if (f.BpmState == 0 || f.Bpm <= 0) _latestHeartRate = -1;

            switch (f.FrameType)
            {
                case EcgWaveProtocol.FrameTail:
                    _gotTailFrame = true;
                    _tailWatchUntil = null;
                    if (f.CaptureState == 1) _stopCompletion?.TrySetResult(true);
                    QueueLog($"[系统] 收到暂停末帧：段 {f.SegmentId}，尾样本 {f.SampleCount} 点");
                    break;
                case EcgWaveProtocol.FrameFault:
                    QueueLog($"[设备] 故障主动上报：原因码 {f.FaultReason}（{EcgWaveProtocol.DescribeFault(f.FaultReason)}）");
                    break;
                case EcgWaveProtocol.FrameSnapshot:
                    _tailWatchUntil = null;
                    QueueLog($"[设备] 状态快照回复：请求号 0x{f.ReqId:X4}，采集状态 {f.CaptureState}，BPM {f.Bpm}");
                    break;
            }

            if (f.SampleCount == 0)
            {
                AddPacketLocked("收", "统一帧93零点", hexStr, 1, f.SegmentId, -1, 0, -1, -1);
                QueueLog($"[{DateTime.Now:HH:mm:ss.fff}] 原始收← {hexStr}");
                return;
            }

            if (f.Adc == null && f.Processed == null) return;
            _hasAdcChannelSeen = f.Adc != null;

            if ((IsEcgTesting || _waitingForStart) && !_acquisitionStartTime.HasValue)
                _acquisitionStartTime = DateTime.UtcNow;

            long resyncPoints = (long)(_sampleRateHz * 2.0);
            if (_lastSegId >= 0 && f.SegmentId == _lastSegId)
            {
                long backwards = _expectedNextIndex - f.FirstIndex;
                long forwards = f.FirstIndex - _expectedNextIndex;
                if (backwards > 0)
                {
                    if (backwards <= resyncPoints)
                    {
                        AddPacketLocked("收", "05/93 索引重复或倒序", hexStr, 1, f.SegmentId, (int)f.FirstIndex, 0, -1, -1);
                        return;
                    }
                    QueueLog($"[系统] 设备索引大幅回退：期望 {_expectedNextIndex} 实收 {f.FirstIndex}，按新段重新同步");
                }
                else if (forwards > resyncPoints)
                {
                    QueueLog($"[系统] 设备索引大幅跳跃：缺 {forwards} 点，按新段重新同步");
                }
                else if (forwards > 0)
                {
                    if (forwards > int.MaxValue - (long)_pointIndex - f.SampleCount) return;
                    _pointIndex += (int)forwards;
                    QueueLog($"[系统] 样本索引缺口: 期望 {_expectedNextIndex} 实收 {f.FirstIndex}，缺 {forwards} 点");
                }
            }
            _lastSegId = f.SegmentId;
            _expectedNextIndex = f.FirstIndex + f.SampleCount;

            if (f.BpmState != 0 && f.Bpm > 0 && f.QualityState == 2 && f.BpmIndex != uint.MaxValue &&
                f.DeviceLatestIndex != uint.MaxValue && f.BpmIndex <= f.DeviceLatestIndex)
                _latestHeartRate = f.Bpm;
            else
                _latestHeartRate = -1;

            _segPoints += f.SampleCount;
            if (f.Adc != null)
            {
                int saturated = 0;
                int lo = int.MaxValue, hi = int.MinValue;
                foreach (int value in f.Adc)
                {
                    uint raw = (uint)value;
                    if (raw == 0u || raw == 0xFFFFFFu) saturated++;
                    if (value < lo) lo = value;
                    if (value > hi) hi = value;
                }
                if (lo < _segAdcMin) _segAdcMin = lo;
                if (hi > _segAdcMax) _segAdcMax = hi;
                if (saturated > 0)
                {
                    _segAdcSat += saturated;
                    if (!_statSaturationLogged)
                    {
                        _statSaturationLogged = true;
                        QueueLog($"[设备] 段 {f.SegmentId} 出现 ADC 饱和 {saturated} 点（0 或 0xFFFFFF），请检查前端增益与模拟器幅度");
                    }
                }
            }
            if (f.Processed != null)
                _segValid += f.Valid == null ? f.SampleCount : f.Valid.Count(flag => flag);
            _statDeliveredIndex = f.FirstIndex + f.SampleCount - 1;

            if (_displaySkipUntilIndex == -2)
                _displaySkipUntilIndex = f.FirstIndex + (long)(EcgWaveProtocol.SkipStartWaveformSeconds * _sampleRateHz);

            int startX = _pointIndex + 1;
            if (_pointQueue.Count >= MaxPendingWavePoints || _mvPointQueue.Count >= MaxPendingWavePoints)
            {
                _pointIndex += f.SampleCount;
                Interlocked.Add(ref _hostDroppedPoints, f.SampleCount);
                return;
            }
            for (int i = 0; i < f.SampleCount; i++)
            {
                _pointIndex++;
                long deviceIndex = f.FirstIndex + i;
                if (deviceIndex < _displaySkipUntilIndex) continue;
                if (f.Adc != null)
                    _pointQueue.Enqueue(new EcgSample(_pointIndex, f.Adc[i], f.SegmentId, (int)(f.FirstIndex + i), _latestHeartRate, _connectionId));
                if (f.Processed != null)
                {
                    bool valid = f.Valid == null || f.Valid[i];
                    double processed = valid ? f.Processed[i] / 100.0 : double.NaN;
                    _mvPointQueue.Enqueue(new EcgSample(_pointIndex, processed, f.SegmentId, (int)(f.FirstIndex + i),
                        _latestHeartRate, _connectionId, IsProcessed: true));
                }
            }
            int seq = AddPacketLocked("收", "波形帧93", hexStr, 1, f.SegmentId, (int)f.FirstIndex, f.SampleCount, startX, _pointIndex);
            QueueLog($"[{DateTime.Now:HH:mm:ss.fff}] #{seq} 原始收← {hexStr}");
        }

        private int AddPacketLocked(string dir, string kind, string hex, int crcOk,
            int segmentId, int firstIndex, int pointCount, int startX, int endX)
        {
            lock (_pktLock)
            {
                int seq = ++_pktSeq;
                _packetRecords.Add(new EcgPacketRecord
                {
                    Seq = seq, Time = DateTime.Now, Dir = dir, Kind = kind, Hex = hex, CrcOk = crcOk,
                    SegmentId = segmentId, FirstIndex = firstIndex, PointCount = pointCount,
                    StartX = startX, EndX = endX
                });
                if (_packetRecords.Count > 24000) _packetRecords.RemoveRange(0, 4000);
                return seq;
            }
        }

        private void QueueLog(string text)
        {
            _logQueue.Enqueue(text);
            while (_logQueue.Count > 2000) _logQueue.TryDequeue(out _);
        }

        private void AddLog(string text) => QueueLog(text);

        private void PostRefresh()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            if (dispatcher.CheckAccess()) RefreshUiState();
            else dispatcher.BeginInvoke(new Action(RefreshUiState));
        }

        // ==================== UI 定时器 ====================

        private void UiTimer_Tick()
        {
            if (!_isPaused)
            {
                UpdateStatusUi();
                UpdateWindowBpm();
            }

            // 暂停后末帧看门狗：500ms 未收到末帧则发 07/17 查快照
            DateTime? tailDue;
            bool needQuery;
            lock (_rxLock)
            {
                tailDue = _tailWatchUntil;
                needQuery = !_controlFlowActive && tailDue.HasValue && DateTime.Now >= tailDue.Value && !_gotTailFrame;
                if (needQuery) _tailWatchUntil = null;
            }
            if (needQuery && _service.IsConnected)
            {
                ushort reqId;
                lock (_rxLock) { reqId = ++_snapshotReqId; }
                QueueLog("[系统] 暂停后未收到末帧，发 07/17 查状态快照");
                _ = _service.SendAsync(EcgWaveProtocol.FuncDevice, EcgWaveProtocol.CmdStateSnapshot,
                    new[] { (byte)(reqId & 0xFF), (byte)(reqId >> 8) });
            }

            if (CanStopEcgTest && _captureStopSeconds > 0)
            {
                DateTime? acqStart;
                lock (_rxLock) { acqStart = _acquisitionStartTime; }
                if (acqStart.HasValue && (DateTime.UtcNow - acqStart.Value).TotalSeconds >= _captureStopSeconds)
                {
                    lock (_rxLock) { _acquisitionStartTime = null; }
                    string detail = $"{_captureStopSeconds:F1}s";
                    QueueLog($"[系统] 采集时间已到（{detail}），自动结束ECG采集");
                    _ = StopCaptureAsync($"采集时间到（{detail}）");
                }
            }

            bool addedAny = false;
            lock (_rawLock)
            {
                int added = 0;
                while (added < 5000 && _pointQueue.TryDequeue(out var sample))
                {
                    _rawData.Add(sample);
                    added++;
                    addedAny = true;
                }
                int mvAdded = 0;
                while (mvAdded < 5000 && _mvPointQueue.TryDequeue(out var mvSample))
                {
                    _mvRawData.Add(mvSample);
                    mvAdded++;
                    addedAny = true;
                }

                QueueWaveformBatchLocked();
                double latest = Math.Max(_rawData.Count == 0 ? 0 : _rawData[^1].X,
                                         _mvRawData.Count == 0 ? 0 : _mvRawData[^1].X);
                TrimWaveformLocked(_rawData, latest);
                TrimWaveformLocked(_mvRawData, latest);

                var rateData = _rawData.Count > 0 ? _rawData : _mvRawData;
                if (addedAny && rateData.Count > 0)
                {
                    DateTime nowUtc = DateTime.UtcNow;
                    double xNow = rateData[^1].X;
                    if (_rateT0 == default) { _rateT0 = nowUtc; _rateX0 = xNow; }
                    else
                    {
                        double secs = (nowUtc - _rateT0).TotalSeconds;
                        if (secs >= 5.0)
                        {
                            double hz = (xNow - _rateX0) / secs;
                            if (!_isPaused && hz > 0 && Math.Abs(hz - _sampleRateHz) < _sampleRateHz * 0.3)
                            {
                                int shown = (int)Math.Round(hz);
                                if (Math.Abs(shown - _sampleRateHz) < 5) shown = (int)Math.Round(_sampleRateHz);
                                MeasuredRateText = $"实测速率 {shown} Hz";
                            }
                            else if (!_isPaused && hz > 0)
                                MeasuredRateText = $"实测速率 {hz:F1} Hz";
                            _rateT0 = nowUtc;
                            _rateX0 = xNow;
                        }
                    }
                }
            }

            ApplyAdcChannelMode();
            PumpViews();

            if (!_isPaused)
            {
                if (_recorder.Error is string writeError && !RecordingStatus.StartsWith("自动存盘失败", StringComparison.Ordinal))
                    RecordingStatus = $"自动存盘失败 · {writeError}";
                long drops = Interlocked.Read(ref _hostDroppedPoints);
                if (drops != _lastReportedDropCount)
                {
                    _lastReportedDropCount = drops;
                    QueueLog($"[系统] 接收队列满，累计跳过 {drops} 个点，波形及 CSV 有缺口");
                }

                if (_logQueue.Count > 0 && _mvPointQueue.Count < 1000)
                {
                    var logsToAdd = new List<string>();
                    var budget = Stopwatch.StartNew();
                    while (logsToAdd.Count < 2000 && budget.ElapsedMilliseconds < 8)
                    {
                        if (!_logQueue.TryDequeue(out var log)) break;
                        logsToAdd.Add(log);
                    }
                    if (logsToAdd.Count > 0)
                    {
                        foreach (var line in logsToAdd)
                        {
                            _logLines.Enqueue(line);
                            while (_logLines.Count > 500) _logLines.Dequeue();
                        }
                        _packetLogDirty = true;
                    }
                }

                // 报文文本每 100 ms 重建一次，避免 25 ms 一刷把大字符串反复交给 TextBox
                if (_packetLogDirty && (DateTime.UtcNow - _packetLogRenderedAt).TotalMilliseconds >= 100)
                {
                    _packetLogRenderedAt = DateTime.UtcNow;
                    _packetLogDirty = false;
                    _packetLogBuilder.Clear();
                    foreach (var line in _logLines) _packetLogBuilder.AppendLine(line);
                    PacketLogText = _packetLogBuilder.ToString();
                }
            }
        }

        private void ApplyAdcChannelMode()
        {
            bool show;
            lock (_rxLock)
            {
                show = AdcChannelMode switch
                {
                    1 => true,
                    2 => false,
                    _ => _hasAdcChannelSeen
                };
            }
            if (HasAdcChannel != show) HasAdcChannel = show;
        }

        private void UpdateWindowBpm()
        {
            double? start = Adc.XAxes[0].MinLimit, end = Adc.XAxes[0].MaxLimit;
            if (!start.HasValue || !end.HasValue || end <= start)
            {
                WindowBpmText = "-- bpm";
                return;
            }
            var values = new List<int>();
            lock (_rawLock)
            {
                var data = _mvRawData.Count != 0 ? _mvRawData : _rawData;
                int first = LowerBoundX(data, start.Value);
                int last = LowerBoundX(data, end.Value + 1e-6);
                double step = Math.Max(_sampleRateHz, (end.Value - start.Value) / 1200);
                double next = start.Value;
                for (int i = first; i < last;)
                {
                    var sample = data[i];
                    if (sample.HeartRate > 0 && double.IsFinite(sample.Y))
                    {
                        values.Add(sample.HeartRate);
                        next = Math.Max(sample.X, next) + step;
                        i = LowerBoundX(data, next);
                    }
                    else
                    {
                        i = LowerBoundX(data, sample.X + Math.Max(_sampleRateHz / 10, step / 10));
                    }
                }
            }
            double? mean = EcgBpmStatistics.RobustMean(values);
            WindowBpmText = mean.HasValue
                ? $"{Math.Round(mean.Value, MidpointRounding.AwayFromZero):F0} bpm"
                : "-- bpm";
        }

        private void UpdateStatusUi()
        {
            if ((DateTime.UtcNow - _statusUiUpdatedAt).TotalMilliseconds < 100) return;
            _statusUiUpdatedAt = DateTime.UtcNow;

            int segId; byte origin, sensor, quality, capture; bool hasSample, final; long points, valid, sat, adcMin, adcMax, delivered, deviceLatest;
            byte resultCode;
            lock (_rxLock)
            {
                segId = _statSegmentId;
                origin = _statSegmentOrigin;
                sensor = _statSensorState;
                quality = _statQualityState;
                capture = _statCaptureState;
                hasSample = _statHasSample;
                final = _statFinal;
                points = _segPoints;
                valid = _segValid;
                sat = _segAdcSat;
                adcMin = _segAdcMin;
                adcMax = _segAdcMax;
                delivered = _statDeliveredIndex;
                deviceLatest = _statDeviceLatestIndex;
                resultCode = _statMeasurementResultCode;
            }

            SegmentStatusText = segId < 0 ? "段：--" : $"段：{segId}（{(origin == 1 ? "FIFO 恢复" : "开始")}）";
            LinkStateText = $"采集：{EcgWaveProtocol.DescribeCaptureState(capture)} ｜ 传感器：{EcgWaveProtocol.DescribeSensorState(sensor)}"
                          + $" ｜ 质量：{EcgWaveProtocol.DescribeQualityState(quality)}{(hasSample ? "" : " ｜ 无样本")}{(final ? " ｜ 末帧" : "")}";
            ValidRatioText = points > 0 ? $"有效点：{(valid * 100.0 / points):F1}%（{valid}/{points}）" : "有效点：--";
            AdcSaturationText = points > 0 ? $"ADC 饱和：{sat}" : "ADC 饱和：--";
            if (adcMin <= adcMax && adcMax > long.MinValue)
            {
                double range = adcMax - adcMin;
                string headroom = "--";
                double half = range / 2.0;
                if (half > 0)
                {
                    double margin = Math.Max(0, Math.Min(0xFFFFFF - adcMax, adcMin));
                    double times = 1.0 + margin / half;
                    headroom = times >= 100 ? ">100 倍" : $"{times:F2} 倍";
                }
                AdcRangeText = $"ADC 峰峰：{adcMin}~{adcMax}（{range:F0}，余量 {headroom}）";
            }
            else AdcRangeText = "ADC 峰峰：--";
            IndexLagText = deviceLatest >= 0 && delivered >= 0 ? $"索引滞后：{Math.Max(0, deviceLatest - delivered)} 点" : "索引滞后：--";
            MeasurementResultText = resultCode == 0xFF ? "--" : EcgWaveProtocol.DescribeMeasurementResult(resultCode);

            bool stopped = !Adc.IsFollowing || !Millivolts.IsFollowing;
            FollowHintText = stopped ? "已停住查看历史，点「回到最新」恢复实时" : "";
        }

        // ==================== 波形缓存 / 自动存盘 ====================

        private void QueueWaveformBatchLocked(bool force = false)
        {
            if (!_recordWaveform || _recorder.Error != null) return;
            long now = Stopwatch.GetTimestamp();
            if (!force && _lastSaveAt != 0 && Stopwatch.GetElapsedTime(_lastSaveAt, now).TotalSeconds < 5) return;
            _lastSaveAt = now;

            double after = Math.BitIncrement(_savedThrough);
            int adcStart = LowerBoundX(_rawData, after);
            int waveStart = LowerBoundX(_mvRawData, after);
            if (adcStart == _rawData.Count && waveStart == _mvRawData.Count) return;
            _sessionCsvPath ??= NewSessionPath();
            var adc = _rawData.GetRange(adcStart, _rawData.Count - adcStart);
            var wave = _mvRawData.GetRange(waveStart, _mvRawData.Count - waveStart);
            if (!_recorder.TryWrite(new EcgWaveformRecorder.Batch(_sessionCsvPath, _recordingRate, wave.Count > 0 && wave[0].IsProcessed, adc, wave)))
            {
                RecordingStatus = "自动存盘积压 · 请检查磁盘";
                return;
            }
            _savedThrough = Math.Max(adc.Count == 0 ? _savedThrough : adc[^1].X,
                                    wave.Count == 0 ? _savedThrough : wave[^1].X);
            RecordingStatus = $"自动存盘 · {Path.GetFileName(_sessionCsvPath)}";
        }

        private static string NewSessionPath()
        {
            Directory.CreateDirectory(TestDataPaths.EcgCaptureDirectory);
            return Path.Combine(TestDataPaths.EcgCaptureDirectory,
                $"ECG波形数据_自动_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.csv");
        }

        private void ResetSessionRecording()
        {
            _sessionCsvPath = null;
            // 与参考一致：新连接只从当前已有数据的末尾往后存，不复写上一连接遗留的点
            double last = double.NegativeInfinity;
            lock (_rawLock)
            {
                if (_rawData.Count > 0) last = _rawData[^1].X;
                if (_mvRawData.Count > 0) last = Math.Max(last, _mvRawData[^1].X);
            }
            _savedThrough = last;
            _lastSaveAt = 0;
            _recordingRate = _sampleRateHz;
        }

        /// <summary>清空链路统计（调用方需持有 _rxLock）：换段、清空、重连、新采集都从这里归零。</summary>
        private void ResetLinkStatsLocked()
        {
            _statSegmentId = -1;
            _statSegmentOrigin = 0;
            _statSensorState = 0;
            _statQualityState = 0xFF;
            _statCaptureState = 0xFF;
            _statHasSample = false;
            _statFinal = false;
            _statMeasurementResultCode = 0xFF;
            _statDeliveredIndex = -1;
            _statDeviceLatestIndex = -1;
            _segPoints = 0;
            _segValid = 0;
            _segAdcSat = 0;
            _segAdcMin = long.MaxValue;
            _segAdcMax = long.MinValue;
            _statSaturationLogged = false;
        }

        private void DrainPendingSamples()
        {
            lock (_rawLock)
            {
                while (_pointQueue.TryDequeue(out var sample)) _rawData.Add(sample);
                while (_mvPointQueue.TryDequeue(out var sample)) _mvRawData.Add(sample);
            }
        }

        private void FlushRecording(bool force)
        {
            if (!_recordWaveform && !force) return;
            lock (_rawLock)
            {
                // 先把接收线程已入队、UiTimer 还未来得及取走的尾点并进原始列表，再整批写盘
                while (_pointQueue.TryDequeue(out var adcSample)) _rawData.Add(adcSample);
                while (_mvPointQueue.TryDequeue(out var waveSample)) _mvRawData.Add(waveSample);
                QueueWaveformBatchLocked(force: true);
            }
        }

        private void TrimWaveformLocked(List<EcgSample> data, double latest)
        {
            if (data.Count == 0 || latest - data[0].X <= RetentionSeconds * _sampleRateHz) return;
            double cutoff = latest - RetentionSeconds * _sampleRateHz + TrimChunkSeconds * _sampleRateHz;
            int cut = LowerBoundX(data, cutoff);
            if (_recordWaveform && cut > 0 && data[cut - 1].X > _savedThrough)
            {
                RecordingStatus = "有波形未存盘 · 请检查磁盘";
                QueueLog("[系统] 内存达到留存上限，较早的未存盘数据已移出");
            }
            data.RemoveRange(0, cut);
        }

        // ==================== 视图与读图操作 ====================

        internal void SetHint(string text) => HintText = text;

        public void ApplyRegionSelection(EcgTraceChannel channel, double x1, double x2)
        {
            if (x1 > x2) (x1, x2) = (x2, x1);
            List<EcgSample> list;
            lock (_rawLock) list = channel == Adc ? new List<EcgSample>(_rawData) : new List<EcgSample>(_mvRawData);

            var (start, end) = channel.RangeOf(list, x1, x2);
            int count = 0;
            double max = double.MinValue, min = double.MaxValue, sum = 0;
            for (int i = start; i < end; i++)
            {
                double y = channel.Value(list[i]);
                if (!double.IsFinite(y)) continue;
                count++;
                if (y > max) max = y;
                if (y < min) min = y;
                sum += y;
            }

            if (count < 2)
            {
                channel.ClearSelection();
                return;
            }

            double rate = _sampleRateHz;
            channel.ShowSelection(count, x1 / rate, x2 / rate, max, min, sum / count);
            _log.Info($"ECG 区间统计（{channel.Title}）：{count} 点，最大 {max}，最小 {min}，平均 {sum / count}");
        }

        public void UpdateCursor(EcgTraceChannel channel, double x, double y, double pxPerX, double pxPerY, double xTol)
        {
            List<EcgSample> list;
            lock (_rawLock) list = channel == Adc ? new List<EcgSample>(_rawData) : new List<EcgSample>(_mvRawData);

            var (start, end) = channel.RangeOf(list, x - xTol, x + xTol);
            if (end <= start)
            {
                channel.ShowCursor(null, null);
                return;
            }

            int best = -1;
            double bestDistance = double.MaxValue;
            for (int i = start; i < end; i++)
            {
                double vy = channel.Value(list[i]);
                if (!double.IsFinite(vy)) continue;
                double dx = (list[i].X - x) * pxPerX;
                double dy = (vy - y) * pxPerY;
                double distance = dx * dx + dy * dy;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }

            if (best < 0) channel.ShowCursor(null, null);
            else channel.ShowCursor(list[best].X, channel.Value(list[best]));
        }

        internal void PumpViews()
        {
            List<EcgSample> adcSnapshot, mvSnapshot;
            int pointIndex;
            double rate = _sampleRateHz;
            lock (_rawLock)
            {
                adcSnapshot = new List<EcgSample>(_rawData);
                mvSnapshot = new List<EcgSample>(_mvRawData);
            }
            lock (_rxLock) pointIndex = _pointIndex;

            double last = pointIndex;
            if (adcSnapshot.Count > 0) last = Math.Max(last, adcSnapshot[^1].X);
            if (mvSnapshot.Count > 0) last = Math.Max(last, mvSnapshot[^1].X);

            foreach (var channel in Channels)
            {
                if (channel.IsViewDrifted()) channel.IsFollowing = false;

                var data = channel == Adc ? adcSnapshot : mvSnapshot;
                double window = channel.WindowSeconds * rate;
                double vxMax, vxMin;
                if (channel.IsFollowing)
                {
                    vxMax = Math.Max(last, window);
                    vxMin = vxMax - window;
                }
                else
                {
                    vxMax = channel.XAxes[0].MaxLimit ?? last;
                    vxMin = channel.XAxes[0].MinLimit ?? (vxMax - window);
                }

                channel.BuildDisplay(data, vxMin, vxMax);
                if (channel.IsFollowing) channel.ApplyFollowWindow(vxMin, vxMax);
            }
        }

        // ==================== 页面切换与收尾 ====================

        public void LeavePage()
        {
            _log.Info($"已离开 ECG 波形采集页：{_service.PortSummary}");
        }

        public void EnterPage()
        {
            RefreshUiState();
        }

        public void StopAndAwaitWrapUp(int timeoutMs = 5_000)
        {
            _uiTimer.Stop();
            if (_awaitingWrapUp) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                FlushRecording(force: true);
                _service.StopAndAwaitWrapUp(timeoutMs);
                return;
            }

            _awaitingWrapUp = true;
            try
            {
                FlushRecording(force: true);
                var pending = Task.Run(() => _service.StopAndAwaitWrapUp(timeoutMs));
                var frame = new DispatcherFrame();
                pending.ContinueWith(_ => dispatcher.Invoke(() => frame.Continue = false), TaskScheduler.Default);
                _ = Task.Delay(timeoutMs).ContinueWith(_ => dispatcher.Invoke(() => frame.Continue = false), TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                _awaitingWrapUp = false;
            }
        }

        private bool _awaitingWrapUp;

        // ==================== 状态刷新 ====================

        private void RefreshUiState()
        {
            OnPropertyChanged(nameof(IsPortOpen));
            OnPropertyChanged(nameof(PortText));
            OnPropertyChanged(nameof(SampleRateHz));
            OnPropertyChanged(nameof(SampleRateText));
            OnPropertyChanged(nameof(IsEcgTesting));
            OnPropertyChanged(nameof(IsPortBusy));
            OnPropertyChanged(nameof(DeviceModeText));
            OnPropertyChanged(nameof(StopEcgTestButtonText));
            OnPropertyChanged(nameof(CanTogglePort));
            OnPropertyChanged(nameof(CanSelectPort));
            OnPropertyChanged(nameof(CanReadDeviceMode));
            OnPropertyChanged(nameof(CanEnterEcgMode));
            OnPropertyChanged(nameof(CanExitEcgMode));
            OnPropertyChanged(nameof(CanStartEcgTest));
            OnPropertyChanged(nameof(CanStopEcgTest));
            OnPropertyChanged(nameof(CanOperateNormal));
            OnPropertyChanged(nameof(CanChangeAcquisitionTime));
            RequeryCommands();
        }

        private void ApplyIdentity(byte[]? payload)
        {
            var identity = EcgWaveProtocol.ParseIdentity(payload);
            if (identity == null)
            {
                lock (_rxLock)
                {
                    _identity = null;
                    _protocolConfirmed = false;
                    _lastMode = 0xFF;
                }
                return;
            }
            lock (_rxLock)
            {
                _identity = identity;
                _protocolConfirmed = identity.CanStreamEcg;
                _lastMode = identity.CanStreamEcg ? identity.Mode : (byte)0xFF;
                if (identity.Hz is 250 or 500) _sampleRateHz = identity.Hz;
                else if (identity.Mode == 1) _sampleRateHz = 500;
                _recordingRate = _sampleRateHz;
            }
        }

        /// <summary>全量缩略图包络：优先 Goodix 通道，按像素列取 min/max。</summary>
        public bool TryBuildOverview(int columns, out EcgOverviewEnvelope envelope)
        {
            envelope = new EcgOverviewEnvelope();
            List<EcgSample> data;
            lock (_rawLock) data = _mvRawData.Count > 0 ? new List<EcgSample>(_mvRawData) : new List<EcgSample>(_rawData);
            if (data.Count < 2 || columns < 2) return false;

            double x0 = data[0].X, x1 = data[^1].X;
            if (!(x1 > x0)) x1 = x0 + 1;
            var hi = new double[columns];
            var lo = new double[columns];
            for (int i = 0; i < columns; i++) { hi[i] = double.NegativeInfinity; lo[i] = double.PositiveInfinity; }
            double yMin = double.PositiveInfinity, yMax = double.NegativeInfinity;
            foreach (var s in data)
            {
                if (!double.IsFinite(s.Y)) continue;
                int col = (int)((s.X - x0) / (x1 - x0) * (columns - 1));
                if (col < 0) col = 0; else if (col >= columns) col = columns - 1;
                if (s.Y < lo[col]) lo[col] = s.Y;
                if (s.Y > hi[col]) hi[col] = s.Y;
                if (s.Y < yMin) yMin = s.Y;
                if (s.Y > yMax) yMax = s.Y;
            }
            if (!(yMax > yMin)) return false;

            // 空列沿用相邻列，包络线不被打断
            double lastLo = yMin, lastHi = yMax;
            for (int i = 0; i < columns; i++)
            {
                if (double.IsPositiveInfinity(lo[i])) { lo[i] = lastLo; hi[i] = lastHi; }
                else { lastLo = lo[i]; lastHi = hi[i]; }
            }
            envelope = new EcgOverviewEnvelope
            {
                X0 = x0, X1 = x1, YMin = yMin, YMax = yMax, Columns = columns, Hi = hi, Lo = lo
            };
            return true;
        }

        private static int LowerBoundX(IReadOnlyList<EcgSample> data, double x)
        {
            int lo = 0, hi = data.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (data[mid].X < x) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }
}
