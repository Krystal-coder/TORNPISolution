using System.Globalization;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Service
{
    /// <summary>
    /// ECG 波形 CSV 格式（与参考上位机 MainViewModel 同一口径）：
    /// 首行 #采样率=500，列 = 时间(s),连接号,采集段号,首索引,ADC原始值,Goodix 处理值,心率(bpm)。
    /// ADC 与 Goodix 两路按 X 对齐；无效 Goodix（NaN）与缺失值留空。
    /// </summary>
    public static class EcgCaptureCsvWriter
    {
        public static string Header(int layout, bool processed)
        {
            string column = processed ? "Goodix 处理值" : "电压(mV)";
            return layout switch
            {
                5 => $"时间(s),连接号,采集段号,首索引,ADC原始值,{column},心率(bpm)",
                2 => $"时间(s),{column},心率(bpm)",
                _ => "时间(s),ADC原始值,心率(bpm)"
            };
        }

        public static void WriteWaveformCsv(string path, int layout, bool processed, double rate,
            IReadOnlyList<EcgSample> adc, IReadOnlyList<EcgSample> mv)
        {
            using var writer = new StreamWriter(path, false, new System.Text.UTF8Encoding(false));
            writer.WriteLine(FormattableString.Invariant($"#采样率={rate:F0}"));
            writer.WriteLine(Header(layout, processed));
            WriteRows(writer, layout, adc, mv, rate);
        }

        public static void WriteRows(TextWriter output, int layout, IReadOnlyList<EcgSample> adc,
            IReadOnlyList<EcgSample> wave, double rate)
        {
            int ai = 0, wi = 0;
            while ((layout != 2 && ai < adc.Count) || (layout != 1 && wi < wave.Count))
            {
                double ax = layout != 2 && ai < adc.Count ? adc[ai].X : double.PositiveInfinity;
                double wx = layout != 1 && wi < wave.Count ? wave[wi].X : double.PositiveInfinity;
                double x = Math.Min(ax, wx);
                EcgSample? a = ax == x ? adc[ai++] : null;
                EcgSample? w = wx == x ? wave[wi++] : null;
                EcgSample sample = w ?? a!.Value;
                output.Write((x / rate).ToString("F4", CultureInfo.InvariantCulture));
                if (layout == 5)
                {
                    output.Write($",{sample.ConnId},{(sample.SegmentId < 0 ? "" : sample.SegmentId)},{(sample.IndexInSeg < 0 ? "" : sample.IndexInSeg)}");
                }
                if (layout != 2)
                    output.Write($",{a?.Y.ToString("F0", CultureInfo.InvariantCulture)}");
                if (layout != 1)
                    output.Write(w.HasValue && double.IsFinite(w.Value.Y) ? "," + w.Value.Y.ToString("F2", CultureInfo.InvariantCulture) : ",");
                output.WriteLine(sample.HeartRate > 0 ? $",{sample.HeartRate}" : ",");
            }
        }
    }
}
