using System.Collections.Generic;
using PreySense.Frontend.Services;
using PreySense.Frontend.ViewModels;

namespace PreySense.Frontend
{
    public partial class MainWindow
    {
        /// <summary>
        /// Tray shortcuts, rebuilt from the view model each time the menu opens so checks match the window.
        /// Actions reuse the window's commands; ones that may ask a question (GPU switch, MUX restart,
        /// "Keep this refresh rate?") bring the window up first so the prompt has a place to appear.
        /// </summary>
        private IReadOnlyList<TrayMenuItem> BuildTrayMenu()
        {
            static string T(string text) => LocalizationService.Translate(text);
            var items = new List<TrayMenuItem>();

            if (DataContext is MainViewModel vm && !_isExplicitExit)
            {
                TrayMenuItem Mode(string name, byte mode, bool active) =>
                    new(T(name), () => vm.SetModeCommand.Execute(mode.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        Checked: active, Radio: true);
                items.Add(new TrayMenuItem(T("Performance Mode"), Children:
                [
                    Mode("Eco", 6, vm.IsEcoActive),
                    Mode("Quiet", 0, vm.IsQuietActive),
                    Mode("Balanced", 1, vm.IsBalancedActive),
                    Mode("Performance", 4, vm.IsPerformActive),
                    Mode("Turbo", 5, vm.IsTurboActive),
                ]));

                TrayMenuItem Gpu(string name, int mux, bool active) =>
                    new(T(name), () => WithWindow(() => vm.SetGpuMuxModeCommand.Execute(mux.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                        Checked: active, Radio: true);
                var gpuModes = new List<TrayMenuItem> { Gpu("Auto", 1, vm.IsGpuAutoActive) };
                if (vm.ShowDdsGpuTiles)
                {
                    gpuModes.Add(Gpu("iGPU", 0, vm.IsGpuOptimusActive));
                    gpuModes.Add(Gpu("dGPU", 2, vm.IsGpuNvidiaOnlyActive));
                }
                gpuModes.Add(new TrayMenuItem(T("MUX (restart)"),
                    () => WithWindow(() => vm.SetBiosDiscreteGpuCommand.Execute(null)),
                    Checked: vm.IsBiosDiscreteGpuActive, Radio: true));
                items.Add(new TrayMenuItem(T("GPU Mode"), Children: gpuModes));

                if (vm.TrayRefreshRateChoices() is var (rateOptions, currentRate))
                {
                    string current = $"{currentRate} Hz";
                    var rates = new List<TrayMenuItem>();
                    foreach (string option in rateOptions)
                    {
                        string picked = option;
                        rates.Add(new TrayMenuItem(option, () => WithWindow(() => _ = vm.CommitPickedRefreshRateAsync(picked)),
                            Checked: option == current, Radio: true));
                    }
                    items.Add(new TrayMenuItem(T("Refresh Rate"), Children: rates));
                }

                items.Add(new TrayMenuItem(T("Fans"), Children: FanModeItems(vm)));
                items.Add(new TrayMenuItem(T("Overlay"), OverlayBridge.Toggle, Checked: OverlayBridge.IsEnabled));
                items.Add(new TrayMenuItem(T("Lighting") + "…", () => WithWindow(ShowToolWindow<Views.KeyboardWindow>)));
                items.Add(new TrayMenuItem(T("Battery…"), () => WithWindow(ShowToolWindow<Views.BatteryWindow>)));
                items.Add(new TrayMenuItem(T("Power…"), () => WithWindow(ShowToolWindow<Views.PowerWindow>)));
                items.Add(TrayMenuItem.Separator);
            }

            items.Add(new TrayMenuItem(T("Check for Updates"), () => _ = UpdateCheckService.CheckForUpdatesManuallyAsync(null)));
            items.Add(new TrayMenuItem(T("Quit"), QuitApplication));
            return items;
        }

        /// <summary>Auto / Max / Custom for the active performance mode, as saved in its fan settings.</summary>
        private static IReadOnlyList<TrayMenuItem> FanModeItems(MainViewModel vm)
        {
            static string T(string text) => LocalizationService.Translate(text);
            byte mode = vm.ActivePowerMode;
            var store = PreySense.Core.Configuration.ConfigurationService.Instance;
            int current = FanSettingsFor(store.GetCurrent().Fans, mode).ControlMode;

            TrayMenuItem Item(string name, PreySense.Mode.FanControlMode control) =>
                new(T(name), () => _ = SetFanControlAsync(vm, mode, control), Checked: current == (int)control, Radio: true);
            return
            [
                Item("Auto", PreySense.Mode.FanControlMode.Auto),
                Item("Max", PreySense.Mode.FanControlMode.Max),
                Item("Custom", PreySense.Mode.FanControlMode.Custom),
            ];
        }

        private static PreySense.Core.Configuration.ModeFanCurveConfig FanSettingsFor(
            PreySense.Core.Configuration.FanConfig fans, byte mode) => mode switch
        {
            0 => fans.Quiet,
            6 => fans.Eco,
            4 => fans.Performance,
            5 => fans.Turbo,
            _ => fans.Balanced
        };

        private static async System.Threading.Tasks.Task SetFanControlAsync(MainViewModel vm, byte mode, PreySense.Mode.FanControlMode control)
        {
            try
            {
                PreySense.Core.Configuration.ConfigurationService.Instance.Update(config =>
                    FanSettingsFor(config.Fans, mode).ControlMode = (int)control);
                if (mode == vm.ActivePowerMode) await vm.ApplyFanProfileAsync();
            }
            catch (System.Exception ex)
            {
                PreySense.AppLogger.Error($"Tray fan mode change failed: {ex.Message}");
            }
        }

        /// <summary>Shows or hides the CPU/GPU temperature tray icons from the saved settings.</summary>
        private void ApplyTrayTemperatureIcons()
        {
            if (_trayIconManager == null) return;
            var general = PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent().General;
            _trayIconManager.SetTemperatureIcons(general.TrayCpuTemperature, general.TrayGpuTemperature,
                () => PreySense.Core.Hardware.Phn16_73EcTelemetry.ForThisMachine()?.ReadGpuTemperature());
        }

        /// <summary>Shows the main window, then runs an action whose prompts or windows belong to it.</summary>
        private void WithWindow(System.Action action)
        {
            if (_isExplicitExit) return;
            ShowAndRestore();
            action();
        }
    }
}
