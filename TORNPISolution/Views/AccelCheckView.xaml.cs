using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TORNPISolution.ViewModels;

namespace TORNPISolution.Views
{
    /// <summary>
    /// 加速度充电检查页的界面侧逻辑
    /// </summary>
    public partial class AccelCheckView : UserControl
    {
        /// <summary>贴底判定余量（行）：ScrollUnit=Item 时偏移按行计，差一行以内仍算贴着最新一条</summary>
        private const double TailToleranceItems = 1.0;

        private AccelCheckViewModel? _viewModel;
        private double _lastOffset = -1;
        private bool _scrollQueued;

        public AccelCheckView()
        {
            InitializeComponent();

            SampleGrid.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnGridScrollChanged));
            DataContextChanged += (_, _) => AttachViewModel();
            AttachViewModel();
        }

        private void AttachViewModel()
        {
            if (DataContext is not AccelCheckViewModel vm || ReferenceEquals(_viewModel, vm)) return;

            if (_viewModel != null)
            {
                _viewModel.Rows.CollectionChanged -= OnRowsAppended;
                _viewModel.PropertyChanged -= OnChartToggled;
            }
            _viewModel = vm;
            vm.Rows.CollectionChanged += OnRowsAppended;
            vm.PropertyChanged += OnChartToggled;
            ApplyChartRowHeight();
        }

        /// <summary>曲线行高 / 最大化布局：展开时行高占星、折叠时收成 0</summary>
        private void OnChartToggled(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AccelCheckViewModel.IsChartVisible)
                || e.PropertyName == nameof(AccelCheckViewModel.IsChartMaximized))
            {
                ApplyChartRowHeight();
                ApplyChartMaximized();
            }
        }

        private void ApplyChartRowHeight()
            => ChartRow.Height = _viewModel?.IsChartVisible == true
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;

        /// <summary>最大化时把曲线卡片抬到整页（跨满 5 行并置顶），还原时放回第 4 行</summary>
        private void ApplyChartMaximized()
        {
            var maximized = _viewModel?.IsChartVisible == true && _viewModel?.IsChartMaximized == true;
            if (maximized)
            {
                Grid.SetRow(ChartCard, 0);
                Grid.SetRowSpan(ChartCard, 5);
                Panel.SetZIndex(ChartCard, 100);
                ChartCard.Margin = new Thickness(0);
            }
            else
            {
                Grid.SetRow(ChartCard, 3);
                Grid.SetRowSpan(ChartCard, 1);
                Panel.SetZIndex(ChartCard, 0);
                ChartCard.Margin = new Thickness(0, 8, 0, 0);
            }
        }

        private void OnGridScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            var moved = Math.Abs(e.VerticalOffset - _lastOffset) > 0.01;
            _lastOffset = e.VerticalOffset;

            // 只加长、视口没动
            if (e.ExtentHeightChange != 0 && !moved) return;

            _viewModel?.SetTailFollow(e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - TailToleranceItems);
        }

        private void OnRowsAppended(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != NotifyCollectionChangedAction.Add) return;

            // 补历史时一批能插满 500 行，一条一次派发会把滚动请求排成队；本轮派发只滚一次
            if (_scrollQueued) return;
            _scrollQueued = true;

            // 本轮布局跑完才有最后一行的容器，直接滚会照旧 extent 算位置
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _scrollQueued = false;
                if (SampleGrid.Items.Count > 0) SampleGrid.ScrollIntoView(SampleGrid.Items[^1]);
            }), DispatcherPriority.Background);
        }
    }
}
