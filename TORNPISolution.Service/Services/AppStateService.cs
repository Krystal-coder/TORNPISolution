using System.Text.Json;
using TORNPISolution.Interface;
using TORNPISolution.Share.Enum;

namespace TORNPISolution.Service
{
    /// <summary>
    /// 应用工位状态服务：程序目录 Config\app_state.json 存"上次停留的页面"。
    /// 文件只读一次进内存，之后重复读不再开文件；写盘走临时文件 + 改名替换。
    /// 旧版本文件里的 LastModuleCategory 与已删除的单板页面 "Board" 都会被容错忽略。
    /// </summary>
    public class AppStateService : IAppStateService
    {
        private static readonly string StatePath =
            Path.Combine(AppContext.BaseDirectory, "Config", "app_state.json");

        private static readonly string TempPath = StatePath + ".tmp";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly ILogService _log = new LogService(nameof(AppStateService));

        private WorkbenchPage _lastPage = WorkbenchPage.WholeMachine;
        private bool _read;
        private readonly object _sync = new();

        /// <inheritdoc/>
        public WorkbenchPage LoadLastPage()
        {
            lock (_sync)
            {
                Read();
                return _lastPage;
            }
        }

        /// <summary>读一次盘（已读过直接返回）</summary>
        private void Read()
        {
            if (_read) return;
            _read = true;

            try
            {
                if (File.Exists(StatePath))
                {
                    var state = JsonSerializer.Deserialize<AppState>(File.ReadAllText(StatePath), JsonOptions);
                    _lastPage = ParseSavedPage(state?.LastWorkbenchPage);
                }
            }
            catch (Exception ex)
            {
                // 半截或被手工改坏的文件不影响使用：按整机测试页开，下次切页会重写
                _log.Warn($"工位状态文件不可用，按{WorkbenchPage.WholeMachine.ToDisplay()}启动：{ex.Message}");
            }

            _log.Info($"本机工位页面：{_lastPage.ToDisplay()}（{StatePath}）");
        }

        /// <summary>只认当前存在的页面名；旧文件里的 "Board"、数字或工位选择页一律落回整机测试页</summary>
        private static WorkbenchPage ParseSavedPage(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || int.TryParse(value, out _))
                return WorkbenchPage.WholeMachine;

            return Enum.TryParse<WorkbenchPage>(value, ignoreCase: true, out var page)
                   && Enum.IsDefined(page)
                   && page != WorkbenchPage.Entry
                ? page
                : WorkbenchPage.WholeMachine;
        }

        /// <inheritdoc/>
        public void SaveLastPage(WorkbenchPage page)
        {
            lock (_sync)
            {
                _lastPage = page;
                _read = true;
                Write();
            }
        }

        /// <summary>整档写盘：先写临时文件再改名替换，写一半被断电不会留下不可用的状态文件</summary>
        private void Write()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
                var json = JsonSerializer.Serialize(new AppState
                {
                    LastWorkbenchPage = _lastPage.ToString(),
                }, JsonOptions);

                File.WriteAllText(TempPath, json);
                File.Move(TempPath, StatePath, true);
                _log.Info($"工位状态已保存：页面 {_lastPage.ToDisplay()}");
            }
            catch (Exception ex)
            {
                _log.Error($"工位状态保存失败（本次运行内仍生效，重启后会回到上次的页面）：{ex.Message}");
            }
        }

        private sealed class AppState
        {
            /// <summary>上次停留的工位页面；老文件里没这个字段时按默认值落回整机测试页</summary>
            public string? LastWorkbenchPage { get; set; }
        }
    }
}
