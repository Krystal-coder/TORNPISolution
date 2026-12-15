using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace TORNPISolution.Converters
{
    /// <summary>
    /// 「左侧导航选中项 → 面板可见性」转换器
    /// </summary>
    [ValueConversion(typeof(string), typeof(Visibility))]
    public class NavKeyToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is string key && parameter is string want && key == want
                ? Visibility.Visible
                : Visibility.Collapsed;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// 「值相等 → bool」双向转换器
    /// </summary>
    public class ValueEqualsConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value != null && parameter != null && value.ToString() == parameter.ToString();

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not true) return DependencyProperty.UnsetValue;
            var text = parameter?.ToString() ?? string.Empty;
            if (targetType == typeof(int) || targetType == typeof(long) || targetType == typeof(double))
                return System.Convert.ChangeType(text, targetType, culture);
            return text;
        }
    }

    /// <summary>
    /// 「true → 隐藏」转换器
    /// </summary>
    [ValueConversion(typeof(bool), typeof(Visibility))]
    public class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is true ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
