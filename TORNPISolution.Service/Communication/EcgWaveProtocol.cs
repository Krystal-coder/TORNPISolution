using System.Text;

namespace TORNPISolution.Service.Communication
{
    /// <summary>07/13 设备协议信息回包（结构同参考固件 FirmwareBurnProtocol/Cdc.Identity）。</summary>
    public sealed record EcgDeviceIdentity(
        string Version, byte Major, byte Minor, byte Mode, ushort Caps, ushort Hz,
        byte PointsPerFrame, byte Format, string Firmware)
    {
        /// <summary>按参考上位机 ConfirmProtocolMode 口径确认当前固件能否当 ECG 数据源：-1 不匹配。</summary>
        public int ConfirmedMode => (Mode, Hz, Format) switch
        {
            (0, 250, 2) => 0,
            (0, 0, 0xFF) => 0,
            (1, 500, 2) => 1,
            _ => -1
        };

        public bool CanStreamEcg => ConfirmedMode >= 0;
    }

    /// <summary>05/93 统一数据帧（协议 2.2：固定状态头 + TLV 数据块）解析结果。</summary>
    public sealed class EcgUnifiedFrame
    {
        public byte FrameType;
        public byte SegmentOrigin;
        public int SegmentId;
        public byte CaptureState;
        public byte SensorState;
        public byte QualityState;
        public uint FirstIndex;
        public int SampleCount;
        public byte BpmState;
        public bool HasSample;
        public bool Final;
        public byte ResultCode;
        public byte FaultReason;
        public int Bpm;
        public int ReqId;
        public uint BpmIndex = uint.MaxValue;
        public uint DeviceLatestIndex = uint.MaxValue;
        public int? FrameHz;
        public int[]? Adc;
        public int[]? Processed;
        public bool[]? Valid;
    }

    /// <summary>
    /// 整机 ECG 采集协议（参考 xuanwu_pc_tools_v1.1.7 最新固件）：
    ///   07/13 协议信息（mode/hz/caps/format/版本）
    ///   07/11 进入/退出 ECG 500 Hz 模式（data = 01 / 00）
    ///   05/73 开始/结束推流（data = 05 00 / 05 01），应答 payload[0] 为状态码
    ///   05/74 查询采集状态（0 运行 / 1 已暂停 / 2 故障）
    ///   07/17 状态快照请求（data = reqId u16 LE）
    ///   05/93 统一数据帧：TLV 01=ADC uint32、02=Goodix 处理值 int32（÷100 = mV）、11=逐点有效位
    ///   05/8E 心率推送（正常应用模式）
    /// 帧格式与 ProductProtocol 相同：EF Len Func Ctrl Data CRC16LE FE。
    /// </summary>
    public static class EcgWaveProtocol
    {
        public const byte FuncMeasure = 0x05;
        public const byte FuncDevice = 0x07;

        public const byte CmdProtocolInfo = 0x13;
        public const byte CmdModeSwitch = 0x11;
        public const byte CmdStateSnapshot = 0x17;
        public const byte CmdEcgTest = 0x73;
        public const byte CmdCaptureState = 0x74;
        public const byte CmdHeartRate = 0x8E;
        public const byte CmdUnified = 0x93;

        public const byte FrameData = 1;
        public const byte FrameTail = 2;
        public const byte FrameFault = 3;
        public const byte FrameSnapshot = 4;

        public const double SkipStartWaveformSeconds = 5.0;

        /// <summary>解析 07/13 应答的 payload（不含 Func/Ctrl）。</summary>
        public static EcgDeviceIdentity? ParseIdentity(byte[]? payload)
        {
            if (payload == null || payload.Length < 11 || payload[0] != 0 || payload[1] != 2) return null;
            ushort caps = (ushort)(payload[4] | (payload[5] << 8));
            // 与参考 ConfirmProtocolMode 同口径：协议次版本 >= 2 且 caps bit4（ECG 统一帧）必须上报
            if (payload[2] < 2 || (caps & 0x10) == 0) return null;
            int fwLen = payload[10];
            if (fwLen <= 0 || payload.Length != 11 + fwLen) return null;
            string fw = Encoding.ASCII.GetString(payload, 11, fwLen);
            return new EcgDeviceIdentity(
                fw, payload[1], payload[2], payload[3],
                caps,
                (ushort)(payload[6] | (payload[7] << 8)),
                payload[8], payload[9], fw);
        }

        /// <summary>解析 05/93 帧 payload。返回 null 表示帧头/TLV 不合法或纯状态帧以外的坏帧由调用方丢弃。</summary>
        public static EcgUnifiedFrame? ParseUnified(byte[]? payload)
        {
            if (payload == null || payload.Length < 40) return null;
            if (payload[0] != 2) return null;
            int headerLen = payload[1];
            if (headerLen < 40 || headerLen > payload.Length) return null;

            var frame = new EcgUnifiedFrame
            {
                FrameType = payload[2],
                SegmentOrigin = payload[3],
                SegmentId = payload[4] | (payload[5] << 8),
                CaptureState = payload[6],
                SensorState = payload[7],
                FirstIndex = ReadUInt32(payload, 8),
                SampleCount = payload[12],
                QualityState = payload[13],
                BpmState = payload[14],
                HasSample = payload[15] != 0,
                Final = payload[16] != 0,
                ResultCode = payload[17],
                FaultReason = payload[19],
                Bpm = payload[20] | (payload[21] << 8),
                ReqId = payload[22] | (payload[23] << 8),
                BpmIndex = ReadUInt32(payload, 24),
                DeviceLatestIndex = ReadUInt32(payload, 28),
            };

            if (payload.Length >= 42)
            {
                int hz = payload[38] | (payload[39] << 8);
                if (hz == 250 || hz == 500) frame.FrameHz = hz;
            }

            if (frame.FrameType is < 1 or > 4 || frame.SampleCount > 16) return null;
            if (frame.SampleCount > 0 && (frame.FrameType > 2 || frame.FirstIndex + (uint)frame.SampleCount > uint.MaxValue))
                return null;

            if (frame.SampleCount == 0) return frame;

            int[]? adc = null;
            int[]? processed = null;
            bool[]? valid = null;
            int p = headerLen;
            int end = payload.Length;
            bool bad = false;
            while (p + 2 <= end)
            {
                int type = payload[p];
                int len = payload[p + 1];
                if (p + 2 + len > end) { bad = true; break; }
                switch (type)
                {
                    case 0x01 when adc == null && len == frame.SampleCount * 4:
                        adc = ReadInt32Block(payload, p + 2, len);
                        bad = adc.Any(value => (uint)value > 0xFFFFFF);
                        break;
                    case 0x02 when processed == null && len == frame.SampleCount * 4:
                        processed = ReadInt32Block(payload, p + 2, len);
                        break;
                    case 0x11 when valid == null && len == frame.SampleCount:
                        valid = new bool[len];
                        for (int i = 0; i < len; i++)
                        {
                            if (payload[p + 2 + i] > 1) bad = true;
                            valid[i] = payload[p + 2 + i] == 1;
                        }
                        break;
                    case 0x01 or 0x02 or 0x11:
                        bad = true;
                        break;
                }
                if (bad) break;
                p += 2 + len;
            }

            if (bad || p != end || (valid != null && processed == null)) return null;
            frame.Adc = adc;
            frame.Processed = processed;
            frame.Valid = valid;
            return frame;
        }

        public static string DescribeFault(byte code) => code switch
        {
            0 => "无故障", 1 => "资源初始化失败", 2 => "芯片初始化或就绪失败", 3 => "通道或采样率配置异常",
            4 => "算法异常", 5 => "启动失败或超时", 6 => "解帧样本超时", 7 => "FIFO恢复达上限",
            8 => "停采失败", 9 => "中断/FIFO配置失败", _ => "未知故障"
        };

        public static string DescribeCaptureState(byte state) => state switch
        {
            0 => "运行中", 1 => "已暂停", 2 => "故障", 3 => "启动中", 4 => "停止中", _ => "--"
        };

        public static string DescribeSensorState(byte state) => state switch
        {
            0 => "未知", 1 => "检测中", 2 => "就绪", 3 => "故障", _ => $"?{state}"
        };

        public static string DescribeQualityState(byte state) => state switch
        {
            0 => "未知", 1 => "预热", 2 => "有效", 3 => "QC 跳过", 4 => "算法错误", _ => "--"
        };

        public static string DescribeMeasurementResult(byte code) => code switch
        {
            0 => "Inconclusive", 1 => "Regular beat", 2 => "Retain", 3 => "Irregular beat",
            4 => "High HR", 5 => "Low HR", _ => "--"
        };

        private static int[] ReadInt32Block(byte[] data, int off, int len)
        {
            var arr = new int[len / 4];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = BitConverter.ToInt32(data, off + i * 4);
            return arr;
        }

        private static uint ReadUInt32(byte[] data, int off) =>
            (uint)(data[off] | (data[off + 1] << 8) | (data[off + 2] << 16) | (data[off + 3] << 24));
    }
}
