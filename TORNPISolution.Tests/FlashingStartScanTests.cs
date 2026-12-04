using System.IO;
using System.IO.Ports;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using System.Xml.Linq;
using TORNPISolution.Interface;
using TORNPISolution.Share.Models;
using TORNPISolution.ViewModels;
using Xunit;

namespace TORNPISolution.Tests;

public class FlashingStartScanTests
{
    [Fact]
    public Task StartRoundAutomaticallyScansSelectedChannelsAndContinues() => RunStaAsync(async () =>
    {
        var scanner = new RecordingScanner(channels =>
            channels.Select(channel => new BarcodeScanResult(channel, "读码器", $"BAR-{channel}")).ToArray());
        var flashing = new RecordingFlashingService();
        var viewModel = CreateViewModel(scanner, flashing);
        var port = viewModel.AvailablePorts.FirstOrDefault();

        viewModel.SelectFlashCommand.Execute(null);
        foreach (var card in viewModel.Channels.Skip(1)) card.Selected = false;
        viewModel.Channels[0].WizProPortName = port ?? string.Empty;
        viewModel.RequireBarcode = true;

        viewModel.StartRoundCommand.Execute(null);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntil(() => !viewModel.IsScanning);

        Assert.Equal(new[] { 1 }, scanner.Channels);
        if (port != null)
        {
            await WaitUntil(() => flashing.Started || !string.IsNullOrWhiteSpace(viewModel.StatusText));
            Assert.True(flashing.Started);
            Assert.Equal("本轮烧 Flash：1 路并发", viewModel.StatusText);
        }
        else
        {
            Assert.Contains("配置还有问题", viewModel.StatusText, StringComparison.Ordinal);
        }
    });

    [Fact]
    public Task StartRoundDoesNotFlashWhenScanFails() => RunStaAsync(async () =>
    {
        var scanner = new RecordingScanner(channels =>
            channels.Select(channel => new BarcodeScanResult(channel, "读码器", Error: "未读到条码")).ToArray());
        var flashing = new RecordingFlashingService();
        var viewModel = CreateViewModel(scanner, flashing);
        var port = viewModel.AvailablePorts.FirstOrDefault();

        viewModel.SelectFlashCommand.Execute(null);
        foreach (var card in viewModel.Channels.Skip(1)) card.Selected = false;
        viewModel.Channels[0].WizProPortName = port ?? string.Empty;
        viewModel.RequireBarcode = true;

        viewModel.StartRoundCommand.Execute(null);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntil(() => !viewModel.IsScanning);

        Assert.False(flashing.Started);
        Assert.Equal("扫码失败：成功 0 路，失败 1 路", viewModel.StatusText);
    });

    [Fact]
    public Task SingleChannelStartScansOnlyThatChannel() => RunStaAsync(async () =>
    {
        var scanner = new RecordingScanner(channels =>
            channels.Select(channel => new BarcodeScanResult(channel, "读码器", $"BAR-{channel}")).ToArray());
        var flashing = new RecordingFlashingService();
        var viewModel = CreateViewModel(scanner, flashing);
        var port = viewModel.AvailablePorts.FirstOrDefault();
        var card = viewModel.Channels[4];

        viewModel.SelectFlashCommand.Execute(null);
        foreach (var other in viewModel.Channels) other.Selected = false;
        card.WizProPortName = port ?? string.Empty;
        viewModel.RequireBarcode = true;

        viewModel.StartSelectedChannelCommand.Execute(card);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntil(() => !viewModel.IsScanning);

        Assert.Equal(new[] { 5 }, scanner.Channels);
    });

    [Fact]
    public void ToolbarNoLongerHasStandaloneScanButtons()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var buttons = LoadView().Descendants(presentation + "Button")
            .Select(element => (string?)element.Attribute("Content"))
            .ToHashSet();

        Assert.DoesNotContain("扫码所选", buttons);
        Assert.DoesNotContain("扫码全部", buttons);
    }

    [Fact]
    public void ToolbarTooltipsAreConcise()
    {
        var tooltips = LoadView().Descendants()
            .SelectMany(element => element.Attributes())
            .Where(attribute => attribute.Name.LocalName == "ToolTip")
            .Select(attribute => attribute.Value)
            .ToHashSet();

        Assert.Contains("自动复位；不勾则人工按键", tooltips);
        Assert.Contains("开烧前自动按勾选通道扫码", tooltips);
        Assert.DoesNotContain(tooltips, value => value.Length > 30);
    }

    [Fact]
    public void ParameterHintIsConcise()
    {
        var texts = LoadView().Descendants()
            .Where(element => element.Name.LocalName == "TextBlock")
            .Select(element => (string?)element.Attribute("Text"))
            .ToHashSet();

        Assert.Contains("参数在「配置 → 烧录配置」修改", texts);
        Assert.DoesNotContain("参数在菜单「配置 → 烧录配置」里改：「全局参数」是两颗芯片共用的，「通道配置」一行就是一条路", texts);
    }

    [Fact]
    public Task ActionHintsAreConcise() => RunStaAsync(() =>
    {
        var viewModel = CreateViewModel(new RecordingScanner(_ => Array.Empty<BarcodeScanResult>()), new RecordingFlashingService());

        viewModel.SelectFlashCommand.Execute(null);
        Assert.Equal("只烧 SPI Flash", viewModel.ActionHintText);

        viewModel.SelectFreqchipCommand.Execute(null);
        Assert.Equal("只烧富芮坤；提示时按复位", viewModel.ActionHintText);

        viewModel.SelectAllCommand.Execute(null);
        Assert.Equal("All：先整批 Flash，再整批富芮坤", viewModel.ActionHintText);

        viewModel.Config.EnablePhaseOverlap = true;
        viewModel.Config.PhaseOverlapSeconds = 3;
        viewModel.SelectFlashCommand.Execute(null);
        viewModel.SelectAllCommand.Execute(null);
        Assert.Equal("All：两段并行，间隔 3 秒", viewModel.ActionHintText);
        return Task.CompletedTask;
    });

    [Fact]
    public Task MissingPortIssueIsConcise() => RunStaAsync(async () =>
    {
        var scanner = new RecordingScanner(channels =>
            channels.Select(channel => new BarcodeScanResult(channel, "读码器", $"BAR-{channel}")).ToArray());
        var flashing = new RecordingFlashingService();
        var viewModel = CreateViewModel(scanner, flashing);

        viewModel.SelectFlashCommand.Execute(null);
        foreach (var card in viewModel.Channels.Skip(1)) card.Selected = false;
        viewModel.RequireBarcode = true;

        viewModel.StartRoundCommand.Execute(null);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntil(() => !viewModel.IsScanning);

        Assert.False(flashing.Started);
        Assert.Equal("配置还有问题：烧录器串口未配：通道 1", viewModel.StatusText);
    });

    private static FlashingViewModel CreateViewModel(
        IFlashingBarcodeService scanner, IFlashingService flashing) => new(
            new ConfigServiceStub(),
            flashing,
            DispatchProxy.Create<IFlashRecordService, ServiceProxy>(),
            scanner);

    private static XDocument LoadView() => XDocument.Load(
        Path.Combine(AppContext.BaseDirectory, "TestData", "FlashingView.xaml"));

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.True(condition());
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

    private sealed class ConfigServiceStub : IFlashingConfigService
    {
        private readonly FlashingConfig _config = new();
        public FlashingConfig Load() => _config;
        public void Save(FlashingConfig config) { }
    }

    private sealed class RecordingScanner(Func<IReadOnlyList<int>, IReadOnlyList<BarcodeScanResult>> results)
        : IFlashingBarcodeService
    {
        public TaskCompletionSource Entered { get; } = new();
        public IReadOnlyList<int> Channels { get; private set; } = Array.Empty<int>();

        public Task<IReadOnlyList<BarcodeScanResult>> ScanAsync(
            IReadOnlyList<int> channels, CancellationToken ct = default)
        {
            Channels = channels.ToArray();
            Entered.TrySetResult();
            return Task.FromResult(results(channels));
        }
    }

    private sealed class RecordingFlashingService : IFlashingService
    {
        public bool Started { get; private set; }

        public Task<IReadOnlyList<ChannelFlashReport>> RunRoundAsync(
            FlashAction action, IReadOnlyList<int>? channels,
            Action<ChannelFlashReport>? onChannelUpdate, CancellationToken ct = default)
        {
            Started = true;
            var reports = (channels ?? Array.Empty<int>()).Select(channel => new ChannelFlashReport(
                channel,
                $"通道 {channel}",
                string.Empty,
                action,
                FlashStage.Succeeded,
                100,
                "成功",
                FlashResult.Ok("成功"),
                Array.Empty<string>(),
                TimeSpan.FromMilliseconds(1))).ToArray();
            return Task.FromResult<IReadOnlyList<ChannelFlashReport>>(reports);
        }

        public void CancelChannel(int channel) { }

        public Task<string?> PrepareMcuResetAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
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
