using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Gpu;
using PreySense.Helpers;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
public class DisplayRefreshRecoveryTests
{
    [TestMethod]
    public void RefreshRateReadRetriesWhileTheRouteIsSettling()
    {
        var hardware = new SettlingDisplay(badReads: 2);
        var vm = Create(hardware);
        int delay = MainViewModel.RefreshRateRetryDelayMs;
        MainViewModel.RefreshRateRetryDelayMs = 0;
        try
        {
            var snapshot = vm.ReadRefreshRateSnapshot();
            Assert.AreEqual(240, snapshot.CurrentRate);
            CollectionAssert.AreEqual(new List<int> { 60, 120, 240 }, snapshot.Rates);
            Assert.AreEqual(3, hardware.Reads);
        }
        finally { MainViewModel.RefreshRateRetryDelayMs = delay; }
    }

    [TestMethod]
    public void RefillingTheRateListReselectsAnUnchangedRate()
    {
        var vm = Create(new SettlingDisplay(badReads: 0));
        var builtIn = new List<DisplayManager.DisplayTargetInfo> { new("int", @"\.\DISPLAY1", "", true) };
        vm.ApplyRefreshRateSnapshot(new(builtIn, null, [60, 120, 240], 240));
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.ApplyRefreshRateSnapshot(new(builtIn, null, [30, 48, 60, 120, 240], 240));
        CollectionAssert.Contains(raised, nameof(MainViewModel.SelectedRefreshRateOption));
    }

    [TestMethod]
    public async Task ADisplayChangeDuringAManualSwitchIsReplayedWhenItEnds()
    {
        var vm = Create(new SettlingDisplay(badReads: 0));
        Set(vm, "_gpuSwitchInProgress", 1);
        await vm.RefreshDisplayAndDdsStateAsync();
        Assert.IsTrue((bool)Get(vm, "_pendingDisplayRefreshAfterSwitch")!);

        typeof(MainViewModel).GetMethod("CompleteGpuSwitchAndFlushPendingDisplayRefresh", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null);
        Assert.AreEqual(0, (int)Get(vm, "_gpuSwitchInProgress")!);
        Assert.IsFalse((bool)Get(vm, "_pendingDisplayRefreshAfterSwitch")!);
        var replay = Get(vm, "_displaySettingsDebounceCts") as CancellationTokenSource;
        Assert.IsNotNull(replay, "The deferred display change must be read again.");
        Set(vm, "_disposed", true);
        replay.Cancel();
    }

    private static MainViewModel Create(IHardwareService hardware)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        Set(vm, "<AvailableRefreshRates>k__BackingField", new ObservableCollection<string>());
        Set(vm, "<AvailableDisplays>k__BackingField", new ObservableCollection<DisplayChoice>());
        Set(vm, "_hw", hardware);
        Set(vm, "_dispatcher", Dispatcher.CurrentDispatcher);
        Set(vm, "_displaySettingsDebounceLock", new object());
        return vm;
    }

    private static object? Get(object target, string name) =>
        typeof(MainViewModel).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);

    private static void Set(object target, string name, object value) =>
        typeof(MainViewModel).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

    private sealed class SettlingDisplay(int badReads) : MockHardwareService, IHardwareService
    {
        public int Reads;
        public IReadOnlyList<DisplayManager.DisplayTargetInfo> GetActiveDisplays() =>
            [new("int", @"\.\DISPLAY1", "", true)];
        public int GetDisplayRefreshRate(string? displayId) => ++Reads <= badReads ? 0 : 240;
        public List<int> GetSupportedRefreshRates(string? displayId) => [60, 120, 240];
        public new DdsStatus? GetDdsStatus() => new(true, true, DdsActiveMux.Optimus, 0, 0);
    }
}
