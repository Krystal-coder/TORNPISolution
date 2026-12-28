namespace TORNPISolution.Share.Enum
{
    /// <summary>
    /// 主窗口的页面：启动落在工位选择页，点哪个进哪个，进去了就是整屏那个工位的界面。
    /// 烧录与固件更新都不走测试方案那套，与整机测试平级成一层页面。
    /// </summary>
    public enum WorkbenchPage
    {
        /// <summary>整机测试工位</summary>
        WholeMachine = 0,

        /// <summary>固件更新工位（USB CDC 固件更新，原单板测试工位位置）</summary>
        FirmwareUpdate = 1,

        /// <summary>烧录工位</summary>
        Flashing = 2,

        /// <summary>工位选择页：三个工位入口摆在这一页，启动就落在这里，各工位页的返回键也回到这里</summary>
        Entry = 3,

        /// <summary>加速度充电检查：整机工位下的辅助功能页，不拖模块、不进方案、不产测试项</summary>
        AccelCheck = 4,

        /// <summary>ECG 波形采集：与加速度充电检查同层的辅助功能页，只看波形与导 CSV，不进方案、不产测试项</summary>
        EcgCapture = 5,
    }

    /// <summary>页面显示名：菜单标题、确认提示、日志都从这里取，免得中文文案散成几份</summary>
    public static class WorkbenchPageExtensions
    {
        public static string ToDisplay(this WorkbenchPage page) => page switch
        {
            WorkbenchPage.FirmwareUpdate => "固件更新",
            WorkbenchPage.Flashing => "烧录",
            WorkbenchPage.Entry => "工位选择",
            WorkbenchPage.AccelCheck => "加速度充电检查",
            WorkbenchPage.EcgCapture => "ECG 波形采集",
            _ => "整机测试",
        };
    }
}
