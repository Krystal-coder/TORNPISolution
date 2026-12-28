using Microsoft.Win32;
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;


namespace TORNPISolution.Service.Upgrade;

public record Identity(string Version, int Minor, byte Mode, ushort Caps, ushort Hz, bool Premium)
{
    public uint? BootVersion { get; init; }
    public DeviceProfile? Profile { get; init; }
    public bool Ecg => Premium && (Caps & 0x10) != 0;
    public bool Bp => (Caps & 0x800) != 0;
    public bool Upgrade => Minor >= 3 && (Caps & 0x208) != 0;
    public static Identity Parse(byte[]? b)
    {
        if (b == null || b.Length < 12 || b[0] != 0 || b[1] != 2 || b[3] > 1 || b.Length != 11 + b[10])
            throw new InvalidDataException("未收到有效的玄武 CDC 2.x 设备信息");
        string version = Encoding.ASCII.GetString(b, 11, b[10]);
        var match = Regex.Match(version, @"\AV\d+\.\d+\.\d+\.TOR\.([BP])\d{6}(?:-[A-Za-z0-9]+)?\z");
        if (!match.Success) throw new InvalidDataException("固件标识不匹配，已停止识别");
        return new(version, b[2], b[3], BitConverter.ToUInt16(b,4), BitConverter.ToUInt16(b,6), match.Groups[1].Value=="P");
    }
}

public sealed record DeviceProfile(bool BleEnabled, uint UiCapacity)
{
    public static DeviceProfile? Parse(byte[]? data) => data is [0, 1, _, _, _, _, _]
        ? new((data[2] & 1) != 0, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(3)))
        : null;
}

public static class Cdc
{
    private const byte CmdWriteDeviceTime = 0xA1;
    private const byte CmdReadDeviceTime = 0xA2;

    public static SerialPort Create(string name, int read, int write, int baud=921600) =>
        new(name, baud) {ReadTimeout=read, WriteTimeout=write, DtrEnable=false, RtsEnable=false};

    // Match the USB descriptor before probing. Never sweep unrelated serial equipment.
    public static string[] UsbPorts()
    {
        var present = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        if (usb != null)
        foreach (var id in usb.GetSubKeyNames().Where(x=>Regex.IsMatch(x, @"^VID_FFAA&PID_5555(&|$)", RegexOptions.IgnoreCase)))
        {
            using var key = usb.OpenSubKey(id);
            if (key == null) continue;
            foreach (var instance in key.GetSubKeyNames())
            {
                using var parameters = key.OpenSubKey(instance + @"\Device Parameters");
                if (parameters?.GetValue("PortName") is string port && present.Contains(port)) result.Add(port);
            }
        }
        return result.OrderBy(x=>x).ToArray();
    }

    public static Identity Probe(string name, CancellationToken token)
    {
        using var port = Create(name,60,500);
        port.Open();
        Identity identity = ReadIdentity(port, token);
        uint? boot = (identity.Caps & FirmwareBurnProtocol.CapBootBurn) == 0 ? null :
            ParseBootVersion(FirmwareBurnProtocol.Transact(port, FirmwareBurnProtocol.CmdBootVersion, [], 600, token));
        return identity with { BootVersion = boot, Profile = ReadProfile(port, token) };
    }

    /* BLE 已关闭，时间同步改走 USB 07/A1、07/A2。请求/响应都是
     * uint32 UTC 秒 + int8 时区小时 + 3 B 保留，未指定时使用当前 PC 本地时区。 */
    internal static DateTimeOffset ReadDeviceTime(string name, CancellationToken token, int timezoneHours)
    {
        byte[] request = new byte[4];
        request[0] = unchecked((byte)(sbyte)timezoneHours);
        using var port = Create(name, 500, 500);
        port.Open();
        byte[] payload = FirmwareBurnProtocol.Transact(port, CmdReadDeviceTime, request, 1200, token)
            ?? throw new TimeoutException("设备未应答时间查询");
        if (payload.Length < 8) throw new InvalidDataException("设备返回的时间数据长度不足");
        uint utc = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
        int timezone = unchecked((sbyte)payload[4]);
        if (timezone < -12 || timezone > 12) throw new InvalidDataException("设备返回了无效时区");
        return DateTimeOffset.FromUnixTimeSeconds(utc).ToOffset(TimeSpan.FromHours(timezone));
    }

    internal static void WriteDeviceTime(string name, DateTimeOffset when, CancellationToken token)
    {
        byte[] request = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(0, 4), (uint)when.ToUnixTimeSeconds());
        int timezone = Math.Clamp((int)Math.Truncate(when.Offset.TotalHours), -12, 12);
        request[4] = unchecked((byte)(sbyte)timezone);
        using var port = Create(name, 500, 500);
        port.Open();
        byte[] payload = FirmwareBurnProtocol.Transact(port, CmdWriteDeviceTime, request, 1200, token)
            ?? throw new TimeoutException("设备未应答时间写入");
        if (payload.Length < 1 || payload[0] != 0) throw new InvalidOperationException("设备拒绝写入时间");
    }

    internal static uint? ParseBootVersion(byte[]? data) => data is [0, 1, _, _, _, _]
        ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2))
        : null;

    internal static DeviceProfile? ReadProfile(SerialPort port, CancellationToken token) =>
        DeviceProfile.Parse(FirmwareBurnProtocol.Transact(port, 0x19, [], 400, token));

    private static Identity ReadIdentity(SerialPort port, CancellationToken token)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 1250)
        {
            var frame = FirmwareBurnProtocol.ReadFrame(port, 1250 - (int)deadline.ElapsedMilliseconds, token);
            if (frame is { Func:7, Ctrl:0x13 }) return Identity.Parse(frame.Value.Payload);
            if (frame == null) break;
        }
        token.ThrowIfCancellationRequested();
        return Identity.Parse(FirmwareBurnProtocol.Transact(port,0x13,[],1200,token));
    }
}
