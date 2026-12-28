using TORNPISolution.Interface;
using TORNPISolution.Service.Communication;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service
{
    /// <summary>
    /// 整机 ECG 采集的串口运行层：常驻持有产品（DUT）串口，只负责收发原始协议帧；
    /// 帧解析与状态机在界面 VM（协议口径与参考 xuanwu_pc_tools_v1.1.7 一致：07/13、07/11、05/73、05/93）。
    /// 同一个 COM 口只能有一个持有者，连着时整机/加速度不得开方案；互斥在界面上挡。
    /// </summary>
    public sealed class EcgCaptureService : IDisposable
    {
        private readonly IInstrumentConfigService _configService;
        private readonly ILogService _log = new LogService(nameof(EcgCaptureService));
        private readonly object _gate = new();

        private ProductStreamController? _channel;
        private int _connecting;
        private int _disconnecting;

        public EcgCaptureService(IInstrumentConfigService configService)
        {
            _configService = configService;
        }

        /// <summary>收到的每一个通过 CRC 的原始帧（读线程触发，订阅方只许入队/加锁记录，不得直接碰界面）。</summary>
        public event Action<ProductProtocol.ParsedFrame>? FrameReceived;

        public bool IsConnected { get; private set; }

        public bool IsDisconnecting => Volatile.Read(ref _disconnecting) > 0;

        public bool IsPortBusy => IsConnected || Volatile.Read(ref _connecting) > 0 || Volatile.Read(ref _disconnecting) > 0;

        public string PortSummary { get; private set; } = "未连接";

        public async Task<string> ConnectAsync(CancellationToken ct = default)
        {
            var claimed = false;
            try
            {
                if (IsConnected) return string.Empty;
                if (Interlocked.CompareExchange(ref _connecting, 1, 0) != 0)
                    return "这一路正在连接（最多 5 秒），等它给回执再点";
                claimed = true;

                var settings = _configService.Load().Product;
                var channel = new ProductStreamController(settings);
                channel.FrameReceived += OnFrame;
                try
                {
                    await Task.Run(channel.Open, ct).ConfigureAwait(false);
                }
                catch
                {
                    channel.FrameReceived -= OnFrame;
                    channel.Dispose();
                    throw;
                }

                lock (_gate)
                {
                    _channel = channel;
                    IsConnected = true;
                    PortSummary = $"{settings.PortName} @ {settings.BaudRate}";
                }

                _log.Info($"ECG 采集已连接 {PortSummary}");
                return $"已连上 {PortSummary}，点「读取模式／版本」确认设备协议与模式";
            }
            finally
            {
                if (claimed) Interlocked.Exchange(ref _connecting, 0);
            }
        }

        public async Task DisconnectAsync()
        {
            var claimed = Interlocked.CompareExchange(ref _disconnecting, 1, 0) == 0;
            if (!claimed) return;
            try
            {
                ProductStreamController? owned;
                lock (_gate)
                {
                    owned = _channel;
                    _channel = null;
                    IsConnected = false;
                    PortSummary = "未连接";
                }

                if (owned != null)
                {
                    owned.FrameReceived -= OnFrame;
                    await Task.Run(owned.Close).ConfigureAwait(false);
                    owned.Dispose();
                }

                _log.Info("ECG 采集已断开产品串口");
            }
            finally
            {
                Interlocked.Exchange(ref _disconnecting, 0);
            }
        }

        /// <summary>发一帧，不等应答（调用方自己从 FrameReceived 里等）。</summary>
        public Task SendAsync(byte func, byte ctrl, byte[]? data = null)
        {
            var channel = _channel ?? throw new InvalidOperationException("产品串口未连接");
            return channel.SendAsync(new ProductCmd(func, ctrl), $"{func:X2}/{ctrl:X2}", data);
        }

        /// <summary>发一帧并等同一控制码的应答；超时返回 null。</summary>
        public async Task<ProductProtocol.ParsedFrame?> RequestAsync(byte func, byte ctrl, byte[]? data = null,
            int timeoutMs = 3000, CancellationToken ct = default)
        {
            var channel = _channel ?? throw new InvalidOperationException("产品串口未连接");
            return await channel.RequestAsync(new ProductCmd(func, ctrl), $"{func:X2}/{ctrl:X2}", data, timeoutMs, ct)
                .ConfigureAwait(false);
        }

        private void OnFrame(ProductProtocol.ParsedFrame frame) => FrameReceived?.Invoke(frame);

        /// <summary>关窗口前调用：限时收尾，超时只记账不拦退出。</summary>
        public void StopAndAwaitWrapUp(int timeoutMs = 5_000)
        {
            if (!IsConnected) return;
            try
            {
                Task.Run(DisconnectAsync).Wait(timeoutMs);
            }
            catch (Exception ex)
            {
                _log.Warn($"退出时 ECG 采集收尾未完成（{ex.GetType().Name} {ex.Message}）");
            }
        }

        public void Dispose() => StopAndAwaitWrapUp();
    }
}
