using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TORNPISolution.ViewModels;

namespace TORNPISolution.Views
{
    /// <summary>
    /// 烧录配置对话框（菜单：配置 → 烧录配置）
    /// </summary>
    public partial class FlashConfigWindow : Window
    {
        private readonly TORNPISolution.Share.Models.FlashingConfig? _snapshot;
        private bool _saved;

        public FlashConfigWindow(FlashingViewModel viewModel)
        {
            DataContext = viewModel;
            _snapshot = viewModel.CaptureConfigSnapshot();
            InitializeComponent();
        }

        private FlashingViewModel? ViewModel => DataContext as FlashingViewModel;

        /// <summary>保存：落盘成功后关窗；失败留着，错误原因就写在窗口下面那一行</summary>
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel?.SaveConfigFromDialog() != true) return;

            _saved = true;
            Close();
        }

        /// <summary>关闭：未保存的改动一律放弃，关窗时恢复打开前的配置</summary>
        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(EventArgs e)
        {
            if (!_saved && ViewModel != null && _snapshot != null)
                ViewModel.RestoreConfigSnapshot(_snapshot);

            base.OnClosed(e);
        }

        // ==================== 路径浏览 ====================

        private void BrowseFreqchipTool_Click(object sender, RoutedEventArgs e)
            => Browse((TextBox)FreqchipToolBox, "烧录工具", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*");

        private void BrowseFreqchipFirmware_Click(object sender, RoutedEventArgs e)
            => Browse((TextBox)FreqchipFirmwareBox, "固件文件", "所有文件 (*.*)|*.*");

        private void BrowseSlqTool_Click(object sender, RoutedEventArgs e)
            => Browse((TextBox)SlqToolBox, "多通道烧录器工具 slq.exe", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*");

        private void BrowseSlqFirmware_Click(object sender, RoutedEventArgs e)
            => Browse((TextBox)SlqFirmwareBox, "烧录器固件（--m3）", "固件 (*.bin)|*.bin|所有文件 (*.*)|*.*");

        private void BrowseWizProProjectDataTool_Click(object sender, RoutedEventArgs e)
            => Browse((TextBox)WizProProjectDataToolBox, "WizProXF_PlusX.exe", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*");

        private void BrowseWizProProjectDataFile_Click(object sender, RoutedEventArgs e)
            => Browse((TextBox)WizProProjectDataFileBox, "工程数据文件", "工程数据 (*.bin;*.hex;*.s19;*.elf)|*.bin;*.hex;*.s19;*.elf|所有文件 (*.*)|*.*");

        /// <summary>开文件框并把选中的路径写进目标文本框；取消时原值不动，避免一次误点清空路径框里现成的路径</summary>
        private void Browse(TextBox target, string title, string filter)
        {
            var dialog = new OpenFileDialog
            {
                Title = title,
                Filter = filter,
                CheckFileExists = true,
            };

            // 起点定在当前路径所在目录；目录已经不在了就不给（InitialDirectory 填个坏目录会让文件框直接抛异常）
            var directory = SafeDirectory(target.Text);
            if (directory.Length > 0 && System.IO.Directory.Exists(directory)) dialog.InitialDirectory = directory;

            if (dialog.ShowDialog(this) != true) return;

            // 写 Text 就靠 TwoWay 绑定进配置对象，这里不碰配置本身
            target.Text = dialog.FileName;
        }

        private static string SafeDirectory(string? path)
        {
            try
            {
                return string.IsNullOrWhiteSpace(path) ? string.Empty : System.IO.Path.GetDirectoryName(path) ?? string.Empty;
            }
            catch
            {
                // 路径框里是手打的半截内容时别抛：退回默认目录就行
                return string.Empty;
            }
        }
    }
}
