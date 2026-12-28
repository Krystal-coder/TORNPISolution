using System.Windows.Controls;

namespace TORNPISolution.Views
{
    /// <summary>固件更新工位页：界面只做布局，扫描/升级/协议都在 FirmwareUpdateViewModel 与 Service.Upgrade 里。</summary>
    public partial class FirmwareUpdateView : UserControl
    {
        public FirmwareUpdateView()
        {
            InitializeComponent();
            // 绑定整段文本刷新后滚到最新一条；用户正在选字复制时不抢滚动
            LogTextBox.TextChanged += (_, _) =>
            {
                if (LogTextBox.SelectionLength == 0) LogTextBox.ScrollToEnd();
            };
        }
    }
}
