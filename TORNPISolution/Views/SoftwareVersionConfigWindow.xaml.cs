using System.Windows;

namespace TORNPISolution.Views
{
    /// <summary>
    /// 软件版本配置窗口：修改嵌软版本管控规格（Spec.ExpectedFirmwareVersion）。
    /// 保存前需身份验证，修改后立即生效，后续测试轮次均按新值判定。
    /// </summary>
    public partial class SoftwareVersionConfigWindow : Window
    {
        public SoftwareVersionConfigWindow()
        {
            InitializeComponent();
            TxtVersion.Text = TORNPISolution.Service.Spec.ExpectedFirmwareVersion;
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new PasswordInputDialog { Owner = this };
            if (dlg.ShowDialog() != true) return;

            if (dlg.Username != "admin" || dlg.Password != "admin")
            {
                MessageBox.Show("用户名或密码错误", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var newVersion = TxtVersion.Text.Trim();
            if (string.IsNullOrWhiteSpace(newVersion))
            {
                MessageBox.Show("版本号不能为空", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                TORNPISolution.Service.Spec.SaveExpectedFirmwareVersion(newVersion);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"保存软件版本配置失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            TORNPISolution.Service.Spec.ExpectedFirmwareVersion = newVersion;

            MessageBox.Show($"嵌软版本管控规格已更新为：{newVersion}\n\n修改后立即生效，后续测试轮次均按新值判定。",
                "保存成功", MessageBoxButton.OK, MessageBoxImage.Information);

            DialogResult = true;
            Close();
        }
    }
}
