using System;
using System.Drawing;
using PreySense.Mode;

namespace PreySense.Core.Services
{
    public enum PowerSourceKind
    {
        Unknown = -1,
        Battery = 0,
        Ac = 1
    }

    public readonly record struct HardwareTelemetry(
        int CpuTemp,
        int GpuTemp,
        int CpuRpm,
        int GpuRpm,
        int CpuFanMaxRpm,
        int GpuFanMaxRpm,
        float BatteryPercent,
        bool IsAcConnected,
        int BatteryDischargeRateMw,
        float? CpuPkgPowerWatts = null,
        PowerSourceKind PowerSource = PowerSourceKind.Ac
    );

    /// <summary>
    /// Unified hardware control and telemetry interface for PreySense.
    /// Cleanly isolates the UI from Acer WMI, NVAPI, ENEK HID, and CPU driver MSR specifics.
    /// </summary>
    public interface IHardwareService
    {
        // Power source state (live AC/battery transitions use Acer APGeEvent via TurboKeyWatcher)
        PowerSourceKind GetPowerSource();

        // Power Profiles
        byte CurrentPowerMode { get; }
        bool TryGetPowerMode(out byte mode) { mode = CurrentPowerMode; return true; }
        bool SetPowerMode(byte mode);
        bool EnsurePowerMode(byte mode) => SetPowerMode(mode);
        event EventHandler<byte>? PowerModeChanged;

        // Fan Control
        bool SetFanMode(byte cpuMode, byte gpuMode);
        bool SetFanSpeeds(byte cpuPercentage, byte gpuPercentage);
        bool SetStartupFanSpeeds(byte cpuPercentage, byte gpuPercentage) => SetFanSpeeds(cpuPercentage, gpuPercentage);
        /// <summary>
        /// True when changing Custom fan requests skips the firmware call (and its machine-wide SMI pause), so a
        /// curve can send every change instead of batching them.
        /// </summary>
        bool FanSpeedChangesAreCheap => false;
        /// <summary>Applies the Windows power mode saved for an Acer mode. Mocks change nothing.</summary>
        bool ApplyWindowsPowerMode(byte acerMode) => false;
        void InvalidateFanTargets() { }

        // Battery Control
        int GetBatteryChargeLimit();
        bool SetBatteryChargeLimit(int limitMode);

        // GPU Limits (power limits are governed via NVPCF / driver)
        int? GetGpuMuxMode();
        bool SetGpuMuxMode(int muxMode);
        bool IsBiosDiscreteGpuActive { get; }

        // NVIDIA Advanced Optimus (Dynamic Display Switch / DDS - Reboot-Free)
        bool IsDdsAvailable { get; }
        /// <summary>
        /// Windows reports the NVIDIA GPU in D0 (CM_POWER_DATA, no driver call). Passive refreshes skip the DDS
        /// read when it is false: checking DDS initializes the NVIDIA control-panel library. Mocks report awake.
        /// </summary>
        bool IsNvidiaGpuAwake() => true;
        void RefreshGpuAdapter() { }
        bool IsDdsSupported();
        Gpu.DdsStatus? GetDdsStatus();
        bool HasDdsBlockers();
        (bool Success, string Message) SetDdsMode(Gpu.DdsDisplayMode mode);

        // RGB Keyboard Lighting
        bool IsRgbAvailable => true;
        void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4);
        void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4, byte brightness);
        void SetRgbHardwareEffect(int mode, byte r, byte g, byte b, byte brightness, byte speed, byte direction);
        int? TryGetLightingDeviceBrightness(string deviceId) => null;

        // Cover / Top Logo Backlight
        bool IsCoverLightingAvailable => false;
        void SetCoverLogoLighting(int mode, Color color, byte brightness, byte speed, bool enabled = true);

        // Native WMI / platform system controls
        bool TryGetLcdOverdrive(out bool enabled) { enabled = false; return false; }
        bool TryGetLcdOverdriveForRestore(out bool enabled) => TryGetLcdOverdrive(out enabled);
        bool SetLcdOverdrive(bool enable);
        void SetKbdBacklightTimeoutSeconds(int seconds);
        bool TryGetKeyboardBacklightStatus(out PreySense.Core.Hardware.AcerEcHidBacklight.Status status) { status = default; return false; }
        void NoteKeyboardBrightness(byte brightness) { }
        int GetUsbChargingLevel();
        int GetUsbChargingLevelForRestore() => GetUsbChargingLevel();
        void SetUsbChargingLevel(int percent);

        // Display & Vision. The parameterless members target the built-in panel.
        int GetDisplayRefreshRate();
        bool SetDisplayRefreshRate(int hz);
        System.Collections.Generic.List<int> GetSupportedRefreshRates();

        // A display id from GetActiveDisplays(); null is the built-in panel.
        System.Collections.Generic.IReadOnlyList<PreySense.Helpers.DisplayManager.DisplayTargetInfo> GetActiveDisplays() =>
            System.Array.Empty<PreySense.Helpers.DisplayManager.DisplayTargetInfo>();
        int GetDisplayRefreshRate(string? displayId) => displayId is null ? GetDisplayRefreshRate() : 0;
        bool SetDisplayRefreshRate(int hz, string? displayId) => displayId is null && SetDisplayRefreshRate(hz);
        System.Collections.Generic.List<int> GetSupportedRefreshRates(string? displayId) =>
            displayId is null ? GetSupportedRefreshRates() : new();

    }
}
