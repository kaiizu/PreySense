using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PreySense.Frontend.ViewModels;
using PreySense.Helpers;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
public class DisplayListDeferralTests
{
    private static readonly List<DisplayManager.DisplayTargetInfo> BuiltInOnly =
        [new DisplayManager.DisplayTargetInfo("int", @"\.\DISPLAY1", "", true)];

    [TestMethod]
    public void AHiddenDashboardKeepsItsDisplayListsUntilItIsShownAgain()
    {
        var vm = Create();
        vm.ApplyRefreshRateSnapshot(new(BuiltInOnly, null, [240, 120, 60], 240));
        var rates = vm.AvailableRefreshRates.ToList();

        // Advanced Optimus moved the panel to the dGPU while the window was hidden: fewer rates, new current.
        vm.SetDisplayListsDeferred(true);
        vm.ApplyRefreshRateSnapshot(new(BuiltInOnly, null, [240, 60], 60));
        CollectionAssert.AreEqual(rates, vm.AvailableRefreshRates.ToList());
        Assert.AreEqual("240 Hz", vm.SelectedRefreshRateOption);

        // The tray menu still offers what is live now.
        var tray = vm.TrayRefreshRateChoices();
        Assert.IsNotNull(tray);
        CollectionAssert.AreEqual(new[] { "240 Hz", "60 Hz" }, tray.Value.Options.ToArray());
        Assert.AreEqual(60, tray.Value.Current);

        vm.SetDisplayListsDeferred(false);
        CollectionAssert.AreEqual(new[] { "240 Hz", "60 Hz" }, vm.AvailableRefreshRates.ToArray());
        Assert.AreEqual("60 Hz", vm.SelectedRefreshRateOption);
    }

    private static MainViewModel Create()
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        Set(vm, "<AvailableRefreshRates>k__BackingField", new ObservableCollection<string>());
        Set(vm, "<AvailableDisplays>k__BackingField", new ObservableCollection<DisplayChoice>());
        Set(vm, "_dispatcher", Dispatcher.CurrentDispatcher);
        return vm;
    }

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
}
