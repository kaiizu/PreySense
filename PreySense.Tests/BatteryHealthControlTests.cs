using System.Reflection;
using System.Runtime.CompilerServices;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Helpers;

namespace PreySense.Tests;

[TestClass]
public class BatteryHealthControlTests
{
    [TestMethod]
    public void ChargeLimitRequiresAnExplicitSuccessAndNoFirmwareError()
    {
        Assert.IsTrue(WmiController.IsBatteryModeAccepted((ushort)0, true));
        Assert.IsTrue(WmiController.IsBatteryModeAccepted((ushort)0, null));
        Assert.IsTrue(WmiController.IsBatteryModeAccepted(null, 0u));
        Assert.IsFalse(WmiController.IsBatteryModeAccepted(null, null));
        Assert.IsFalse(WmiController.IsBatteryModeAccepted((ushort)0, false));
        Assert.IsFalse(WmiController.IsBatteryModeAccepted((ushort)0, 1u));
        Assert.IsFalse(WmiController.IsBatteryModeAccepted((ushort)1, true));
    }

    [TestMethod]
    public async Task RejectedLimitLeavesTheVisibleSettingUnchanged()
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        using var gate = new SemaphoreSlim(1, 1);
        typeof(MainViewModel).GetField("_hw", flags)!.SetValue(vm, new RejectingBatteryHardware());
        typeof(MainViewModel).GetField("_modeSwitchGate", flags)!.SetValue(vm, gate);
        vm.IsBatteryLimitEnabled = false;
        vm.BatteryLimitPercent = 100;

        await vm.ToggleBatteryLimitAsync();

        Assert.IsFalse(vm.IsBatteryLimitEnabled);
        Assert.AreEqual(100, vm.BatteryLimitPercent);
        Assert.Contains("firmware did not confirm", vm.DiagnosticMessage);
    }

    private sealed class RejectingBatteryHardware : MockHardwareService, IHardwareService
    {
        public new bool SetBatteryChargeLimit(int mode) => false;
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void HealthModeIsReadIndependentlyOfCalibrationMode(int mode)
    {
        Assert.AreEqual(mode, WmiController.DecodeBatteryHealthMode(0x03, [0, 0], [(byte)mode, 1, 0, 0, 0]));
    }

    [TestMethod]
    public void UnknownOrInvalidReadbackCannotBeTreatedAsAnAppliedLimit()
    {
        byte[] disabled = [0, 0, 0, 0, 0];
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x02, [0, 0], disabled));
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x01, [1, 0], disabled));
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x01, [0, 1], disabled));
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x01, null, disabled));
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x01, [0, 0], null));
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x01, [0, 0], [0]));
        Assert.IsNull(WmiController.DecodeBatteryHealthMode(0x01, [0, 0], [0xFF, 0, 0, 0, 0]));
    }
}
