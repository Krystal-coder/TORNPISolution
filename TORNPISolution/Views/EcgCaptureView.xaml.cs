using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TORNPISolution.Share.Models;
using TORNPISolution.ViewModels;

namespace TORNPISolution.Views
{
    /// <summary>
    /// ECG 波形采集页：界面只做布局；采样、协议状态机与读图算法在 EcgCaptureViewModel 与两路 EcgTraceChannel 上。
    /// 本文件负责缩略图绘制/拖动定位与报文行单击定位。
    /// </summary>
    public partial class EcgCaptureView : UserControl
    {
        private readonly DispatcherTimer _overviewTimer;
        private bool _draggingOverview;
        private MouseButtonEventArgs? _logDownArgs;

        public EcgCaptureView()
        {
            InitializeComponent();
            // 报文文本整体刷新后滚到最新一条；用户正在选字复制时不抢滚动
            LogTextBox.TextChanged += (_, _) =>
            {
                if (LogTextBox.SelectionLength == 0) LogTextBox.ScrollToEnd();
            };
            _overviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _overviewTimer.Tick += (_, _) => UpdateOverview();
            Loaded += (_, _) => _overviewTimer.Start();
            Unloaded += (_, _) => _overviewTimer.Stop();
        }

        private EcgCaptureViewModel? ViewModel => DataContext as EcgCaptureViewModel;

        // ==================== 工具栏「应用」采集时间 ====================

        private void ApplyAcquisition_Click(object sender, RoutedEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null) return;
            if (!double.TryParse(AcquisitionSecondsBox.Text.Trim(), out double seconds) ||
                double.IsNaN(seconds) || !double.IsFinite(seconds) || seconds < 0)
            {
                MessageBox.Show("采集时间无效，请输入 0（不限时）或正数秒数。", "采集时间",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            vm.AcquisitionSeconds = seconds;
            vm.SetHint(seconds > 0 ? $"采集时间已应用：{seconds:F1} s" : "采集时间已应用：不限时（0）");
        }

        // ==================== 缩略图 ====================

        private void Overview_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverview();

        private void UpdateOverview()
        {
            var vm = ViewModel;
            if (vm == null) return;
            int columns = (int)Math.Floor(OverviewCanvas.ActualWidth);
            if (columns < 2) return;

            if (!vm.TryBuildOverview(columns, out var env))
            {
                OverviewPath.Data = null;
                OverviewWindow.Visibility = Visibility.Collapsed;
                OverviewHint.Visibility = Visibility.Visible;
                return;
            }
            OverviewHint.Visibility = Visibility.Collapsed;

            double width = OverviewCanvas.ActualWidth;
            double height = OverviewCanvas.ActualHeight;
            double pad = 3;
            double spanX = Math.Max(1e-9, env.X1 - env.X0);
            double spanY = Math.Max(1e-9, env.YMax - env.YMin);
            double MapX(double x) => (x - env.X0) / spanX * width;
            double MapY(double y) => height - pad - (y - env.YMin) / spanY * (height - 2 * pad);

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(0, MapY(env.Lo[0])), true, true);
                for (int i = 1; i < env.Columns; i++)
                    ctx.LineTo(new Point(i, MapY(env.Lo[i])), true, false);
                for (int i = env.Columns - 1; i >= 0; i--)
                    ctx.LineTo(new Point(i, MapY(env.Hi[i])), true, false);
            }
            geometry.Freeze();
            OverviewPath.Data = geometry;

            double? min = vm.Adc.XAxes[0].MinLimit, max = vm.Adc.XAxes[0].MaxLimit;
            if (min.HasValue && max.HasValue && max > min)
            {
                double left = Math.Max(0, MapX(min.Value));
                double right = Math.Min(width, MapX(max.Value));
                Canvas.SetLeft(OverviewWindow, left);
                OverviewWindow.Width = Math.Max(2, right - left);
                Canvas.SetTop(OverviewWindow, 0);
                OverviewWindow.Height = height;
                OverviewWindow.Visibility = Visibility.Visible;
            }
            else
            {
                OverviewWindow.Visibility = Visibility.Collapsed;
            }
        }

        private void Overview_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null) return;
            _draggingOverview = true;
            OverviewCanvas.CaptureMouse();
            SeekOverview(e.GetPosition(OverviewCanvas).X);
            e.Handled = true;
        }

        private void Overview_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_draggingOverview) return;
            SeekOverview(e.GetPosition(OverviewCanvas).X);
        }

        private void Overview_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_draggingOverview) return;
            _draggingOverview = false;
            OverviewCanvas.ReleaseMouseCapture();
        }

        private void Overview_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null) return;
            vm.Adc.FollowLatestCommand.Execute(null);
            vm.Millivolts.FollowLatestCommand.Execute(null);
            e.Handled = true;
        }

        private void SeekOverview(double pixelX)
        {
            var vm = ViewModel;
            if (vm == null || OverviewCanvas.ActualWidth <= 0) return;
            if (!vm.TryBuildOverview((int)Math.Floor(OverviewCanvas.ActualWidth), out var env)) return;
            double x = env.X0 + pixelX / OverviewCanvas.ActualWidth * (env.X1 - env.X0);
            double window = vm.Adc.WindowSeconds * vm.SampleRateHz;
            double x1 = x - window / 2, x2 = x + window / 2;
            foreach (var channel in vm.Channels)
            {
                channel.IsFollowing = false;
                channel.ApplyFollowWindow(x1, x2);
            }
            vm.PumpViews();
        }

        // ==================== 报文行单击定位 ====================

        private void LogTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 有文本选中（拖选复制）时不抢点击；没选中才记下这一下
            _logDownArgs = LogTextBox.SelectionLength > 0 ? null : e;
        }

        private void LogTextBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_logDownArgs == null || LogTextBox.SelectionLength > 0) return;
            _logDownArgs = null;
            var vm = ViewModel;
            if (vm == null) return;

            var pos = e.GetPosition(LogTextBox);
            int charIndex = LogTextBox.GetCharacterIndexFromPoint(pos, true);
            if (charIndex < 0) return;
            int lineIndex = LogTextBox.GetLineIndexFromCharacterIndex(charIndex);
            if (lineIndex < 0) return;
            string line = LogTextBox.GetLineText(lineIndex);

            var match = Regex.Match(line, @"^\s*\[\d{2}:\d{2}:\d{2}\.\d{3}\]\s*#(\d+)\s");
            if (!match.Success) return;
            if (!int.TryParse(match.Groups[1].Value, out int seq)) return;
            if (!vm.TryLocatePacket(seq, out string error))
            {
                vm.SetHint(error);
            }
            e.Handled = true;
        }
    }
}
