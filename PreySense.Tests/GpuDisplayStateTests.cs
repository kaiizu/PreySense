using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Gpu;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
public class GpuDisplayStateTests
{
    [TestMethod]
    public void GpuTilesUseFourColumnsInHybridAndTwoInBiosDiscreteMode()
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        vm.ActiveGpuMuxMode = 1;
        Assert.IsTrue(vm.ShowDdsGpuTiles);
        Assert.AreEqual(4, vm.GpuModeTileColumns);
        vm.ActiveGpuMuxMode = 2;
        Assert.AreEqual(4, vm.GpuModeTileColumns);
        vm.IsBiosDiscreteGpuActive = true;
        Assert.IsFalse(vm.ShowDdsGpuTiles);
        Assert.AreEqual(2, vm.GpuModeTileColumns);
    }

    [TestMethod]
    public void AutomaticSelectionAndPhysicalDisplayRoutingAreDifferentStates()
    {
        var autoIgpu = new DdsStatus(true, true, DdsActiveMux.Optimus, 0, 0);
        var autoDgpu = autoIgpu with { ActiveMux = DdsActiveMux.dGPU };
        Assert.IsTrue(autoIgpu.Matches(DdsDisplayMode.Automatic));
        Assert.IsTrue(autoDgpu.Matches(DdsDisplayMode.Automatic));
        Assert.IsFalse(autoDgpu.Matches(DdsDisplayMode.NvidiaGpuOnly));
    }

    [TestMethod]
    public void UnknownManualRouteClearsThePreviouslyConfirmedGpuSelection()
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        var apply = typeof(MainViewModel).GetMethod("ApplyDdsStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var manual = new DdsStatus(true, false, DdsActiveMux.dGPU, 0, 0);
        apply.Invoke(vm, [manual]);
        Assert.IsTrue(vm.IsGpuNvidiaOnlyActive);
        apply.Invoke(vm, [manual with { ActiveMux = DdsActiveMux.Unknown }]);
        Assert.AreEqual(-1, vm.ActiveGpuMuxMode);
        Assert.AreEqual("—", vm.GpuMuxModeName);
    }

    [TestMethod]
    [DataRow(false, DdsActiveMux.Optimus, 0)]
    [DataRow(false, DdsActiveMux.dGPU, 2)]
    [DataRow(true, DdsActiveMux.Optimus, 1)]
    public void RefusedLastSwitchStillShowsTheCurrentMode(bool automatic, DdsActiveMux mux, int expected)
    {
        // Captured on a PHN16-73: IsAutomatic=false, ActiveMux=Optimus, KmdResponse=1 (last switch refused).
        // The current route is still known, so a tile must stay highlighted.
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        var apply = typeof(MainViewModel).GetMethod("ApplyDdsStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(vm, [new DdsStatus(true, automatic, mux, 1, 0)]);
        Assert.AreEqual(expected, vm.ActiveGpuMuxMode);
        // Switch confirmation stays strict.
        Assert.IsFalse(new DdsStatus(true, automatic, mux, 1, 0).Matches(DdsDisplayMode.Optimus));
    }

    [TestMethod]
    public void RefusedLastSwitchStillCountsAsAKnownLiveSelection()
    {
        // With KmdResponse=1 the live route is still known, so a firmware MUX value staged for the
        // next boot must not override it (HasKnownDdsSelection guards the firmware read).
        Assert.IsTrue(MainViewModel.HasKnownDdsSelection(new DdsStatus(true, false, DdsActiveMux.Optimus, 1, 0)));
        Assert.IsTrue(MainViewModel.HasKnownDdsSelection(new DdsStatus(true, true, DdsActiveMux.Unknown, 1, 0)));
        Assert.IsFalse(MainViewModel.HasKnownDdsSelection(new DdsStatus(true, false, DdsActiveMux.Unknown, 1, 0)));
        Assert.IsFalse(MainViewModel.HasKnownDdsSelection(new DdsStatus(false, false, DdsActiveMux.Optimus, 0, 0)));
        Assert.IsFalse(MainViewModel.HasKnownDdsSelection(null));
    }

    [TestMethod]
    public void UnconfirmedOrFailedDriverStatesNeverMatchARequestedMode()
    {
        var status = new DdsStatus(true, false, DdsActiveMux.dGPU, 0, 0);
        Assert.IsTrue(status.Matches(DdsDisplayMode.NvidiaGpuOnly));
        Assert.IsFalse(status.Matches(DdsDisplayMode.Optimus));
        Assert.IsFalse((status with { KmdResponse = 1 }).Matches(DdsDisplayMode.NvidiaGpuOnly));
        Assert.IsFalse((status with { IsSupported = false }).Matches(DdsDisplayMode.NvidiaGpuOnly));
        Assert.IsFalse((status with { IsAutomatic = true, ActiveMux = DdsActiveMux.Unknown }).Matches(DdsDisplayMode.Automatic));
    }

    [TestMethod]
    public async Task DisplaySwitchWaitsForSensorReadsAndPreventsNewOnes()
    {
        var reader = HardwareOperationGate.TryEnterTelemetry();
        Assert.IsNotNull(reader);
        var switching = HardwareOperationGate.EnterDisplaySwitchAsync();
        Assert.IsFalse(switching.IsCompleted);
        reader.Dispose();
        using (await switching)
            Assert.IsNull(HardwareOperationGate.TryEnterTelemetry());
        // Disposing an old read lease twice must not unlock someone else's work.
        reader.Dispose();
        using var resumed = HardwareOperationGate.TryEnterTelemetry();
        Assert.IsNotNull(resumed);
        Assert.IsNull(HardwareOperationGate.TryEnterTelemetry());
    }

    [TestMethod]
    public async Task RejectedGpuSwitchKeepsTheConfirmedSelection()
    {
        var hardware = new RejectingDds();
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel).GetField("_hw", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, hardware);
        typeof(MainViewModel).GetField("_activeGpuMuxMode", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, 1);
        await vm.SetGpuMuxModeAsync(2);
        Assert.AreEqual(1, hardware.Requests);
        Assert.AreEqual(1, vm.ActiveGpuMuxMode);
        Assert.IsTrue(vm.IsGpuAutoActive);
        Assert.IsFalse(vm.IsGpuNvidiaOnlyActive);
        Assert.Contains("blocked by test driver", vm.DiagnosticMessage);
    }

    [TestMethod]
    public void ASwitchIsConfirmedWhenTheDriverMovedToTheRequestedMode()
    {
        var manual = new DdsStatus(true, false, DdsActiveMux.Optimus, 1, 0);
        var automatic = manual with { IsAutomatic = true };
        // The driver keeps KmdResponse 1 for a while after a successful switch to Automatic.
        Assert.IsTrue(MainViewModel.ReachedRequestedMode(manual, automatic, DdsDisplayMode.Automatic));
        Assert.IsTrue(MainViewModel.ReachedRequestedMode(manual, automatic with { KmdResponse = 0 }, DdsDisplayMode.Automatic));
        // No movement is not a confirmation, and an unknown state never is.
        Assert.IsFalse(MainViewModel.ReachedRequestedMode(manual, manual, DdsDisplayMode.Automatic));
        Assert.IsFalse(MainViewModel.ReachedRequestedMode(automatic, automatic, DdsDisplayMode.Automatic));
        Assert.IsFalse(MainViewModel.ReachedRequestedMode(manual, null, DdsDisplayMode.Automatic));
        Assert.IsFalse(MainViewModel.ReachedRequestedMode(manual, automatic with { ActiveMux = DdsActiveMux.Unknown, IsAutomatic = false }, DdsDisplayMode.Automatic));
    }

    [TestMethod]
    public async Task SwitchSucceedsWhileTheDriverStillReportsTheLastResponse()
    {
        var hardware = new StickyResponseDds();
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel).GetField("_hw", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, hardware);
        typeof(MainViewModel).GetField("_activeGpuMuxMode", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, 0);
        // The refresh-rate lists are re-read after a switch; give the uninitialized view model empty ones.
        foreach (var field in typeof(MainViewModel).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
            if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(System.Collections.ObjectModel.ObservableCollection<>))
                field.SetValue(vm, Activator.CreateInstance(field.FieldType));
        var apply = typeof(MainViewModel).GetMethod("ApplyGpuMuxModeCoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)apply.Invoke(vm, [1, false])!;
        Assert.AreEqual(1, hardware.Requests);
        Assert.IsTrue(vm.IsGpuAutoActive);
        Assert.Contains("set to Automatic", vm.DiagnosticMessage);

        // Already in Automatic with KmdResponse 1: nothing to commit.
        await (Task)apply.Invoke(vm, [1, false])!;
        Assert.AreEqual(1, hardware.Requests);
        Assert.Contains("already set", vm.DiagnosticMessage);
    }

    [TestMethod]
    [DataRow(DdsDisplayMode.NvidiaGpuOnly, 60, 60, 1)]
    [DataRow(DdsDisplayMode.Automatic, 60, 60, 1)]
    [DataRow(DdsDisplayMode.Automatic, 48, 240, 0)]
    [DataRow(DdsDisplayMode.NvidiaGpuOnly, 240, 240, 0)]
    [DataRow(DdsDisplayMode.NvidiaGpuOnly, 0, 240, 0)]
    public async Task ManualDdsSwitchPreservesThePanelRateWhenSupported(
        DdsDisplayMode target, int previousHz, int expectedHz, int expectedWrites)
    {
        var hardware = new RefreshResetDds(target != DdsDisplayMode.Automatic, previousHz);
        var vm = CreateDdsViewModel(hardware);
        var apply = typeof(MainViewModel).GetMethod("ApplyGpuMuxModeCoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)apply.Invoke(vm, [(int)target, false])!;

        Assert.AreEqual((int)target, vm.ActiveGpuMuxMode);
        Assert.AreEqual(expectedHz, hardware.Rate);
        Assert.AreEqual(expectedHz, vm.CurrentRefreshRate);
        Assert.AreEqual(expectedWrites, hardware.RateWrites);
    }

    private sealed class RefreshResetDds(bool automatic, int previousHz) : MockHardwareService, IHardwareService
    {
        public int Rate = previousHz;
        public int RateWrites;

        public new DdsStatus? GetDdsStatus() => new(true, automatic,
            automatic ? DdsActiveMux.Optimus : DdsActiveMux.dGPU, 0, 0);

        public new (bool Success, string Message) SetDdsMode(DdsDisplayMode mode)
        {
            automatic = mode == DdsDisplayMode.Automatic;
            Rate = 240;
            return (true, "applied");
        }

        public int GetDisplayRefreshRate(string? displayId) => displayId is null ? Rate : 0;
        public List<int> GetSupportedRefreshRates(string? displayId) =>
            displayId is null ? (automatic ? [60, 120, 240] : [30, 48, 60, 120, 240]) : [];

        public bool SetDisplayRefreshRate(int hz, string? displayId)
        {
            Assert.IsNull(displayId, "The DDS switch may only retime the internal panel.");
            RateWrites++;
            Rate = hz;
            return true;
        }
    }

    private sealed class StickyResponseDds : MockHardwareService, IHardwareService
    {
        public int Requests;
        private bool _automatic;
        public new DdsStatus? GetDdsStatus() => new(true, _automatic, DdsActiveMux.Optimus, 1, 0);
        public new (bool Success, string Message) SetDdsMode(DdsDisplayMode mode)
        {
            Requests++;
            _automatic = mode == DdsDisplayMode.Automatic;
            return (true, "ok");
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(DdsActiveMux.Optimus)]
    [DataRow(DdsActiveMux.dGPU)]
    public async Task AlreadyAutomaticLiveDriverState_DoesNotCommitOrRefreshAdapters(DdsActiveMux route)
    {
        var hardware = new RecordingDds(new(true, true, route, 0, 0));
        var store = PreySense.Core.Configuration.ConfigurationService.Instance;
        var original = store.GetCurrent();
        try
        {
            var vm = CreateDdsViewModel(hardware);
            await vm.SetGpuMuxModeAsync(1);
            Assert.AreEqual(0, hardware.Requests);
            Assert.AreEqual(1, hardware.StatusReads);
            Assert.AreEqual(0, hardware.SupportReads);
            Assert.AreEqual(0, hardware.AdapterRefreshes);
            Assert.IsTrue(vm.IsGpuAutoActive);
            Assert.IsFalse(vm.IsBusy);
        }
        finally { store.Save(original); }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task CachedAutomaticSelection_DoesNotSkipARequiredLiveDriverChange()
    {
        var hardware = new RecordingDds(new(true, false, DdsActiveMux.Optimus, 0, 0));
        var store = PreySense.Core.Configuration.ConfigurationService.Instance;
        var original = store.GetCurrent();
        try
        {
            var vm = CreateDdsViewModel(hardware);
            await vm.SetGpuMuxModeAsync(1);
            Assert.AreEqual(1, hardware.Requests);
            Assert.AreEqual(2, hardware.StatusReads, "One live preflight and one required post-commit confirmation.");
            Assert.AreEqual(0, hardware.SupportReads);
            Assert.AreEqual(1, hardware.AdapterRefreshes);
            Assert.IsTrue(vm.IsGpuAutoActive);
        }
        finally { store.Save(original); }
    }

    [TestMethod]
    public void StatusReadFailuresHaveApiSpecificDescriptions()
    {
        Assert.AreEqual("general NVIDIA API failure", NvidiaDdsService.DescribeStatusReadFailure(1));
        Assert.AreEqual("access denied in NVIDIA API", NvidiaDdsService.DescribeStatusReadFailure(9));
        Assert.AreEqual("unclassified NVIDIA API failure", NvidiaDdsService.DescribeStatusReadFailure(123));
    }

    [TestMethod]
    public async Task FailedBackgroundStatusReadPreservesSelectionWithoutWriting()
    {
        var hardware = new UnavailableDds();
        var vm = CreateDdsViewModel(hardware);
        await vm.RefreshDisplayAndDdsStateAsync();
        Assert.AreEqual(1, hardware.Reads);
        Assert.AreEqual(0, hardware.SupportReads);
        Assert.AreEqual(0, hardware.Writes);
        Assert.IsTrue(vm.IsGpuAutoActive);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FirmwareDiscreteIsHighlightedOnlyWhenLiveDdsCannotReportTheMode(bool liveDds)
    {
        var hardware = new FirmwareDiscreteDds(liveDds ? new(true, true, DdsActiveMux.dGPU, 0, 0) : null);
        var vm = CreateDdsViewModel(hardware);
        typeof(MainViewModel).GetField("_dispatcher", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, null);
        await vm.RefreshDisplayAndDdsStateAsync();

        Assert.AreEqual(!liveDds, vm.IsBiosDiscreteGpuActive);
        Assert.AreEqual(liveDds, vm.IsGpuAutoActive);
        Assert.AreEqual(liveDds ? "Automatic" : "dGPU Only", vm.GpuMuxModeName);
        Assert.AreEqual(liveDds ? 0 : 1, hardware.FirmwareReads);
    }

    [TestMethod]
    public async Task AutoDetectsFirmwareDiscreteEvenBeforeTheDisplayRefresh()
    {
        var hardware = new FirmwareDiscreteDds(null);
        var vm = CreateDdsViewModel(hardware);

        await vm.SetGpuMuxModeAsync((int)DdsDisplayMode.Automatic);

        Assert.IsTrue(vm.IsBiosDiscreteGpuActive);
        Assert.AreEqual(1, hardware.FirmwareReads);
        Assert.AreEqual(0, hardware.DdsWrites);
        Assert.AreEqual(0, hardware.SetGpuMuxModeCallCount, "A restart must be confirmed before staging a firmware change.");
    }

    [TestMethod]
    public async Task PassiveRefreshKeepsTheKnownModeWhileTheDgpuSleeps()
    {
        // Upstream #108 / 3e29ddb: the DDS read initializes NvCpl, so display-change, resume and window-shown
        // refreshes must not make it while Windows reports the dGPU outside D0.
        var hardware = new SleepAwareDds { Awake = false };
        var vm = CreateDdsViewModel(hardware);

        // No known mode yet (startup): even an asleep dGPU is read once, so the mode is never left unknown.
        await vm.RefreshDisplayAndDdsStateAsync();
        Assert.AreEqual(1, hardware.Reads);
        Assert.IsTrue(vm.IsGpuAutoActive);

        // Known mode and dGPU asleep: the passive refresh keeps it without touching the driver.
        await vm.RefreshDisplayAndDdsStateAsync();
        await vm.RefreshDisplayAndDdsStateAsync();
        Assert.AreEqual(1, hardware.Reads);
        Assert.IsTrue(vm.IsGpuAutoActive);

        // Awake again: the refresh reads live.
        hardware.Awake = true;
        await vm.RefreshDisplayAndDdsStateAsync();
        Assert.AreEqual(2, hardware.Reads);
    }

    [TestMethod]
    public void ModeSwitchesUpdateTheModeKeptForPassiveRefreshes()
    {
        var hardware = new SleepAwareDds { Awake = false };
        var vm = CreateDdsViewModel(hardware);
        var apply = typeof(MainViewModel).GetMethod("ApplyDdsStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var read = typeof(MainViewModel).GetMethod("ReadGpuDisplayState", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // A confirmed switch to Optimus (applied by the switch path) is what a later asleep refresh must report.
        apply.Invoke(vm, [new DdsStatus(true, false, DdsActiveMux.Optimus, 0, 0)]);
        var (_, dds) = ((bool, DdsStatus?))read.Invoke(vm, [true])!;
        Assert.AreEqual(0, hardware.Reads);
        Assert.AreEqual(0, MainViewModel.DdsModeIndex(dds));
    }

    private sealed class SleepAwareDds : MockHardwareService, IHardwareService
    {
        public bool Awake;
        public int Reads;
        public new bool IsDdsAvailable => true;
        public bool IsNvidiaGpuAwake() => Awake;
        public new DdsStatus? GetDdsStatus()
        {
            Reads++;
            return new DdsStatus(true, true, DdsActiveMux.Optimus, 0, 0);
        }
    }

    private sealed class FirmwareDiscreteDds(DdsStatus? status) : MockHardwareService, IHardwareService
    {
        public int FirmwareReads, DdsWrites;
        public new DdsStatus? GetDdsStatus() => status;
        public new int? GetGpuMuxMode()
        {
            FirmwareReads++;
            return PreySense.Helpers.AcerWmi.GpuMux.Discrete;
        }
        public new (bool Success, string Message) SetDdsMode(DdsDisplayMode mode)
        {
            DdsWrites++;
            return (false, "unexpected DDS write");
        }
    }

    private sealed class UnavailableDds : MockHardwareService, IHardwareService
    {
        public int Reads, SupportReads, Writes;
        public new DdsStatus? GetDdsStatus() { Reads++; return null; }
        public new bool IsDdsSupported() { SupportReads++; return false; }
        public new (bool Success, string Message) SetDdsMode(DdsDisplayMode mode)
        { Writes++; return (false, "unexpected write"); }
    }

    private static MainViewModel CreateDdsViewModel(IHardwareService hardware)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel).GetField("_hw", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, hardware);
        typeof(MainViewModel).GetField("_activeGpuMuxMode", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, 1);
        // The refresh-rate lists are re-read after a switch; give the uninitialized view model empty ones.
        foreach (var field in typeof(MainViewModel).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
            if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(System.Collections.ObjectModel.ObservableCollection<>))
                field.SetValue(vm, Activator.CreateInstance(field.FieldType));
        // Monitor selector list (fork): refresh-rate snapshots update it alongside the GPU state.
        typeof(MainViewModel).GetField("<AvailableDisplays>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, new System.Collections.ObjectModel.ObservableCollection<DisplayChoice>());
        typeof(MainViewModel).GetField("_dispatcher", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, Dispatcher.CurrentDispatcher);
        return vm;
    }

    private sealed class RecordingDds(DdsStatus status) : MockHardwareService, IHardwareService
    {
        public int Requests, StatusReads, SupportReads, AdapterRefreshes;
        public new DdsStatus? GetDdsStatus() { StatusReads++; return status; }
        public new bool IsDdsSupported() { SupportReads++; return status.IsSupported; }
        public void RefreshGpuAdapter() => AdapterRefreshes++;
        public new (bool Success, string Message) SetDdsMode(DdsDisplayMode mode)
        {
            Requests++;
            status = new(true, mode == DdsDisplayMode.Automatic,
                mode == DdsDisplayMode.NvidiaGpuOnly ? DdsActiveMux.dGPU : DdsActiveMux.Optimus, 0, 0);
            return (true, "applied");
        }
    }

    private sealed class RejectingDds : MockHardwareService, IHardwareService
    {
        public int Requests;
        public new (bool Success, string Message) SetDdsMode(DdsDisplayMode mode)
        {
            Requests++;
            return (false, "blocked by test driver");
        }
    }

}
