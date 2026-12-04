using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using TORNPISolution.Interface;
using TORNPISolution.Share.Models;
using TORNPISolution.ViewModels;
using Xunit;

namespace TORNPISolution.Tests;

public class FlashingViewModelScanStateTests
{
    [Fact]
    public Task ScanningLocksConfigurationAndStartCommands() => RunStaAsync(async () =>
    {
        var release = new TaskCompletionSource<IReadOnlyList<BarcodeScanResult>>();
        var scanner = new BlockingScanner(release.Task);
        var viewModel = new FlashingViewModel(
            new ConfigServiceStub(),
            DispatchProxy.Create<IFlashingService, ServiceProxy>(),
            DispatchProxy.Create<IFlashRecordService, ServiceProxy>(),
            scanner);

        viewModel.RequireBarcode = true;
        foreach (var card in viewModel.Channels.Skip(2)) card.Selected = false;
        viewModel.StartRoundCommand.Execute(null);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(viewModel.IsScanning);
        Assert.False(viewModel.IsIdle);
        Assert.False(viewModel.TryOpenConfig());
        Assert.False(viewModel.StartRoundCommand.CanExecute(null));

        var finished = new TaskCompletionSource();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FlashingViewModel.IsScanning) && !viewModel.IsScanning)
                finished.TrySetResult();
        };
        release.SetResult(new[]
        {
            new BarcodeScanResult(1, "读码器1", "A"),
            new BarcodeScanResult(2, "读码器1", "B")
        });
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(viewModel.TryOpenConfig());
        Assert.True(viewModel.IsIdle);
    });

    [Fact]
    public Task ScanningRaisesIsIdleNotificationAndDisablesBoundControls() => RunStaAsync(async () =>
    {
        var release = new TaskCompletionSource<IReadOnlyList<BarcodeScanResult>>();
        var scanner = new BlockingScanner(release.Task);
        var viewModel = new FlashingViewModel(
            new ConfigServiceStub(),
            DispatchProxy.Create<IFlashingService, ServiceProxy>(),
            DispatchProxy.Create<IFlashRecordService, ServiceProxy>(),
            scanner);
        var checkbox = new CheckBox();
        checkbox.SetBinding(CheckBox.IsEnabledProperty, new Binding(nameof(FlashingViewModel.IsIdle))
        {
            Source = viewModel
        });
        var idleNotifications = new List<bool>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FlashingViewModel.IsIdle))
                idleNotifications.Add(viewModel.IsIdle);
        };

        viewModel.RequireBarcode = true;
        foreach (var card in viewModel.Channels.Skip(2)) card.Selected = false;
        viewModel.StartRoundCommand.Execute(null);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(new[] { false }, idleNotifications);
        Assert.False(checkbox.IsEnabled);

        var finished = new TaskCompletionSource();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FlashingViewModel.IsIdle) && viewModel.IsIdle)
                finished.TrySetResult();
        };
        release.SetResult(Array.Empty<BarcodeScanResult>());
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(new[] { false, true }, idleNotifications);
        Assert.True(checkbox.IsEnabled);
    });

    [Fact]
    public Task ScanExceptionClearsPreviousBarcodesForRequestedChannels() => RunStaAsync(async () =>
    {
        var scanner = new ThrowingScanner();
        var viewModel = new FlashingViewModel(
            new ConfigServiceStub(),
            DispatchProxy.Create<IFlashingService, ServiceProxy>(),
            DispatchProxy.Create<IFlashRecordService, ServiceProxy>(),
            scanner);
        viewModel.Channels[0].Barcode = "旧-A";
        viewModel.Channels[1].Barcode = "旧-B";
        viewModel.Channels[2].Barcode = "保留-C";
        viewModel.RequireBarcode = true;
        foreach (var card in viewModel.Channels.Skip(2)) card.Selected = false;

        viewModel.StartRoundCommand.Execute(null);
        await scanner.Entered.WaitAsync(TimeSpan.FromSeconds(3));
        var finished = new TaskCompletionSource();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FlashingViewModel.IsScanning) && !viewModel.IsScanning)
                finished.TrySetResult();
        };
        scanner.Release();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(string.Empty, viewModel.Channels[0].Barcode);
        Assert.Equal(string.Empty, viewModel.Channels[1].Barcode);
        Assert.Equal("保留-C", viewModel.Channels[2].Barcode);
        Assert.False(viewModel.IsScanning);
    });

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

    private sealed class BlockingScanner(Task<IReadOnlyList<BarcodeScanResult>> result) : IFlashingBarcodeService
    {
        public TaskCompletionSource Entered { get; } = new();
        public Task<IReadOnlyList<BarcodeScanResult>> ScanAsync(
            IReadOnlyList<int> channels, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            return result;
        }
    }

    private sealed class ThrowingScanner : IFlashingBarcodeService
    {
        private readonly TaskCompletionSource _entered = new();
        private readonly TaskCompletionSource _release = new();
        public Task Entered => _entered.Task;

        public async Task<IReadOnlyList<BarcodeScanResult>> ScanAsync(
            IReadOnlyList<int> channels, CancellationToken ct = default)
        {
            _entered.TrySetResult();
            await _release.Task;
            throw new InvalidOperationException("相机离线");
        }

        public void Release() => _release.TrySetResult();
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
