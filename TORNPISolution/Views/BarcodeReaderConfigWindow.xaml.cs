using System.Windows;
using TORNPISolution.Service;
using TORNPISolution.Service.Flashing;
using TORNPISolution.ViewModels;

namespace TORNPISolution.Views
{
    /// <summary>
    /// 海康读码器配置对话框（菜单：配置 → 海康读码器配置）：单板测试删除后保留读码器配置入口。
    /// DataContext 用 InstrumentConfigViewModel；保存走 SaveCore() 写 instruments.json，整机/烧录运行中不落盘。
    /// </summary>
    public partial class BarcodeReaderConfigWindow : Window
    {
        public BarcodeReaderConfigWindow(InstrumentConfigViewModel instruments)
        {
            DataContext = instruments;
            InitializeComponent();

            // 旧配置里没填通道的读码器（0）先把默认通道显示出来：按清单顺序 1-2、3-4、5-6、7-8
            var readers = instruments.Config.BarcodeReaders;
            for (int i = 0; i < readers.Count; i++)
            {
                var reader = readers[i];
                if (reader.FirstChannel is >= 1 and <= 8 && reader.SecondChannel is >= 1 and <= 8) continue;
                reader.FirstChannel = i * 2 + 1;
                reader.SecondChannel = i * 2 + 2;
            }
        }

        private InstrumentConfigViewModel ViewModel => (InstrumentConfigViewModel)DataContext;

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (TestRunState.IsRunning || FlashRunState.IsRunning || FlashRunState.IsScanning)
            {
                MessageBox.Show("整机测试或烧录正在运行，等它结束再改读码器配置（改完正在跑的这一轮判定口径会对不上）",
                    "海康读码器配置", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var usedChannels = new Dictionary<int, string>();
            for (int i = 0; i < ViewModel.Config.BarcodeReaders.Count; i++)
            {
                var reader = ViewModel.Config.BarcodeReaders[i];
                if (!reader.Enabled) continue;
                string label = string.IsNullOrWhiteSpace(reader.Name) ? $"第 {i + 1} 台读码器" : reader.Name;
                if (!System.Net.IPAddress.TryParse(reader.IpAddress?.Trim(), out _))
                {
                    MessageBox.Show($"{label} 的 IP 地址无效：{reader.IpAddress}", "海康读码器配置",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (reader.Port is < 1 or > 65535 || reader.TriggerPort is < 1 or > 65535)
                {
                    MessageBox.Show($"{label} 的端口号必须在 1~65535 之间（结果口 {reader.Port}，触发口 {reader.TriggerPort}）",
                        "海康读码器配置", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (reader.Port == reader.TriggerPort)
                {
                    MessageBox.Show($"{label} 的结果口与触发口不能相同（都是 {reader.Port}）", "海康读码器配置",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (reader.FirstChannel is < 1 or > 8 || reader.SecondChannel is < 1 or > 8)
                {
                    MessageBox.Show($"{label} 的烧录通道必须在 1~8 之间（第1码通道 {reader.FirstChannel}，第2码通道 {reader.SecondChannel}）",
                        "海康读码器配置", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (reader.FirstChannel == reader.SecondChannel)
                {
                    MessageBox.Show($"{label} 的两个烧录通道不能相同（都是 {reader.FirstChannel}）", "海康读码器配置",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                foreach (var channel in new[] { reader.FirstChannel, reader.SecondChannel })
                {
                    if (usedChannels.TryGetValue(channel, out var other))
                    {
                        MessageBox.Show($"烧录通道{channel}被 {other} 和 {label} 同时占用，同一通道只能分给一台相机",
                            "海康读码器配置", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    usedChannels[channel] = label;
                }
            }

            if (ViewModel.SaveCore())
            {
                Close();
            }
        }

        private void SwapChannels_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Parent: System.Windows.Controls.Grid grid }) return;
            var first = FindChannelBox(grid, nameof(TORNPISolution.Share.Models.HikBarcodeReaderSettings.FirstChannel));
            var second = FindChannelBox(grid, nameof(TORNPISolution.Share.Models.HikBarcodeReaderSettings.SecondChannel));
            if (first is null || second is null) return;
            (first.Text, second.Text) = (second.Text, first.Text);
        }

        private static System.Windows.Controls.TextBox? FindChannelBox(System.Windows.Controls.Grid grid, string propertyName)
            => grid.Children.OfType<System.Windows.Controls.TextBox>()
                .FirstOrDefault(box => box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.ParentBinding.Path.Path == propertyName);

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
