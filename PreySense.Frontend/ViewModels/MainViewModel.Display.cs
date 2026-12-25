using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PreySense.Frontend.Services;
using PreySense.Gpu;
using PreySense.Helpers;

namespace PreySense.Frontend.ViewModels
{
    /// <summary>A display offered by the monitor selector. A null id is the built-in panel.</summary>
    public sealed record DisplayChoice(string? Id, string Name)
    {
        // The app's ComboBox template renders items as text; never show the record dump.
        public override string ToString() => Name;
    }

    public partial class MainViewModel
    {
        // Display & Vision
        [ObservableProperty] private int _currentRefreshRate;
        [ObservableProperty] private bool _isAutoRefreshRateEnabled = false;
        [ObservableProperty] private bool _is60HzSupported = false;
        [ObservableProperty] private bool _is120HzSupported = false;
        [ObservableProperty] private bool _is240HzSupported;
        [ObservableProperty] private bool _isAutoRefreshRateVisible = true;
        /// <summary>False while the selected display is off (e.g. the built-in panel with the lid closed).</summary>
        [ObservableProperty] private bool _isRefreshRateControlAvailable = true;
        [ObservableProperty] private string? _refreshRateUnavailableText;

        // Monitor selector: shown only when an external display is active. Not persisted: every start
        // targets the built-in panel, so PreySense never retimes an external monitor on its own.
        public ObservableCollection<DisplayChoice> AvailableDisplays { get; } = new();
        [ObservableProperty] private DisplayChoice? _selectedDisplayChoice;
        [ObservableProperty] private bool _isDisplaySelectorVisible;
        /// <summary>Auto refresh rate only retimes the built-in panel; disabled while a monitor is selected.</summary>
        [ObservableProperty] private bool _isBuiltInDisplaySelected = true;
        private volatile string? _selectedDisplayId;
        private bool _isUpdatingDisplayChoices;

        internal const int RefreshRateConfirmSeconds = 15;
        /// <summary>Asks whether to keep a manual change: (newHz, previousHz) → keep. Replaceable in tests.</summary>
        internal Func<int, int, Task<bool>>? ConfirmRefreshRateChange { get; set; }

        public ObservableCollection<string> AvailableRefreshRates { get; } = new();
        [ObservableProperty] private string? _selectedRefreshRateOption;
        private bool _isUpdatingRefreshRateSelection = false;

        private readonly object _displaySettingsDebounceLock = new();
        private CancellationTokenSource? _displaySettingsDebounceCts;
        private static readonly int[] DisplayFollowUpDelaysMs = [5000, 10000];


        public bool Is240HzActive => CurrentRefreshRate == 240;
        public bool Is120HzActive => CurrentRefreshRate == 120;
        public bool Is60HzActive => CurrentRefreshRate == 60;

        private void NotifyRefreshRateChanged()
        {
            OnPropertyChanged(nameof(Is240HzActive));
            OnPropertyChanged(nameof(Is120HzActive));
            OnPropertyChanged(nameof(Is60HzActive));
        }

        /// <summary>Active displays plus the selected display's rates, read off the UI thread.</summary>
        internal sealed record RefreshRateSnapshot(
            IReadOnlyList<DisplayManager.DisplayTargetInfo> Displays, string? DisplayId, List<int>? Rates, int CurrentRate,
            bool AutoSelected = false);

        /// <summary>The selected monitor was picked because the built-in panel was off, not by the user.</summary>
        private volatile bool _displayAutoSelected;

        private const int RefreshRateReadAttempts = 5;
        internal static int RefreshRateRetryDelayMs = 250;

        internal RefreshRateSnapshot ReadRefreshRateSnapshot()
        {
            IReadOnlyList<DisplayManager.DisplayTargetInfo> displays = Array.Empty<DisplayManager.DisplayTargetInfo>();
            try { displays = _hw.GetActiveDisplays(); }
            catch (Exception ex) { AppLogger.Error($"Display enumeration failed: {ex.Message}"); }

            // A selected monitor that was unplugged falls back to the built-in panel.
            string? id = _selectedDisplayId;
            bool autoSelected = id != null && _displayAutoSelected;
            if (id != null && !displays.Any(d => !d.IsBuiltIn && d.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                (id, autoSelected) = (null, false);

            // "Second screen only": the built-in panel is off, so pick the active monitor instead of
            // leaving the selector empty. Once the panel is back, an automatic pick returns to it.
            bool builtInActive = displays.Count == 0 || displays.Any(d => d.IsBuiltIn);
            if (autoSelected && builtInActive)
                (id, autoSelected) = (null, false);
            if (id == null && !builtInActive && displays.FirstOrDefault(d => !d.IsBuiltIn) is { } external)
                (id, autoSelected) = (external.Id, true);

            List<int>? rates = null;
            int current = 0;
            try
            {
                // Right after a GPU route change Windows can briefly report no mode or a rate outside the list.
                for (int attempt = 0; ; attempt++)
                {
                    rates = _hw.GetSupportedRefreshRates(id);
                    current = _hw.GetDisplayRefreshRate(id);
                    if (displays.Count == 0 || (current > 1 && rates.Contains(current)) ||
                        attempt == RefreshRateReadAttempts - 1 || _disposed)
                        break;
                    Thread.Sleep(RefreshRateRetryDelayMs);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Display refresh rate read failed: {ex.Message}");
            }
            return new RefreshRateSnapshot(displays, id, rates, current, autoSelected);
        }

        // Set once the main window has been shown and then hidden. Upstream found on a PHN16S-71 that rebuilding
        // the refresh-rate ComboBox of a hidden, already realized window keeps NVIDIA Advanced Optimus from moving
        // the panel back to the iGPU after a game (#95), so while hidden only the state is kept and the lists wait.
        private bool _displayListsDeferred;
        private RefreshRateSnapshot? _pendingRefreshRateSnapshot;

        internal void SetDisplayListsDeferred(bool deferred)
        {
            _displayListsDeferred = deferred;
            if (deferred || _pendingRefreshRateSnapshot is not { } pending) return;
            _pendingRefreshRateSnapshot = null;
            ApplyRefreshRateSnapshot(pending);
        }

        internal static string[] RefreshRateOptions(IEnumerable<int>? supportedRates, int currentRate)
        {
            var rates = (supportedRates ?? []).Distinct().ToList();
            if (currentRate > 0 && !rates.Contains(currentRate)) rates.Add(currentRate);
            return rates.OrderByDescending(r => r).Select(r => $"{r} Hz").ToArray();
        }

        /// <summary>Refresh-rate choices for the tray menu, including state that arrived while the window was hidden.</summary>
        internal (IReadOnlyList<string> Options, int Current)? TrayRefreshRateChoices()
        {
            if (_pendingRefreshRateSnapshot is { } pending)
            {
                var options = RefreshRateOptions(pending.Rates, pending.CurrentRate);
                return options.Length > 0 && pending.CurrentRate > 0 ? (options, pending.CurrentRate) : null;
            }
            return IsRefreshRateControlAvailable && AvailableRefreshRates.Count > 0
                ? (AvailableRefreshRates.ToList(), CurrentRefreshRate)
                : null;
        }

        internal void ApplyRefreshRateSnapshot(RefreshRateSnapshot snapshot)
        {
            _displayAutoSelected = snapshot.AutoSelected;
            if (_displayListsDeferred)
            {
                _pendingRefreshRateSnapshot = snapshot;
                _selectedDisplayId = snapshot.DisplayId;
                if (_hw is ProductionHardwareService production) production.DisplayGpuTarget = snapshot.DisplayId;
                return;
            }
            ApplyDisplayChoices(snapshot.Displays, snapshot.DisplayId);
            ApplyRefreshRateOptions(snapshot.Rates, snapshot.CurrentRate);
        }

        private void InitializeRefreshRates() => ApplyRefreshRateSnapshot(ReadRefreshRateSnapshot());

        private int ReadBuiltInRefreshRate()
        {
            try { return _hw.GetDisplayRefreshRate(null); }
            catch (Exception ex)
            {
                AppLogger.Error($"Could not read panel refresh rate before GPU switch: {ex.Message}");
                return 0;
            }
        }

        // Runs after a confirmed manual DDS switch while the caller holds the display switch lease.
        private void RestoreBuiltInRefreshRate(int previousHz)
        {
            if (previousHz <= 0) return;
            try
            {
                int currentHz = _hw.GetDisplayRefreshRate(null);
                if (currentHz <= 0 || currentHz == previousHz ||
                    !_hw.GetSupportedRefreshRates(null).Contains(previousHz))
                    return;

                if (!_hw.SetDisplayRefreshRate(previousHz, null))
                    AppLogger.Error($"Could not restore panel refresh rate to {previousHz} Hz after GPU switch.");
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Could not restore panel refresh rate after GPU switch: {ex.Message}");
            }
        }

        private void ApplyDisplayChoices(IReadOnlyList<DisplayManager.DisplayTargetInfo> displays, string? selectedId)
        {
            var choices = BuildDisplayChoices(displays);
            _isUpdatingDisplayChoices = true;
            try
            {
                if (!AvailableDisplays.SequenceEqual(choices))
                {
                    AvailableDisplays.Clear();
                    foreach (var choice in choices) AvailableDisplays.Add(choice);
                }
                _selectedDisplayId = selectedId;
                IsBuiltInDisplaySelected = selectedId is null;
                if (_hw is ProductionHardwareService production) production.DisplayGpuTarget = selectedId;
                SelectedDisplayChoice = AvailableDisplays.FirstOrDefault(c => c.Id == selectedId);
                IsDisplaySelectorVisible = displays.Any(d => !d.IsBuiltIn);
            }
            finally { _isUpdatingDisplayChoices = false; }
        }

        internal static List<DisplayChoice> BuildDisplayChoices(IReadOnlyList<DisplayManager.DisplayTargetInfo> displays)
        {
            var choices = new List<DisplayChoice>();
            var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var display in displays)
            {
                string name = display.IsBuiltIn
                    ? LocalizationService.Translate("Built-in display")
                    : string.IsNullOrWhiteSpace(display.Name) ? LocalizationService.Translate("External display") : display.Name;
                used[name] = used.TryGetValue(name, out int count) ? count + 1 : 1;
                if (used[name] > 1) name = $"{name} {used[name]}";
                choices.Add(new DisplayChoice(display.IsBuiltIn ? null : display.Id, name));
            }
            return choices;
        }

        partial void OnSelectedDisplayChoiceChanged(DisplayChoice? value)
        {
            if (_isUpdatingDisplayChoices || value == null) return;
            _displayAutoSelected = false;
            _selectedDisplayId = value.Id;
            IsBuiltInDisplaySelected = value.Id is null;
            if (_hw is ProductionHardwareService production) production.DisplayGpuTarget = value.Id;
            _ = RefreshSelectedDisplayRatesAsync();
        }

        private async Task RefreshSelectedDisplayRatesAsync()
        {
            var snapshot = await Task.Run(ReadRefreshRateSnapshot);
            if (_disposed) return;
            if (_dispatcher == null || _dispatcher.CheckAccess()) ApplyRefreshRateSnapshot(snapshot);
            else await _dispatcher.InvokeAsync(() => { if (!_disposed) ApplyRefreshRateSnapshot(snapshot); });
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            DisplayManager.InvalidateDisplayGpuNameCache();
            TriggerDisplayStateRefresh();
        }

        public void TriggerDisplayStateRefresh()
        {
            if (_disposed) return;
            var lockObj = _displaySettingsDebounceLock ?? this;
            lock (lockObj)
            {
                _displaySettingsDebounceCts?.Cancel();
                _displaySettingsDebounceCts?.Dispose();
                _displaySettingsDebounceCts = new CancellationTokenSource();
                var token = _displaySettingsDebounceCts.Token;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(300, token).ConfigureAwait(false);
                        if (token.IsCancellationRequested || _disposed) return;
                        await RefreshDisplayAndDdsStateAsync().ConfigureAwait(false);
                        // The NVIDIA driver can change the GPU mode on its own several seconds after a
                        // display change (it leaves Automatic once an external monitor on the dGPU is up),
                        // so read it again rather than keep showing the earlier state.
                        foreach (int delayMs in DisplayFollowUpDelaysMs)
                        {
                            await Task.Delay(delayMs, token).ConfigureAwait(false);
                            if (token.IsCancellationRequested || _disposed) return;
                            await RefreshDisplayAndDdsStateAsync().ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                });
            }
        }

        private void DisposeDisplaySettingsWatcher()
        {
            var lockObj = _displaySettingsDebounceLock ?? this;
            lock (lockObj)
            {
                _displaySettingsDebounceCts?.Cancel();
                _displaySettingsDebounceCts?.Dispose();
                _displaySettingsDebounceCts = null;
            }
        }

        private bool _pendingDisplayRefreshAfterSwitch;
        private int _displayReadGeneration;

        // A display change during a manual GPU switch is replayed once the switch ends instead of being lost.
        private bool ShouldDeferDisplayRefresh()
        {
            lock (_displaySettingsDebounceLock ?? this)
            {
                if (Volatile.Read(ref _gpuSwitchInProgress) == 0) return false;
                _pendingDisplayRefreshAfterSwitch = true;
                return true;
            }
        }

        private void CompleteGpuSwitchAndFlushPendingDisplayRefresh()
        {
            lock (_displaySettingsDebounceLock ?? this)
            {
                Volatile.Write(ref _gpuSwitchInProgress, 0);
                if (!_pendingDisplayRefreshAfterSwitch) return;
                _pendingDisplayRefreshAfterSwitch = false;
                if (!_disposed) TriggerDisplayStateRefresh();
            }
        }

        public async Task RefreshDisplayAndDdsStateAsync()
        {
            if (_disposed) return;
            int revision = Volatile.Read(ref _gpuDisplayRevision);
            if (ShouldDeferDisplayRefresh()) return;
            // An older read that finishes late must not overwrite a newer one.
            int readGeneration = Interlocked.Increment(ref _displayReadGeneration);

            var result = await Task.Run(() =>
            {
                var (biosDiscrete, dds) = ReadGpuDisplayState(passive: true);

                return (biosDiscrete, dds, display: ReadRefreshRateSnapshot());
            });

            if (_disposed || ShouldDeferDisplayRefresh() ||
                revision != Volatile.Read(ref _gpuDisplayRevision) ||
                readGeneration != Volatile.Read(ref _displayReadGeneration))
                return;

            if (_dispatcher == null || _dispatcher.CheckAccess())
            {
                ApplyDisplayAndDdsState(result, revision, readGeneration);
            }
            else
            {
                _ = _dispatcher.InvokeAsync(() => ApplyDisplayAndDdsState(result, revision, readGeneration));
            }
        }

        private void ApplyDisplayAndDdsState(
            (bool biosDiscrete, DdsStatus? dds, RefreshRateSnapshot display) result,
            int revision, int readGeneration)
        {
            if (_disposed || ShouldDeferDisplayRefresh() ||
                revision != Volatile.Read(ref _gpuDisplayRevision) ||
                readGeneration != Volatile.Read(ref _displayReadGeneration))
                return;

            bool wasBiosDiscrete = IsBiosDiscreteGpuActive;
            IsBiosDiscreteGpuActive = result.biosDiscrete;
            if (IsBiosDiscreteGpuActive)
                GpuMuxModeName = "dGPU Only";

            if (result.dds != null || wasBiosDiscrete)
            {
                ApplyDdsStatus(result.dds);
            }

            ApplyRefreshRateSnapshot(result.display);
        }

        private void UpdateLiveRefreshRate(int hz)
        {
            _isUpdatingRefreshRateSelection = true;
            try
            {
                CurrentRefreshRate = hz;
                string option = $"{hz} Hz";
                if (!AvailableRefreshRates.Contains(option)) AvailableRefreshRates.Add(option);
                SelectedRefreshRateOption = option;
                NotifyRefreshRateChanged();
            }
            finally { _isUpdatingRefreshRateSelection = false; }
        }

        private void ApplyRefreshRateOptions(List<int>? supportedRates, int hwRate)
        {
            try
            {
                if (supportedRates == null || supportedRates.Count == 0)
                    supportedRates = new List<int>();

                _isUpdatingRefreshRateSelection = true;
                CurrentRefreshRate = Math.Max(0, hwRate);

                string[] nextRates = RefreshRateOptions(supportedRates, CurrentRefreshRate);
                bool optionsChanged = !AvailableRefreshRates.SequenceEqual(nextRates);
                if (optionsChanged)
                {
                    AvailableRefreshRates.Clear();
                    foreach (string rate in nextRates)
                        AvailableRefreshRates.Add(rate);
                }

                IsRefreshRateControlAvailable = nextRates.Length > 0 && CurrentRefreshRate > 0;
                RefreshRateUnavailableText = IsRefreshRateControlAvailable
                    ? null
                    : LocalizationService.Translate(IsDisplaySelectorVisible
                        ? "The laptop screen is off. Choose a monitor to change its refresh rate."
                        : "The laptop screen is off. Refresh rate applies to the built-in screen only.");

                Is60HzSupported = supportedRates.Contains(60);
                Is120HzSupported = supportedRates.Contains(120);
                Is240HzSupported = supportedRates.Contains(240);

                string? selection = CurrentRefreshRate > 0 ? $"{CurrentRefreshRate} Hz" : null;
                bool selectionUnchanged = SelectedRefreshRateOption == selection;
                SelectedRefreshRateOption = selection;
                // Refilling the list clears the ComboBox selection even when the rate is the same.
                if (optionsChanged && selectionUnchanged)
                    OnPropertyChanged(nameof(SelectedRefreshRateOption));

                NotifyRefreshRateChanged();
            }
            finally
            {
                _isUpdatingRefreshRateSelection = false;
            }
        }

        // Selection changes never touch the display: keyboard navigation or a stray arrow key on the
        // closed dropdown must not switch modes. The view commits only a deliberate pick from the open list.

        /// <summary>A rate picked from the open dropdown. Applies it, then asks to keep it or reverts.</summary>
        public async Task CommitPickedRefreshRateAsync(string? option)
        {
            if (!TryParseRefreshRate(option, out int hz) || !IsRefreshRateControlAvailable)
            {
                RestoreRefreshRateSelection();
                return;
            }
            int previous = CurrentRefreshRate;
            if (hz == previous)
            {
                RestoreRefreshRateSelection();
                return;
            }

            // Pin the target: the revert must hit the same monitor even if the selector changes meanwhile.
            string? displayId = _selectedDisplayId;
            await SetRefreshRateOnAsync(hz, displayId);
            if (_disposed || CurrentRefreshRate != hz || previous <= 0 || displayId != _selectedDisplayId) return;

            bool keep;
            try { keep = ConfirmRefreshRateChange == null || await ConfirmRefreshRateChange(hz, previous); }
            catch (Exception ex)
            {
                AppLogger.Error($"Refresh rate confirmation failed: {ex.Message}");
                keep = false;
            }
            if (keep || _disposed) return;

            await SetRefreshRateOnAsync(previous, displayId);
            if (!_disposed && displayId == _selectedDisplayId && CurrentRefreshRate == previous)
                DiagnosticMessage = LocalizationService.Format("Display: reverted to {0} Hz", previous);
        }

        /// <summary>The dropdown closed without a pick (Escape / click away): show the live rate again.</summary>
        public void RestoreRefreshRateSelection() => UpdateLiveRefreshRate(CurrentRefreshRate);

        internal static bool TryParseRefreshRate(string? option, out int hz)
        {
            hz = 0;
            return !string.IsNullOrWhiteSpace(option)
                && int.TryParse(option.Replace("Hz", "", StringComparison.OrdinalIgnoreCase).Trim(), out hz)
                && hz > 0;
        }


        /// <summary>Applies a rate to the display selected in the monitor selector.</summary>
        [RelayCommand]
        public Task SetRefreshRateAsync(object? hzParam)
        {
            int hz = hzParam switch
            {
                int i => i,
                string s when int.TryParse(s.Replace("Hz", "").Trim(), out int parsed) => parsed,
                _ => 0
            };
            return hz <= 0 ? Task.CompletedTask : SetRefreshRateOnAsync(hz, _selectedDisplayId);
        }

        /// <summary>Applies a rate to one display (null = built-in). The UI follows only if it is the selected one.</summary>
        internal async Task SetRefreshRateOnAsync(int hz, string? displayId)
        {
            if (hz <= 0) return;
            bool shown() => displayId == _selectedDisplayId;
            try
            {
                using var hardwareLease = await PreySense.Core.Services.HardwareOperationGate.EnterDisplaySwitchAsync();
                var result = await Task.Run(() =>
                {
                    if (_hw.GetDisplayRefreshRate(displayId) == hz) return (applied: true, actual: hz);
                    bool applied = _hw.SetDisplayRefreshRate(hz, displayId);
                    int actual = _hw.GetDisplayRefreshRate(displayId);
                    return (applied, actual);
                });
                if (_disposed || !shown()) return;
                UpdateLiveRefreshRate(result.actual > 0 ? result.actual : CurrentRefreshRate);
                DiagnosticMessage = !result.applied
                    ? $"Display rejected {hz}Hz. Still at {CurrentRefreshRate}Hz."
                    : result.actual != hz
                        ? $"{hz}Hz was not confirmed. Still at {CurrentRefreshRate}Hz."
                        : $"Display: {hz}Hz";
            }
            catch (Exception ex)
            {
                if (_disposed || !shown()) return;
                UpdateLiveRefreshRate(CurrentRefreshRate);
                DiagnosticMessage = $"Could not change refresh rate: {ex.Message}";
            }
        }

        partial void OnIsAutoRefreshRateEnabledChanged(bool value)
        {
            if (_suppressPowerProfile || _isRestoringSession || _disposed)
                return;
            if (value)
                ApplyAutoRefreshForPower(IsAcConnected);
        }

        [RelayCommand]
        public void ToggleAutoRefreshRate()
        {
            IsAutoRefreshRateEnabled = !IsAutoRefreshRateEnabled;
            QueuePersistSessionSettings();
            DiagnosticMessage = IsAutoRefreshRateEnabled
                ? "Auto Refresh Rate: 60 Hz on battery, highest rate when plugged in"
                : "Auto Refresh Rate: Disabled";
        }

        /// <summary>Auto refresh rate always targets the built-in panel, whatever the selector shows.</summary>
        internal void ApplyAutoRefreshForPower(bool onExternalPower)
        {
            if (!IsAutoRefreshRateEnabled)
                return;
            _ = ApplyAutoRefreshForPowerAsync(onExternalPower);
        }

        internal async Task ApplyAutoRefreshForPowerAsync(bool onExternalPower)
        {
            List<int> rates;
            try { rates = await Task.Run(() => _hw.GetSupportedRefreshRates((string?)null)); }
            catch { return; }
            // Built-in panel off: never retime an external monitor.
            if (rates.Count == 0) return;
            int targetHz = onExternalPower ? rates.Max() : 60;
            await SetRefreshRateOnAsync(targetHz, null);
        }


    }
}
