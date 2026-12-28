using System.Buffers.Binary;
using System.IO;
using System.IO.Ports;
using System.Text;

namespace TORNPISolution.Service.Upgrade;

/// <summary>
/// USB CDC 统一固件升级协议（同一份代码用于基础款与高端款，靠设备上报的 mode 分流）。
/// 三类镜像共用一套命令码：
///   APP    0x40~0x46 → OSPI 暂存 → Bootloader 搬运
///   Boot   0x47~0x4B → Boot B + BootROM A/B 搬移
///   资源   0x4C~0x4F → UI 资源写外部 NOR
///   复位   0x50      → 任意状态可用，回 ACK 后设备重启
/// 独占串口 921600，仅用于人工实板升级。
/// </summary>
public static class FirmwareBurnProtocol
{
    public const byte Func = 0x07;
    public const byte Head = 0xEF;
    public const byte Tail = 0xFE;
    public const uint BurnMagic = 0x4E525542;   // "BURN"
    public const int DataMax = 147;             // PKT_DATA_MAX(151) - 4B offset
    public const int AckStep = 512;
    public const uint MergedMagic = 0x51525251;

    public const byte CmdProtocolInfo = 0x13;
    public const byte CmdBurnEnter = 0x40;
    public const byte CmdBurnBegin = 0x41;
    public const byte CmdBurnData = 0x42;
    public const byte CmdBurnEnd = 0x43;
    public const byte CmdBurnAbort = 0x44;
    public const byte CmdBurnStatus = 0x45;
    public const byte CmdBurnExit = 0x46;
    public const byte CmdBootBegin = 0x47;
    public const byte CmdBootData = 0x48;
    public const byte CmdBootEnd = 0x49;
    public const byte CmdBootStatus = 0x4A;
    public const byte CmdBootVersion = 0x4B;
    public const byte CmdResBegin = 0x4C;
    public const byte CmdResData = 0x4D;
    public const byte CmdResStatus = 0x4E;
    public const byte CmdResEnd = 0x4F;
    public const byte CmdSystemReset = 0x50;
    public const int BootBMax = 32 * 1024;
    public const int BasicUiSize = 9 * 1024 * 1024;
    public const int PremiumUiSize = 4 * 1024 * 1024;

    /// <summary>07/13 能力位：bit3=APP 烧录，bit8=Boot 自升级，bit9=USB 资源烧录，bit10=07/50 复位。</summary>
    public const ushort CapBurn = 0x0008;
    public const ushort CapBootBurn = 0x0100;
    public const ushort CapResBurn = 0x0200;
    public const ushort CapReset = 0x0400;

    /// <summary>AppVersion/BootVersion 从镜像内提取，仅用于 END 回包丢失后的重启核对；
    /// 提取不到时为 null，此时只要设备回到应用即视为确认。</summary>
    public sealed record ImageInfo(string Kind, string Description, uint FirmwareLength, uint Crc32, byte[] Body,
                                   bool IsBoot = false, bool IsResource = false,
                                   string? AppVersion = null, uint? BootVersion = null);

    /// <summary>Time 是事件在后台线程发生的时刻，避免 UI 线程忙时日志时间戳失真。
    /// Log=false 只更新状态栏/进度条，不追加日志（高频进度用）。</summary>
    public sealed record ProgressInfo(int Percent, string Message, bool Log = true, DateTimeOffset? Time = null);

    private static void Report(IProgress<ProgressInfo> progress, int percent, string message, bool log = true)
        => progress.Report(new ProgressInfo(percent, message, log, DateTimeOffset.Now));

    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// <summary>复现固件 components/modules/crc32/crc32.c 的 Crc32CalByByte。
    /// 注意不是标准 zlib CRC32：C 实现用 int crc 与 crc/256（带符号、向零截断），
    /// 必须逐字节模拟，否则 Boot 烧录的 CRC 回读校验必然失败。</summary>
    public static uint Crc32CalByByte(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte x in data)
        {
            int signed = crc >= 0x80000000u ? (int)(crc - 0x100000000u) : (int)crc;
            uint high = (uint)(signed / 256) & 0xFFFFFFFFu;
            crc = ((crc << 8) & 0xFFFFFFFFu) ^ Crc32Table[(high ^ x) & 0xFF];
        }
        return crc;
    }

    /// <summary>按固件 boot_commit() 的 256B 分块累加方式算 Boot 镜像 CRC。</summary>
    public static uint Crc32CalByByteChunked(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        for (int i = 0; i < data.Length; i += 256)
            crc = Crc32CalByByte(crc, data.Slice(i, Math.Min(256, data.Length - i)));
        return crc;
    }

    /// <summary>标准 zlib crc32，用于校验 bootloader_burn.bin 头部 image_crc。</summary>
    public static uint Crc32Zlib(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte x in data)
            crc = Crc32Table[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>HEAD + LEN + func + ctrl + data + CRC16(LE) + TAIL，与 MainViewModel.BuildFrame 同格式。</summary>
    public static byte[] BuildFrame(byte func, byte ctrl, ReadOnlySpan<byte> data)
    {
        byte[] frame = new byte[2 + 2 + data.Length + 3];
        frame[0] = Head;
        frame[1] = (byte)(data.Length + 2);
        frame[2] = func;
        frame[3] = ctrl;
        data.CopyTo(frame.AsSpan(4));
        ushort crc = Crc16(frame.AsSpan(0, frame.Length - 3));
        frame[^3] = (byte)crc;
        frame[^2] = (byte)(crc >> 8);
        frame[^1] = Tail;
        return frame;
    }

    public static void WriteFrame(SerialPort port, byte func, byte ctrl, ReadOnlySpan<byte> data)
    {
        byte[] frame = BuildFrame(func, ctrl, data);
        port.Write(frame, 0, frame.Length);
    }

    /// <summary>从流中解一帧，返回 (func, ctrl, payload)。无帧返回 null。</summary>
    public static (byte Func, byte Ctrl, byte[] Payload)? ReadFrame(SerialPort port, int timeoutMs, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        List<byte> buf = new();
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            int value;
            try
            {
                value = port.ReadByte();
            }
            catch (TimeoutException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return null;
            }

            if (value < 0) continue;
            byte b = (byte)value;
            if (buf.Count == 0)
            {
                if (b != Head) continue;
                buf.Add(b);
                continue;
            }
            buf.Add(b);
            if (buf.Count < 2) continue;

            int total = buf[1] + 5;
            if (buf.Count < total) continue;

            byte[] frame = buf.Take(total).ToArray();
            buf.Clear();
            if (frame[^1] != Tail) continue;
            ushort expect = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(frame.Length - 3, 2));
            if (Crc16(frame.AsSpan(0, frame.Length - 3)) != expect) continue;
            int payloadLen = Math.Max(0, frame[1] - 2);
            return (frame[2], frame[3], frame.Skip(4).Take(payloadLen).ToArray());
        }
        return null;
    }

    private static byte[]? WaitForReply(SerialPort port, byte ctrl, int timeoutMs, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var frame = ReadFrame(port, Math.Min(200, Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds)), token);
            if (frame is null) continue;
            if (frame.Value.Func == Func && frame.Value.Ctrl == ctrl) return frame.Value.Payload;
        }
        return null;
    }

    public static byte[]? Transact(SerialPort port, byte ctrl, ReadOnlySpan<byte> data, int timeoutMs, CancellationToken token)
    {
        try
        {
            WriteFrame(port, Func, ctrl, data);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
        return WaitForReply(port, ctrl, timeoutMs, token);
    }

    /// <summary>littlefs 超级块里 "littlefs" 魔数的字节；实际镜像中它不一定落在
    /// 0x1000 起始（实测 9m_basic_ui_data_1210.bin 在 0x1008），故在前两个块内搜索。</summary>
    private static readonly byte[] LittleFsMagic = Encoding.ASCII.GetBytes("littlefs");

    internal static bool LooksLikeLittleFs(ReadOnlySpan<byte> header, int imageLength)
    {
        if (imageLength is not (BasicUiSize or PremiumUiSize)) return false;
        const int blockSize = 4096;
        for (int offset = 8; offset + 24 <= header.Length && offset < 8192; offset += blockSize)
        {
            if (!header.Slice(offset, LittleFsMagic.Length).SequenceEqual(LittleFsMagic)) continue;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offset + 12, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offset + 16, 4));
            uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offset + 20, 4));
            if ((version >> 16) == 2 && size == blockSize && (ulong)size * blocks == (ulong)imageLength)
                return true;
        }
        return false;
    }

    /// <summary>识别三类镜像：APP por.bin（尾部 8B = 长度 + CRC32）、UI 资源包、
    /// Boot/整片烧录包（0x2000 起载荷）。其余裸 bin 拒绝。</summary>
    public static ImageInfo DetectImage(string path)
    {
        byte[] body = File.ReadAllBytes(path);
        string name = Path.GetFileName(path);
        string digestPath = path + ".sha256";
        if (File.Exists(digestPath))
        {
            string expected = File.ReadAllText(digestPath).Trim();
            string actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("镜像 SHA-256 与同名校验文件不匹配，停止升级。");
        }

        // UI 资源镜像：分区大小 + 前两个块内出现 littlefs 超级块魔数。
        // 先于 APP 判断，因为 APP 镜像最大 948KB，9MB 大小本身已排除 APP。
        if (LooksLikeLittleFs(body, body.Length))
        {
            return new ImageInfo("RES", $"{name}：{body.Length / (1024 * 1024)} MiB UI 资源镜像（LittleFS）",
                                 (uint)body.Length, 0u, body, IsResource: true);
        }

        if (body.Length > 8)
        {
            uint fwLen = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(body.Length - 8, 4));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(body.Length - 4, 4));
            if (fwLen > 0 && fwLen == body.Length - 8)
            {
                if (fwLen > 0xEB000 || Crc32CalByByte(0, body.AsSpan(0, (int)fwLen)) != crc)
                    throw new InvalidOperationException("APP 超出 USB 长度上限或校验尾 CRC 不符。");
                return new ImageInfo("APP", $"{name}：APP 镜像 + 8B 校验尾", fwLen, crc, body,
                                     AppVersion: ExtractAppVersion(body));
            }
        }
        if (body.Length >= 0x30)
        {
            uint imageLen = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8, 4));
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0x1C, 4));
            if (magic == MergedMagic && body.Length == 0x2000 + imageLen)
            {
                // bootloader_burn.bin：头部 48B + 填充，载荷从 0x2000 起，image_crc 在 0x18。
                // por_burn_merged.bin 头部相同但 imageLen ~948KB（Boot+APP），远超 Boot B 32KB。
                // 因此用长度区分即可；不能读 0x2C 当 magic（那里是 tail=0x00008020）。
                if (imageLen > 0 && imageLen <= BootBMax)
                {
                    byte[] payload = body.AsSpan(0x2000, (int)imageLen).ToArray();
                    // 头部是 zlib.crc32（产线包格式），仅用于校验文件完整性；
                    // 固件 boot_commit() 用 Crc32CalByByte 256B 分块回读校验，必须换算。
                    uint headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0x18, 4));
                    if (Crc32Zlib(body.AsSpan(0, 36)) != BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(36, 4)))
                        throw new InvalidOperationException("Boot 文件头 info_crc 不符。");
                    uint fileCrc = Crc32Zlib(payload);
                    if (fileCrc != headerCrc)
                        throw new InvalidOperationException($"Boot 镜像头部 CRC 不匹配（{fileCrc:X8} vs {headerCrc:X8}），文件可能损坏。");
                    uint bootCrc = Crc32CalByByteChunked(payload);
                    return new ImageInfo("BOOT", $"{name}：Bootloader 镜像（带头）", imageLen, bootCrc,
                        payload, IsBoot: true, BootVersion: ExtractBootVersion(payload));
                }
                throw new InvalidOperationException("这是整片烧录包 por_burn_merged.bin，不能用 USB 升级，请走产线整片流程。");
            }
        }
        if (body.Length >= 4)
        {
            uint sp = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0, 4));
            if (sp >= 0x20000000 && sp <= 0x200FFFFF)
                throw new InvalidOperationException("这是无 CRC 尾的裸 bin，请改用 keil/output/por.bin（APP）或 bootloader_burn.bin（Boot）。");
        }
        throw new InvalidOperationException("无法识别固件格式，请选择 por.bin / bootloader_burn.bin / UI 资源包。");
    }

    /// <summary>在 APP 镜像里按 V&lt;主&gt;.&lt;次&gt;.&lt;修订&gt;.TOR.&lt;P|B&gt;&lt;数字&gt; 严格匹配 SOFT_VERSION，
    /// 用于重启后核对设备实际运行的版本。严格解析可避免把相邻 rodata 一并吞进候选串；
    /// 基础款末段为 B（如 V1.0.0.TOR.B265101），必须与设备 07/13 上报串完全一致。</summary>
    private static string? ExtractAppVersion(byte[] body)
    {
        string text = Encoding.ASCII.GetString(body);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != 'V') continue;
            int j = i + 1;
            if (!ConsumeDigits(text, ref j)) continue;
            if (j >= text.Length || text[j] != '.') continue;
            j++;
            if (!ConsumeDigits(text, ref j)) continue;
            if (j >= text.Length || text[j] != '.') continue;
            j++;
            if (!ConsumeDigits(text, ref j)) continue;
            if (j + 5 > text.Length || string.CompareOrdinal(text, j, ".TOR.", 0, 5) != 0) continue;
            j += 5;
            if (j >= text.Length || (text[j] != 'P' && text[j] != 'B')) continue;
            j++;
            if (!ConsumeDigits(text, ref j)) continue;
            if (j < text.Length && text[j] == '-')
            {
                int k = j + 1;
                while (k < text.Length && IsAsciiTagChar(text[k])) k++;
                if (k > j + 1) j = k;
            }
            return text[i..j];
        }
        return null;
    }

    private static bool IsAsciiTagChar(char c)
    {
        return (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
    }

    private static bool ConsumeDigits(string s, ref int i)
    {
        int start = i;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
        return i > start;
    }

    /// <summary>扫描 Boot 镜像内的 boot_version_tag_t：'BOOT' + version(4B) + ~version(4B) + 0x52534556（小端 VESR）。</summary>
    private static uint? ExtractBootVersion(byte[] payload)
    {
        for (int i = 0; i + 16 <= payload.Length; i++)
        {
            if (payload[i] != (byte)'B' || payload[i + 1] != (byte)'O' ||
                payload[i + 2] != (byte)'O' || payload[i + 3] != (byte)'T') continue;
            if (payload[i + 12] != (byte)'V' || payload[i + 13] != (byte)'E' ||
                payload[i + 14] != (byte)'S' || payload[i + 15] != (byte)'R') continue;
            uint ver = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(i + 4, 4));
            uint inv = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(i + 8, 4));
            if ((ver ^ inv) == 0xFFFFFFFFu) return ver;
        }
        return null;
    }

    /// <summary>解析 07/13 应答里的 APP 版本串：payload[10]=长度，版本从 payload[11] 起。</summary>
    private static string? ParseAppVersion(byte[] payload)
    {
        if (payload.Length < 12) return null;
        int len = payload[10];
        if (len <= 0 || 11 + len > payload.Length) return null;
        return Encoding.ASCII.GetString(payload, 11, len);
    }

    /// <summary>END 回包丢失时，等设备重启回来，用 07/13（APP）或 07/4B（Boot）核对本次镜像，
    /// 避免把"已成功但 ACK 丢失"误判为失败。全程用 None token，取消也要先确认结果。</summary>
    private static bool ConfirmAfterEnd(string portName, string[] before, ImageInfo image,
                                        IProgress<ProgressInfo> progress, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        DateTime started = DateTime.UtcNow;
        int attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            attempt++;

            HashSet<string> candidates = new(StringComparer.OrdinalIgnoreCase) { portName };
            HashSet<string> present = new(StringComparer.OrdinalIgnoreCase);
            foreach (string p in Cdc.UsbPorts())
            {
                present.Add(p);
                if (!before.Contains(p, StringComparer.OrdinalIgnoreCase)) candidates.Add(p);
            }

            /* 重启期间 COM 端口会整体消失，明确区分"没端口（在重启）"与"有端口但在响应中"，
             * 避免长时间只显示"第 N 次探测"像卡住。 */
            List<string> visible = new();
            foreach (string c in candidates)
                if (present.Contains(c)) visible.Add(c);

            int waitedSec = (int)(DateTime.UtcNow - started).TotalSeconds;
            string state = visible.Count > 0
                ? $"正在探测 [{string.Join(", ", visible)}]"
                : "未检测到 COM 端口，设备正在重启";
            Report(progress, 98,
                $"等待设备重启并核对版本… {state}，已等待 {waitedSec} s / 最多 {timeoutMs / 1000} s",
                log: attempt == 1 || attempt % 5 == 0);

            foreach (string dev in candidates)
            {
                SerialPort? ser = null;
                try
                {
                    ser = Open(dev);
                    byte[]? info = Transact(ser, CmdProtocolInfo, ReadOnlySpan<byte>.Empty, 1200, CancellationToken.None);
                    if (info is null || info.Length < 6 || info[0] != 0 || TryBurnStatus(ser) is not null)
                    {
                        CloseQuietly(ser);
                        continue;
                    }

                    if (image.IsBoot)
                    {
                        byte[]? v = Transact(ser, CmdBootVersion, ReadOnlySpan<byte>.Empty, 1200, CancellationToken.None);
                        if (v is null || v.Length < 6 || v[0] != 0 || v[1] != 1)
                        {
                            CloseQuietly(ser);
                            continue;
                        }
                        uint got = BinaryPrimitives.ReadUInt32LittleEndian(v.AsSpan(2, 4));
                        CloseQuietly(ser);
                        if (image.BootVersion is not uint expect || got != expect) continue;
                        Report(progress, 100, $"Boot 版本=0x{got:X8}，与目标版本一致");
                        return true;
                    }

                    string? running = ParseAppVersion(info);
                    CloseQuietly(ser);
                    if (string.IsNullOrEmpty(image.AppVersion) || string.IsNullOrEmpty(running) ||
                        !string.Equals(running, image.AppVersion, StringComparison.Ordinal))
                    {
                        continue;   // 还跑在旧 APP，继续等
                    }
                    Report(progress, 100, $"APP 版本={running}，与目标版本一致");
                    return true;
                }
                catch (Exception)
                {
                    CloseQuietly(ser);
                }
            }

            Thread.Sleep(500);
        }
        return false;
    }

    private static SerialPort Open(string port)
    {
        var ser = Cdc.Create(port, 60, 5000);
        try
        {
            ser.Open();
            ser.DiscardInBuffer();
            ser.DiscardOutBuffer();
        }
        catch { ser.Dispose(); throw; }
        return ser;
    }

    private static void CloseQuietly(SerialPort? port)
    {
        try
        {
            if (port?.IsOpen == true) port.Close();
            port?.Dispose();
        }
        catch (Exception)
        {
            // 设备复位/重枚举时 pyserial 与 .NET SerialPort 都会抛 ClearCommError 类异常，忽略。
        }
    }

    /// <summary>查 07/13 能力位，返回设备当前模式（0=正常应用，1=ECG 500 Hz 台架）。</summary>
    private static byte CheckCapability(SerialPort port, ushort required = CapBurn)
    {
        byte[]? payload = Transact(port, CmdProtocolInfo, ReadOnlySpan<byte>.Empty, 2000, CancellationToken.None);
        if (payload is null || payload.Length < 6 || payload[0] != 0)
            throw new InvalidOperationException(
                "07/13 无响应：设备可能停在烧录模式（点“退出烧录模式”等它重启），或串口被其它程序/主窗口占用。");
        byte minor = payload[2];
        ushort caps = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
        if (payload[1] != 2 || minor < 3 || (caps & required) != required)
            throw new InvalidOperationException($"固件更新能力不匹配（协议 v{payload[1]}.{minor}，caps=0x{caps:X4}，需要 0x{required:X4}）。");
        return payload[3];
    }

    /// <summary>
    /// 资源升级前置检查：固件必须实现 0x4C~0x4F 并在 07/13 上报 caps bit9。
    /// 高端款固件目前只有 BLE 侧资源升级（无 usb_res 模块），会在此处被拦下并给出明确提示，
    /// 避免白等 15 s 才报“0x4C 会话启动失败”。
    /// </summary>
    internal static void CheckResourceTarget(Identity target, DeviceProfile? profile, uint imageSize)
    {
        if (target.Minor < 3 || (target.Caps & CapResBurn) == 0 || target.Mode != 0)
            throw new InvalidOperationException("当前固件或模式未开放 USB UI 升级，请切回正常应用。");

        uint expected = (uint)(target.Premium ? PremiumUiSize : BasicUiSize);
        // The legacy basic implementation had a fixed 9 MiB partition and no 07/19 command.
        if (profile == null && target.Premium)
            throw new InvalidOperationException("高端款固件未报告 UI 分区容量，请确认送检 APP 版本。");
        if (profile != null && profile.UiCapacity != expected)
            throw new InvalidOperationException($"设备报告的 UI 分区 {profile.UiCapacity} B 与机型布局不一致。");
        if (imageSize != expected)
        {
            if (imageSize == (uint)(target.Premium ? BasicUiSize : PremiumUiSize))
            {
                string targetName = target.Premium ? "高端款" : "基础款";
                string otherName = target.Premium ? "基础款" : "高端款";
                string otherUi = target.Premium ? "9 MiB" : "4 MiB";
                throw new InvalidOperationException(
                    $"所选 UI 镜像 {imageSize / (1024 * 1024)} MiB，当前设备为{targetName}（需要 {expected / (1024 * 1024)} MiB）。" +
                    $"若要切换到{otherName}，请先升级{otherName} APP，设备重启后再烧录 {otherUi} UI 资源包。");
            }
            throw new InvalidOperationException(
                $"所选 UI 镜像 {imageSize / (1024 * 1024)} MiB，当前设备需要 {expected / (1024 * 1024)} MiB。");
        }
    }

    private static void CheckResourceCapability(SerialPort port, uint imageSize, CancellationToken token,
        IProgress<ProgressInfo> progress)
    {
        var target = Identity.Parse(Transact(port, CmdProtocolInfo, [], 1500, token));
        if ((target.Caps & CapResBurn) == 0 || target.Mode != 0)
            throw new InvalidOperationException("当前固件或模式未开放 USB UI 升级，请切回正常应用。");
        var profile = Cdc.ReadProfile(port, token);
        CheckResourceTarget(target, profile, imageSize);
        Report(progress, 0, $"设备 {target.Version} · UI 分区 {imageSize / (1024 * 1024)} MiB 已核对", log: true);
    }

    /// <summary>读 0x4E 会话状态：state(1=擦除中 2=就绪 3=写入中 4=已完成 5=失败) + 已收字节数。
    /// 没有活动会话时固件回 ERROR，这里统一返回 null。</summary>
    private static (byte State, uint Received)? QueryResSession(SerialPort port, int timeoutMs = 1500)
    {
        byte[]? st = Transact(port, CmdResStatus, ReadOnlySpan<byte>.Empty, timeoutMs, CancellationToken.None);
        if (st is null || st.Length < 9 || st[0] != 0) return null;
        return (st[4], BinaryPrimitives.ReadUInt32LittleEndian(st.AsSpan(5, 4)));
    }

    /// <summary>
    /// 残留会话清理：固件把 0x4F 定义成“取消”（非 DONE 状态收到 END 置 FAILED，
    /// 而 BEGIN 允许从 FAILED 重入），因此这里先探测再取消，正常情况不必断电。
    /// 老固件没有取消语义，取消后状态不变，此时给出“点复位设备”的可执行结论。
    /// </summary>
    private static void EnsureNoActiveResourceSession(SerialPort port, IProgress<ProgressInfo> progress)
    {
        var st = QueryResSession(port);
        if (st is null || st.Value.State is 0 or 5) return;      // IDLE / FAILED：可直接 BEGIN

        if (st.Value.State is not (1 or 2 or 3))
            throw new InvalidOperationException("上次资源已收满或状态未知。0x4F 可能提交旧镜像，请先核对并复位。");
        Report(progress, 1,
            $"检测到残留资源会话（state={st.Value.State}，已写入 {st.Value.Received} B），发 0x4F 取消…",
            log: true);
        Transact(port, CmdResEnd, ReadOnlySpan<byte>.Empty, 3000, CancellationToken.None);  // 取消回 ERROR，属预期
        Thread.Sleep(200);

        var st2 = QueryResSession(port);
        if (st2 is not null && st2.Value.State is 1 or 2 or 3 or 4)
            throw new InvalidOperationException(
                $"设备仍停在资源会话 state={st2.Value.State}，说明该固件不支持 0x4F 取消。" +
                "请点「复位设备」，或断电重启后再点开始升级。");
        Report(progress, 1, "残留会话已取消，继续开始新的资源会话", log: true);
    }

    /// <summary>
    /// 发 05/73 停采（data = 05 01）。ECG 台架模式下采集中发 07/40 会被 ecg_busy 门禁拒绝，
    /// 升级前主动停一次，免得用户还要先去主窗口点“停止采集”。基础款不会进入本函数。
    /// </summary>
    private static void StopEcgCaptureQuietly(SerialPort port, int timeoutMs)
    {
        try
        {
            WriteFrame(port, 0x05, 0x73, new byte[] { 5, 1 });
        }
        catch (Exception)
        {
            return;
        }

        // 05/73 的 ACK 走 func=0x05，不能复用 WaitForReply（只认 Func=0x07），这里按 ctrl 匹配。
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            int wait = Math.Min(200, Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds));
            var frame = ReadFrame(port, wait, CancellationToken.None);
            if (frame is null) continue;
            if (frame.Value.Ctrl == 0x73) return;
        }
    }

    private static bool ProbeReady(SerialPort port, uint fwLen, uint crc)
    {
        byte[]? payload = Transact(port, CmdBurnStatus, ReadOnlySpan<byte>.Empty, 800, CancellationToken.None);
        if (payload is null || payload.Length != 13) return false;
        uint devLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(5, 4));
        uint devCrc = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(9, 4));
        return devLen == fwLen && devCrc == crc;
    }

    /// <summary>
    /// 探测设备是否停在烧录模式：烧录模式必答 07/45（13 B 会话信息）。
    /// 正常 APP 一般回错误长度或不回，统一返回 null，由调用方继续走 07/13 流程。
    /// </summary>
    private static byte[]? TryBurnStatus(SerialPort port)
    {
        try
        {
            byte[]? payload = Transact(port, CmdBurnStatus, ReadOnlySpan<byte>.Empty, 500, CancellationToken.None);
            return payload is { Length: 13 } ? payload : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>发 0x46 退出烧录模式后，等设备重启回 APP 并重新应答 07/13。</summary>
    private static SerialPort WaitForAppReady(string oldPort, string[] before, int timeoutMs,
        CancellationToken token, IProgress<ProgressInfo> progress)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        int attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            HashSet<string> candidates = new() { oldPort };
            foreach (string p in Cdc.UsbPorts())
            {
                if (!before.Contains(p, StringComparer.OrdinalIgnoreCase)) candidates.Add(p);
            }

            attempt++;
            Report(progress, 1,
                $"等待设备重启并重新应答 07/13… 第 {attempt} 次探测",
                log: attempt == 1 || attempt % 10 == 0);

            foreach (string dev in candidates)
            {
                SerialPort? ser = null;
                try
                {
                    ser = Open(dev);
                    byte[]? info = Transact(ser, CmdProtocolInfo, ReadOnlySpan<byte>.Empty, 1200, CancellationToken.None);
                    if (info is { Length: >= 6 } && info[0] == 0) return ser;
                }
                catch (Exception) { /* 端口尚未就绪或不是目标设备 */ }
                CloseQuietly(ser);
            }

            for (int waited = 0; waited < 300 && DateTime.UtcNow < deadline; waited += 50)
            {
                token.ThrowIfCancellationRequested();
                Thread.Sleep(50);
            }
        }
        throw new TimeoutException(
            "设备未在预期时间内退出烧录模式。请点“退出烧录模式”后再试，或重新插拔 USB。");
    }

    private static SerialPort WaitAndOpen(string oldPort, string[] before, uint fwLen, uint crc,
        int timeoutMs, CancellationToken token, IProgress<ProgressInfo> progress)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        int attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            HashSet<string> candidates = new() { oldPort };
            foreach (string p in Cdc.UsbPorts())
            {
                if (!before.Contains(p, StringComparer.OrdinalIgnoreCase)) candidates.Add(p);
            }

            // 每轮都刷新状态栏，避免重枚举这段最长 20 s 看起来像卡死。
            attempt++;
            Report(progress, 2,
                $"等待设备重枚举… 第 {attempt} 次探测 [{string.Join(", ", candidates)}]（07/45 STATUS）",
                log: attempt == 1 || attempt % 10 == 0);

            foreach (string dev in candidates)
            {
                SerialPort? ser = null;
                try
                {
                    ser = Open(dev);
                    if (ProbeReady(ser, fwLen, crc))
                    {
                        Report(progress, 3, $"已在 {dev} 确认烧录会话");
                        return ser;
                    }
                }
                catch (Exception) { /* 端口尚未就绪或不是目标设备，继续尝试 */ }
                CloseQuietly(ser);
            }

            // 分段 sleep，保证"取消"能及时响应。
            for (int waited = 0; waited < 300 && DateTime.UtcNow < deadline; waited += 50)
            {
                token.ThrowIfCancellationRequested();
                Thread.Sleep(50);
            }
        }
        throw new TimeoutException("设备未在预期时间内重枚举或 07/45 会话不匹配。请检查串口日志 [BURN] enter refused / [BURN] enter。");
    }

    /// <summary>UI 资源整包烧录：0x4C BEGIN → 轮询 0x4E 至 READY → 0x4D DATA(512B ACK)
    /// → 0x4F END。资源不经 07/40、不重枚举、不写 OSPI、不置 OTA 标志，正常应用模式即可用。</summary>
    private static void BurnResource(ImageInfo image, string portName, CancellationToken token,
                                     IProgress<ProgressInfo> progress)
    {
        SerialPort? port = null;
        string[] before = SerialPort.GetPortNames();
        try
        {
            port = Open(portName);

            /* 残留烧录模式：上次 APP/Boot 会话没收尾时，0x4C 会被固件的烧录分支吞掉并回 ERROR，
             * 表现就是"资源会话启动失败"。先探测 07/45，命中就发 0x46 等设备回到应用。 */
            if (TryBurnStatus(port) is not null)
            {
                Report(progress, 1, "设备停在烧录模式，先发 0x46 退出并等待回到应用…", log: true);
                try
                {
                    WriteFrame(port, Func, CmdBurnExit, ReadOnlySpan<byte>.Empty);
                }
                catch (Exception)
                {
                    // 设备复位时写失败属正常，交给下面的重新枚举等待
                }
                CloseQuietly(port);
                port = null;
                port = WaitForAppReady(portName, before, 20000, token, progress);
            }

            CheckResourceCapability(port!, image.FirmwareLength, token, progress);
            EnsureNoActiveResourceSession(port!, progress);

            Report(progress, 0, $"UI 资源 {image.FirmwareLength} B，开始擦除对应资源分区…");
            byte[] beginData = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(beginData, image.FirmwareLength);
            byte[]? beginAck = Transact(port!, CmdResBegin, beginData, 15000, token);
            if (beginAck is null || beginAck.Length == 0 || beginAck[0] != 0)
                throw new InvalidOperationException(
                    "0x4C 资源会话启动失败（设备拒绝）。常见原因：正在测压/BLE 升级、" +
                    "已有未完成的资源会话、UI 文件系统卸载失败。请点「复位设备」后重试；" +
                    "仍失败请查设备串口日志 [otaRes] 开头的那一行。");

            // 轮询擦除状态：响应是 app_ota_rsp_hdr_t，state 在偏移 4（READY=2, FAILED=5）。
            DateTime eraseDeadline = DateTime.UtcNow.AddSeconds(900);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                byte[]? st = Transact(port, CmdResStatus, ReadOnlySpan<byte>.Empty, 3000, token);
                if (st is null || st.Length < 9 || st[0] != 0)
                    throw new TimeoutException("0x4E 资源状态查询失败。");
                byte state = st[4];
                if (state == 2) { Report(progress, 3, "擦除完成，开始传输"); break; }
                if (state == 5) throw new InvalidOperationException("资源区擦除失败，请点「复位设备」后重试。");
                if (DateTime.UtcNow > eraseDeadline)
                    throw new TimeoutException("资源擦除超时（>900s），请检查 Flash 或点「复位设备」后重试。");
                Thread.Sleep(500);
            }

            byte[] body = image.Body;
            int sent = 0, prevWindow = 0, lastPct = 3;
            int resumeCount = 0;                 // 断点续传次数（连续失败上限内自动重试）
            DateTime t0 = DateTime.UtcNow;
            while (sent < body.Length)
            {
                token.ThrowIfCancellationRequested();
                int chunkLen = Math.Min(DataMax, body.Length - sent);
                byte[] data = new byte[4 + chunkLen];
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)sent);
                Array.Copy(body, sent, data, 4, chunkLen);
                WriteFrame(port, Func, CmdResData, data);
                sent += chunkLen;

                if (sent / AckStep != prevWindow / AckStep || sent == body.Length)
                {
                    byte[]? ack = WaitForReply(port, CmdResData, 5000, token);
                    if (ack is null || ack.Length == 0 || ack[0] != 0)
                    {
                        /* ACK 丢失/被拒有两种可能：USB 侧丢了一帧（设备 offset 落在后面，
                         * 后续每包都被回 ERROR），或设备写失败。两者都可以用 0x4E 拿到
                         * 设备真实进度，回到该偏移重发 —— 传输中途失败不必从头再来。 */
                        var dev = QueryResSession(port, 3000);
                        if (dev is null || dev.Value.State is not (1 or 2 or 3 or 4))
                            throw new InvalidOperationException(
                                $"资源会话已中断（state={dev?.State.ToString() ?? "无应答"}，offset={sent}）。" +
                                "请点「复位设备」后重试。");
                        if (dev.Value.Received > (uint)sent)
                            throw new InvalidOperationException(
                                $"设备已收 {dev.Value.Received} B 超过上位机发送量 {sent} B，数据不一致，" +
                                "请点「复位设备」后重新烧录。");
                        if (++resumeCount > 8)
                            throw new TimeoutException(
                                $"资源数据传输连续失败（offset={sent}），已自动续传 {resumeCount - 1} 次仍不通过。" +
                                "请检查 USB 线缆/串口，或点「复位设备」后重试。");

                        sent = (int)dev.Value.Received;
                        prevWindow = sent;
                        try { port.DiscardInBuffer(); } catch (Exception) { }   // 丢掉排队中的 ERROR/旧 ACK
                        Report(progress, 2,
                            $"ACK 失败，设备已收 {sent} B，从该偏移续传（第 {resumeCount} 次）", log: true);
                        continue;
                    }
                    prevWindow = sent;
                }
                int pct = 3 + (sent * 94 / body.Length);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    Report(progress, pct, $"已传 {sent} / {body.Length} B，用时 {(DateTime.UtcNow - t0).TotalSeconds:F1}s",
                           log: pct % 10 == 0 || pct >= 96);
                }
            }

            byte[]? endAck = Transact(port, CmdResEnd, ReadOnlySpan<byte>.Empty, 10000, token);
            if (endAck is null || endAck.Length == 0 || endAck[0] != 0)
                throw new InvalidOperationException("0x4F 资源提交失败（数据不完整或镜像无效）。");
            Report(progress, 100, "UI 资源提交成功，设备约 1s 后复位；重启后请确认界面与资源版本");
        }
        finally
        {
            CloseQuietly(port);
        }
    }

    /// <summary>从版本串提取镜像/设备型号族：B=基础款，P=高端款；格式不符返回 null。</summary>
    public static char? AppFamily(string? version)
    {
        if (string.IsNullOrEmpty(version)) return null;
        int idx = version.IndexOf(".TOR.", StringComparison.Ordinal);
        if (idx < 0 || idx + 5 >= version.Length) return null;
        char family = version[idx + 5];
        return family is 'B' or 'P' ? family : null;
    }

    /// <summary>
    /// APP 镜像型号检查。允许基础款与高端款互切（同一硬件可刷另一产品线 APP）：
    /// 切换后 UI 分区（9 MiB ↔ 4 MiB）与 KVDB 起始地址不同，首次启动会进恢复模式，
    /// 需要紧接着烧录目标型号的 UI 资源包。这里只提示，不再拦截 APP 烧录。
    /// </summary>
    private static void CheckAppFamily(SerialPort port, ImageInfo image, CancellationToken token,
                                       IProgress<ProgressInfo> progress)
    {
        if (image.IsBoot) return;
        var target = Identity.Parse(Transact(port, CmdProtocolInfo, [], 1500, token));
        char? imageFamily = AppFamily(image.AppVersion);
        if (imageFamily is null)
            throw new InvalidOperationException("无法从 APP 镜像识别版本型号（需 Vx.y.z.TOR.B/P...）。");
        char targetFamily = target.Premium ? 'P' : 'B';
        if (imageFamily != targetFamily)
        {
            string from = target.Premium ? "高端款" : "基础款";
            string to = imageFamily == 'P' ? "高端款" : "基础款";
            string uiSize = imageFamily == 'P' ? "4 MiB" : "9 MiB";
            Report(progress, 1,
                $"型号切换：{from} → {to}（APP 升级后首次启动会因 UI 分区不匹配进入恢复模式，请随后烧录 {uiSize} UI 资源包）",
                log: true);
        }
    }

    public static void Burn(string path, string portName, CancellationToken token, IProgress<ProgressInfo> progress)
    {
        ImageInfo image = DetectImage(path);
        Report(progress, 0, $"固件 {image.Kind}: len={image.FirmwareLength} crc={image.Crc32:X8}");

        // 资源镜像走独立流程（0x4C~0x4F），不经 07/40 进入烧录模式。
        if (image.IsResource)
        {
            BurnResource(image, portName, token, progress);
            return;
        }

        string[] before = SerialPort.GetPortNames();
        byte[] enterData = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(enterData.AsSpan(0, 4), BurnMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(enterData.AsSpan(4, 4), image.FirmwareLength);
        BinaryPrimitives.WriteUInt32LittleEndian(enterData.AsSpan(8, 4), image.Crc32);

        SerialPort? port = null;
        bool entered = false;      // 07/40 已发出：设备可能已进入烧录模式（ACK 可能丢失）
        bool committed = false;    // 0x43/0x49 已确认提交，设备会自行复位
        try
        {
            port = Open(portName);
            Report(progress, 1, $"打开 {portName} @ 921600，检查设备状态");
            /* 上一次中断（取消/工具异常/ACK 丢失）可能把设备留在烧录模式：
             * 烧录模式下 07/45 必答而 07/13 可能不答，直接查能力位会误报"07/13 无响应"。
             * 这里先探测，分两种情况：
             *  a) 同一固件且还没开始传 → 复用现有会话，跳过 07/40 与重枚举；
             *  b) 会话不匹配或已传过数据 → 先发 0x46 退出，等设备回 APP 再走正常流程。 */
            byte[]? burnState = TryBurnStatus(port);
            entered = burnState is not null;
            ushort requiredCaps = image.IsBoot ? (ushort)(CapBurn | CapBootBurn) : CapBurn;
            bool resumeSession = false;
            if (burnState is not null)
            {
                uint devLen = BinaryPrimitives.ReadUInt32LittleEndian(burnState.AsSpan(5, 4));
                uint devCrc = BinaryPrimitives.ReadUInt32LittleEndian(burnState.AsSpan(9, 4));
                uint devRecv = BinaryPrimitives.ReadUInt32LittleEndian(burnState.AsSpan(1, 4));
                if (burnState[0] == 0 && devRecv == 0 &&
                    devLen == image.FirmwareLength && devCrc == image.Crc32)
                {
                    resumeSession = true;
                    entered = true;
                    Report(progress, 3, "设备已在该固件的烧录会话中，跳过 07/40 直接传数据", log: true);
                }
                else
                {
                    Report(progress, 1, "设备停在烧录模式（会话不匹配或已传过数据），先发 0x46 退出…", log: true);
                    try
                    {
                        WriteFrame(port, Func, CmdBurnExit, ReadOnlySpan<byte>.Empty);
                    }
                    catch (Exception) { }
                    CloseQuietly(port);
                    port = null;
                    port = WaitForAppReady(portName, before, 20000, token, progress);
                    entered = false;
                }
            }

            if (!resumeSession)
            {
                byte devMode = CheckCapability(port!, requiredCaps);
                CheckAppFamily(port!, image, token, progress);

                /* 高端款在 ECG 500 Hz 采集中时 07/40 会被 ecg_busy 门禁拒绝（[BURN] enter refused）。
                 * 这里主动发一次 05/73 停采，用户不用先回主窗口点“停止采集”。
                 * 基础款 07/13 固定上报 mode=0，本分支不会执行，故同一份代码两仓通用。 */
                if (devMode == 1)
                {
                    Report(progress, 1, "设备在 ECG 采集模式，先自动停采（05/73）再升级", log: true);
                    StopEcgCaptureQuietly(port!, 1500);
                    Thread.Sleep(300);
                }

                Report(progress, 1, $"设备模式={devMode}，检查烧录门禁", log: true);

                // 07/40 ACK 可能在 D+ 拉低时丢失，不把"无 ACK"当失败，改由 07/45 会话确认。
                entered = true;
                byte[]? enterAck = Transact(port!, CmdBurnEnter, enterData, 3000, token);
                if (enterAck is not null && enterAck.Length > 0 && enterAck[0] != 0)
                    throw new InvalidOperationException(
                        $"07/40 被拒绝(0x{enterAck[0]:X2})：设备仍在测压 / ECG 采集 / BLE OTA / 关机流程。" +
                        "台架模式请确认已停采；一直失败先点“退出烧录模式”（0x46）等设备重启再试。");
                Report(progress, 2, "已发 07/40，等待设备重枚举…");
                CloseQuietly(port);
                port = null;

                port = WaitAndOpen(portName, before, image.FirmwareLength, image.Crc32, 20000, token, progress);
            }

            CheckCapability(port!, requiredCaps);
            CheckAppFamily(port!, image, token, progress);

            // APP 的 0x41 只要 fw_len(4B)；Boot 的 0x47 要 fw_len(4B)+crc32(4B)。
            byte[] lenData = image.IsBoot ? new byte[8] : new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(lenData, image.FirmwareLength);
            if (image.IsBoot)
                BinaryPrimitives.WriteUInt32LittleEndian(lenData.AsSpan(4, 4), image.Crc32);
            byte beginCtrl = image.IsBoot ? CmdBootBegin : CmdBurnBegin;
            byte dataCtrl = image.IsBoot ? CmdBootData : CmdBurnData;
            byte endCtrl = image.IsBoot ? CmdBootEnd : CmdBurnEnd;
            byte[]? ack = Transact(port, beginCtrl, lenData, 8000, token);
            if (ack is null || ack.Length == 0 || ack[0] != 0)
                throw new InvalidOperationException($"0x{beginCtrl:X2} 擦除失败或无响应。");
            Report(progress, 4, image.IsBoot ? "Boot B 已擦除，开始传输" : "暂存区已擦除，开始传输");

            byte[] body = image.Body;              // 已含 8B 长度 + CRC 尾
            int sent = 0;
            int prevWindow = 0;
            int lastPct = 4;
            DateTime t0 = DateTime.UtcNow;
            while (sent < body.Length)
            {
                token.ThrowIfCancellationRequested();
                int chunkLen = Math.Min(DataMax, body.Length - sent);
                byte[] data = new byte[4 + chunkLen];
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)sent);
                Array.Copy(body, sent, data, 4, chunkLen);
                try
                {
                    WriteFrame(port, Func, dataCtrl, data);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                {
                    throw new IOException($"offset={sent} 写入失败，设备可能已断开：{ex.Message}", ex);
                }
                sent += chunkLen;

                if (sent / AckStep != prevWindow / AckStep || sent == body.Length)
                {
                    byte[]? dataAck = WaitForReply(port, dataCtrl, 3000, token);
                    if (dataAck is null || dataAck.Length == 0 || dataAck[0] != 0)
                        throw new TimeoutException($"数据 ACK 超时/拒绝 offset={sent}，设备可能仍处于烧录模式，可重试或先发 07/44 中止。");
                    prevWindow = sent;
                }
                // 只在百分比变化时上报，且每 10% 才写一条日志：
                // ~6000 帧全量刷 TextBox 会把 UI 线程堵死，表现为"卡住/最后才跳到完成"。
                int pct = 4 + (sent * 91 / body.Length);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    Report(progress, pct,
                        $"已传 {sent} / {body.Length} B，用时 {(DateTime.UtcNow - t0).TotalSeconds:F1}s",
                        log: pct % 10 == 0 || pct >= 96);
                }
            }

            byte[] endData = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(endData.AsSpan(0, 4), image.FirmwareLength);
            BinaryPrimitives.WriteUInt32LittleEndian(endData.AsSpan(4, 4), image.Crc32);
            Report(progress, 96, $"命令组：BEGIN=0x{beginCtrl:X2} DATA=0x{dataCtrl:X2} END=0x{endCtrl:X2}（IsBoot={image.IsBoot}）");
            Report(progress, 97, "数据已传完，设备正在校验并搬运，约 10 秒，请勿断电/拔线（此阶段取消无效）");

            /* END 一旦发出，设备必然走"校验 → arm OTA → 复位"，取消也无法回退；
             * 而 ACK 常在复位瞬间丢包，所以回包只作为"快速成功"通道，不能作为唯一判据。 */
            byte[]? endAck;
            try
            {
                endAck = Transact(port, endCtrl, endData, 20000, token);
            }
            catch (OperationCanceledException)
            {
                endAck = null;
                Report(progress, 97, "已在提交阶段，取消不能回退升级；继续核对设备重启结果…");
            }

            if (endAck is { Length: > 0 } && endAck[0] != 0)
                throw new InvalidOperationException($"设备拒绝提交 0x{endCtrl:X2}（状态 0x{endAck[0]:X2}）。请检查镜像及设备日志。");
            committed = endAck is [0];
            CloseQuietly(port);
            port = null;

            /* 无论是否收到 END 回包，都等设备重启并核对版本：
             * 既能把 10 s 搬运期可视化，也能识别"ACK 丢了但其实成功了"。 */
            Report(progress, 98, "设备正在校验/搬运，等待重启后核对版本…");
            bool verified = ConfirmAfterEnd(portName, before, image, progress, 40000);
            if (!verified && !committed)
                throw new TimeoutException(
                    $"0x{endCtrl:X2} 未收到回包，且重启后 40 s 内未核实到目标版本。" +
                    "请查看诊断串口 [BURN] / [BOOT] 日志，再用「读取模式／版本」确认设备状态。");
            if (!verified)
            {
                throw new TimeoutException("设备已接受提交，尚未核对目标版本。请读取版本并检查启动日志。");
            }
            committed = true;
        }
        finally
        {
            /* 取消/异常退出时设备可能还停在烧录分支（没有正常业务），
             * 统一补发 0x46 让它复位回 APP；已提交时设备会自行复位，不再打扰。 */
            if (entered && !committed)
                ExitBurnQuietly(port, portName, before);
            CloseQuietly(port);
        }
    }

    /// <summary>尽力把设备从烧录模式踢回正常应用。0x46 会触发设备复位，可重复发送。
    /// 端口可能在重枚举阶段已被关闭，因此先试当前端口，再按“新增端口 + 原端口”各试一次；
    /// 全程吞异常：取消路径不应该因为清理失败而掩盖原始错误。</summary>
    private static void ExitBurnQuietly(SerialPort? openPort, string portName, string[] before)
    {
        if (openPort is { IsOpen: true })
        {
            try
            {
                WriteFrame(openPort, Func, CmdBurnExit, ReadOnlySpan<byte>.Empty);
                Thread.Sleep(100);
            }
            catch (Exception) { }
            return;
        }

        foreach (string name in Cdc.UsbPorts())
        {
            if (!before.Contains(name, StringComparer.OrdinalIgnoreCase) && TrySendBurnExit(name))
                return;
        }
        TrySendBurnExit(portName);
    }

    private static bool TrySendBurnExit(string portName)
    {
        SerialPort? ser = null;
        try
        {
            ser = Open(portName);
            WriteFrame(ser, Func, CmdBurnExit, ReadOnlySpan<byte>.Empty);
            Thread.Sleep(100);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            CloseQuietly(ser);
        }
    }

    /// <summary>
    /// 07/50 软件复位：清掉只能靠 RAM 清除的状态（资源会话 state / 已收字节数）。
    /// 先查 07/13 caps bit10，只有设备上报支持才发 07/50；
    /// 烧录模式走退出命令，其余模式要求明确的复位能力，避免发送重复命令。
    /// </summary>
    public static void ResetDevice(string portName, CancellationToken token, IProgress<ProgressInfo> progress)
    {
        string[] before = SerialPort.GetPortNames();
        using (var port = Open(portName))
        {
            bool inBurn = TryBurnStatus(port) is not null;
            CheckCapability(port, inBurn ? CapBurn : CapReset);
            byte cmd = inBurn ? CmdBurnExit : CmdSystemReset;
            Report(progress, 1, $"发送 07/{cmd:X2} 复位…", log: true);
            byte[]? ack = Transact(port, cmd, ReadOnlySpan<byte>.Empty, 1500, token);
            if (ack is not [0])
                throw new TimeoutException("复位未获明确确认，请重新读取设备状态，避免重复发送。");
        }

        Report(progress, 2, "等待设备重启并重新应答 07/13…", log: true);
        SerialPort? alive = null;
        try
        {
            alive = WaitForAppReady(portName, before, 25000, token, progress);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("设备复位后未重新应答 07/13。请重新插拔 USB 或点主窗口「刷新串口」后再试。");
        }
        finally
        {
            CloseQuietly(alive);
        }
        Report(progress, 100, "设备已复位；资源会话等 RAM 状态已清零", log: true);
    }

    public static void SendSimple(string portName, byte ctrl)
    {
        SerialPort? port = null;
        try
        {
            port = Open(portName);
            WriteFrame(port, Func, ctrl, ReadOnlySpan<byte>.Empty);
        }
        finally
        {
            CloseQuietly(port);
        }
    }
}
