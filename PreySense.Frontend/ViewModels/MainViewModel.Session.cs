using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using PreySense.Core.Driver;
using PreySense.Core.Hardware;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Helpers;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels
{
    public partial class MainViewModel
    {
        private bool _sessionHooksAttached;
        private bool _isRestoringSession;
        private readonly TaskCompletionSource _applicationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _startupRestoreCancellation = new();
        internal void NotifyApplicationReady() => _applicationReady.TrySetResult();

        private void AttachSessionLifecycleHooks()
        {
            if (_sessionHooksAttached)
                return;

            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            SystemEvents.SessionEnding += OnSessionEnding;
            _sessionHooksAttached = true;
        }

        private void DetachSessionLifecycleHooks()
        {
            if (!_sessionHooksAttached)
                return;

            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            _sessionHooksAttached = false;
        }

        private void LoadSessionPreferences(PreySense.Core.Configuration.PreySenseConfig? initialConfig = null)
        {
            try
            {
                var cfg = initialConfig ?? PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent();

                _suppressPowerProfile = true;
                IsAutoRefreshRateEnabled = cfg.Display.AutoRefreshRate;
                IsBatteryLimitEnabled = cfg.Battery.ChargeLimitEnabled;
                _usbChargingCutoffPercent = cfg.Battery.UsbPowerOffChargingCutoffPercent;

                if (cfg.Session.AcPowerMode is 0 or 1 or 4 or 5 or 6)
                    AcPowerModeIndex = ProfileManager.SourceProfileIndex(cfg.Session.AcPowerMode);
                BatteryPowerModeIndex = cfg.Session.BatteryPowerMode is 0 or 1 or 4 or 5 or 6
                    ? ProfileManager.SourceProfileIndex(cfg.Session.BatteryPowerMode)
                    : ProfileManager.SourceProfileIndex(ProfileManager.DefaultBatterySourceMode);

                // Start from the current source preference, never the previous session's mode.
                try
                {
                    var source = _hw.GetPowerSource();
                    if (source != PowerSourceKind.Unknown)
                    {
                        UpdatePowerSourceState(source);
                        ActivePowerMode = source == PowerSourceKind.Battery
                            ? ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex)
                            : ProfileManager.SourceProfileMode(AcPowerModeIndex);
                        UpdateModeName(ActivePowerMode);
                    }
                }
                catch (Exception ex) { AppLogger.Log($"Startup power source unavailable: {ex.Message}"); }

                _suppressPowerProfile = false;
            }
            catch (Exception ex)
            {
                _suppressPowerProfile = false;
                AppLogger.Log($"LoadSessionPreferences: {ex.Message}");
            }
        }

        private readonly object _sessionPersistGate = new();
        private Task _sessionPersistChain = Task.CompletedTask;

        public void PersistSessionSettings(bool includeLighting = false)
        {
            if (_disposed || _isRestoringSession)
                return;

            PersistSessionSettingsSnapshot(
                (byte)ActivePowerMode,
                IsAutoRefreshRateEnabled,
                IsBatteryLimitEnabled,
                ProfileManager.SourceProfileMode(AcPowerModeIndex),
                ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex));

            if (includeLighting)
                SaveLightingSettings();
        }

        internal void QueuePersistSessionSettings(bool includeLighting = false)
        {
            if (_disposed || _isRestoringSession)
                return;

            byte activeMode = (byte)ActivePowerMode;
            bool autoRefresh = IsAutoRefreshRateEnabled;
            bool batteryLimit = IsBatteryLimitEnabled;
            byte acMode = ProfileManager.SourceProfileMode(AcPowerModeIndex);
            byte batteryMode = ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex);

            lock (_sessionPersistGate)
            {
                _sessionPersistChain = _sessionPersistChain.ContinueWith(
                    _ => PersistSessionSettingsSnapshot(activeMode, autoRefresh, batteryLimit, acMode, batteryMode),
                    System.Threading.CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }

            if (includeLighting)
                SaveLightingSettings();
        }

        internal void DrainSessionPersistence()
        {
            Task pending;
            lock (_sessionPersistGate)
                pending = _sessionPersistChain;
            try { pending.GetAwaiter().GetResult(); }
            catch { }
        }

        private static void PersistSessionSettingsSnapshot(
            byte activePowerMode,
            bool autoRefreshRate,
            bool batteryChargeLimitEnabled,
            byte acPowerMode,
            byte batteryPowerMode)
        {
            try
            {
                PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg =>
                {
                    cfg.Session.ActivePowerMode = activePowerMode;
                    cfg.Display.AutoRefreshRate = autoRefreshRate;
                    cfg.Battery.ChargeLimitEnabled = batteryChargeLimitEnabled;
                    cfg.Session.AcPowerMode = acPowerMode;
                    cfg.Session.BatteryPowerMode = batteryPowerMode;
                });
            }
            catch (Exception ex)
            {
                AppLogger.Log($"PersistSessionSettings: {ex.Message}");
            }
        }


        private async Task InitializeSessionAsync()
        {
            await _applicationReady.Task;
            if (_disposed) return;
            await RestoreSessionSettingsAsync("startup");
            if (_disposed) return;
            _ = ApplyStartupLightingAsync();
            await _dispatcher.InvokeAsync(InitializeGameMode);
            if (_disposed || _hw is MockHardwareService) return;
            _ = RestoreDeferredStartupSettingsAsync(_startupRestoreCancellation.Token);
        }

        private async Task RestoreDeferredStartupSettingsAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6), token);
                if (_disposed || token.IsCancellationRequested) return;
                _ = RefreshStartupPreferenceAsync();
                await RunStartupSettingAsync(async () =>
                {
                    await InitializeHardwareDiscoveryAsync();
                    await InitializeLcdOverdriveAsync(PreySense.Core.Configuration.ConfigurationService.Instance);
                });

                await Task.Delay(TimeSpan.FromSeconds(5), token);
                await RunStartupSettingAsync(() =>
                {
                    if (_currentPowerSource == PowerSourceKind.Unknown) return Task.CompletedTask;
                    int chargeLimit = IsBatteryLimitEnabled ? 1 : 0;
                    return Task.Run(() => _hw.SetBatteryChargeLimit(chargeLimit), token);
                });

                await Task.Delay(TimeSpan.FromSeconds(4), token);
                await RunStartupSettingAsync(() =>
                {
                    if (_currentPowerSource == PowerSourceKind.Unknown) return Task.CompletedTask;
                    int cutoff = _usbChargingCutoffPercent;
                    return Task.Run(() => ApplyUsbChargingCutoff(cutoff, onlyIfChanged: true), token);
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }

            async Task RunStartupSettingAsync(Func<Task> apply)
            {
                if (!await TryEnterModeSwitchGateAsync()) return;
                try
                {
                    token.ThrowIfCancellationRequested();
                    await apply();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLogger.Error($"Deferred startup setting failed: {ex.Message}");
                }
                finally { ExitModeSwitchGate(); }
            }
        }

        public async Task RestoreSessionSettingsAsync(string reason)
        {
            if (_disposed)
                return;

            bool gateHeld = false;
            try
            {
                if (!await TryEnterModeSwitchGateAsync()) return;
                gateHeld = true;
                _isRestoringSession = true;
                AppLogger.Log($"Restoring PreySense session settings ({reason}).");
                bool isStartup = string.Equals(reason, "startup", StringComparison.OrdinalIgnoreCase);
                byte mode = ActivePowerMode;
                PowerSourceKind source = PowerSourceKind.Unknown;
                string restoreWarning = string.Empty;
                await Task.Run(() =>
                {
                    try
                    {
                        source = _hw.GetPowerSource();
                    }
                    catch
                    {
                    }

                    if (source == PowerSourceKind.Unknown)
                    {
                        restoreWarning = "Power source: —. Source-specific settings were not applied.";
                        return;
                    }
                    mode = source == PowerSourceKind.Battery
                        ? ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex)
                        : ProfileManager.SourceProfileMode(AcPowerModeIndex);

                    (mode, restoreWarning) = ApplyPersistedHardwareSettings(mode, isStartup);
                    if (isStartup)
                        ApplyStartupBatteryRefreshRate();
                });

                if (source != PowerSourceKind.Unknown && !isStartup)
                {
                    await ApplySavedLightingAsync();
                    await Task.Run(() => _hw.SetKbdBacklightTimeoutSeconds(KbdTimeoutSeconds));
                }

                if (string.Equals(reason, "resume", StringComparison.OrdinalIgnoreCase) && OverlayBridge.ShouldRun)
                    await _dispatcher.InvokeAsync(OverlayBridge.StartIfNeeded);

                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed)
                        return;
                    UpdatePowerSourceState(source);
                    ActivePowerMode = mode;
                    UpdateModeName(mode);
                    NotifyModeSelectionsChanged();
                    if (source == PowerSourceKind.Unknown) { DiagnosticMessage = restoreWarning; return; }
                    if (!isStartup) ScheduleHotkeyLightingRestoreAfterModeSwitch();
                    bool onAc = source == PowerSourceKind.Ac;
                    _lastAcState = onAc;
                    ApplyAutoRefreshForPower(onAc);
                    DiagnosticMessage = isStartup
                        ? "Saved settings applied."
                        : "Saved settings reapplied after wake.";
                    if (!string.IsNullOrEmpty(restoreWarning))
                        DiagnosticMessage = "Some settings could not be restored: " + restoreWarning;
                });
            }
            catch (Exception ex)
            {
                AppLogger.Log($"RestoreSessionSettingsAsync ({reason}): {ex.Message}");
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed) DiagnosticMessage = $"Could not restore settings: {ex.Message}";
                });
            }
            finally
            {
                if (gateHeld)
                {
                    _isRestoringSession = false;
                    ExitModeSwitchGate();
                }
            }
            if (!_disposed && string.Equals(reason, "resume", StringComparison.OrdinalIgnoreCase) && _gameLaunchWatcher != null)
                await _gameLaunchWatcher.RecheckForegroundAfterResumeAsync();
        }

        private (byte Mode, string Warning) ApplyPersistedHardwareSettings(byte mode, bool isStartup)
        {
            var failures = new System.Collections.Generic.List<string>();
            var restored = RestoreSavedPowerMode(mode, onlyIfModeChanged: isStartup);
            if (!restored.Success) failures.Add("Power profile: " + restored.Status);
            bool modeConfirmed = _hw.TryGetPowerMode(out byte confirmedMode);
            if (modeConfirmed) mode = confirmedMode;
            int tau = TauForMode(mode);
            if (_dispatcher == null || _dispatcher.CheckAccess()) TauSeconds = tau;
            else _ = _dispatcher.BeginInvoke(() => TauSeconds = tau);
            if (!ApplyCpuBoostForMode(mode)) failures.Add("CPU boost could not be applied by Windows");
            mode = RestoreFanModeForConfirmedMode(modeConfirmed ? mode : null, isStartup) ?? mode;

            if (!isStartup)
            {
                _hw.SetBatteryChargeLimit(IsBatteryLimitEnabled ? 1 : 0);
                try { ApplyUsbChargingCutoff(_usbChargingCutoffPercent); }
                catch (Exception ex) { failures.Add(ex.Message); }
                ApplyPersistedLcdOverdrive();
            }
            string warning = string.Join("; ", failures);
            if (failures.Count > 0) AppLogger.Log("Settings restore partial: " + warning);
            return (mode, warning);
        }

        private void ApplyStartupBatteryRefreshRate()
        {
            if (!IsAutoRefreshRateEnabled)
                return;

            bool onBattery = false;
            int hz = 0;
            try
            {
                onBattery = _hw.GetPowerSource() == PowerSourceKind.Battery;
                hz = _hw.GetDisplayRefreshRate();
            }
            catch
            {
                return;
            }

            // hz is 0 while the built-in panel is off: leave external monitors alone.
            if (onBattery && hz > 0 && hz != 60)
                _hw.SetDisplayRefreshRate(60);
        }

        private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume)
                return;

            PreySense.Core.Services.CpuUsageMonitor.InvalidateBaseline();
            PreySense.Core.Services.TelemetryCoordinator.InvalidateCurrentSnapshot();
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            PreySense.Helpers.DisplayManager.InvalidateDisplayGpuNameCache();
            TriggerDisplayStateRefresh();

            _ = (_dispatcher ?? App.Current?.Dispatcher)?.InvokeAsync(async () =>
            {
                if (_disposed)
                    return;
                await RestoreSessionSettingsAsync("resume");
            });
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            PersistSessionSettings();
        }
    }
}
