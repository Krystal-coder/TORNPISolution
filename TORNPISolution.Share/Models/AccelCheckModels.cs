using System.Globalization;
using System.Text.RegularExpressions;

namespace TORNPISolution.Share.Models
{
    /// <summary>
    /// 产品 0x60 主动推送的一帧加速度采样；角度算法与嵌入式 s_accel_sample 一致（单位 °，加速度单位 g）。
    /// 原始 X/Y/Z 为 mg（int16 小端），姿态角用 atan2/atan 现算，与产品端上报口径对齐。
    /// </summary>
    public sealed class AccelSample
    {
        /// <summary>产品侧累计序号（uint32，跨姿态标签不重置，丢帧靠它的跳变发现）</summary>
        public uint DeviceSeq { get; init; }

        /// <summary>X 轴加速度（mg）</summary>
        public short X { get; init; }

        /// <summary>Y 轴加速度（mg）</summary>
        public short Y { get; init; }

        /// <summary>Z 轴加速度（mg）</summary>
        public short Z { get; init; }

        /// <summary>上位机收到该帧的时刻（实测帧间隔由它算）</summary>
        public DateTime ReceivedAt { get; init; }

        public double Xg => X / 1000.0;
        public double Yg => Y / 1000.0;
        public double Zg => Z / 1000.0;

        /// <summary>绕 X 轴转角（°）：atan2(Y, Z)</summary>
        public double RollDegrees => Math.Atan2(Yg, Zg) * Rad2Deg;

        /// <summary>绕 Y 轴转角（°）：atan(-X / √(Y²+Z²))</summary>
        public double PitchDegrees => Math.Atan(-Xg / Math.Sqrt(Yg * Yg + Zg * Zg)) * Rad2Deg;

        /// <summary>合矢量模（g）：静态应≈1，明显偏离说明传感器或装配异常</summary>
        public double ResultantG => Math.Sqrt(Xg * Xg + Yg * Yg + Zg * Zg);

        private const double Rad2Deg = 57.29578;
    }

    /// <summary>
    /// 角度小工具：把角度规整到 (-180,180]，以及把逐帧 Roll 解缠（消除 ±180 附近 +179/-179 跳变导致的求和抵消）。
    /// </summary>
    public static class AccelAngleMath
    {
        /// <summary>规整到 (-180, 180]</summary>
        public static double Normalize180(double degrees)
        {
            var d = degrees % 360.0;
            if (d > 180.0) d -= 360.0;
            else if (d <= -180.0) d += 360.0;
            return d;
        }

        /// <summary>
        /// 相对上一帧的解缠值把本帧原始角接上：新值 = 上一解缠值 + 规整后的最小夹角差。
        /// 用于对一整段倒放/近 ±180 的 Roll 连续累加，避免 +179 与 -179 相抵算成 0。
        /// </summary>
        public static double UnwrapNext(double previousUnwrapped, double previousRaw, double raw)
            => previousUnwrapped + Normalize180(raw - previousRaw);
    }

    /// <summary>
    /// 本档（姿态标签）示教出来的名义角：Roll/Pitch 各一个，null 表示该轴没示教。
    /// </summary>
    public sealed record AccelNominal(double? Roll, double? Pitch)
    {
        /// <summary>至少示教了一个轴才算"本档已置零"</summary>
        public bool HasAny => Roll != null || Pitch != null;
    }

    /// <summary>
    /// 加速度姿态角与名义角的比对：Roll / Pitch 两轴各自算偏差、各自判定，名义角优先取示教值。
    /// 名义角有三档来源（从高到低）：
    ///   1) 本姿态置零（示教）——直接记下实测的 Roll/Pitch 均值；
    ///   2) 标签里的显式双轴角——"R60 P0" / "R-60 P0" / "R180" 这种带 R、P 关键字的写法；
    ///   3) 旧标签里的孤立单数字——"60°"、"平放0°"：按实测更接近的那一轴兜底，另一轴按 0°。
    /// 偏差只比倾角大小、不比方向：实测 −41 对设置 45 记 4°（倒放这种对称姿态读数一致，属固有口径）。
    /// </summary>
    public static class AccelAngleJudge
    {
        public const string AxisRoll = "Roll";
        public const string AxisPitch = "Pitch";
        public const string AxisBoth = "Roll & Pitch";

        public static readonly string[] Axes = { AxisRoll, AxisPitch, AxisBoth };

        /// <summary>合矢量合理下限（g）：静态下三轴合成应≈1g，低于它多半是掉线/自由落体/标度偏小</summary>
        public const double MinResultantG = 0.80;

        /// <summary>合矢量合理上限（g）：高于它多半是标度偏大或设备在运动</summary>
        public const double MaxResultantG = 1.20;

        /// <summary>
        /// 从姿态标签里捞"第一个数"（含负号与小数），供界面提示存在性判断：
        /// "平放0°"、"−90 度侧立"、"45"、"R60 P0" 都能读。读不出来返回 null。
        /// </summary>
        public static double? ParseTagAngle(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;

            var match = Regex.Match(Normalize(tag), @"-?\d+(\.\d+)?");
            return match.Success ? double.Parse(match.Value, CultureInfo.InvariantCulture) : null;
        }

        /// <summary>
        /// 从标签解析"显式双轴名义角"：带 R、P 关键字时分别给 Roll / Pitch（缺哪个哪个为 null）。
        /// 不带 R/P 关键字（纯数字旧标签）返回 null，交给 <see cref="Evaluate"/> 走单数字兜底。
        /// 例：R60 P0 → (60, 0)；R-60 → (-60, null)；P90 → (null, 90)。
        /// </summary>
        public static AccelNominal? ParseDualNominal(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;

            var text = Normalize(tag);
            var roll = MatchGroup(RollKey, text);
            var pitch = MatchGroup(PitchKey, text);
            if (roll == null && pitch == null) return null;
            return new AccelNominal(roll, pitch);
        }

        /// <summary>标签是否带可用的名义角（显式双轴角或旧单数字），界面提示用</summary>
        public static bool HasNominal(string? tag)
            => ParseDualNominal(tag) != null || ParseTagAngle(tag) != null;

        /// <summary>
        /// 把一条采样连同比对结果算成完整记录：表格与 CSV 都从这里出，两边口径不会分叉。
        /// 两轴各自算偏差（用于显示），是否判该轴由 axis 决定（Roll / Pitch / Roll&amp;Pitch），
        /// 被判的轴里只要有任一轴偏差超容差就记超限，并标出是哪一轴。
        /// </summary>
        public static AccelCheckRecord Evaluate(int seq, string angleTag, AccelSample sample,
            string axis, double toleranceDegrees, AccelNominal? taught = null)
        {
            var nominal = ResolveNominal(angleTag, sample, taught);

            var judgeRoll = axis != AxisPitch;
            var judgePitch = axis != AxisRoll;

            var rollDev = nominal.Roll.HasValue ? Deviation(sample.RollDegrees, nominal.Roll.Value) : (double?)null;
            var pitchDev = nominal.Pitch.HasValue ? Deviation(sample.PitchDegrees, nominal.Pitch.Value) : (double?)null;

            var rollExceeded = judgeRoll && rollDev.HasValue && rollDev.Value > toleranceDegrees;
            var pitchExceeded = judgePitch && pitchDev.HasValue && pitchDev.Value > toleranceDegrees;
            var judged = (judgeRoll && rollDev.HasValue) || (judgePitch && pitchDev.HasValue);

            // 数据有效性：角度算不出数字、或合矢量明显偏离 1g（掉线/自由落体/标度错/装配异常）都算无效帧，绝不当合格
            var invalid = !double.IsFinite(sample.RollDegrees)
                          || !double.IsFinite(sample.PitchDegrees)
                          || sample.ResultantG < MinResultantG
                          || sample.ResultantG > MaxResultantG;

            return new AccelCheckRecord(seq, angleTag, sample, axis,
                nominal.Roll, nominal.Pitch, rollDev, pitchDev,
                rollExceeded, pitchExceeded, !judged, invalid);
        }

        /// <summary>
        /// 名义角来源（从高到低）：示教 > 标签显式 R/P > 旧单数字按实测更接近的轴兜底（另一轴 0°）。
        /// 都读不出则两轴都为 null，表示这条无法比对。
        /// </summary>
        private static AccelNominal ResolveNominal(string angleTag, AccelSample sample, AccelNominal? taught)
        {
            if (taught?.HasAny == true) return taught;

            var dual = ParseDualNominal(angleTag);
            if (dual != null) return dual;

            var single = ParseTagAngle(angleTag);
            if (single == null) return new AccelNominal(null, null);

            // 标签角不知道在哪个轴上：哪轴实测更接近它就把它分给哪轴，另一轴按 0°（按倾角大小比，与偏差口径一致）
            var rollCloser = Math.Abs(Math.Abs(sample.RollDegrees) - Math.Abs(single.Value))
                             <= Math.Abs(Math.Abs(sample.PitchDegrees) - Math.Abs(single.Value));
            return rollCloser ? new AccelNominal(single.Value, 0) : new AccelNominal(0, single.Value);
        }

        /// <summary>倾角大小之差：翻上翻下算同一个姿态，符号不进偏差，实测值本身照原样显示与落盘</summary>
        private static double Deviation(double measured, double nominal)
            => Math.Abs(Math.Abs(measured) - Math.Abs(nominal));

        /// <summary>Roll 轴关键字：横滚/横滚角/Roll/R 都认（长的写在前，正则按序择一）</summary>
        private static readonly Regex RollKey = new(
            @"(?:横滚角|横滚|roll|r)\s*[:：=]?\s*([-+]?\d+(?:\.\d+)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Pitch 轴关键字：俯仰/俯仰角/Pitch/P 都认</summary>
        private static readonly Regex PitchKey = new(
            @"(?:俯仰角|俯仰|pitch|p)\s*[:：=]?\s*([-+]?\d+(?:\.\d+)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>按关键字正则取后面的角，支持负号小数；找不到返回 null</summary>
        private static double? MatchGroup(Regex pattern, string text)
        {
            var match = pattern.Match(text);
            return match.Success ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }

        /// <summary>把全角负号（−，U+2212）归一成半角，正则才认</summary>
        private static string Normalize(string tag) => tag.Replace('−', '-');
    }

    /// <summary>
    /// 加速度充电检查的一条记录
    /// 本地序号 + 采集时的姿态标签 + 采样 + 两轴各自的名义角与偏差 + 判定结果
    /// 判定轴与容差是采集时的设置；Roll/Pitch 偏差都算出来用于显示，是否参与超限由 CompareAxis 决定。
    /// </summary>
    public sealed record AccelCheckRecord(int Seq, string AngleTag, AccelSample Sample, string CompareAxis,
        double? RollNominal, double? PitchNominal,
        double? RollDeviation, double? PitchDeviation,
        bool RollExceeded, bool PitchExceeded, bool NotJudged, bool Invalid)
    {
        /// <summary>合矢量（g）：静态应≈1；超出合理范围已在 Invalid 里体现</summary>
        public double ResultantG => Sample.ResultantG;

        /// <summary>任一被判轴超容差</summary>
        public bool Exceeded => RollExceeded || PitchExceeded;

        /// <summary>至少比过一轴（false 即"未比对"）</summary>
        public bool Judged => !NotJudged;

        /// <summary>不合格：角度超差 或 数据无效（无效帧绝不能算合格）</summary>
        public bool Failed => Exceeded || Invalid;
    }
}
