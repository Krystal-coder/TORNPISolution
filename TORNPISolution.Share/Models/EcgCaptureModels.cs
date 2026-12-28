namespace TORNPISolution.Share.Models
{
    /// <summary>
    /// 05/93 统一数据帧解出的一个采样点（与参考上位机 EcgModels.EcgSample 同口径）。
    /// X = 全局采样序号（÷ 采样率 = 秒）；Y 为 ADC 原值或 Goodix 处理值；处理值无效时为 NaN。
    /// </summary>
    public readonly record struct EcgSample(
        double X,
        double Y,
        int SegmentId = -1,
        int IndexInSeg = -1,
        int HeartRate = -1,
        int ConnId = 0,
        bool IsProcessed = false);

    /// <summary>报文收发记录：波形帧附带其采样点 X 区间，供导出 CSV 与报文定位。</summary>
    public class EcgPacketRecord
    {
        public int Seq;
        public DateTime Time;
        public string Dir = "";
        public string Kind = "";
        public string Hex = "";
        public int CrcOk = -1;
        public int SegmentId = -1;
        public int FirstIndex = -1;
        public int PointCount;
        public int StartX = -1;
        public int EndX = -1;
    }

    /// <summary>顶部缩略图包络：全量数据按像素列压成的 min/max 数组，空列用 NaN 表示。</summary>
    public class EcgOverviewEnvelope
    {
        public double X0 = 0;
        public double X1 = 0;
        public double YMin = 0;
        public double YMax = 0;
        public int Columns = 0;
        public double[] Hi = Array.Empty<double>();
        public double[] Lo = Array.Empty<double>();
    }

    /// <summary>当前固件是否仍上报 01 ADC 原始块。</summary>
    public static class EcgBpmStatistics
    {
        public static double? RobustMean(List<int> values)
        {
            if (values.Count == 0) return null;
            if (values.Count < 3) return values.Average();

            int[] sorted = values.Order().ToArray();
            double center = Median(sorted);
            var deviations = values.Select(value => Math.Abs(value - center)).ToList();
            deviations.Sort();
            double limit = Math.Max(5.0, 3.5 * 1.4826 * Median(deviations));
            bool Outlier(int i) => Math.Abs(values[i] - center) > limit;
            return values.Where((_, i) => !Outlier(i) ||
                (i > 0 && Outlier(i - 1)) ||
                (i + 1 < values.Count && Outlier(i + 1))).Average();
        }

        private static double Median(IReadOnlyList<double> sorted) =>
            (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2.0;

        private static double Median(IReadOnlyList<int> sorted) =>
            (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2.0;
    }
}
