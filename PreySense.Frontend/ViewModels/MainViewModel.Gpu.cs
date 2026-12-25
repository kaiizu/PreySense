using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PreySense.Core.Driver;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Gpu;
using PreySense.Helpers;

namespace PreySense.Frontend.ViewModels
{
    public partial class MainViewModel
    {
        private int _gpuSwitchInProgress;
        private int _gpuDisplayRevision;

        // GPU Power Target & Driver Hardware Controls
        [ObservableProperty] private int? _gpuBasePowerWatts;



        [ObservableProperty] private string _gpuStateDescription = "—";
        [ObservableProperty] private string _activeGpuPowerCeiling = "—";
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGpuOptimusActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAutoActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuNvidiaOnlyActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuEnduranceActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuStandardActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuUltimateActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAdvancedOptimusActive))]
        private int _activeGpuMuxMode = -1; // 0 = Optimus (iGPU), 1 = Automatic (Auto DDS), 2 = NVIDIA GPU Only (dGPU)
        [ObservableProperty] private string _gpuMuxModeName = "—";
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGpuEnduranceActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuStandardActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuUltimateActive))]
        [NotifyPropertyChangedFor(nameof(GpuModeTileColumns))]
        [NotifyPropertyChangedFor(nameof(IsGpuOptimusActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAutoActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuNvidiaOnlyActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAdvancedOptimusActive))]
        [NotifyPropertyChangedFor(nameof(ShowDdsGpuTiles))]
        private bool _isBiosDiscreteGpuActive;

        public bool ShowDdsGpuTiles => !IsBiosDiscreteGpuActive;
        public int GpuModeTileColumns => IsBiosDiscreteGpuActive ? 2 : 4;

        // GPU selection flags (0=Optimus, 1=Automatic, 2=NVIDIA Only)
        public bool IsGpuEnduranceActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 0;
        public bool IsGpuStandardActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 1;
        public bool IsGpuUltimateActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 2;
        public bool IsGpuOptimusActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 0;
        public bool IsGpuAutoActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 1;
        public bool IsGpuNvidiaOnlyActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 2;
        public bool IsGpuAdvancedOptimusActive => ActiveGpuMuxMode == 2 && !IsBiosDiscreteGpuActive;
        partial void OnIsBiosDiscreteGpuActiveChanged(bool value)
        {
            if (value)
                GpuMuxModeName = "dGPU Only";
        }

        private DdsStatus? _lastDdsStatus;

        /// <param name="passive">
        /// Display-change, resume and window-shown refreshes. While Windows reports the dGPU asleep they keep the
        /// last known DDS state instead of reading it: the read initializes the NVIDIA control-panel library and can
        /// wake the GPU (upstream 3e29ddb, #108). Startup and explicit GPU operations always read live, so the mode
        /// is never left unknown.
        /// </param>
        private (bool biosDiscrete, DdsStatus? dds) ReadGpuDisplayState(bool passive = false)
        {
            try
            {
                if (_hw.IsBiosDiscreteGpuActive) return (true, null);
            }
            catch (Exception ex) { AppLogger.Error($"GPU topology read failed: {ex.Message}"); }

            var cached = Volatile.Read(ref _lastDdsStatus);
            if (passive && HasKnownDdsSelection(cached) && !_hw.IsNvidiaGpuAwake())
                return (false, cached);

            DdsStatus? dds = ReadLiveDdsStatus();
            if (HasKnownDdsSelection(dds)) Volatile.Write(ref _lastDdsStatus, dds);
            else if (passive && HasKnownDdsSelection(cached)) dds = cached;
            return (!HasKnownDdsSelection(dds) && ReadFirmwareDiscrete(), dds);
        }

        private DdsStatus? ReadLiveDdsStatus()
        {
            try { return _hw.IsDdsAvailable ? _hw.GetDdsStatus() : null; }
            catch (Exception ex)
            {
                AppLogger.Error($"GPU display status read failed: {ex.Message}");
                return null;
            }
        }

        // A firmware setting can be staged for the next boot. A known live
        // DDS selection takes precedence over it.
        internal static bool HasKnownDdsSelection(DdsStatus? dds) => DdsModeIndex(dds) != null;

        /// <summary>
        /// The mode the driver is in now (0 Optimus, 1 Automatic, 2 NVIDIA GPU Only), or null when unknown.
        /// KmdResponse is the kernel driver's answer to the last switch request, not part of the current state:
        /// on a PHN16-73 it stays 1 after the driver itself leaves Automatic (e.g. when an external monitor
        /// wired to the dGPU is connected) and for several seconds after a successful switch.
        /// </summary>
        internal static int? DdsModeIndex(DdsStatus? status) => status switch
        {
            { IsSupported: true, IsAutomatic: true } => 1,
            { IsSupported: true, ActiveMux: DdsActiveMux.dGPU } => 2,
            { IsSupported: true, ActiveMux: DdsActiveMux.Optimus } => 0,
            _ => null
        };

        /// <summary>
        /// A switch is confirmed when the driver reports the requested mode with no error, or when its
        /// state moved from another mode to the requested one (the driver may still report KmdResponse 1).
        /// </summary>
        internal static bool ReachedRequestedMode(DdsStatus? before, DdsStatus? after, DdsDisplayMode target) =>
            after?.Matches(target) == true
            || (DdsModeIndex(after) == (int)target && DdsModeIndex(before) != (int)target);

        private bool ReadFirmwareDiscrete()
        {
            try { return _hw.GetGpuMuxMode() == AcerWmi.GpuMux.Discrete; }
            catch (Exception ex)
            {
                AppLogger.Error($"Firmware GPU MUX read failed: {ex.Message}");
                return false;
            }
        }

        private void NotifyGpuSelectionsChanged()
        {
            OnPropertyChanged(nameof(ShowDdsGpuTiles));
            OnPropertyChanged(nameof(GpuModeTileColumns));
            OnPropertyChanged(nameof(IsGpuEnduranceActive));
            OnPropertyChanged(nameof(IsGpuStandardActive));
            OnPropertyChanged(nameof(IsGpuUltimateActive));
            OnPropertyChanged(nameof(IsGpuOptimusActive));
            OnPropertyChanged(nameof(IsGpuAutoActive));
            OnPropertyChanged(nameof(IsGpuNvidiaOnlyActive));
            OnPropertyChanged(nameof(IsGpuAdvancedOptimusActive));
        }

        private void ApplyDdsStatus(DdsStatus? status)
        {
            // Every applied live state (startup, mode switches, refreshes) feeds the passive-refresh cache.
            if (HasKnownDdsSelection(status)) Volatile.Write(ref _lastDdsStatus, status);
            if (IsBiosDiscreteGpuActive) return;
            ActiveGpuMuxMode = DdsModeIndex(status) ?? -1;
            GpuMuxModeName = GetGpuModeName(ActiveGpuMuxMode);
        }

        private static string GetGpuModeName(int mode) => mode switch
        {
            2 => "NVIDIA GPU Only",
            1 => "Automatic",
            0 => "Optimus",
            _ => "—"
        };

        private static void SaveGpuModePreference(int mode)
        {
            try
            {
                PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg =>
                {
                    cfg.Session.GpuModePreference = Math.Clamp(mode, 0, 2);
                });
            }
            catch { }
        }

        [RelayCommand]
        public async Task SetGpuMuxModeAsync(object? muxParam)
        {
            int muxVal = muxParam switch
            {
                int i => i,
                byte b => (int)b,
                string s when int.TryParse(s, out int parsed) => parsed,
                _ => -1
            };
            if (muxVal < 0 || muxVal > 2) return;

            if (IsBiosDiscreteGpuActive)
            {
                if (muxVal == 1)
                    await RestoreBiosAutomaticAsync();
                return;
            }

            await ApplyGpuMuxModeCoreAsync(muxVal, persistPreference: true);
        }

        private async Task ApplyGpuMuxModeCoreAsync(int muxVal, bool persistPreference)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _gpuSwitchInProgress, 1, 0) != 0)
            {
                DiagnosticMessage = "GPU mode switch already in progress.";
                return;
            }
            System.Threading.Interlocked.Increment(ref _gpuDisplayRevision);
            DiagnosticMessage = $"Switching GPU mode to {GetGpuModeName(muxVal)}...";
            IsBusy = true;
            try
            {
                using var hardwareLease = await HardwareOperationGate.EnterDisplaySwitchAsync();
                var current = await Task.Run(ReadLiveDdsStatus);
                if (!HasKnownDdsSelection(current) && await Task.Run(ReadFirmwareDiscrete))
                {
                    IsBiosDiscreteGpuActive = true;
                    if (muxVal == (int)DdsDisplayMode.Automatic)
                        await RestoreBiosAutomaticAsync();
                    else
                        DiagnosticMessage = "Select Auto and restart to leave firmware dGPU Only mode.";
                    return;
                }
                if (current?.IsSupported != true)
                {
                    DiagnosticMessage = "NVIDIA Advanced Optimus is not available.";
                    return;
                }
                var targetDdsMode = (DdsDisplayMode)muxVal;
                if (DdsModeIndex(current) == muxVal)
                {
                    // Auto may currently route through either GPU. Do not reset its MUX
                    // to the Optimus base or COMMIT an unchanged live driver preference.
                    ApplyDdsStatus(current);
                    if (persistPreference) SaveGpuModePreference(muxVal);
                    DiagnosticMessage = $"GPU mode already set to {GetGpuModeName(muxVal)}.";
                    return;
                }
                var prevRenderMode = System.Windows.Media.RenderOptions.ProcessRenderMode;
                try
                {
                    System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    if (System.Windows.Application.Current is App app &&
                        ReferenceEquals(_dispatcher, app.Dispatcher) &&
                        !_dispatcher.HasShutdownStarted)
                    {
                        await _dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    }
                    if (_hw is ProductionHardwareService) await Task.Run(NvmlHelper.Shutdown);
                    int panelHz = await Task.Run(ReadBuiltInRefreshRate);
                    var (ok, msg) = await Task.Run(() => _hw.SetDdsMode(targetDdsMode));
                    if (!ok)
                    {
                        ApplyDdsStatus(await Task.Run(() => _hw.GetDdsStatus()));
                        DiagnosticMessage = $"Could not switch GPU mode: {msg}";
                        return;
                    }
                    DdsStatus? confirmed = null;
                    for (int attempt = 0; attempt < 20; attempt++)
                    {
                        confirmed = await Task.Run(() => _hw.GetDdsStatus());
                        if (ReachedRequestedMode(current, confirmed, targetDdsMode)) break;
                        if (attempt < 19) await Task.Delay(250);
                    }
                    ApplyDdsStatus(confirmed);
                    if (!ReachedRequestedMode(current, confirmed, targetDdsMode))
                    {
                        bool blocked = await Task.Run(() => _hw.HasDdsBlockers());
                        DiagnosticMessage = blocked
                            ? "GPU switch blocked by an app. Close it and try again."
                            : "GPU mode change was not confirmed.";
                        return;
                    }
                    // Adapter handles acquired before re-enable may still be invalid.
                    await Task.Run(_hw.RefreshGpuAdapter);
                    if (persistPreference)
                        SaveGpuModePreference(muxVal);
                    DiagnosticMessage = $"GPU mode set to {GetGpuModeName(muxVal)}.";
                    ApplyRefreshRateSnapshot(await Task.Run(() =>
                    {
                        RestoreBuiltInRefreshRate(panelHz);
                        return ReadRefreshRateSnapshot();
                    }));
                }
                finally { System.Windows.Media.RenderOptions.ProcessRenderMode = prevRenderMode; }
            }
            catch (Exception ex) { DiagnosticMessage = $"GPU mode error: {ex.Message}"; }
            finally
            {
                IsBusy = false;
                CompleteGpuSwitchAndFlushPendingDisplayRefresh();
            }
        }

        [RelayCommand]
        public async Task SetBiosDiscreteGpuAsync()
        {
            if (IsBiosDiscreteGpuActive)
                return;

            await SetBiosGpuModeAsync(
                PreySense.Helpers.AcerWmi.GpuMux.Discrete,
                "Would you like to switch to dGPU Only mode and restart now?",
                "PreySense • Hardware Discrete GPU",
                " • Hardware Display MUX");
        }

        private Task RestoreBiosAutomaticAsync() => SetBiosGpuModeAsync(
            AcerWmi.GpuMux.Automatic, "Would you like to switch to Auto and restart now?",
            "PreySense • Auto", " • Auto");

        private async Task SetBiosGpuModeAsync(int muxMode, string message, string title, string subtitle)
        {
            if (!ConfirmGpuRestart(message, title, subtitle))
                return;

            IsBusy = true;
            try
            {
                bool ok = await Task.Run(() => _hw.SetGpuMuxMode(muxMode));
                if (ok)
                {
                    IsBiosDiscreteGpuActive = muxMode == PreySense.Helpers.AcerWmi.GpuMux.Discrete;
                    NotifyGpuSelectionsChanged();
                    DiagnosticMessage = "Restarting to apply the GPU mode...";
                    RestartToApplyGpuMode();
                }
                else
                {
                    DiagnosticMessage = "Could not set the GPU mode.";
                }
            }
            catch (Exception ex)
            {
                DiagnosticMessage = $"GPU mode error: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        private static bool ConfirmGpuRestart(string message, string title, string subtitle)
        {
            if (System.Windows.Application.Current is not App app || app.Dispatcher == null)
                return false;

            bool? dialogResult = false;
            void Show()
            {
                bool previousAutoHideSuppression = App.SuppressAutoHide;
                App.SuppressAutoHide = true;
                try
                {
                    var dialog = new Views.CustomModalDialog
                    {
                        Owner = app.MainWindow,
                        Title = title,
                        HeaderSubtitle = subtitle,
                        Message = message,
                        ConfirmText = "Apply & Restart Now"
                    };
                    dialogResult = dialog.ShowDialog();
                }
                finally
                {
                    App.SuppressAutoHide = previousAutoHideSuppression;
                }
            }

            if (app.Dispatcher.CheckAccess())
                Show();
            else
                app.Dispatcher.Invoke(Show);

            return dialogResult == true;
        }

        private static void RestartToApplyGpuMode()
        {
            // /t 0 and no comment. A delayed shutdown with /c opens a second Windows dialog.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/r /t 0 /f",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }


    }
}
