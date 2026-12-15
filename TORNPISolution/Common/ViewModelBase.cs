using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

namespace TORNPISolution.Common
{
    /// <summary>
    /// 所有 ViewModel 的基类，提供属性通知
    /// </summary>
    public abstract class ViewModelBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        /// <summary>
        /// 设置字段值并在值变化时触发通知，返回是否发生变化
        /// </summary>
        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected static void RequeryCommands()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            // 不保证调用方就在 UI 线程上，而 CommandManager 只认当前线程
            if (dispatcher.CheckAccess()) CommandManager.InvalidateRequerySuggested();
            else dispatcher.BeginInvoke(new Action(CommandManager.InvalidateRequerySuggested));
        }
    }
}
