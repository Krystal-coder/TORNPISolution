using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using TORNPISolution.Interface;
using TORNPISolution.Service;
using TORNPISolution.Service.Flashing;
using TORNPISolution.Share.Models;
using TORNPISolution.ViewModels;
using Xunit;

namespace TORNPISolution.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public class FlashingScanInterlockCollection
{
    public const string Name = "Flashing scan interlock";
}

[Collection(FlashingScanInterlockCollection.Name)]
public class FlashingScanInterlockTests
{
    [Fact]
    public Task ScanningBlocksWholeMachineRuns() => RunStaAsync(async () =>
    {
        FlashRunState.SetRunning(false);
        TestRunState.SetRunning(false);
        try
        {
            var release = new TaskCompletionSource<IReadOnlyList<BarcodeScanResult>>();
            var scanner = new BlockingScanner(release.Task);
            var flashing = Flashing(scanner);
            var instruments = new InstrumentConfigService();
            var moduleService = new ModuleService();
            var main = CreateMain(flashing, moduleService, new TestItemService(), instruments);

            flashing.RequireBarcode = true;
            foreach (var card in flashing.Channels.Skip(2)) card.Selected = false;
            flashing.StartRoundCommand.Execute(null);
            await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            main.PlanModules.Add(new TestModuleViewModel(moduleService.Modules[0]));
            main.RunOrStopCommand.Execute(null);
            Assert.False(main.IsRunning);
            Assert.False(TestRunState.IsRunning);

            release.SetResult(Array.Empty<BarcodeScanResult>());
            await WaitUntil(() => !flashing.IsScanning);
        }
        finally
        {
            FlashRunState.SetRunning(false);
            FlashRunState.SetScanning(false);
            TestRunState.SetRunning(false);
        }
    });

    [Fact]
    public Task RunningTestPreventsStartingAnotherScan()
    {
        TestRunState.SetRunning(true);
        try
        {
            var scanner = new BlockingScanner(Task.FromResult<IReadOnlyList<BarcodeScanResult>>([]));
            var flashing = Flashing(scanner);
            flashing.RequireBarcode = true;

            Assert.False(flashing.StartRoundCommand.CanExecute(null));
            flashing.StartRoundCommand.Execute(null);

            Assert.False(scanner.Entered.Task.IsCompleted);
            Assert.False(flashing.IsScanning);
            return Task.CompletedTask;
        }
        finally
        {
            TestRunState.SetRunning(false);
        }
    }

    private static FlashingViewModel Flashing(IFlashingBarcodeService scanner) => new(
        new FlashingConfigService(),
        DispatchProxy.Create<IFlashingService, ServiceProxy>(),
        DispatchProxy.Create<IFlashRecordService, ServiceProxy>(),
        scanner);

    private static MainViewModel CreateMain(
        FlashingViewModel flashing,
        ModuleService modules,
        TestItemService items,
        InstrumentConfigService instruments) => new(
            modules,
            items,
            new PlanService(),
            DispatchProxy.Create<IAppStateService, ServiceProxy>(),
            flashing,
            new FirmwareUpdateViewModel(),
            new AccelCheckViewModel(new AccelCheckService(instruments)),
            new EcgCaptureViewModel(new EcgCaptureService(instruments)),
            null!,
            DispatchProxy.Create<ITestDataService, ServiceProxy>(),
            DispatchProxy.Create<ITestReportService, ServiceProxy>(),
            new InstrumentConfigService());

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

    private sealed class FlashingConfigService : IFlashingConfigService
    {
        public FlashingConfig Load() => new();
        public void Save(FlashingConfig config) { }
    }

    private sealed class InstrumentConfigService : IInstrumentConfigService
    {
        public InstrumentConnectionConfig Load() => new();
        public void Save(InstrumentConnectionConfig config) { }
    }

    private sealed class ModuleService : ITestModuleService
    {
        public List<TestModuleModel> Modules { get; } = [new() { Id = "M01", Name = "测试模块" }];
        public IReadOnlyList<TestModuleModel> GetAllModules() => Modules;
    }

    private sealed class PlanService : ITestPlanService
    {
        public IReadOnlyList<string> GetPlanNames() => [];
        public IReadOnlyDictionary<string, TestPlanConfig> GetAllPlans() => new Dictionary<string, TestPlanConfig>();
        public TestPlanConfig? LoadPlan(string planName) => null;
        public void SavePlan(TestPlanConfig config) { }
        public void DeletePlan(string planName) { }
    }

    private sealed class TestItemService : ITestItemService
    {
        public event Action<string, string>? DeviceConnectionFailed { add { } remove { } }
        public event Func<string, string, Task>? OperatorPromptRequested { add { } remove { } }
        public event Action<string, PressureSamplePoint>? PressureSampled { add { } remove { } }
        public Task<Dictionary<string, TestItemResult>> TestItemxx(
            int index, TestModuleModel module, Func<string, TestItemResult, Task>? onItemCompleted,
            CancellationToken token) => Task.FromResult(new Dictionary<string, TestItemResult>());
        public void BeginPlanRun() { }
        public bool ImplementsModule(string moduleId) => true;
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
