using System.Globalization;
using System.Windows.Input;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using TORNPISolution.Common;
using TORNPISolution.Share.Models;

namespace TORNPISolution.ViewModels
{
    /// <summary>一路波形的显示口径：标题、单位、读数与轴标签格式、线色、纵轴默认量程与纵轴可缩到的最小跨度</summary>
    public sealed record EcgTraceStyle(string Title, string UnitLabel, string ReadoutFormat, string AxisLabelFormat,
                                      SKColor Stroke, double YMin, double YMax, double MinYSpan);

    /// <summary>
    /// 波形页一路通道的视图状态：坐标轴、显示序列、跟随/框选与读数文案。
    /// 两路共用宿主里的一份采样序号（X = 全局采样序号，÷ 采样率 = 秒），各取一个字段、各调各的量程。
    /// </summary>
    public sealed class EcgTraceChannel : ViewModelBase
    {
        private const double DefaultWindowSeconds = 12;
        private const int MaxDisplayPoints = 3_000;
        private const double MinXSpanPoints = 25;
        private const double MaxXSpanPoints = 900_000;
        private const double MaxYSpan = 10_000_000;
        private const double ZoomInFactor = 0.8;
        private const double ZoomOutFactor = 1.25;

        private readonly EcgCaptureViewModel _host;
        private readonly EcgTraceStyle _style;
        private double _lastAppliedMinLimit = double.NaN;
        private double _lastAppliedMaxLimit = double.NaN;
        private bool _skipDriftCheck;
        private double _lastViewMin = double.NaN;
        private double _lastViewMax = double.NaN;
        private int _lastViewCount = -1;
        private double _lastViewLastX = double.NaN;

        public EcgTraceChannel(EcgCaptureViewModel host, EcgTraceStyle style, Func<EcgSample, double> value)
        {
            _host = host;
            _style = style;
            Value = value;

            Title = style.Title;
            UnitLabel = style.UnitLabel;

            Points = new RangeObservableCollection<ObservablePoint>();
            MarkPoints = new RangeObservableCollection<ObservablePoint>();
            Series = new ISeries[]
            {
                new LineSeries<ObservablePoint>
                {
                    Values = Points,
                    EnableNullSplitting = true,
                    LineSmoothness = 0f,
                    Stroke = new SolidColorPaint(style.Stroke) { StrokeThickness = 1.5f },
                    Fill = null,
                    GeometrySize = 0,
                    AnimationsSpeed = TimeSpan.Zero
                },
                new ScatterSeries<ObservablePoint>
                {
                    Values = MarkPoints,
                    GeometrySize = 10,
                    Fill = new SolidColorPaint(SKColors.Orange),
                    Stroke = null,
                    AnimationsSpeed = TimeSpan.Zero
                }
            };

            XAxes = new[] { BuildAxis("时间 (s)", 0.2, v => (v / _host.SampleRateHz).ToString("F2", CultureInfo.InvariantCulture) + " s", 0, DefaultWindowSeconds * 500) };
            YAxes = new[]
            {
                BuildAxis(style.Title, 0.5, v => v.ToString(style.AxisLabelFormat, CultureInfo.InvariantCulture), style.YMin, style.YMax)
            };

            WindowText = DefaultWindowSeconds.ToString("F1", CultureInfo.InvariantCulture);
            WindowSeconds = DefaultWindowSeconds;
            YMinText = style.YMin.ToString(style.AxisLabelFormat, CultureInfo.InvariantCulture);
            YMaxText = style.YMax.ToString(style.AxisLabelFormat, CultureInfo.InvariantCulture);

            ApplyAxisCommand = new RelayCommand(ApplyAxis);
            ZoomInCommand = new RelayCommand(() => ApplyZoom(ZoomInFactor));
            ZoomOutCommand = new RelayCommand(() => ApplyZoom(ZoomOutFactor));
            ResetZoomCommand = new RelayCommand(ResetZoom);
            FollowLatestCommand = new RelayCommand(FollowLatest);
            ClearSelectionCommand = new RelayCommand(ClearSelection);
        }

        public string Title { get; }
        public string UnitLabel { get; }
        public Func<EcgSample, double> Value { get; }
        public RangeObservableCollection<ObservablePoint> Points { get; }
        public RangeObservableCollection<ObservablePoint> MarkPoints { get; }
        public ISeries[] Series { get; }
        public Axis[] XAxes { get; }
        public Axis[] YAxes { get; }

        public string WindowText
        {
            get => _windowText;
            set => SetProperty(ref _windowText, value);
        }
        private string _windowText = "12";

        public double WindowSeconds { get; private set; } = DefaultWindowSeconds;

        public string YMinText
        {
            get => _yMinText;
            set => SetProperty(ref _yMinText, value);
        }
        private string _yMinText = string.Empty;

        public string YMaxText
        {
            get => _yMaxText;
            set => SetProperty(ref _yMaxText, value);
        }
        private string _yMaxText = string.Empty;

        public bool IsFollowing { get; set; } = true;
        public bool HasSelection { get; private set; }

        private string _selectionRangeText = NoSelectionHint;
        public string SelectionRangeText
        {
            get => _selectionRangeText;
            private set => SetProperty(ref _selectionRangeText, value);
        }

        private string _selectionValueText = string.Empty;
        public string SelectionValueText
        {
            get => _selectionValueText;
            private set => SetProperty(ref _selectionValueText, value);
        }

        private const string NoSelectionHint = "按住 Shift + 左键在波形上拖出一段，松开后在这里看这段的波峰波谷与平均";

        public double? CursorSample { get; private set; }
        public double? CursorValue { get; private set; }
        public string CursorText { get; private set; } = string.Empty;

        public ICommand ApplyAxisCommand { get; }
        public ICommand ZoomInCommand { get; }
        public ICommand ZoomOutCommand { get; }
        public ICommand ResetZoomCommand { get; }
        public ICommand FollowLatestCommand { get; }
        public ICommand ClearSelectionCommand { get; }

        public string FormatValue(double value) => value.ToString(_style.ReadoutFormat, CultureInfo.InvariantCulture);
        internal EcgCaptureViewModel Host => _host;

        private static Axis BuildAxis(string name, double minStep, Func<double, string> labeler,
                                      double minLimit, double maxLimit) => new()
        {
            Name = name,
            NamePaint = new SolidColorPaint(SKColors.Black),
            LabelsPaint = new SolidColorPaint(SKColors.Black),
            TextSize = 14,
            MinStep = minStep,
            Labeler = labeler,
            MinZoomDelta = 0.1,
            MinLimit = minLimit,
            MaxLimit = maxLimit,
            SeparatorsPaint = new SolidColorPaint(new SKColor(255, 182, 193)) { StrokeThickness = 1 },
            SubseparatorsCount = 4,
            SubseparatorsPaint = new SolidColorPaint(new SKColor(255, 182, 193, 100)) { StrokeThickness = 0.75f }
        };

        // ==================== 本路的轴键 ====================

        private void ApplyAxis()
        {
            if (!TryReadAxisInputs(out var window, out var min, out var max))
            {
                _host.SetHint($"{Title}：X宽度要填大于 0.1 的秒数，Y上下限要填数字且上限大于下限");
                return;
            }

            ApplyWindowAndYRange(window, min, max);
            _host.SetHint($"{Title}：X宽度 {window:0.##} s，Y 固定 {min.ToString(_style.AxisLabelFormat, CultureInfo.InvariantCulture)}"
                        + $" ~ {max.ToString(_style.AxisLabelFormat, CultureInfo.InvariantCulture)} {UnitLabel}");
        }

        private void ApplyZoom(double factor)
        {
            var zoomingIn = factor < 1;
            IsFollowing = false;

            var xAxis = XAxes[0];
            var xMin = xAxis.MinLimit ?? 0;
            var xMax = xAxis.MaxLimit ?? DefaultWindowSeconds * _host.SampleRateHz;
            var xSpan = (xMax - xMin) * factor;
            if (zoomingIn ? xSpan >= MinXSpanPoints : xSpan <= MaxXSpanPoints)
            {
                var xCenter = (xMin + xMax) / 2;
                xAxis.MinLimit = xCenter - xSpan / 2;
                xAxis.MaxLimit = xCenter + xSpan / 2;
                WindowSeconds = xSpan / _host.SampleRateHz;
                WindowText = WindowSeconds.ToString("F1", CultureInfo.InvariantCulture);
            }

            var yAxis = YAxes[0];
            if (yAxis.MinLimit.HasValue && yAxis.MaxLimit.HasValue)
            {
                var yMin = yAxis.MinLimit.Value;
                var yMax = yAxis.MaxLimit.Value;
                var ySpan = (yMax - yMin) * factor;
                if (zoomingIn ? ySpan >= _style.MinYSpan : ySpan <= MaxYSpan)
                {
                    var yCenter = (yMin + yMax) / 2;
                    yAxis.MinLimit = yCenter - ySpan / 2;
                    yAxis.MaxLimit = yCenter + ySpan / 2;
                    YMinText = yAxis.MinLimit.Value.ToString(_style.AxisLabelFormat, CultureInfo.InvariantCulture);
                    YMaxText = yAxis.MaxLimit.Value.ToString(_style.AxisLabelFormat, CultureInfo.InvariantCulture);
                }
            }

            _host.SetHint($"{Title}：X宽度 {WindowSeconds:0.##} s，Y {YMinText} ~ {YMaxText} {UnitLabel}");
            _host.PumpViews();
        }

        private void ResetZoom()
        {
            ResetAxis();
            _host.SetHint($"{Title}：已重置缩放，X宽度 {DefaultWindowSeconds:0.##} s，Y {YMinText} ~ {YMaxText} {UnitLabel}");
            _host.PumpViews();
        }

        private void FollowLatest()
        {
            RearmFollow();
            _host.SetHint($"{Title}：横轴回到贴着最新数据");
            _host.PumpViews();
        }

        public void ResetAxis()
        {
            WindowSeconds = DefaultWindowSeconds;
            WindowText = DefaultWindowSeconds.ToString("F1", CultureInfo.InvariantCulture);
            YMinText = _style.YMin.ToString(_style.AxisLabelFormat, CultureInfo.InvariantCulture);
            YMaxText = _style.YMax.ToString(_style.AxisLabelFormat, CultureInfo.InvariantCulture);
            YAxes[0].MinLimit = _style.YMin;
            YAxes[0].MaxLimit = _style.YMax;
            ApplyFollowWindow(0, DefaultWindowSeconds * _host.SampleRateHz);
            IsFollowing = true;
        }

        public void LockAxisFromInputs()
        {
            if (TryReadAxisInputs(out var window, out var min, out var max)) ApplyWindowAndYRange(window, min, max);
        }

        private void ApplyWindowAndYRange(double window, double min, double max)
        {
            WindowSeconds = window;
            YAxes[0].MinLimit = min;
            YAxes[0].MaxLimit = max;
            RearmFollow();
            _host.PumpViews();
        }

        private void RearmFollow()
        {
            IsFollowing = true;
            _skipDriftCheck = true;
        }

        private bool TryReadAxisInputs(out double window, out double min, out double max)
        {
            window = ParseOrNull(WindowText) ?? 0;
            min = ParseOrNull(YMinText) ?? double.NaN;
            max = ParseOrNull(YMaxText) ?? double.NaN;
            return window > 0.1 && min < max;
        }

        private static double? ParseOrNull(string? text)
            => double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

        // ==================== 视图重建 ====================

        public void BuildDisplay(IReadOnlyList<EcgSample> data, double vxMin, double vxMax)
        {
            double lastX = data.Count > 0 ? data[^1].X : double.NaN;
            if (vxMin == _lastViewMin && vxMax == _lastViewMax
                && data.Count == _lastViewCount && lastX == _lastViewLastX) return;

            _lastViewMin = vxMin;
            _lastViewMax = vxMax;
            _lastViewCount = data.Count;
            _lastViewLastX = lastX;

            int start = LowerBoundX(data, vxMin);
            int end = LowerBoundX(data, vxMax + 1e-6);
            int count = end - start;
            if (count <= 0)
            {
                Points.ReplaceRange(Array.Empty<ObservablePoint>());
                return;
            }

            if (count <= MaxDisplayPoints)
            {
                var raw = new List<ObservablePoint>(count);
                bool prevFinite = false;
                for (int i = start; i < end; i++)
                {
                    var y = Value(data[i]);
                    if (!double.IsFinite(y))
                    {
                        if (prevFinite) raw.Add(new ObservablePoint(data[i].X, null));
                        prevFinite = false;
                        continue;
                    }
                    if (prevFinite && i > start && data[i].X - data[i - 1].X > 1.5)
                        raw.Add(new ObservablePoint((data[i - 1].X + data[i].X) / 2, null));
                    raw.Add(new ObservablePoint(data[i].X, y));
                    prevFinite = true;
                }
                Points.ReplaceRange(raw);
                return;
            }

            var buckets = MaxDisplayPoints / 2;
            var decimated = new List<ObservablePoint>(MaxDisplayPoints + 2);
            for (int b = 0; b < buckets; b++)
            {
                int i0 = start + (int)((long)count * b / buckets);
                int i1 = start + (int)((long)count * (b + 1) / buckets);
                if (i1 <= i0) continue;

                int iMin = -1, iMax = -1;
                for (int i = i0; i < i1; i++)
                {
                    double y = Value(data[i]);
                    if (!double.IsFinite(y)) continue;
                    if (iMin < 0 || y < Value(data[iMin])) iMin = i;
                    if (iMax < 0 || y > Value(data[iMax])) iMax = i;
                }
                if (iMin < 0) continue;

                int first = Math.Min(iMin, iMax);
                int second = Math.Max(iMin, iMax);
                decimated.Add(new ObservablePoint(data[first].X, Value(data[first])));
                if (second != first)
                    decimated.Add(new ObservablePoint(data[second].X, Value(data[second])));
            }

            Points.ReplaceRange(decimated);
        }

        public void ApplyFollowWindow(double vxMin, double vxMax)
        {
            XAxes[0].MinLimit = vxMin;
            XAxes[0].MaxLimit = vxMax;
            _lastAppliedMinLimit = vxMin;
            _lastAppliedMaxLimit = vxMax;
        }

        public bool IsViewDrifted()
        {
            if (!IsFollowing) return false;
            if (_skipDriftCheck)
            {
                _skipDriftCheck = false;
                return false;
            }

            var min = XAxes[0].MinLimit ?? double.NaN;
            var max = XAxes[0].MaxLimit ?? double.NaN;
            return Math.Abs(min - _lastAppliedMinLimit) > 1 || Math.Abs(max - _lastAppliedMaxLimit) > 1;
        }

        /// <summary>按 X 范围取下标范围 [start,end)。</summary>
        public (int Start, int End) RangeOf(IReadOnlyList<EcgSample> data, double x1, double x2)
            => (LowerBoundX(data, x1), LowerBoundX(data, x2 + 1e-6));

        public void ShowSelection(long count, double startSeconds, double endSeconds,
                                  double max, double min, double mean)
        {
            if (!HasSelection)
            {
                HasSelection = true;
                OnPropertyChanged(nameof(HasSelection));
            }

            SelectionRangeText = $"{startSeconds:F3} ~ {endSeconds:F3} s（{endSeconds - startSeconds:F3} s，{count:N0} 点）";
            SelectionValueText = $"最大 {FormatValue(max)} ｜ 最小 {FormatValue(min)} ｜ "
                               + $"峰峰 {FormatValue(max - min)} ｜ 平均 {FormatValue(mean)}（{UnitLabel}）";
        }

        public void ClearSelection()
        {
            if (!HasSelection) return;
            HasSelection = false;
            SelectionRangeText = NoSelectionHint;
            SelectionValueText = string.Empty;
            OnPropertyChanged(nameof(HasSelection));
        }

        public void ShowCursor(double? sampleIndex, double? value)
        {
            CursorSample = sampleIndex;
            CursorValue = value;
            CursorText = sampleIndex == null || value == null
                ? string.Empty
                : $"{sampleIndex.Value / _host.SampleRateHz:F3} s ｜ {FormatValue(value.Value)} {UnitLabel}";
            OnPropertyChanged(nameof(CursorText));
        }

        /// <summary>报文定位：在图上标一个点。</summary>
        public void SetMark(double? x, double y)
        {
            if (x == null)
            {
                MarkPoints.Clear();
                return;
            }
            MarkPoints.ReplaceRange(new[] { new ObservablePoint(x.Value, y) });
        }

        public void ResetView()
        {
            ClearSelection();
            ShowCursor(null, null);
            Points.ReplaceRange(Array.Empty<ObservablePoint>());
            MarkPoints.Clear();
            RearmFollow();
            _lastViewMin = double.NaN;
            _lastViewMax = double.NaN;
            _lastViewCount = -1;
            _lastViewLastX = double.NaN;
        }

        private static int LowerBoundX(IReadOnlyList<EcgSample> data, double x)
        {
            int lo = 0, hi = data.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (data[mid].X < x) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }
}
