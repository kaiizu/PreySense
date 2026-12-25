using System;
using System.Drawing;
using PreySense.Battery;
using PreySense.Core.Hardware;
using PreySense.Core.Services;
using PreySense.Gpu;
using PreySense.Helpers;
using PreySense.Mode;
using PreySense.Rgb;

namespace PreySense.Frontend.Services
{
    public sealed class ProductionHardwareService : IHardwareService, ITelemetrySources, IExtendedLightingHardware, IDisposable
    {
        private readonly WmiController _wmi;
        private readonly BatteryPowerReader _batteryPowerReader = new();
        private readonly Lazy<CustomLightingEffectsEngine> _lightingEngine;
        private readonly Lazy<int?> _memorySpeed = new(ReadMemorySpeed);
        private readonly Lazy<Phn16_73EcTelemetry?> _ecTelemetry = new(Phn16_73EcTelemetry.ForThisMachine);
        private int _kbdTimeoutSeconds;

        public event EventHandler<byte>? PowerModeChanged;

        public byte CurrentPowerMode
        {
            get
            {
                if (_wmi.TryGetPowerProfile(out byte mode))
                    return mode;
                return byte.MaxValue; // Unavailable, never claim a hardware mode.
            }
        }

        private NvidiaGpuControl Gpu => NvidiaGpuControl.Shared;
        public bool TryGetPowerMode(out byte mode) => _wmi.TryGetPowerProfile(out mode);
        public CustomLightingEffectsEngine LightingEngine => _lightingEngine.Value;
        public WmiController Wmi => _wmi;

        public ProductionHardwareService()
        {
            _wmi = new WmiController();
            _lightingEngine = new Lazy<CustomLightingEffectsEngine>(() =>
            {
                var engine = new CustomLightingEffectsEngine(_wmi);
                engine.SetIdleTimeoutSeconds(_kbdTimeoutSeconds);
                _wmi.AttachLightingEngine(engine);
                return engine;
            }, true);
            // Force attach before any WMI lighting path can lazy-create a second engine.
            _ = LightingEngine;
            // Hardwired Acer targets: probe HID/EC once at process start, never again.
            _ = _wmi.OemLighting.Discover();
            TelemetryCoordinator.ConfigureMetricSampler(SampleTelemetrySnapshot);
        }

        public PowerSourceKind GetPowerSource() => _wmi.ReadPowerSource();

        private TelemetrySnapshot SampleTelemetrySnapshot(TelemetryMetrics requested, bool fanOnly) =>
            TelemetryCollector.Read(requested, this, fanOnly);

        CpuTelemetrySnapshot? ITelemetrySources.ReadCpuUsage() => CpuUsageMonitor.GetSnapshot(aggregateOnly: true);
        int? ITelemetrySources.ReadCpuTemperature() =>
            _ecTelemetry.Value?.ReadCpuTemperature() ?? CpuDriverRuntime.Telemetry?.ReadPackageTemperature();
        float? ITelemetrySources.ReadCpuVoltage() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadCoreVoltageVid();
        float? ITelemetrySources.ReadCpuPower() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadPackagePowerWatts();
        ulong? ITelemetrySources.ReadCpuThrottleReasons() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadPackageThrottleReasons();
        int? ITelemetrySources.ReadRamSpeed() => _memorySpeed.Value;
        /// <summary>Display whose driving GPU the main window reports (null = built-in panel). Set by the monitor selector.</summary>
        public string? DisplayGpuTarget { get; set; }
        string? ITelemetrySources.ReadDisplayGpuName() => DisplayManager.GetDisplayGpuName(DisplayGpuTarget);
        BatteryPowerReading? ITelemetrySources.ReadBatteryPower() => _batteryPowerReader.Read();
        NvidiaGpuControl.Metrics ITelemetrySources.ReadGpu(TelemetryMetrics metrics)
        {
            // Temperature alone comes from the EC, so the NVIDIA device is not looked at. Fan control, the tray
            // icons and the graph history ask for it every second, and the per-second display-device query
            // stopped NVIDIA's Automatic mode from moving the panel back to the iGPU after a game (issue #95).
            if ((metrics & TelemetryMetrics.Gpu) == TelemetryMetrics.GpuTemperature && _ecTelemetry.Value is { } ecOnly)
            {
                // Release an NVML session the dashboard or Power window opened, so the dGPU can still sleep (RTD3).
                NvmlHelper.Shutdown();
                return new NvidiaGpuControl.Metrics(false, ecOnly.ReadGpuTemperature(), null, null, null, null, null, null, null);
            }
            // Read Windows' cached power data before touching NVAPI/NVML or even
            // constructing the GPU client. Missing/asleep adapters remain asleep.
            if (DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") != 1)
            {
                NvmlHelper.Shutdown();
                return default;
            }
            var ec = (metrics & TelemetryMetrics.GpuTemperature) != 0 ? _ecTelemetry.Value : null;
            return Gpu.ReadMetrics(metrics, ec is null ? null : ec.ReadGpuTemperature);
        }

        CpuClockSnapshot ITelemetrySources.ReadCpuClockSnapshot(TelemetryMetrics requested) => ReadDriverClocks(requested);

        private static CpuClockSnapshot ReadDriverClocks(TelemetryMetrics requested)
        {
            bool active = (requested & TelemetryMetrics.CpuClock) != 0;
            bool effective = (requested & TelemetryMetrics.CpuEffectiveClock) != 0;
            if (!active && !effective) return default;
            var sample = PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.SampleTopologyClocks(includeEffective: effective);
            if (sample is not { } clocks) return default;
            static int? Max(int? a, int? b) => a.HasValue && b.HasValue ? Math.Max(a.Value, b.Value) : a ?? b;
            return new(active ? clocks.PCoreActiveMhz : null, active ? clocks.ECoreActiveMhz : null,
                active ? Max(clocks.PCoreActiveMhz, clocks.ECoreActiveMhz) : null,
                effective ? Max(clocks.PCoreEffectiveMhz, clocks.ECoreEffectiveMhz) : null);
        }

        (int? Performance, int? Efficiency) ITelemetrySources.ReadCpuClocks()
        {
            var clocks = ReadDriverClocks(TelemetryMetrics.CpuClock);
            return (clocks.PerformanceMhz, clocks.EfficiencyMhz);
        }

        (int? ActiveMhz, int? EffectiveMhz) ITelemetrySources.ReadCpuActiveEffectiveClocks()
        {
            var clocks = ReadDriverClocks(TelemetryMetrics.CpuClock | TelemetryMetrics.CpuEffectiveClock);
            return (clocks.ActiveMhz, clocks.EffectiveMhz);
        }

        (int? Pl1Watts, int? Pl2Watts) ITelemetrySources.ReadCpuPowerLimits()
        {
            var backend = PreySense.Core.Hardware.CpuDriverRuntime.Backend;
            var controller = PreySense.Core.Hardware.CpuDriverRuntime.PowerLimits;
            if (backend is null || controller is null || !backend.TryReadMchbar(out ulong mchbar))
                return default;

            var snap = controller.ReadMmioPowerLimits(mchbar);
            if (snap is not { Success: true })
                return default;

            return (snap.Pl1Watts > 0 ? snap.Pl1Watts : null, snap.Pl2Watts > 0 ? snap.Pl2Watts : null);
        }

        (int? Percent, int? UsedMb) ITelemetrySources.ReadRamUsage()
        {
            var memory = SystemMemoryMonitor.GetMemoryInfo();
            return (memory?.UsedPercent, memory?.UsedMb);
        }

        (int? Cpu, int? Gpu) ITelemetrySources.ReadFanRpms(bool cpu, bool gpu)
        {
            var (cpuRpm, gpuRpm) = _ecTelemetry.Value?.ReadFanRpms(cpu, gpu) ?? default;
            bool readCpuWmi = cpu && !cpuRpm.HasValue;
            bool readGpuWmi = gpu && !gpuRpm.HasValue;
            if (readCpuWmi || readGpuWmi)
            {
                var fans = _wmi.ReadThermalSensors(includeTemperatures: false, readCpuRpm: readCpuWmi, readGpuRpm: readGpuWmi);
                cpuRpm ??= fans.CpuRpm >= 0 ? fans.CpuRpm : null;
                gpuRpm ??= fans.GpuRpm >= 0 ? fans.GpuRpm : null;
            }
            return (cpuRpm, gpuRpm);
        }

        private static int? ReadMemorySpeed()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT ConfiguredClockSpeed FROM Win32_PhysicalMemory");
                using var results = searcher.Get();
                foreach (System.Management.ManagementObject module in results)
                {
                    using (module)
                        if (module["ConfiguredClockSpeed"] is uint speed && speed > 0) return (int)speed;
                }
            }
            catch (System.Management.ManagementException) { }
            return null;
        }


        public void RefreshGpuAdapter()
        {
            DisplayManager.InvalidateDisplayGpuNameCache();
            NvidiaGpuControl.Shared.RefreshDevice();
        }

        public bool SetPowerMode(byte mode) => ApplyPowerMode(mode, onlyIfChanged: false);

        public bool EnsurePowerMode(byte mode) => ApplyPowerMode(mode, onlyIfChanged: true);

        private bool ApplyPowerMode(byte mode, bool onlyIfChanged)
        {
            bool ok = onlyIfChanged ? _wmi.EnsurePowerMode(mode) : _wmi.SetPowerMode(mode);
            if (ok)
            {
                PowerModeChanged?.Invoke(this, mode);
            }
            return ok;
        }

        public bool SetFanMode(byte cpuMode, byte gpuMode)
        {
            return _wmi.SetFanControl(cpuMode);
        }

        public bool SetFanSpeeds(byte cpuPercentage, byte gpuPercentage)
        {
            return _wmi.SetFanControl(2, cpuPercentage, gpuPercentage);
        }

        public bool SetStartupFanSpeeds(byte cpuPercentage, byte gpuPercentage) =>
            _wmi.SetStartupFanSpeeds(cpuPercentage, gpuPercentage);
        public bool FanSpeedChangesAreCheap => WmiController.CustomFanSpeedChangesSkipFirmware;
        public bool ApplyWindowsPowerMode(byte acerMode) => WindowsPowerModeService.ApplyForMode(acerMode);

        public void InvalidateFanTargets() => _wmi.InvalidateFanTargets();

        public int GetBatteryChargeLimit()
        {
            return BatteryControl.GetBatteryLimit();
        }

        public bool SetBatteryChargeLimit(int limitMode)
        {
            return BatteryControl.SetBatteryLimit(_wmi, limitMode);
        }

        public bool IsNvidiaGpuAwake() => DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") == 1;

        public int? GetGpuMuxMode()
        {
            return _wmi.GetGpuMuxModeWmi();
        }

        public bool SetGpuMuxMode(int muxMode)
        {
            return _wmi.SetGpuMuxMode(muxMode);
        }

        public bool IsBiosDiscreteGpuActive
        {
            get
            {
                // BIOS dGPU only keeps the iGPU device node, but Windows reports it Off Line.
                return DeviceHelper.IsDiscreteGpuOnlyDisplay();
            }
        }

        public bool IsDdsAvailable => NvidiaDdsService.Instance.IsAvailable;
        public bool IsDdsSupported() => NvidiaDdsService.Instance.IsDdsSupported();
        public DdsStatus? GetDdsStatus() => NvidiaDdsService.Instance.GetStatus();
        public bool HasDdsBlockers() => NvidiaDdsService.Instance.HasBlockingApps();
        public (bool Success, string Message) SetDdsMode(DdsDisplayMode mode) => NvidiaDdsService.Instance.SetMode(mode);

        public bool IsRgbAvailable => _wmi.IsEnekRgbAvailable || _wmi.OemLighting.HasKeyboard;
        public System.Collections.Generic.IReadOnlyList<LightingDeviceInfo> DiscoverLightingDevices(bool refresh = false) =>
            _wmi.OemLighting.Discover(refresh: refresh);
        public int? TryGetLightingDeviceBrightness(string deviceId) =>
            _wmi.OemLighting.TryGetDeviceBrightness(deviceId);
        public void ApplyLightingDevice(string deviceId, PreySense.Core.Configuration.DeviceLightingConfig settings)
        {
            if (_wmi.OemLighting.Discover().Any(d => d.Id == deviceId && d.Kind == "Keyboard") && _lightingEngine.IsValueCreated)
                LightingEngine.StopAndWait();
            // The view model already resolved the shared palette for the confirmed mode.
            // Reading firmware again here can return the previous mode during a transition.
            _wmi.ApplyLightingDevice(deviceId, settings);
        }

        public void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4) =>
            SetRgbAllZones(z1, z2, z3, z4, _wmi.Brightness);

        public void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4, byte brightness)
        {
            LightingEngine.StopAndWait();
            _wmi.SetZoneColors([z1, z2, z3, z4], brightness);
        }

        public void SetRgbHardwareEffect(int mode, byte r, byte g, byte b, byte brightness, byte speed, byte direction)
        {
            LightingEngine.StopAndWait();
            _wmi.SetRgbMode(mode, r, g, b, brightness, speed, direction);
        }

        public bool IsCoverLightingAvailable => _wmi.IsCoverLogoHidAvailable;
        public void SetCoverLogoLighting(int mode, Color color, byte brightness, byte speed, bool enabled = true)
        {
            _wmi.SetLogoLighting(mode, color.R, color.G, color.B, brightness, speed, enabled);
        }

        // WMI / platform system controls
        public bool TryGetLcdOverdrive(out bool enabled) => _wmi.TryGetLcdOverdrive(out enabled);
        public bool TryGetLcdOverdriveForRestore(out bool enabled) => _wmi.TryGetLcdOverdriveForRestore(out enabled);
        public bool SetLcdOverdrive(bool enable)
        {
            return _wmi.SetLcdOverdrive(enable);
        }

        public void SetKbdBacklightTimeoutSeconds(int seconds)
        {
            _kbdTimeoutSeconds = Math.Max(0, seconds);
            bool softwareOwnsTimeout = _lightingEngine.IsValueCreated && LightingEngine.IsRunning && _kbdTimeoutSeconds > 0;
            // Animation frames reset the EC idle timer. While a software effect is running, keep the hardware timeout off.
            try { _wmi.SetLedTimeoutSeconds(softwareOwnsTimeout ? 0 : _kbdTimeoutSeconds); }
            finally
            {
                if (_lightingEngine.IsValueCreated)
                    LightingEngine.SetIdleTimeoutSeconds(_kbdTimeoutSeconds);
            }
        }

        public bool TryGetKeyboardBacklightStatus(out PreySense.Core.Hardware.AcerEcHidBacklight.Status status) =>
            _wmi.TryGetEcHidKeyboardStatus(out status);

        public void NoteKeyboardBrightness(byte brightness) => _wmi.NoteBrightness(brightness);

        public int GetUsbChargingLevel() => _wmi.GetUsbChargingLevel();
        public int GetUsbChargingLevelForRestore() => _wmi.GetUsbChargingLevelForRestore();
        public void SetUsbChargingLevel(int percent) => _wmi.SetUsbChargingLevel(percent);

        public int GetDisplayRefreshRate() => DisplayManager.GetCurrentRefreshRate();
        public bool SetDisplayRefreshRate(int hz) => DisplayManager.SetRefreshRate(hz);
        public System.Collections.Generic.List<int> GetSupportedRefreshRates() => DisplayManager.GetSupportedRefreshRates();
        public System.Collections.Generic.IReadOnlyList<DisplayManager.DisplayTargetInfo> GetActiveDisplays() => DisplayManager.GetActiveDisplays();
        public int GetDisplayRefreshRate(string? displayId) => DisplayManager.GetCurrentRefreshRate(displayId);
        public bool SetDisplayRefreshRate(int hz, string? displayId) => DisplayManager.SetRefreshRate(hz, displayId);
        public System.Collections.Generic.List<int> GetSupportedRefreshRates(string? displayId) => DisplayManager.GetSupportedRefreshRates(displayId);




        public void Dispose()
        {
            if (_lightingEngine.IsValueCreated)
                _lightingEngine.Value.Dispose();
            _batteryPowerReader.Dispose();
            _wmi.Dispose();
            TelemetryCoordinator.Reset();
            GC.SuppressFinalize(this);
        }
    }
}
