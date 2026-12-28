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
using TORNPISolution.Share.Models;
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
    public Task ReaderRowsShowEditableFirstAndSecondChannel() => RunStaAsync(async () =>
    {
        var xaml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "BarcodeReaderConfigWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var templateXml = xaml.Root!.Element(presentation + "Window.Resources")!
            .Elements(presentation + "DataTemplate")
            .Single(template => (string?)template.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) == "Template.ReaderRow");
        foreach (var attribute in templateXml.Descendants().Attributes().ToArray())
        {
            if (attribute.Value.Contains("{StaticResource Style.ToolButton}", StringComparison.Ordinal)
                || attribute.Value == "SwapChannels_Click")
            {
                attribute.Remove();
                continue;
            }
            attribute.Value = attribute.Value
                .Replace("{StaticResource Brush.Panel.Border}", "LightGray", StringComparison.Ordinal);
        }
        var template = (DataTemplate)XamlReader.Parse(templateXml.ToString());
        var readers = new ItemsControl
        {
            ItemTemplate = template,
            ItemsSource = new[]
            {
                new HikBarcodeReaderSettings { Name = "读码器1", FirstChannel = 1, SecondChannel = 2 },
                new HikBarcodeReaderSettings { Name = "读码器2", FirstChannel = 4, SecondChannel = 3 }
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

        var rows = Enumerable.Range(0, 2)
            .Select(index => (ContentPresenter)readers.ItemContainerGenerator.ContainerFromIndex(index)!)
            .Select(container => Descendants<Border>(container)
                .First(border => border.DataContext is HikBarcodeReaderSettings))
            .ToArray();
        var boxes = rows.Select(row =>
        {
            var grid = (Grid)row.Child;
            var textBoxes = grid.Children.OfType<TextBox>()
                .Where(box => box.GetBindingExpression(TextBox.TextProperty) is not null)
                .ToArray();
            return textBoxes;
        }).ToArray();
        await Dispatcher.Yield(DispatcherPriority.DataBind);

        var channelBoxes = boxes.Select(row => row
            .Where(box => box.GetBindingExpression(TextBox.TextProperty)!.ParentBinding.Path.Path
                is nameof(HikBarcodeReaderSettings.FirstChannel) or nameof(HikBarcodeReaderSettings.SecondChannel))
            .ToArray()).ToArray();
        Assert.All(channelBoxes, row => Assert.Equal(2, row.Length));
        Assert.Equal(new[] { "1", "2" }, channelBoxes[0].Select(box => box.Text));
        Assert.Equal(new[] { "4", "3" }, channelBoxes[1].Select(box => box.Text));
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
