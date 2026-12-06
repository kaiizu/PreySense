using System;
using CommunityToolkit.Mvvm.ComponentModel;
using PreySense.Battery;
using PreySense.Core.Services;
using PreySense.Frontend.Controls;
using PreySense.Frontend.Services;

namespace PreySense.Frontend.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] private string _cpuTemperatureText = "—";
    [ObservableProperty] private string _gpuTemperatureText = "—";
    [ObservableProperty] private string _cpuFanText = "—";
    [ObservableProperty] private string _gpuFanText = "—";
    [ObservableProperty] private string _activeGpuDisplayMode = "—";
    [ObservableProperty] private string _batteryPowerText = "—";
    [ObservableProperty] private string _batteryStateText = "—";
    [ObservableProperty] private string _batteryPercentText = "—";
    [ObservableProperty] private double _batteryPercentValue;
    [ObservableProperty] private string _batteryGlyph = Glyphs.BatteryUnknown;
    [ObservableProperty] private BatteryPowerState _batteryPowerState = BatteryPowerState.Unavailable;
    [ObservableProperty] private string _cpuGraphText = "—";
    [ObservableProperty] private string _gpuGraphText = "—";
    /// <summary>The last minute of CPU and GPU temperature and usage, for the dashboard graphs.</summary>
    public TelemetrySeries CpuHistory => _cpuHistory ??= new();
    public TelemetrySeries GpuHistory => _gpuHistory ??= new();
    private TelemetrySeries? _cpuHistory, _gpuHistory;
    private volatile bool _mainWindowTelemetryVisible;
    private int _mainWindowTelemetryRevision;
    private int _latestUiSnapshotRevision;

    internal void SetMainWindowTelemetryVisible(bool visible)
    {
        if (_disposed) visible = false;
        if (_mainWindowTelemetryVisible == visible) return;
        _mainWindowTelemetryVisible = visible;
        SetDisplayListsDeferred(!visible);
        _mainWindowTelemetryRevision++;
        if (visible) TelemetryCoordinator.SnapshotAvailable += OnMainWindowTelemetrySnapshot;
        else TelemetryCoordinator.SnapshotAvailable -= OnMainWindowTelemetrySnapshot;
        TelemetryCoordinator.SetDemand(TelemetryDemand.MainWindow, visible);
        // The GPU mode can change while the window is hidden (driver or NVIDIA App); show the current one.
        if (visible) TriggerDisplayStateRefresh();
        // Reopening waits for a new shared sample rather than displaying stale readings.
        CpuTemperatureText = GpuTemperatureText = CpuFanText = GpuFanText = ActiveGpuDisplayMode =
            BatteryPowerText = BatteryStateText = BatteryPercentText = "—";
        BatteryPercentValue = 0;
        CpuGraphText = GpuGraphText = "—";
        if (!_keepGraphHistory)
        {
            CpuHistory.Clear();
            GpuHistory.Clear();
        }
        BatteryGlyph = Glyphs.BatteryUnknown;
        BatteryPowerState = BatteryPowerState.Unavailable;
    }

    private void OnMainWindowTelemetrySnapshot(TelemetrySnapshot snapshot)
    {
        if (!_mainWindowTelemetryVisible || _disposed || _dispatcher.HasShutdownStarted) return;
        _latestUiSnapshot = snapshot;
        int revision = System.Threading.Volatile.Read(ref _mainWindowTelemetryRevision);
        System.Threading.Volatile.Write(ref _latestUiSnapshotRevision, revision);
        if (System.Threading.Interlocked.Exchange(ref _telemetryUiUpdateQueued, 1) != 0) return;
        _dispatcher.BeginInvoke(() =>
        {
            System.Threading.Interlocked.Exchange(ref _telemetryUiUpdateQueued, 0);
            if (System.Threading.Volatile.Read(ref _latestUiSnapshotRevision) == _mainWindowTelemetryRevision)
                ApplyMainWindowTelemetry(_latestUiSnapshot);
        });
    }

    internal void ApplyMainWindowTelemetry(TelemetrySnapshot snapshot)
    {
        if (!_mainWindowTelemetryVisible || _disposed) return;
        static string Format(int? value, string unit) => value is >= 0 ? $"{value}{unit}" : "—";
        CpuTemperatureText = Format(snapshot.IsValid ? snapshot.CpuTemp : null, "°C");
        GpuTemperatureText = Format(snapshot.IsValid ? snapshot.GpuTemp : null, "°C");
        CpuFanText = Format(snapshot.IsValid ? snapshot.CpuRpm : null, " RPM");
        GpuFanText = Format(snapshot.IsValid ? snapshot.GpuRpm : null, " RPM");
        ActiveGpuDisplayMode = snapshot.IsValid && !string.IsNullOrWhiteSpace(snapshot.DisplayGpuName)
            ? snapshot.DisplayGpuName : "—";
        if (snapshot.IsValid)
        {
            var (cpuTemp, cpuUse, gpuTemp, gpuUse) = AppendGraphHistory(snapshot);
            CpuGraphText = GraphText(cpuTemp, cpuUse);
            GpuGraphText = GraphText(gpuTemp, gpuUse);
        }

        var battery = FormatBatteryTelemetry(snapshot.IsValid ? snapshot.BatteryPower : null);
        BatteryPowerText = battery.PowerText;
        BatteryStateText = battery.StateText;
        BatteryPercentText = battery.PercentText;
        BatteryPercentValue = battery.PercentValue;
        BatteryGlyph = battery.Glyph;
        BatteryPowerState = battery.State;
    }

    private (int? CpuTemp, int? CpuUse, int? GpuTemp, int? GpuUse) AppendGraphHistory(TelemetrySnapshot snapshot)
    {
        int? cpuTemp = snapshot.CpuTemp is > 0 ? snapshot.CpuTemp : null, gpuTemp = snapshot.GpuTemp is > 0 ? snapshot.GpuTemp : null;
        int? cpuUse = snapshot.CpuUsage is >= 0 ? snapshot.CpuUsage : null, gpuUse = snapshot.GpuUsage is >= 0 ? snapshot.GpuUsage : null;
        CpuHistory.Add(cpuTemp, cpuUse);
        GpuHistory.Add(gpuTemp, gpuUse);
        return (cpuTemp, cpuUse, gpuTemp, gpuUse);
    }

    // ---- Optional history while hidden (General.KeepGraphHistory) ----
    private bool _keepGraphHistory;

    private void StartGraphHistory()
    {
        _keepGraphHistory = PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent().General.KeepGraphHistory;
        if (!_keepGraphHistory) return;
        TelemetryCoordinator.SnapshotAvailable += OnGraphHistorySnapshot;
        TelemetryCoordinator.SetDemand(TelemetryDemand.GraphHistory, true);
    }

    private void StopGraphHistory()
    {
        if (!_keepGraphHistory) return;
        TelemetryCoordinator.SnapshotAvailable -= OnGraphHistorySnapshot;
        TelemetryCoordinator.SetDemand(TelemetryDemand.GraphHistory, false);
    }

    private void OnGraphHistorySnapshot(TelemetrySnapshot snapshot)
    {
        // While the window is visible its own handler records the readings.
        if (_mainWindowTelemetryVisible || _disposed || !snapshot.IsValid || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(() => { if (!_mainWindowTelemetryVisible && !_disposed) AppendGraphHistory(snapshot); });
    }

    /// <summary>"52°C · 12%", dropping whichever reading is missing.</summary>
    internal static string GraphText(int? temperature, int? usage) => (temperature, usage) switch
    {
        (int t, int u) => $"{t}°C · {u}%",
        (int t, null) => $"{t}°C",
        (null, int u) => $"{u}%",
        _ => "—"
    };

    internal readonly record struct BatteryDisplay(
        string PowerText, string StateText, string PercentText, double PercentValue, string Glyph, BatteryPowerState State);

    internal static BatteryDisplay FormatBatteryTelemetry(BatteryPowerReading? reading)
    {
        if (reading is not { } bp)
            return new("—", LocalizationService.Translate("Unavailable"), "—", 0, Glyphs.BatteryUnknown, BatteryPowerState.Unavailable);

        string stateText = bp.State switch
        {
            BatteryPowerState.Charging => LocalizationService.Translate("Charging"),
            BatteryPowerState.Discharging => LocalizationService.Translate("On battery"),
            BatteryPowerState.DischargingOnAc => LocalizationService.Translate("Discharging on AC"),
            // On AC and neither charging nor draining: full, or paused by the charge limit.
            BatteryPowerState.Idle => LocalizationService.Translate("Plugged in"),
            _ => LocalizationService.Translate("Unavailable")
        };

        int? percent = bp.BatteryPercent is float pct && !float.IsNaN(pct)
            ? Math.Clamp((int)Math.Round(pct), 0, 100) : null;
        string glyph = bp.State == BatteryPowerState.Unavailable ? Glyphs.BatteryUnknown
            : bp.IsAcConnected ? Glyphs.BatteryCharging
            : BatteryLevelGlyph(percent);
        return new(bp.FormattedWatts, stateText, percent is int p ? $"{p}%" : "—", percent ?? 0, glyph, bp.State);
    }

    // Outline battery whose bars follow the charge: full from 95%, otherwise 1–6 bars.
    private static string BatteryLevelGlyph(int? percent) => percent switch
    {
        null => Glyphs.BatteryUnknown,
        >= 95 => Glyphs.BatteryFull,
        _ => Math.Clamp((int)Math.Ceiling(percent.Value * 6 / 100.0), 1, 6) switch
        {
            1 => Glyphs.BatteryBar1, 2 => Glyphs.BatteryBar2, 3 => Glyphs.BatteryBar3,
            4 => Glyphs.BatteryBar4, 5 => Glyphs.BatteryBar5, _ => Glyphs.BatteryBar6
        }
    };
}
