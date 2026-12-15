using System.Windows;
using System.Windows.Controls;
using TORNPISolution.ViewModels;

namespace TORNPISolution.Views
{
    /// <summary>
    /// 单板测试页视图：通道卡与各项结果的数据都在 <see cref="BoardChannelViewModel"/> 里
    /// </summary>
    public partial class BoardChannelView : UserControl
    {
        public BoardChannelView()
        {
            InitializeComponent();
        }

        private BoardChannelViewModel? ViewModel => DataContext as BoardChannelViewModel;

        private void ChannelStart_Click(object sender, RoutedEventArgs e) => ViewModel?.StartChannel(CardUnderMenu(sender));

        private void ChannelStop_Click(object sender, RoutedEventArgs e) => ViewModel?.StopChannel(CardUnderMenu(sender));

        private static BoardChannelCardViewModel? CardUnderMenu(object sender)
        {
            var menu = sender switch
            {
                MenuItem item => item.Parent as ContextMenu,
                ContextMenu own => own,
                _ => null,
            };

            return (menu?.PlacementTarget as FrameworkElement)?.DataContext as BoardChannelCardViewModel;
        }
    }
}
