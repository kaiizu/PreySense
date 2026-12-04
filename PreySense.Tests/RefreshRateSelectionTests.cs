using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Helpers;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
public class RefreshRateSelectionTests
{
    private static MainViewModel Create(DisplayHardware hardware, bool panelActive = true)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        void Set(string field, object? value) => typeof(MainViewModel).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, value);
        Set("_hw", hardware);
        Set("_currentRefreshRate", 240);
        Set("_isRefreshRateControlAvailable", panelActive);
        Set("<AvailableRefreshRates>k__BackingField", new ObservableCollection<string> { "240 Hz", "120 Hz", "60 Hz" });
        return vm;
    }

    [TestMethod]
    public void SelectionChangesAloneNeverSwitchTheDisplay()
    {
        // A closed ComboBox moves its selection on arrow keys; that must not retime the panel.
        var hardware = new DisplayHardware();
        var vm = Create(hardware);
        vm.SelectedRefreshRateOption = "120 Hz";
        vm.SelectedRefreshRateOption = "60 Hz";
        Assert.IsEmpty(hardware.Requests);
        Assert.AreEqual(240, hardware.Rate);
    }

    [TestMethod]
    public async Task KeptPickStaysApplied()
    {
        var hardware = new DisplayHardware();
        var vm = Create(hardware);
        (int New, int Previous)? asked = null;
        vm.ConfirmRefreshRateChange = (n, p) => { asked = (n, p); return Task.FromResult(true); };

        await vm.CommitPickedRefreshRateAsync("120 Hz");

        Assert.AreEqual((120, 240), asked);
        CollectionAssert.AreEqual(new[] { 120 }, hardware.Requests);
        Assert.AreEqual(120, vm.CurrentRefreshRate);
    }

    [TestMethod]
    public async Task DeclinedOrExpiredPickRevertsToThePreviousRate()
    {
        var hardware = new DisplayHardware();
        var vm = Create(hardware);
        vm.ConfirmRefreshRateChange = (_, _) => Task.FromResult(false);

        await vm.CommitPickedRefreshRateAsync("120 Hz");

        CollectionAssert.AreEqual(new[] { 120, 240 }, hardware.Requests);
        Assert.AreEqual(240, vm.CurrentRefreshRate);
        Assert.AreEqual("240 Hz", vm.SelectedRefreshRateOption);
        Assert.Contains("240", vm.DiagnosticMessage);
    }

    [TestMethod]
    public async Task FailingConfirmationRevertsInsteadOfKeepingAnUnconfirmedMode()
    {
        var hardware = new DisplayHardware();
        var vm = Create(hardware);
        vm.ConfirmRefreshRateChange = (_, _) => throw new InvalidOperationException("no UI");

        await vm.CommitPickedRefreshRateAsync("60 Hz");

        Assert.AreEqual(240, hardware.Rate);
    }

    [TestMethod]
    public async Task RejectedPickDoesNotAskOrRevert()
    {
        var hardware = new DisplayHardware { Accept = false };
        var vm = Create(hardware);
        bool asked = false;
        vm.ConfirmRefreshRateChange = (_, _) => { asked = true; return Task.FromResult(true); };

        await vm.CommitPickedRefreshRateAsync("120 Hz");

        Assert.IsFalse(asked);
        CollectionAssert.AreEqual(new[] { 120 }, hardware.Requests);
    }

    [TestMethod]
    [DataRow("240 Hz")]
    [DataRow(null)]
    [DataRow("—")]
    public async Task SameOrInvalidPickIsANoOp(string? option)
    {
        var hardware = new DisplayHardware();
        var vm = Create(hardware);
        vm.SelectedRefreshRateOption = "60 Hz";

        await vm.CommitPickedRefreshRateAsync(option);

        Assert.IsEmpty(hardware.Requests);
        Assert.AreEqual("240 Hz", vm.SelectedRefreshRateOption, "Selection shows the live rate again.");
    }

    [TestMethod]
    public async Task NothingIsAppliedWhileTheBuiltInPanelIsOff()
    {
        var hardware = new DisplayHardware { PanelOff = true };
        var vm = Create(hardware, panelActive: false);

        await vm.CommitPickedRefreshRateAsync("120 Hz");
        typeof(MainViewModel).GetField("_isAutoRefreshRateEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, true);
        await vm.ApplyAutoRefreshForPowerAsync(onExternalPower: false);

        Assert.IsEmpty(hardware.Requests);
    }

    [TestMethod]
    public void NoBuiltInPanelDisablesTheControlWithAReason()
    {
        var vm = Create(new DisplayHardware());
        typeof(MainViewModel).GetMethod("ApplyRefreshRateOptions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [new List<int>(), 0]);
        Assert.IsFalse(vm.IsRefreshRateControlAvailable);
        Assert.IsNotNull(vm.RefreshRateUnavailableText);
        Assert.IsNull(vm.SelectedRefreshRateOption);

        typeof(MainViewModel).GetMethod("ApplyRefreshRateOptions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [new List<int> { 60, 240 }, 240]);
        Assert.IsTrue(vm.IsRefreshRateControlAvailable);
        Assert.IsNull(vm.RefreshRateUnavailableText);
    }

    [TestMethod]
    [DataRow(0x80000000u, true)]  // DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL
    [DataRow(11u, true)]          // DisplayPort embedded (eDP)
    [DataRow(6u, true)]           // LVDS
    [DataRow(13u, true)]          // UDI embedded
    [DataRow(5u, false)]          // HDMI
    [DataRow(10u, false)]         // DisplayPort external
    public void OnlyBuiltInOutputsAreRefreshRateTargets(uint technology, bool builtIn)
    {
        Assert.AreEqual(builtIn, DisplayManager.IsBuiltInOutputTechnology(technology));
    }

    [TestMethod]
    public void ColdStartMatchesTheNvidiaPanelAgainstAnInactiveEmbeddedTarget()
    {
        const string intelPanel = @"\\?\DISPLAY#TMA2045#5&11fde816&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        const string nvidiaPanel = @"\\?\DISPLAY#tma2045#5&cab46f&0&UID4353#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        const string externalMonitor = @"\\?\DISPLAY#DEL4321#5&cab46f&0&UID4354#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        var nvidia = new DisplayManager.PanelRoute("NVIDIA", nvidiaPanel, null, 10, 10);
        var intel = new DisplayManager.PanelRoute(null, intelPanel, null, 11, 11);
        var external = new DisplayManager.PanelRoute("External", externalMonitor, null, 10, 10);
        string? embedded = null, alias = null;
        string Edid(string path) => path == externalMonitor ? "external-edid" : "panel-edid";

        Assert.AreEqual(nvidia, DisplayManager.SelectBuiltInPanel([external, nvidia], () => [intel], Edid, ref embedded, ref alias));
        Assert.AreEqual(nvidiaPanel, alias);
        Assert.AreEqual(nvidia, DisplayManager.SelectBuiltInPanel([nvidia], () => [], _ => null, ref embedded, ref alias));
        Assert.IsNull(DisplayManager.SelectBuiltInPanel([external], () => [intel], Edid, ref embedded, ref alias));
    }

    [TestMethod]
    public void NativeConnectorTypeIdentifiesThePanelWithoutReadingEdid()
    {
        var nvidia = new DisplayManager.PanelRoute("NVIDIA", "panel", null, 10, 11);
        string? embedded = null, alias = null;

        Assert.AreEqual(nvidia, DisplayManager.SelectBuiltInPanel([nvidia], () => [], _ => null, ref embedded, ref alias));
        Assert.AreEqual("panel", embedded);
    }

    [TestMethod]
    public void AmbiguousEdidMatchAndClonedSourcesCannotRetargetTheInternalPanel()
    {
        var nvidia = new DisplayManager.PanelRoute("NVIDIA", "panel-dds", null, 10, 10);
        var intel = new DisplayManager.PanelRoute(null, "panel-embedded", null, 11, 11);
        var external = new DisplayManager.PanelRoute("External", "external", null, 10, 10);
        string? embedded = null, alias = null;

        Assert.IsNull(DisplayManager.SelectBuiltInPanel([nvidia, external], () => [intel], _ => "same-edid", ref embedded, ref alias));
        Assert.IsNull(DisplayManager.GetExclusiveSource([nvidia, external with { Source = nvidia.Source }], nvidia));
        Assert.AreEqual(nvidia.Source, DisplayManager.GetExclusiveSource([nvidia, external], nvidia));
    }

    [TestMethod]
    public void MainWindowBlocksArrowKeyNavigationAndClosedDropdownSelection()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "PreySense.slnx"))) root = Path.GetDirectoryName(root)!;
        string xaml = File.ReadAllText(Path.Combine(root, "PreySense.Frontend", "MainWindow.xaml"));
        Assert.Contains("KeyboardNavigation.DirectionalNavigation=\"None\"", xaml);
        Assert.Contains("IsTextSearchEnabled=\"False\"", xaml);
        Assert.Contains("PreviewKeyDown=\"RefreshRateComboBox_PreviewKeyDown\"", xaml);
        Assert.Contains("DropDownClosed=\"RefreshRateComboBox_DropDownClosed\"", xaml);
    }

    private const string LgId = @"\\?\DISPLAY#GSM5D24#5&11fde816&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";

    private static void SetField(MainViewModel vm, string field, object? value) =>
        typeof(MainViewModel).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, value);

    [TestMethod]
    public async Task PicksGoToTheSelectedMonitorAndRevertThere()
    {
        var hardware = new DisplayHardware();
        var vm = Create(hardware);
        SetField(vm, "_selectedDisplayId", LgId);
        SetField(vm, "_currentRefreshRate", 144);
        vm.ConfirmRefreshRateChange = (_, _) => Task.FromResult(false);

        await vm.CommitPickedRefreshRateAsync("120 Hz");

        CollectionAssert.AreEqual(new[] { "120@lg", "144@lg" }, hardware.ExternalRequests);
        Assert.IsEmpty(hardware.Requests, "The built-in panel is never touched.");
        Assert.AreEqual(144, hardware.ExternalRate);
    }

    [TestMethod]
    public async Task AutoRefreshRateNeverRetimesTheSelectedExternalMonitor()
    {
        var hardware = new DisplayHardware { Rate = 60 };
        var vm = Create(hardware);
        SetField(vm, "_selectedDisplayId", LgId);
        SetField(vm, "_isAutoRefreshRateEnabled", true);

        await vm.ApplyAutoRefreshForPowerAsync(onExternalPower: true);

        CollectionAssert.AreEqual(new[] { 240 }, hardware.Requests);
        Assert.IsEmpty(hardware.ExternalRequests);
    }

    [TestMethod]
    public void UnpluggedSelectedMonitorFallsBackToTheBuiltInPanel()
    {
        var vm = Create(new DisplayHardware());
        SetField(vm, "_selectedDisplayId", @"\\?\DISPLAY#GONE#1");
        var snapshot = vm.ReadRefreshRateSnapshot();
        Assert.IsNull(snapshot.DisplayId);
        Assert.AreEqual(240, snapshot.CurrentRate);
    }

    [TestMethod]
    public void SecondScreenOnlySelectsTheActiveMonitorAndReturnsToThePanelLater()
    {
        var hardware = new DisplayHardware { ExternalOnly = true };
        var vm = Create(hardware);
        SetField(vm, "<AvailableDisplays>k__BackingField", new ObservableCollection<DisplayChoice>());

        var snapshot = vm.ReadRefreshRateSnapshot();
        Assert.AreEqual(LgId, snapshot.DisplayId, "With the built-in panel off, the active monitor is selected.");
        Assert.IsTrue(snapshot.AutoSelected);
        Assert.AreEqual(144, snapshot.CurrentRate);
        vm.ApplyRefreshRateSnapshot(snapshot);
        Assert.AreEqual(LgId, vm.SelectedDisplayChoice?.Id);

        hardware.ExternalOnly = false;
        snapshot = vm.ReadRefreshRateSnapshot();
        Assert.IsNull(snapshot.DisplayId, "An automatic pick returns to the panel once it is back.");
        vm.ApplyRefreshRateSnapshot(snapshot);

        // A monitor the user picked stays picked when the panel is on.
        vm.SelectedDisplayChoice = vm.AvailableDisplays.First(c => c.Id == LgId);
        Assert.AreEqual(LgId, vm.ReadRefreshRateSnapshot().DisplayId);
    }

    [TestMethod]
    public void DisplayChoicesNameTheBuiltInPanelAndDisambiguateTwins()
    {
        var choices = MainViewModel.BuildDisplayChoices(new[]
        {
            new DisplayManager.DisplayTargetInfo("int", @"\\.\DISPLAY1", "", true),
            new DisplayManager.DisplayTargetInfo("a", @"\\.\DISPLAY5", "LG ULTRAGEAR", false),
            new DisplayManager.DisplayTargetInfo("b", @"\\.\DISPLAY6", "LG ULTRAGEAR", false),
            new DisplayManager.DisplayTargetInfo("c", @"\\.\DISPLAY7", "", false),
        });
        Assert.IsNull(choices[0].Id, "Built-in panel is addressed by null.");
        Assert.AreEqual("LG ULTRAGEAR", choices[1].Name);
        Assert.AreEqual("LG ULTRAGEAR 2", choices[2].Name);
        Assert.AreEqual("b", choices[2].Id);
        Assert.IsFalse(string.IsNullOrWhiteSpace(choices[3].Name));
        Assert.AreEqual("LG ULTRAGEAR", choices[1].ToString(), "The dropdown shows the name, not the record.");
    }

    private sealed class DisplayHardware : MockHardwareService, IHardwareService
    {
        public bool Accept = true, PanelOff;
        public int Rate = 240, ExternalRate = 144;
        public List<int> Requests = new();
        public List<string> ExternalRequests = new();
        public new List<int> GetSupportedRefreshRates() => PanelOff ? new() : new() { 60, 120, 240 };
        public bool ExternalOnly;
        public IReadOnlyList<DisplayManager.DisplayTargetInfo> GetActiveDisplays() => ExternalOnly
            ? [new(LgId, @"\\.\DISPLAY5", "LG ULTRAGEAR", false)]
            :
            [
                new("int", @"\\.\DISPLAY1", "", true),
                new(LgId, @"\\.\DISPLAY5", "LG ULTRAGEAR", false)
            ];
        public int GetDisplayRefreshRate(string? displayId) =>
            displayId == LgId ? ExternalRate : displayId is null ? GetDisplayRefreshRate() : 0;
        public bool SetDisplayRefreshRate(int hz, string? displayId)
        {
            if (displayId is null) return SetDisplayRefreshRate(hz);
            ExternalRequests.Add($"{hz}@lg");
            if (Accept) ExternalRate = hz;
            return Accept;
        }
        public List<int> GetSupportedRefreshRates(string? displayId) =>
            displayId == LgId ? new() { 60, 120, 144 } : displayId is null ? GetSupportedRefreshRates() : new();
        public new int GetDisplayRefreshRate() => PanelOff ? 0 : Rate;
        public new bool SetDisplayRefreshRate(int hz)
        {
            Requests.Add(hz);
            if (Accept) Rate = hz;
            return Accept;
        }
    }
}
