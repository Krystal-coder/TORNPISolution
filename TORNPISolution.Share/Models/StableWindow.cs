namespace TORNPISolution.Share.Models;

/// <summary>
/// 一段连续、有效、可导出的采样窗口。Start/Count 是源列表中的下标，
/// StartX/EndX 是全局采样序号，StartSeconds/EndSeconds 是时间轴秒数。
/// </summary>
public sealed record StableWindow(
    int Start,
    int Count,
    double StartX,
    double EndX,
    double StartSeconds,
    double EndSeconds,
    double DurationSeconds,
    int SegmentId,
    int ConnId);

/// <summary>
/// 稳定窗口选择器：只按设备采样索引/时间轴判断连续性，不插值、不拼接。
/// 采样点按 X 升序存放；同连接、同段、索引连续且值有效的点才算同一段。
/// </summary>
public static class StableWindowSelector
{
    public const double DefaultWindowSeconds = 30.0;
    /// <summary>停采前额外保留的尾段保护：不计入显示、统计和稳定窗口，避免停采边界的杂波进入图像。</summary>
    public const double StopGuardSeconds = 0.5;
    private const double XStepTolerance = 0.1;
    private const double XMatchTolerance = 0.26;

    public static bool TryBuildExport(
        IReadOnlyList<EcgSample> adc,
        IReadOnlyList<EcgSample> wave,
        double rate,
        double seconds,
        out StableWindow window,
        out List<EcgSample> adcSlice,
        out List<EcgSample> waveSlice,
        out string error,
        bool trimIncompleteCycles = false)
    {
        window = null!;
        adcSlice = new List<EcgSample>();
        waveSlice = new List<EcgSample>();
        error = "";

        bool hasAdc = adc.Count > 0;
        bool hasWave = wave.Count > 0;
        if (!hasAdc && !hasWave)
        {
            error = "没有可导出的波形数据";
            return false;
        }

        // 处理值通道（波形下图）优先作为主通道；没有处理值时退回 ADC 通道。
        IReadOnlyList<EcgSample> primary = hasWave ? wave : adc;
        if (!TrySelect(primary, rate, seconds, out window, out error))
            return false;

        // 40 Hz 周期波形：只保留起止都在同相周期边界上的完整周期，
        // 丢弃结尾/开头未绘制完整的半个周期，避免“正峰最小”被半峰拉低误判。
        if (trimIncompleteCycles &&
            TryTrimToCompleteCycles(primary, window.Start, window.Count, out int trimStart, out int trimCount) &&
            (trimStart != window.Start || trimCount != window.Count))
        {
            window = CreateWindow(primary, trimStart, trimCount, rate);
        }

        var primarySlice = new List<EcgSample>(window.Count);
        for (int i = 0; i < window.Count; i++)
            primarySlice.Add(primary[window.Start + i]);

        if (hasAdc && hasWave)
        {
            if (!TrySliceSecondary(adc, window, "ADC 通道", out List<EcgSample> adcPart, out error))
                return false;
            adcSlice = adcPart;
            waveSlice = primarySlice;
        }
        else if (hasWave)
        {
            waveSlice = primarySlice;
        }
        else
        {
            adcSlice = primarySlice;
        }
        return true;
    }

    /// <summary>
    /// 按上升过零点（带回差防抖）把周期性波形切到完整周期边界：
    /// 第一段起点取第一个确认的上升周期起点，末点取最后一个确认的上升周期起点，
    /// 最后一个周期起点之后尚未回到边界的半周期不进入结果。
    /// </summary>
    internal static bool TryTrimToCompleteCycles(IReadOnlyList<EcgSample> data, int start, int count,
        out int trimmedStart, out int trimmedCount)
    {
        trimmedStart = start;
        trimmedCount = count;
        if (data == null || count < 4 || start < 0 || start + count > data.Count) return false;

        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        int end = start + count;
        for (int i = start; i < end; i++)
        {
            double y = data[i].Y;
            if (!double.IsFinite(y)) continue;
            if (y < min) min = y;
            if (y > max) max = y;
        }
        double range = max - min;
        if (!(range > 1e-9)) return false;

        double center = (min + max) * 0.5;
        double hyst = range * 0.05;
        // 窗口起点本身处在中心线以下时，它已经可以作为第一个上升周期边界；
        // 否则必须等信号先回到中心线以下，避免把起始的半周期当成完整周期。
        bool armed = data[start].Y <= center;
        int lastAtOrBelow = armed ? start : -1;
        var crossings = new List<int>();

        for (int i = start; i < end; i++)
        {
            double y = data[i].Y;
            if (!double.IsFinite(y))
            {
                // 无效点断开周期：不跨缺口把两段拼成一个周期。
                armed = false;
                lastAtOrBelow = -1;
                continue;
            }
            if (y <= center) lastAtOrBelow = i;
            if (y <= center - hyst) armed = true;
            if (armed && y >= center + hyst)
            {
                if (lastAtOrBelow >= start) crossings.Add(lastAtOrBelow);
                armed = false;
            }
        }

        if (crossings.Count < 2) return false;

        int first = crossings[0];
        int last = crossings[^1];
        int newCount = last - first + 1;
        if (newCount < 4) return false;

        trimmedStart = first;
        trimmedCount = newCount;
        return true;
    }

    /// <summary>校验已经裁剪好的稳定窗口切片（连续性、无无效点、双通道逐点对齐）。</summary>
    internal static bool TryValidateSlice(IReadOnlyList<EcgSample> adc, IReadOnlyList<EcgSample> wave,
        out string error)
    {
        error = "";
        bool hasAdc = adc.Count > 0;
        bool hasWave = wave.Count > 0;
        if (!hasAdc && !hasWave)
        {
            error = "没有可导出的波形数据";
            return false;
        }
        if (hasAdc && hasWave && adc.Count != wave.Count)
        {
            error = $"ADC 通道与处理值通道点数不一致（ADC {adc.Count} 点，处理值 {wave.Count} 点）";
            return false;
        }

        IReadOnlyList<EcgSample> primary = hasWave ? wave : adc;
        IReadOnlyList<EcgSample>? secondary = hasAdc && hasWave ? adc : null;
        if (primary.Count < 2)
        {
            error = "稳定窗口有效点不足";
            return false;
        }
        for (int i = 0; i < primary.Count; i++)
        {
            EcgSample sample = primary[i];
            if (!IsUsable(sample))
            {
                error = $"稳定窗口第 {i + 1} 点无效（NaN/Inf）";
                return false;
            }
            if (i > 0 && !IsAdjacent(primary[i - 1], sample))
            {
                error = $"稳定窗口第 {i + 1} 点索引或时间轴不连续（缺口）";
                return false;
            }
            if (secondary != null)
            {
                EcgSample peer = secondary[i];
                if (!IsUsable(peer) || Math.Abs(peer.X - sample.X) > XMatchTolerance ||
                    peer.ConnId != sample.ConnId || peer.SegmentId != sample.SegmentId)
                {
                    error = $"ADC 通道在稳定窗口第 {i + 1} 点时间/段号不匹配";
                    return false;
                }
                if (i > 0 && !IsAdjacent(secondary[i - 1], peer))
                {
                    error = $"ADC 通道在稳定窗口第 {i + 1} 点不连续";
                    return false;
                }
            }
        }
        return true;
    }

    public static bool TrySelect(IReadOnlyList<EcgSample> data, double rate, double seconds,
        out StableWindow window, out string error)
    {
        window = null!;
        error = "";

        if (data == null || data.Count < 2)
        {
            error = "没有可用的波形数据";
            return false;
        }
        if (!double.IsFinite(rate) || rate <= 0)
        {
            error = "采样率无效";
            return false;
        }
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            error = "稳定时长无效";
            return false;
        }

        // 30 s @500 Hz 需要 15000 个采样间隔，即 15001 个点；
        // 这样首尾时间差严格 >= 30.000 s，而不是少一个点。
        double intervalCount = Math.Ceiling(rate * seconds - 1e-9);
        if (!double.IsFinite(intervalCount) || intervalCount < 1 || intervalCount > int.MaxValue - 1)
        {
            error = "稳定时长超出支持范围";
            return false;
        }
        int required = (int)intervalCount + 1;
        if (data.Count < required)
        {
            double availableSeconds = (data.Count - 1) / rate;
            error = $"数据不足：只有 {data.Count} 点（{availableSeconds:F3} s），需要 {required} 点（{seconds:F3} s）";
            return false;
        }

        int runStart = -1;
        int longestCount = 0;
        int breaks = 0;
        int invalid = 0;

        for (int i = 0; i < data.Count; i++)
        {
            if (!IsUsable(data[i]))
            {
                invalid++;
                runStart = -1;
                continue;
            }

            // 前一个点不可用、换连接/换段、时间轴或索引不连续，都会从当前点重新起一段。
            if (runStart < 0)
            {
                runStart = i;
            }
            else if (!IsAdjacent(data[i - 1], data[i]))
            {
                breaks++;
                runStart = i;
            }

            int count = i - runStart + 1;
            if (count > longestCount) longestCount = count;

            if (count >= required)
            {
                window = CreateWindow(data, runStart, required, rate);
                return true;
            }
        }

        if (longestCount > 0)
        {
            double longestSeconds = (longestCount - 1) / rate;
            error = $"没有连续 {seconds:F3} s 有效数据：最长连续 {longestSeconds:F3} s（{longestCount} 点），" +
                    $"需要 {required} 点；无效点 {invalid}，断点 {breaks}";
        }
        else
        {
            error = "没有有效连续波形数据";
        }
        return false;
    }

    private static bool TrySliceSecondary(IReadOnlyList<EcgSample> secondary, StableWindow window,
        string name, out List<EcgSample> slice, out string error)
    {
        slice = new List<EcgSample>(window.Count);
        error = "";

        int start = LowerBoundByX(secondary, window.StartX - XMatchTolerance);
        for (int k = 0; k < window.Count; k++)
        {
            int i = start + k;
            if (i >= secondary.Count)
            {
                error = $"{name}在稳定窗口内不完整：需要 {window.Count} 点，实有 {k} 点";
                return false;
            }
            EcgSample sample = secondary[i];
            if (!IsUsable(sample) ||
                Math.Abs(sample.X - window.StartX - k) > XMatchTolerance ||
                sample.ConnId != window.ConnId ||
                sample.SegmentId != window.SegmentId)
            {
                error = $"{name}在稳定窗口内第 {k + 1} 点时间/段号不匹配";
                return false;
            }
            if (k > 0 && !IsAdjacent(secondary[i - 1], sample))
            {
                error = $"{name}在稳定窗口内第 {k + 1} 点不连续";
                return false;
            }
            slice.Add(sample);
        }
        return true;
    }

    private static int LowerBoundByX(IReadOnlyList<EcgSample> data, double x)
    {
        int lo = 0, hi = data.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (data[mid].X < x) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static StableWindow CreateWindow(IReadOnlyList<EcgSample> data, int start, int count, double rate)
    {
        double startX = data[start].X;
        double endX = data[start + count - 1].X;
        return new StableWindow(
            start,
            count,
            startX,
            endX,
            startX / rate,
            endX / rate,
            (count - 1) / rate,
            data[start].SegmentId,
            data[start].ConnId);
    }

    private static bool IsUsable(EcgSample sample) =>
        double.IsFinite(sample.X) && double.IsFinite(sample.Y);

    private static bool IsAdjacent(EcgSample previous, EcgSample current)
    {
        if (previous.ConnId != current.ConnId ||
            previous.SegmentId != current.SegmentId ||
            previous.IsProcessed != current.IsProcessed)
            return false;

        // 时间轴必须严格相邻：上位机接收队列溢出时索引仍连续，但 X 会跳点，这里能直接拦住。
        double dx = current.X - previous.X;
        if (!(dx > 1.0 - XStepTolerance && dx < 1.0 + XStepTolerance))
            return false;

        // 新版 05/93 帧带段内首索引，用它判断最可靠；老格式/导入 CSV 没有索引时只按 X 间距。
        if (previous.IndexInSeg >= 0 || current.IndexInSeg >= 0)
            return previous.IndexInSeg >= 0 && current.IndexInSeg >= 0 &&
                   (long)previous.IndexInSeg + 1 == current.IndexInSeg;
        return true;
    }
}
