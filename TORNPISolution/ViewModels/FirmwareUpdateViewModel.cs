using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using TORNPISolution.Common;
using TORNPISolution.Interface;
using TORNPISolution.Service;
using TORNPISolution.Service.Upgrade;

namespace TORNPISolution.ViewModels
{
    /// <summary>
    /// 固件更新工位（从参考 xuanwu_pc_tools_v1.1.7 的 USB CDC 固件更新移植）：
    /// 自动扫描 VID_FFAA/PID_5555 的玄武 USB CDC 串口并识别设备（07/13），选择 APP por.bin / Boot bootloader_burn.bin / 4·9 MiB UI 资源包后升级。
    /// 能力门槛（07/13 caps）、跨型号二次确认、Boot 升级高风险确认全部与参考一致；仅支持「选择文件」，不内置固件目录。
    /// </summary>
    public class FirmwareUpdateViewModel : ViewModelBase
    {
        private readonly ILogService _log = new LogService(nameof(FirmwareUpdateViewModel));
        private CancellationTokenSource? _cts;
        private Identity? _identity;
        private FirmwareBurnProtocol.ImageInfo? _selectedImage;
        private string _firmwarePath = "";
        private string _imageInfo = "未选择固件";
        private string _statusText = "就绪";
        private string? _selectedPort;
        private int _progress;
        private bool _running;
        private bool _scanning;
        private string _targetText = "尚未扫描到设备";
        private string _logText = "";
        private readonly StringBuilder _logBuilder = new();
        private readonly Dictionary<string, (Identity? Identity, string? Error)> _scanResults = new(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer _autoTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        private CancellationTokenSource? _probeCts;
        private bool _pageActive;
        private bool _updatingPorts;
        private bool _recheckPorts = true;
        private DateTime _lastFailedProbeAt = DateTime.MinValue;
        private const int FailedProbeRetrySeconds = 2;

        public FirmwareUpdateViewModel()
        {
            _autoTimer.Tick += OnAutoTimerTick;
            ScanCommand = new RelayCommand(async () => await ScanAsync(manual: true), () => !_running && !_scanning);
            BrowseCommand = new RelayCommand(Browse, () => CanOperate);
            StartCommand = new RelayCommand(async () => await StartAsync(), () => CanStart);
            CancelCommand = new RelayCommand(Cancel, () => CanCancel);
            AbortCommand = new RelayCommand(() => SendSimple(0x44, "中止会话"), () => CanOperate && !string.IsNullOrWhiteSpace(SelectedPort));
            ExitCommand = new RelayCommand(() => SendSimple(0x46, "退出烧录模式"), () => CanOperate && !string.IsNullOrWhiteSpace(SelectedPort));
            ResetCommand = new RelayCommand(async () => await ResetAsync(), () => CanOperate && !string.IsNullOrWhiteSpace(SelectedPort));
        }

        public ObservableCollection<string> AvailablePorts { get; } = new();

        public string? SelectedPort
        {
            get => _selectedPort;
            set
            {
                // 扫描增删端口时 ComboBox 会把 SelectedItem 回写成 null，忽略它，由扫描结束统一选中
                if (_updatingPorts) return;
                ApplySelectedPort(value);
            }
        }

        /// <summary>切到某个已经扫描过的串口时，设备身份必须跟着换，不能沿用上一台的版本与机型。</summary>
        private void ApplySelectedPort(string? port)
        {
            if (!string.Equals(_selectedPort, port, StringComparison.Ordinal))
            {
                _selectedPort = port;
                OnPropertyChanged(nameof(SelectedPort));
            }
            SyncPortIdentity();
            RaiseCommandStates();
        }

        private void SyncPortIdentity()
        {
            if (string.IsNullOrWhiteSpace(_selectedPort))
            {
                _identity = null;
                TargetText = _pageActive
                    ? "等待设备识别：接入 USB 后自动识别，也可点「扫描设备」手动查询"
                    : "尚未扫描到设备（请确认 USB 已连接且驱动正常）";
                StatusText = "未发现玄武 USB CDC 设备";
                return;
            }

            if (_scanResults.TryGetValue(_selectedPort, out var scan))
            {
                if (scan.Identity is { } identity)
                {
                    _identity = identity;
                    TargetText = $"设备 APP {identity.Version}   ·   Boot " +
                                 (identity.BootVersion is uint boot ? $"0x{boot:X8}" : "未报告");
                    if (identity.Upgrade)
                    {
                        StatusText = $"已识别设备 {identity.Version}（{_selectedPort}）";
                        return;
                    }
                    TargetText += "（未通过固件更新能力门槛）";
                    StatusText = "设备已连接，但未通过固件更新能力门槛";
                    return;
                }

                _identity = null;
                TargetText = scan.Error != null
                    ? $"{_selectedPort} 识别失败：{scan.Error}"
                    : $"{_selectedPort} 不是玄武 USB CDC 设备";
                StatusText = "设备识别失败，请检查串口是否被占用";
                return;
            }

            _identity = null;
            TargetText = $"{_selectedPort} 正在识别，请稍候…";
            StatusText = "正在识别设备…";
        }

        public string FirmwarePath
        {
            get => _firmwarePath;
            set
            {
                if (!SetProperty(ref _firmwarePath, value)) return;
                RaiseCommandStates();
            }
        }

        public string ImageInfo
        {
            get => _imageInfo;
            private set => SetProperty(ref _imageInfo, value);
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string TargetText
        {
            get => _targetText;
            private set => SetProperty(ref _targetText, value);
        }

        public string LogText
        {
            get => _logText;
            private set => SetProperty(ref _logText, value);
        }

        public int Progress
        {
            get => _progress;
            private set => SetProperty(ref _progress, value);
        }

        public bool IsUpgrading => _running;
        public bool CanOperate => !_running && !_scanning;
        public bool CanStart => CanOperate && _identity?.Upgrade == true &&
                                !string.IsNullOrWhiteSpace(FirmwarePath) && !string.IsNullOrWhiteSpace(SelectedPort);
        public bool CanCancel => _running;

        public ICommand ScanCommand { get; }
        public ICommand BrowseCommand { get; }
        public ICommand StartCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand AbortCommand { get; }
        public ICommand ExitCommand { get; }
        public ICommand ResetCommand { get; }

        /// <summary>进入工位页：立即扫描一次，之后每秒自动检测 USB 插拔与设备重启。</summary>
        public void EnterPage()
        {
            if (_pageActive) return;
            _pageActive = true;
            _recheckPorts = true;
            AddLog("固件更新页已打开；接入玄武 USB CDC 设备后自动识别（VID_FFAA/PID_5555）。");
            _autoTimer.Start();
            _ = ScanAsync(manual: true);
        }

        public void LeavePage()
        {
            _pageActive = false;
            _autoTimer.Stop();
            _probeCts?.Cancel();
        }

        /// <summary>关窗口前调用：停掉自动扫描并请求取消升级。</summary>
        public void StopAndAwaitWrapUp()
        {
            LeavePage();
            try { _cts?.Cancel(); } catch { }
        }

        private async void OnAutoTimerTick(object? sender, EventArgs e)
        {
            try
            {
                await ScanAsync(manual: false);
            }
            catch (Exception ex)
            {
                _log.Warn($"固件更新自动扫描异常：{ex.Message}");
            }
        }

        /// <summary>
        /// 扫描玄武 USB CDC 串口。手动扫描探测全部端口；自动扫描只在端口清单变化、
        /// 当前端口尚未识别、设备刚升级/复位或上次识别失败超过重试间隔时才探测，
        /// 其余时候只读端口清单，不占用串口。
        /// </summary>
        private async Task ScanAsync(bool manual = false)
        {
            if (_running || _scanning) return;
            if (!manual && !_pageActive) return;

            string[] ports;
            try
            {
                ports = Cdc.UsbPorts();
            }
            catch (Exception ex)
            {
                if (manual)
                {
                    StatusText = "扫描失败";
                    AddLog($"扫描失败：{ex.Message}");
                }
                return;
            }

            string[] known = AvailablePorts.ToArray();
            bool portsChanged = !ports.SequenceEqual(known, StringComparer.OrdinalIgnoreCase);
            bool selectedUnprobed = !string.IsNullOrWhiteSpace(_selectedPort) &&
                                    ports.Contains(_selectedPort, StringComparer.OrdinalIgnoreCase) &&
                                    !_scanResults.ContainsKey(_selectedPort);
            bool retryFailed = (DateTime.UtcNow - _lastFailedProbeAt).TotalSeconds >= FailedProbeRetrySeconds &&
                               ports.Any(p => _scanResults.TryGetValue(p, out var r) && r.Identity == null);
            if (!manual && !portsChanged && !selectedUnprobed && !_recheckPorts && !retryFailed) return;

            string? removedSelected = !string.IsNullOrWhiteSpace(_selectedPort) &&
                                      !ports.Contains(_selectedPort, StringComparer.OrdinalIgnoreCase)
                ? _selectedPort
                : null;

            bool fullProbe = manual || _recheckPorts;
            _recheckPorts = false;
            string[] toProbe = fullProbe
                ? ports
                : ports.Where(p => !_scanResults.TryGetValue(p, out var r) || r.Identity == null).ToArray();

            _scanning = true;
            RaiseCommandStates();
            if (manual) StatusText = "正在扫描 USB CDC 设备…";
            else if (toProbe.Length > 0) StatusText = "发现玄武 USB CDC 串口，正在识别设备…";

            var cts = new CancellationTokenSource();
            _probeCts = cts;
            List<(string Port, Identity? Identity, string? Error)>? result = null;
            try
            {
                result = await ProbeAsync(toProbe, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 离开页面/关窗口时取消：丢弃本次结果，重新进入页面会完整重扫
            }
            catch (Exception ex)
            {
                _recheckPorts = true;
                if (manual)
                {
                    StatusText = "扫描失败";
                    AddLog($"扫描失败：{ex.Message}");
                }
            }
            finally
            {
                _probeCts = null;
                _scanning = false;
                cts.Dispose();
                RaiseCommandStates();
            }

            if (result == null || !_pageActive) return;

            ApplyPortList(ports);
            ApplyProbeResults(result, manual);
            if (removedSelected != null)
                AddLog($"串口 {removedSelected} 已断开（设备已拔出或重启）");

            // 当前选择还在就保持；不在时优先选已通过固件更新门槛的设备，其次选第一台
            string? next = !string.IsNullOrWhiteSpace(_selectedPort) &&
                          ports.Contains(_selectedPort, StringComparer.OrdinalIgnoreCase)
                ? _selectedPort
                : ports.FirstOrDefault(p => _scanResults.TryGetValue(p, out var s) && s.Identity is { Upgrade: true })
                  ?? ports.FirstOrDefault();
            ApplySelectedPort(next);

            if (manual && ports.Length == 0)
            {
                StatusText = "未发现玄武 USB CDC 设备";
                AddLog("未发现玄武 USB CDC 设备（VID_FFAA/PID_5555）。");
            }
        }

        private static Task<List<(string Port, Identity? Identity, string? Error)>> ProbeAsync(string[] ports, CancellationToken token)
            => Task.Run(() =>
            {
                var scans = new List<(string Port, Identity? Identity, string? Error)>(ports.Length);
                foreach (string port in ports)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        scans.Add((port, Cdc.Probe(port, token), null));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        scans.Add((port, null, ex.Message));
                    }
                }
                return scans;
            }, token);

        /// <summary>只增删变化的端口，不整体重建列表，避免打断用户当前选择。</summary>
        private void ApplyPortList(string[] ports)
        {
            _updatingPorts = true;
            try
            {
                foreach (string old in AvailablePorts
                             .Where(p => !ports.Contains(p, StringComparer.OrdinalIgnoreCase)).ToArray())
                {
                    AvailablePorts.Remove(old);
                    _scanResults.Remove(old);
                }
                foreach (string port in ports)
                {
                    if (AvailablePorts.Contains(port, StringComparer.OrdinalIgnoreCase)) continue;
                    int index = 0;
                    while (index < AvailablePorts.Count &&
                           string.Compare(AvailablePorts[index], port, StringComparison.OrdinalIgnoreCase) < 0)
                        index++;
                    AvailablePorts.Insert(index, port);
                }
            }
            finally
            {
                _updatingPorts = false;
            }
        }

        private void ApplyProbeResults(List<(string Port, Identity? Identity, string? Error)> results, bool manual)
        {
            foreach (var item in results)
            {
                bool changed = !_scanResults.TryGetValue(item.Port, out var previous) ||
                               previous.Identity?.Version != item.Identity?.Version;
                _scanResults[item.Port] = (item.Identity, item.Error);
                if (item.Identity is { } identity)
                {
                    if (changed || manual)
                        AddLog($"扫描到设备：{identity.Version}，串口 {item.Port}" +
                               (identity.BootVersion is uint boot ? $"，Boot 0x{boot:X8}" : "") +
                               (identity.Upgrade ? "" : "（未通过固件更新能力门槛）"));
                }
                else if (manual && item.Error != null)
                {
                    AddLog($"{item.Port} 识别失败：{item.Error}");
                }
            }
            if (results.Any(item => item.Identity == null))
                _lastFailedProbeAt = DateTime.UtcNow;
        }

        private void Browse()
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择升级镜像（APP 固件 / Bootloader / 4/9 MiB UI 资源包均可）",
                Filter = "所有支持的镜像 (*.bin)|*.bin|APP 固件 (por.bin)|por.bin|Boot 镜像 (bootloader_burn.bin)|bootloader_burn.bin|UI 资源包 (4/9 MiB LittleFS)|*.bin|所有文件 (*.*)|*.*",
                DefaultExt = ".bin",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var info = FirmwareBurnProtocol.DetectImage(dlg.FileName);
                FirmwarePath = dlg.FileName;
                _selectedImage = info;
                ImageInfo = $"{info.Description}\n长度={info.FirmwareLength} (0x{info.FirmwareLength:X})  " +
                            (info.IsResource ? "类型=UI 资源（无 CRC 尾）" : $"CRC32={info.Crc32:X8}") +
                            $"  发送={info.Body.Length} B";
                StatusText = info.IsBoot ? "Boot 镜像已就绪（高风险，会改 Boot A）"
                           : info.IsResource ? "UI 资源已就绪（写外部 NOR，约数分钟）" : "固件已就绪";
                AddLog($"选择镜像：{dlg.FileName}（{info.Description}）");

                if (!info.IsBoot && !info.IsResource &&
                    FirmwareBurnProtocol.AppFamily(info.AppVersion) is char imageFamily &&
                    FirmwareBurnProtocol.AppFamily(_identity?.Version) is char deviceFamily &&
                    imageFamily != deviceFamily)
                {
                    string from = deviceFamily == 'P' ? "高端款" : "基础款";
                    string to = imageFamily == 'P' ? "高端款" : "基础款";
                    string uiSize = imageFamily == 'P' ? "4 MiB" : "9 MiB";
                    AddLog($"提示：所选 APP 为{to}，当前设备为{from}。升级 APP 后首次启动会进入恢复模式（红屏），随后请继续选择{to} {uiSize} UI 资源包升级。");
                }
                if (info.IsBoot)
                {
                    AddLog("注意：Boot 升级由 BootROM 搬运，断电/失败可能导致整机无法启动，请先准备产线整片烧录回滚手段。");
                    AddLog("基础款与高端款共用同一份 Boot 镜像，不区分产品型号。");
                }
                else if (info.IsResource && _identity != null)
                {
                    uint size = info.FirmwareLength;
                    uint expected = (uint)(_identity.Premium ? FirmwareBurnProtocol.PremiumUiSize : FirmwareBurnProtocol.BasicUiSize);
                    if (size != expected)
                    {
                        string current = _identity.Premium ? "高端款" : "基础款";
                        string other = _identity.Premium ? "基础款" : "高端款";
                        AddLog($"提示：所选 UI 资源为 {size / (1024 * 1024)} MiB，当前设备为{current}（需要 {expected / (1024 * 1024)} MiB）。若要切换到{other}，请先升级{other} APP，重启后再烧录对应 UI 资源包。");
                    }
                }
            }
            catch (Exception ex)
            {
                _selectedImage = null;
                FirmwarePath = "";
                ImageInfo = "未选择固件";
                StatusText = "固件不可用";
                MessageBox.Show(ex.Message, "固件不可用", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                RaiseCommandStates();
            }
        }

        private async Task StartAsync()
        {
            if (!CanStart) return;
            if (_selectedImage?.IsBoot == true)
            {
                var confirm = MessageBox.Show(
                    "即将升级 Bootloader：由 BootROM 把 Boot B 搬到 Boot A。\n" +
                    "基础款与高端款共用同一份 Boot 镜像。\n" +
                    "搬运中断电或 CRC 异常可能导致整机无法启动，是否继续？",
                    "Boot 升级确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }
            if (_selectedImage is { IsBoot: false, IsResource: false, AppVersion: not null } appImage &&
                FirmwareBurnProtocol.AppFamily(appImage.AppVersion) is char appFamily &&
                FirmwareBurnProtocol.AppFamily(_identity?.Version) is char deviceFamily &&
                appFamily != deviceFamily)
            {
                string from = deviceFamily == 'P' ? "高端款" : "基础款";
                string to = appFamily == 'P' ? "高端款" : "基础款";
                string uiSize = appFamily == 'P' ? "4 MiB" : "9 MiB";
                string layoutFrom = deviceFamily == 'P' ? "4 MiB UI + KVDB@4 MiB" : "9 MiB UI + KVDB@9 MiB";
                string layoutTo = appFamily == 'P' ? "4 MiB UI + KVDB@4 MiB" : "9 MiB UI + KVDB@9 MiB";
                var confirmFamily = MessageBox.Show(
                    $"即将切换 APP 型号：{from} → {to}。\n\n" +
                    $"1. 分区布局由 {layoutFrom} 变为 {layoutTo}，原设置和历史记录不会保留。\n" +
                    $"2. APP 升级后首次启动会因 UI 文件系统不匹配进入恢复模式（红屏），USB CDC 仍可升级。\n" +
                    $"3. 请紧接着在本页选择{to} {uiSize} UI 资源包升级，完成后设备自动复位。\n\n" +
                    "是否继续？",
                    "跨型号切换确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirmFamily != MessageBoxResult.Yes) return;
            }

            string path = FirmwarePath;
            string port = SelectedPort!;
            bool isResource = _selectedImage?.IsResource == true;
            if (await RunDeviceWorkAsync("升级进行中…", "升级失败", "固件更新失败", "用户取消升级。",
                    (token, progress) => FirmwareBurnProtocol.Burn(path, port, token, progress)))
            {
                StatusText = isResource ? "资源已提交，重启后请检查界面" : "设备应答版本与目标一致";
                AddLog("升级流程已结束；若设备未恢复，请观察诊断串口 [BOOT] / [BURN] 日志。");
            }
        }

        private void Cancel()
        {
            if (Progress >= 97)
            {
                StatusText = "设备正在校验并搬运，取消无效，请等待结果";
                AddLog("已在提交/搬运阶段，取消无效，继续等待设备重启。");
                return;
            }
            _cts?.Cancel();
            StatusText = "正在取消…";
        }

        private void SendSimple(byte ctrl, string desc)
        {
            if (string.IsNullOrWhiteSpace(SelectedPort)) return;
            try
            {
                FirmwareBurnProtocol.SendSimple(SelectedPort!, ctrl);
                AddLog($"已发 0x{ctrl:X2} {desc}");
                StatusText = $"已发 0x{ctrl:X2} {desc}";
            }
            catch (Exception ex)
            {
                AddLog($"发送 0x{ctrl:X2} 失败：{ex.Message}");
                MessageBox.Show(ex.Message, "发送失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                if (ctrl == 0x46) _recheckPorts = true;
            }
        }

        private async Task ResetAsync()
        {
            if (string.IsNullOrWhiteSpace(SelectedPort)) return;
            string port = SelectedPort!;
            if (await RunDeviceWorkAsync("正在复位设备…", "复位失败", "复位失败", "用户取消复位。",
                    (token, progress) => FirmwareBurnProtocol.ResetDevice(port, token, progress)))
                AddLog("设备已复位；此前中断的资源会话状态已清零，可直接重新点「开始升级」。");
        }

        /// <summary>升级与复位共用：独占串口跑一段设备操作，结束后置 _recheckPorts 让自动扫描重新识别。返回是否成功完成。</summary>
        private async Task<bool> RunDeviceWorkAsync(string startStatus, string failureStatus,
            string failureTitle, string cancelledLog,
            Action<CancellationToken, IProgress<FirmwareBurnProtocol.ProgressInfo>> work)
        {
            _running = true;
            _cts = new CancellationTokenSource();
            RaiseCommandStates();
            Progress = 0;
            StatusText = startStatus;

            CancellationToken token = _cts.Token;
            var progress = new Progress<FirmwareBurnProtocol.ProgressInfo>(p =>
            {
                Progress = Math.Clamp(p.Percent, 0, 100);
                StatusText = p.Message;
                if (p.Log) AddLog(p.Message, p.Time);
            });

            try
            {
                await Task.Run(() => work(token, progress), token);
                return true;
            }
            catch (TimeoutException ex)
            {
                StatusText = "结果待核对";
                AddLog(ex.Message);
                return false;
            }
            catch (OperationCanceledException)
            {
                StatusText = "已取消";
                AddLog(cancelledLog);
                return false;
            }
            catch (Exception ex)
            {
                StatusText = failureStatus;
                AddLog($"失败：{ex.Message}");
                MessageBox.Show(ex.Message, failureTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                _running = false;
                _cts?.Dispose();
                _cts = null;
                _recheckPorts = true;
                RaiseCommandStates();
            }
        }

        private void AddLog(string message, DateTimeOffset? time = null)
        {
            string stamp = (time ?? DateTimeOffset.Now).ToLocalTime().ToString("HH:mm:ss.fff");
            _logBuilder.Append('[').Append(stamp).Append("] ").AppendLine(message);
            if (_logBuilder.Length > 200_000)
                _logBuilder.Remove(0, _logBuilder.Length - 150_000);
            LogText = _logBuilder.ToString();
            _log.Info(message);
        }

        private void RaiseCommandStates()
        {
            OnPropertyChanged(nameof(CanOperate));
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(CanCancel));
            RequeryCommands();
        }
    }
}
