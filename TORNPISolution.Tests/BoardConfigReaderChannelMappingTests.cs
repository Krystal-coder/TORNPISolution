using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using TORNPISolution.Interface;
using TORNPISolution.Share.Models;
using TORNPISolution.Views;
using Xunit;

namespace TORNPISolution.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public class BoardConfigUiCollection
{
    public const string Name = "Board config UI";
}

[Collection(BoardConfigUiCollection.Name)]
public class BoardConfigReaderChannelMappingTests
{
    [Fact]
    public Task ReaderRowsShowFixedChannelPairsFromTheirContainerIndex() => RunStaAsync(async () =>
    {
        var xaml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "BoardConfigWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var templateXml = xaml.Root!.Element(presentation + "Window.Resources")!
            .Elements(presentation + "DataTemplate")
            .Single(template => (string?)template.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) == "Template.ReaderRow");
        foreach (var attribute in templateXml.Descendants().Attributes())
        {
            attribute.Value = attribute.Value
                .Replace("{StaticResource Brush.Panel.Border}", "LightGray", StringComparison.Ordinal)
                .Replace(", Converter={StaticResource ReaderChannelConverter}", string.Empty, StringComparison.Ordinal);
        }
        var template = (DataTemplate)XamlReader.Parse(templateXml.ToString());
        var readers = new ItemsControl
        {
            AlternationCount = 4,
            ItemTemplate = template,
            ItemsSource = new[]
            {
                new HikBarcodeReaderSettings { Name = "读码器1" },
                new HikBarcodeReaderSettings { Name = "读码器2" },
                new HikBarcodeReaderSettings { Name = "读码器3" },
                new HikBarcodeReaderSettings { Name = "读码器4" }
            }
        };
        var window = new Window
        {
            Content = readers,
            ShowActivated = false,
            Width = 1000,
            Height = 400
        };
        window.Show();
        window.UpdateLayout();

        var rows = Enumerable.Range(0, 4)
            .Select(index => (ContentPresenter)readers.ItemContainerGenerator.ContainerFromIndex(index)!)
            .Select(container => Descendants<Border>(container)
                .First(border => border.DataContext is HikBarcodeReaderSettings))
            .ToArray();
        var texts = rows.Select(row =>
        {
            var grid = (Grid)row.Child;
            var text = Assert.Single(grid.Children.OfType<TextBlock>());
            var source = text.GetBindingExpression(TextBlock.TextProperty)!.ParentBinding;
            text.SetBinding(TextBlock.TextProperty, new Binding
            {
                Path = source.Path,
                RelativeSource = source.RelativeSource,
                Converter = new ReaderChannelConverter()
            });
            return text;
        }).ToArray();
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        var labels = texts.Select(text => text.Text).ToArray();

        Assert.Equal(new[] { "通道1、2", "通道3、4", "通道5、6", "通道7、8" }, labels);
        window.Close();
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static Task RunStaAsync(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var task = test();
                _ = task.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background),
                    TaskScheduler.Default);
                Dispatcher.Run();
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        return Task.CompletedTask;
    }
}
