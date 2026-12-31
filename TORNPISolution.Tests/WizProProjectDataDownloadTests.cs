using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using System.Xml.Linq;
using TORNPISolution.Interface;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;
using TORNPISolution.ViewModels;
using Xunit;

namespace TORNPISolution.Tests;

public class WizProProjectDataDownloadTests
{
    [Fact]
    public void BuildArgumentsUsesTheConfirmedVendorSyntax()
    {
        var settings = new WizProFlashSettings
        {
            ProjectDataToolPath = @"C:\tools\WizProXF_PlusX.exe",
            ProjectDataFilePath = @"C:\my data\ui(1).bin",
            ProjectDataChipName = "GD25xQ128x",
        };

        Assert.Equal(
            "-CP=GD25xQ128x -LF=\"C:\\my data\\ui(1).bin\" -V3 -ENBLNK -ENERAS -CH=8",
            WizProProjectDataDownloader.BuildArguments(settings));

        var spacedChip = new WizProFlashSettings
        {
            ProjectDataToolPath = settings.ProjectDataToolPath,
            ProjectDataFilePath = settings.ProjectDataFilePath,
            ProjectDataChipName = "GD25 x Q128 x",
        };
        Assert.Equal(
            "-CP=\"GD25 x Q128 x\" -LF=\"C:\\my data\\ui(1).bin\" -V3 -ENBLNK -ENERAS -CH=8",
            WizProProjectDataDownloader.BuildArguments(spacedChip));
    }

    [Fact]
    public void CheckArgumentsRejectsEveryMissingDownloadInput()
    {
        var tool = WriteTemporaryFile("WizProXF_PlusX.exe");
        var data = WriteTemporaryFile("project.bin");

        Assert.NotNull(WizProProjectDataDownloader.CheckArguments(
            new WizProFlashSettings { ProjectDataFilePath = data, ProjectDataChipName = "GD25xQ128x" }));
        Assert.NotNull(WizProProjectDataDownloader.CheckArguments(
            new WizProFlashSettings { ProjectDataToolPath = tool, ProjectDataChipName = "GD25xQ128x" }));
        Assert.NotNull(WizProProjectDataDownloader.CheckArguments(
            new WizProFlashSettings { ProjectDataToolPath = tool, ProjectDataFilePath = data }));
        Assert.Null(WizProProjectDataDownloader.CheckArguments(
            new WizProFlashSettings { ProjectDataToolPath = tool, ProjectDataFilePath = data, ProjectDataChipName = "GD25xQ128x" }));
    }

    [Fact]
    public void DecodeResultTextHandlesUtf8AndAsciiResults()
    {
        var utf8Bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
            .GetBytes("Download Failed. 没有找到编程器");
        Assert.Contains("没有找到编程器", WizProProjectDataDownloader.DecodeResultText(utf8Bytes), StringComparison.Ordinal);

        var asciiBytes = new ASCIIEncoding().GetBytes("Download Success");
        Assert.Equal("Download Success", WizProProjectDataDownloader.DecodeResultText(asciiBytes));
    }

    [Fact]
    public void ParseResultUsesResDWTextAndExitCode()
    {
        var success = WizProProjectDataDownloader.ParseResult("Download Success", 0, Array.Empty<string>());
        Assert.True(success.Success);
        Assert.Equal(FlashStage.Succeeded, success.Stage);

        var failed = WizProProjectDataDownloader.ParseResult("Download Failed. 没有找到编程器", 1, Array.Empty<string>());
        Assert.False(failed.Success);
        Assert.Contains("没有找到编程器", failed.Message, StringComparison.Ordinal);

        var missing = WizProProjectDataDownloader.ParseResult(null, 1, Array.Empty<string>());
        Assert.False(missing.Success);
        Assert.Contains("ResDW.Txt", missing.Message, StringComparison.Ordinal);

        var mismatched = WizProProjectDataDownloader.ParseResult("Download Success", 1, Array.Empty<string>());
        Assert.False(mismatched.Success);
    }

    [Fact]
    public void ProjectDataSettingsRoundTripAndDefaultOldConfig()
    {
        var source = new FlashingConfig
        {
            WizPro = new WizProFlashSettings
            {
                ProjectDataToolPath = @"C:\tools\WizProXF_PlusX.exe",
                ProjectDataFilePath = @"C:\data\project.bin",
                ProjectDataChipName = "GD25xQ128x",
            },
        };

        var restored = JsonSerializer.Deserialize<FlashingConfig>(JsonSerializer.Serialize(source));
        Assert.Equal(source.WizPro.ProjectDataToolPath, restored!.WizPro.ProjectDataToolPath);
        Assert.Equal(source.WizPro.ProjectDataFilePath, restored.WizPro.ProjectDataFilePath);
        Assert.Equal(source.WizPro.ProjectDataChipName, restored.WizPro.ProjectDataChipName);

        var old = JsonSerializer.Deserialize<FlashingConfig>("{\"WizPro\":{\"BaudRate\":1000000}}");
        Assert.Equal(string.Empty, old!.WizPro.ProjectDataToolPath);
        Assert.Equal(string.Empty, old.WizPro.ProjectDataFilePath);
        Assert.Equal(string.Empty, old.WizPro.ProjectDataChipName);
    }

    [Fact]
    public Task DownloadCommandIsAvailableOnlyWhenNoFlashRoundIsRunning() => RunStaAsync(() =>
    {
        var viewModel = CreateViewModel();

        Assert.True(viewModel.DownloadProjectDataCommand.CanExecute(null));

        SetPrivateField(viewModel, "_isRunning", true);
        Assert.False(viewModel.DownloadProjectDataCommand.CanExecute(null));

        SetPrivateField(viewModel, "_isRunning", false);
        SetPrivateField(viewModel, "_isDownloading", true);
        Assert.False(viewModel.DownloadProjectDataCommand.CanExecute(null));
        return Task.CompletedTask;
    });

    [Fact]
    public void FlashingViewExposesTheManualDownloadCommand()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var xaml = LoadTestXaml("FlashingView.xaml");
        var button = xaml.Descendants(presentation + "Button")
            .Single(element => (string?)element.Attribute("Content") == "下载工程数据");

        Assert.Equal("{Binding DownloadProjectDataCommand}", (string?)button.Attribute("Command"));
    }

    [Fact]
    public void FlashConfigExposesToolProjectFileAndChipName()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace markup = "http://schemas.microsoft.com/winfx/2006/xaml";
        var expected = new Dictionary<string, string>
        {
            ["WizProProjectDataToolBox"] = "{Binding Config.WizPro.ProjectDataToolPath, UpdateSourceTrigger=PropertyChanged}",
            ["WizProProjectDataFileBox"] = "{Binding Config.WizPro.ProjectDataFilePath, UpdateSourceTrigger=PropertyChanged}",
            ["WizProProjectDataChipBox"] = "{Binding Config.WizPro.ProjectDataChipName, UpdateSourceTrigger=PropertyChanged}",
        };

        var xaml = LoadTestXaml("FlashConfigWindow.xaml");
        foreach (var pair in expected)
        {
            var box = xaml.Descendants(presentation + "TextBox")
                .Single(element => (string?)element.Attribute(markup + "Name") == pair.Key);
            Assert.Equal(pair.Value, (string?)box.Attribute("Text"));
        }
    }

    private static FlashingViewModel CreateViewModel() => new(
        new ConfigServiceStub(),
        DispatchProxy.Create<IFlashingService, ServiceProxy>(),
        DispatchProxy.Create<IFlashRecordService, ServiceProxy>(),
        DispatchProxy.Create<IFlashingBarcodeService, ServiceProxy>());

    private static string WriteTemporaryFile(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "TORNPISolution.ProjectDataTests", Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    private static XDocument LoadTestXaml(string fileName) => XDocument.Load(
        Path.Combine(AppContext.BaseDirectory, "TestData", fileName));

    private static void SetPrivateField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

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

    private sealed class ConfigServiceStub : IFlashingConfigService
    {
        public FlashingConfig Load() => new();
        public void Save(FlashingConfig config) { }
    }

    public class ServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.ReturnType == typeof(Task)
                ? Task.CompletedTask
                : targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
    }
}
