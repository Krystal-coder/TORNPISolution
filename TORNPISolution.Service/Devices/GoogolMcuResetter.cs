using TORNPISolution.GoogolEtherCAT.GEN;
using TORNPISolution.Interface;
using TORNPISolution.Service.Hardware;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service.Devices
{
    /// <summary>
    /// 主控板的自动复位：工装 D000~D007 接 RST1~RST8，每轮开始先输出高电平；工具报 Ready 后把对应 DO 拉低并保持低电平，下一轮再恢复高电平。
    /// 这块卡是整机测试共用的（HardwareManager 单例），界面那边已用 FlashRunState 挡着，不会和测试轮同时动它。
    /// </summary>
    public class GoogolMcuResetter
    {
        /// <summary>脉冲宽度上限（毫秒）：再长就是在一直按着复位，没意义</summary>
        private const int MaxPulseMs = 1000;

        /// <summary>工装 DO 模块点数（IBM-0016ETN 十六点，本程序只用 D000~D007）：驱动库的 DOSize 是公开字段且全仓没人赋值，恒为 0 时 WriteDOBitOutputValue 会把 D001 以上全判成越界，只有通道 1 打得出去，所以开卡前必须先把点数交代清楚。</summary>
        private const int FixtureDoPoints = 16;

        /// <summary>工装复位输出点数（D000~D007）</summary>
        private const int FixtureResetPoints = 8;

        private readonly ILogService _log;
        private bool _prepared;

        public GoogolMcuResetter(ILogService? log = null)
            => _log = log ?? new LogService(nameof(GoogolMcuResetter));

        private static GENControl Control => HardwareManager.Instance.GenControl;

        /// <summary>卡开好了才准动 DO：没开成就不在这里反复重试，让整轮退回人工按复位，免得八路各卡一次</summary>
        public bool IsReady => Control.IsOpen && _prepared;

        /// <summary>
        /// 开轮前初始化：返回 null 表示后面可以自动复位，否则是给操作人员看的一句话——不抛异常，
        /// 烧录照常跑，只是复位这一动作退回人工按（卡坏了不该把整批烧录一起停掉）。
        /// </summary>
        public async Task<string?> PrepareAsync(CancellationToken ct = default)
        {
            _prepared = false;
            var control = Control;
            control.DOSize = FixtureDoPoints;   // 卡可能已被整机 A00 开过，点数照样要交代，所以下面那句 IsOpen 早退之前先设
            short openCode = 0;

            if (!control.IsOpen)
            {
                try
                {
                    // GTN_Open 内部是阻塞轮询等总线就绪，直接在调用线程上等会把界面钉住
                    openCode = await Task.Run(() => control.GTN_Open(ct), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _log.Warn("固高IO卡初始化被取消，本轮主控复位退回人工按复位键");
                    return "固高IO卡初始化被取消，这一轮主控复位改回人工按复位键";
                }
                catch (Exception ex)
                {
                    _log.Error($"固高IO卡初始化异常：{ex.Message}，本轮主控复位退回人工按复位键");
                    return $"固高IO卡初始化异常：{ex.Message}，这一轮主控复位改回人工按复位键";
                }
            }

            // 以 IsOpen 为准而不是返回码：库在最后同步 IO 那步失败也会把 IsOpen 置真，那时 DO 照样写得出去
            if (!control.IsOpen)
            {
                _log.Error($"固高IO卡初始化未成功（返回码 {openCode}），本轮主控复位退回人工按复位键");
                return $"固高IO卡初始化没成功（返回码 {openCode}），这一轮主控复位改回人工按复位键";
            }

            string? problem = null;
            for (ushort point = 0; point < FixtureResetPoints; point++)
            {
                if (control.WriteDOBitOutputValue(point, 1)) continue;
                problem ??= $"D{point:D3} 置为正常输出失败（卡没打开或点位超出范围）";
            }

            if (problem != null)
            {
                _log.Error($"固高IO卡{problem}，本轮主控复位退回人工按复位键");
                return problem;
            }

            _prepared = true;
            _log.Info("固高IO卡已就绪，D000~D007 已置为正常输出");
            return null;
        }

        /// <summary>
        /// 把这一路切入复位态：拉低后保持低电平，等工具完成握手；下一轮开轮前再由 PrepareAsync 恢复高电平。
        /// 返回 null 表示已经拉低，否则是失败原因。
        /// </summary>
        public string? Pulse(int channel, int pulseMs)
        {
            var control = Control;
            var point = (ushort)(channel - 1);
            var width = Math.Clamp(pulseMs, 1, MaxPulseMs);

            try
            {
                if (!control.WriteDOBitOutputValue(point, 0)) return $"D{point:D3} 拉低失败（卡没打开或点位超出范围）";
                Thread.Sleep(width);
            }
            catch (Exception ex)
            {
                _log.Error($"通道 {channel} 自动复位失败：{ex.Message}");
                return $"D{point:D3} 写入异常：{ex.Message}";
            }

            _log.Info($"通道 {channel} 已自动复位：D{point:D3} 已拉低并保持，等待 {width}ms 后继续握手");
            return null;
        }

        /// <summary>按配置给这一路准备一个"到点就复位"的动作：没勾自动复位或卡没开成就返回 null（=人工按）。</summary>
        public Func<string?>? ResetterFor(FlashingConfig config, int channel)
            => config.UseGoogolReset && IsReady
                ? () => Pulse(channel, config.ResetPulseMs)
                : null;
    }
}
