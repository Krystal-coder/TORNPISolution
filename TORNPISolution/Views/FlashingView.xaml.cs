using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            // 一轮收完（IsRunning 落回 false）把没回车完的残字清掉，免得带到下一颗产品
            if (e.PropertyName == nameof(FlashingViewModel.IsRunning))
            {
                if (ViewModel?.IsRunning != true) _scanBuffer.Clear();
                return;
            }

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

        // ==================== 条码扫码：整页捕获扫码枪输入 → 写到当前选中通道（不放输入框）====================

        private readonly System.Text.StringBuilder _scanBuffer = new();

        /// <summary>进页面就拿焦点：扫码枪的字符要经过本控件才能被 Preview 事件接住</summary>
        private void OnScanHostLoaded(object sender, RoutedEventArgs e) => Focus();

        /// <summary>扫码枪一次上屏一串字符：先攒起来，回车时整段写到当前选中的通道卡片</summary>
        private void OnScanTextInput(object sender, TextCompositionEventArgs e)
        {
            if (ViewModel?.RequireBarcode != true || e.Text.Length == 0) return;

            // 条码只认可打印 ASCII：输入法上屏的中文/控制字符不进缓冲
            foreach (var ch in e.Text)
                if (ch < 0x20 || ch > 0x7E) return;

            _scanBuffer.Append(e.Text);
            e.Handled = true;      // 别让字符跑去列表里做字符导航
        }

        private void OnScanKeyDown(object sender, KeyEventArgs e)
        {
            if (ViewModel?.RequireBarcode != true) return;

            if (e.Key == Key.Enter && _scanBuffer.Length > 0)
            {
                ViewModel.SubmitScan(_scanBuffer.ToString());
                _scanBuffer.Clear();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Back && _scanBuffer.Length > 0)
            {
                _scanBuffer.Length--;
                e.Handled = true;
            }
        }

        /// <summary>点过卡片（选中）后把焦点留在页面里：焦点跑到别的窗口时扫码枪的字符就进不来了</summary>
        private void ChannelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ViewModel?.RequireBarcode != true) return;
            if (!IsKeyboardFocusWithin)
                Dispatcher.BeginInvoke(new Action(() => Focus()), System.Windows.Threading.DispatcherPriority.Input);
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
