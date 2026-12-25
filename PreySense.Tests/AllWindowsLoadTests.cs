using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;
using PreySense.Frontend.Views;

namespace PreySense.Tests;

/// <summary>
/// Shows every feature window against the real application resources so a missing or mistyped
/// shared style or resource key fails here instead of when the user opens the window.
/// MainWindow loads in its snapshot mode (no tray icon, hooks or hardware).
/// </summary>
[TestClass]
// The WPF work runs in a child test host, so this only waits for it and can share the parallel phase.
public class AllWindowsLoadTests
{
    private const string ChildFlag = "PREYSENSE_ALL_WINDOWS_SMOKE_CHILD";
    // Optional: set to a folder to also save a PNG of each window (dark theme) for visual review.
    private const string RenderDirFlag = "PREYSENSE_RENDER_DIR";

    private static void SaveSnapshot(Window window)
    {
        if (Environment.GetEnvironmentVariable(RenderDirFlag) is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        if (window.Content is not FrameworkElement root) return;
        if (root.ActualWidth <= 0 || root.ActualHeight <= 0)
        {
            // Windows that size to content may not have been measured off-screen yet.
            double width = !double.IsNaN(window.Width) && window.Width > 0 ? window.Width : 520;
            root.Measure(new Size(width, double.PositiveInfinity));
            root.Arrange(new Rect(0, 0, width, root.DesiredSize.Height));
        }
        if (root.ActualWidth <= 0 || root.ActualHeight <= 0) return;
        const double scale = 1.5;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale),
            96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
        var visual = new System.Windows.Media.DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(window.Background ?? System.Windows.Media.Brushes.Black, null,
                new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            context.DrawRectangle(new System.Windows.Media.VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        }
        bitmap.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        string fileName = window.GetType() == typeof(Window) ? window.Title : window.GetType().Name;
        using var file = File.Create(Path.Combine(dir, fileName + ".png"));
        encoder.Save(file);
    }

    // Renders the device tabs as on a PHN16-73 (keyboard, Turbo key, cover logo); the mock has no OEM devices.
    private static void AddSampleLightingDevices(PreySense.Frontend.ViewModels.MainViewModel viewModel)
    {
        foreach (var (id, name) in new[] { ("kbd", "Zone Keyboard"), ("turbo", "Turbo Key"), ("logo", "Cover Logo") })
            viewModel.LightingDevices.Add(new PreySense.Rgb.LightingDeviceInfo(id, name, "keyboard", [], [], ""));
        viewModel.SelectedLightingDevice = viewModel.LightingDevices[1];
        typeof(PreySense.Frontend.ViewModels.MainViewModel)
            .GetMethod("NotifyLightingEditorVisibility", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(viewModel, null);
    }

    [TestMethod]
    public void FeatureWindows_ApplyTemplatesWithSharedStyles()
    {
        // WPF Application is a process singleton; run in an isolated test host like the Settings smoke test.
        if (Environment.GetEnvironmentVariable(ChildFlag) != "1")
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("vstest");
            start.ArgumentList.Add(typeof(AllWindowsLoadTests).Assembly.Location);
            start.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName=" +
                typeof(AllWindowsLoadTests).FullName + "." + nameof(FeatureWindows_ApplyTemplatesWithSharedStyles));
            start.Environment[ChildFlag] = "1";
            if (Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 } renderDir)
                start.Environment[RenderDirFlag] = renderDir;
            if (Environment.GetEnvironmentVariable("PREYSENSE_RENDER_FONT") is { Length: > 0 } renderFont)
                start.Environment["PREYSENSE_RENDER_FONT"] = renderFont;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("Isolated window smoke test timed out.");
            }
            Assert.AreEqual(0, process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
            return;
        }

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var app = new PreySense.Frontend.App();
            try
            {
                app.InitializeComponent();
                // Closing the first window must not shut the application down before the others load.
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                if (Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 })
                    PreySense.Frontend.Services.Motion.DisabledForSnapshots = true;
                // Optional font trial: PREYSENSE_RENDER_FONT="<folder with .ttf files>|<family name>".
                if (Environment.GetEnvironmentVariable("PREYSENSE_RENDER_FONT") is { Length: > 0 } fontSpec)
                {
                    var parts = fontSpec.Split('|');
                    var family = parts[0] == "system"
                        ? new System.Windows.Media.FontFamily(parts[1])
                        : new System.Windows.Media.FontFamily(
                            new Uri(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parts[0])) + Path.DirectorySeparatorChar), "./#" + parts[1]);
                    foreach (var dictionary in app.Resources.MergedDictionaries)
                        if (dictionary.Contains("AppFontFamily")) dictionary["AppFontFamily"] = family;
                }
                if (Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 })
                    PreySense.Frontend.Services.ThemeManager.Apply(PreySense.Core.Configuration.ApplicationTheme.Dark, persist: false);
                // Mock hardware so bound windows lay out with realistic content.
                using var viewModel = new PreySense.Frontend.ViewModels.MainViewModel(new PreySense.Core.Services.MockHardwareService());
                Func<Window>[] factories =
                [
                    () =>
                    {
                        if (Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 })
                        {
                            // Representative live readings so the dashboard's pills render at realistic widths.
                            viewModel.CpuTemperatureText = "52°C";
                            // A minute of history: a load burst the temperature follows, then idle.
                            double start = PreySense.Frontend.Controls.TelemetrySeries.Now - 60;
                            for (int i = 0; i <= 60; i++)
                            {
                                double load = i is > 18 and < 38 ? 70 + 20 * Math.Sin(i * 0.7) : 6 + 4 * Math.Sin(i * 1.3);
                                double heat = i < 18 ? 52 : i < 40 ? 52 + Math.Min(26, (i - 18) * 1.6) : 78 - Math.Min(24, (i - 40) * 1.4);
                                viewModel.CpuHistory.Add(start + i, heat + Math.Sin(i * 0.9), load);
                                viewModel.GpuHistory.Add(start + i, i is > 24 and < 46 ? 61 : 45, i is > 24 and < 46 ? 55 + 15 * Math.Sin(i) : 1);
                            }
                            viewModel.CpuGraphText = "54°C · 8%";
                            viewModel.GpuGraphText = "45°C · 1%";
                            viewModel.CpuFanText = "2900 RPM";
                            viewModel.GpuTemperatureText = "44°C";
                            viewModel.GpuFanText = "1800 RPM";
                            viewModel.ActiveGpuDisplayMode = "NVIDIA GeForce RTX 5070 Ti Laptop GPU";
                            viewModel.BatteryPercentText = "85%";
                            viewModel.BatteryPercentValue = 85;
                            viewModel.BatteryPowerText = "+20.1 W";
                            viewModel.BatteryStateText = "Charging";
                            viewModel.BatteryGlyph = PreySense.Frontend.Controls.Glyphs.BatteryCharging;
                            viewModel.BatteryPowerState = PreySense.Battery.BatteryPowerState.Charging;
                        }
                        PreySense.Frontend.MainWindow.SnapshotViewModel = viewModel;
                        return new PreySense.Frontend.MainWindow();
                    },
                    () => new SettingsWindow(), () => new ModeSettingsWindow(), () => new FanCurveWindow(),
                    () => new KeyboardWindow(), () => new MetricsWindow(), () => new OverlaySettingsWindow(),
                    () => new GamesWindow(), () => new TuningSettingsWindow(), () => new LightingSettingsWindow(),
                    () => new FanSettingsWindow(), () => new CustomModalDialog(),
                    () =>
                    {
                        // A reading like the PHN16-73's battery, so the window renders with realistic values.
                        var battery = new BatteryWindow();
                        battery.Show(BatteryWindow.Format(new PreySense.Battery.BatteryDetails(90013, 88242, 70224, 16445, 0,
                            false, false, true, false, 30, "LION", "SIMPLO", "AP21A7T", null, null, null), chargeLimitEnabled: true));
                        return battery;
                    },
                    () =>
                    {
                        // Gaming-like load: CPU near PL1 and limited by power, GPU close to its limit.
                        var power = new PowerWindow();
                        power.Show(PowerWindow.Format(PreySense.Core.Services.TelemetrySnapshot.Empty with
                        {
                            IsValid = true, CpuPkgPowerWatts = 54.6f, CpuPl1Watts = 55, CpuPl2Watts = 115, CpuThrottleReasons = 0x400,
                            GpuPowerWatts = 112.4f, GpuPowerLimitWatts = 115f, GpuThrottleReasons = 0x004, GpuUsage = 97
                        }));
                        return power;
                    }
                ];
                if (Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 })
                {
                    // The theme dropdown's list lives in a popup; render its entries on their own for review.
                    var list = new System.Windows.Controls.StackPanel { Margin = new Thickness(12) };
                    foreach (var (theme, name) in PreySense.Frontend.Services.ThemeManager.Choices)
                    {
                        var p = PreySense.Frontend.Services.ThemeManager.Preview(theme);
                        list.Children.Add(new System.Windows.Controls.ContentPresenter
                        {
                            Content = new PreySense.Frontend.Controls.ThemeChoice(name, p.Background, p.Surface, p.Text, p.Accent),
                            ContentTemplate = (DataTemplate)app.FindResource("ThemeChoiceTemplate"),
                            Margin = new Thickness(0, 4, 0, 4)
                        });
                    }
                    var swatches = new Window { Content = new System.Windows.Controls.Border { Child = list }, Width = 220,
                        SizeToContent = SizeToContent.Height, Style = (Style)app.FindResource("AppWindowRenderingStyle"),
                        Title = "ThemeSwatches" };
                    swatches.ShowActivated = false; swatches.ShowInTaskbar = false; swatches.Left = -20000;
                    swatches.Show(); swatches.UpdateLayout();
                    SaveSnapshot(swatches);
                    swatches.Close();
                }
                foreach (var create in factories)
                {
                    Window? window = null;
                    try
                    {
                        window = create();
                        if (window is KeyboardWindow && Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 })
                            AddSampleLightingDevices(viewModel);
                        if (window is not CustomModalDialog) window.DataContext = viewModel;
                        window.ShowActivated = false;
                        window.ShowInTaskbar = false;
                        window.Left = -20000;
                        window.Show();
                        window.UpdateLayout();
                        if (window.FindName("CustomOption") is System.Windows.Controls.RadioButton custom)
                        {
                            // Render the fan curve editor, the densest state of that window.
                            custom.IsChecked = true;
                            window.UpdateLayout();
                            if (Environment.GetEnvironmentVariable(RenderDirFlag) is { Length: > 0 }
                                && window.FindName("Curve") is PreySense.Frontend.Controls.WpfFanCurveControl curve)
                            {
                                // A representative curve for review: lead-in, ramp, live temperature, a selected point.
                                curve.Points = [new(50, 20), new(60, 35), new(70, 60), new(80, 85), new(88, 100)];
                                curve.LeadIn = 10;
                                curve.Interpolation = PreySense.Mode.FanCurveInterpolation.Linear;
                                curve.CurrentCelsius = 64;
                                curve.SelectedIndex = 2;
                                window.UpdateLayout();
                            }
                        }
                        SaveSnapshot(window);
                    }
                    catch (Exception ex)
                    {
                        throw new AssertFailedException($"{window?.GetType().Name ?? "window"} failed to load: {ex}", ex);
                    }
                    finally { window?.Close(); }
                }
            }
            catch (Exception ex) { failure = ex; }
            finally { app.Shutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(50)), "Window smoke test hung.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
