using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using TORNPISolution.ViewModels;

namespace TORNPISolution.Views
{
    public partial class FlashingView : UserControl
    {
        public FlashingView()
        {
            InitializeComponent();
            DataContextChanged += (_, _) => HookAutoScroll();
        }

        private FlashingViewModel? ViewModel => DataContext as FlashingViewModel;

        
        private void HookAutoScroll()
        {
            if (_hooked != null) _hooked.PropertyChanged -= OnViewModelPropertyChanged;
            _hooked = ViewModel;
            if (_hooked != null) _hooked.PropertyChanged += OnViewModelPropertyChanged;
        }

        private FlashingViewModel? _hooked;

        /// <summary>当前选中卡片的两段（时间线在段上，不在卡片上），滚到底要盯它们的变化</summary>
        private IReadOnlyList<FlashChannelRowViewModel>? _hookedRows;

        /// <summary>选中通道或它的时间线变化 → 滚到底；只重挂一次，卡片实例在轮次之间不变</summary>
        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(FlashingViewModel.SelectedCard)) return;

            if (_hookedRows != null) foreach (var row in _hookedRows) row.PropertyChanged -= OnRowPropertyChanged;
            _hookedRows = ViewModel?.SelectedCard?.Rows;
            if (_hookedRows != null) foreach (var row in _hookedRows) row.PropertyChanged += OnRowPropertyChanged;

            ScrollTraceToEnd();
            ScrollRawToEnd();
        }

        private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FlashChannelRowViewModel.Trace))
                ScrollTraceToEnd();
            else if (e.PropertyName == nameof(FlashChannelRowViewModel.RawLog))
                ScrollRawToEnd();
        }

        private void ScrollTraceToEnd()
        {
            // 布局算完才有实际滚动范围，刚拿到快照就滚会滚不到最新一行
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TraceScroll.ScrollToEnd();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void ScrollRawToEnd()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                RawScroll.ScrollToEnd();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        // ==================== 本轮选择与单路收尾（参数不在这里改，走菜单「配置 → 烧录配置」）====================

        /// <summary>停止测试：只停被右键的那一路，其余路照常跑完</summary>
        private void ChannelStop_Click(object sender, RoutedEventArgs e) => ViewModel?.StopChannel(CardUnderMenu(sender));

        private static FlashChannelCardViewModel? CardUnderMenu(object sender)
        {
            var menu = sender switch
            {
                MenuItem item => item.Parent as ContextMenu,
                ContextMenu own => own,
                _ => null,
            };

            return (menu?.PlacementTarget as FrameworkElement)?.DataContext as FlashChannelCardViewModel;
        }
    }
}
