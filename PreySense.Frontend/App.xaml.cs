using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace PreySense.Frontend
{
    public partial class App : Application
    {
        public static bool SuppressAutoHide { get; set; }
        private static Mutex? _singleInstanceMutex;
        private static EventWaitHandle? _showAppEvent;
        private static Thread? _showAppThread;
        private static volatile bool _exiting;
        private static readonly CancellationTokenSource _startupBackgroundCts = new();
        private static readonly TimeSpan StartupUpdateCheckDelay = TimeSpan.FromSeconds(5);
        private static bool _ownsSingleInstanceMutex;
        private bool _startupCompleted;
        private const string SingleInstanceMutexName = "PreySenseApp_Unique_System_Mutex_999";

        public App()
        {
            // A background control panel must not retain a WPF Direct3D device across
            // NVIDIA's automatic display transitions. Setting this only around manual
            // switches leaves the normal Auto path hardware-accelerated (#66).
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            // Install before InitializeComponent/OnStartup can load resources or configuration.
            DispatcherUnhandledException += (_, args) =>
            {
                args.Handled = true;
                if (_startupCompleted)
                {
                    Services.StartupDiagnostics.CreateReport(args.Exception);
                    return;
                }
                ShowStartupFailure(args.Exception);
                Shutdown(1);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Services.StartupDiagnostics.CreateReport(args.ExceptionObject as Exception
                    ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown application failure."));
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            try
            {
                if (Services.EcFanTableWriteTest.IsInvocation(e.Args))
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    Shutdown(Services.EcFanTableWriteTest.Run(e.Args, SingleInstanceMutexName));
                    return;
                }
                if (Services.EcXramDumpCommand.IsInvocation(e.Args))
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    Shutdown(Services.EcXramDumpCommand.Run(e.Args, SingleInstanceMutexName));
                    return;
                }
                if (Services.EcEfnWriteTest.IsInvocation(e.Args))
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    Shutdown(Services.EcEfnWriteTest.Run(e.Args, SingleInstanceMutexName));
                    return;
                }
                if (Services.EcResearchCommand.IsInvocation(e.Args))
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    Shutdown(Services.EcResearchCommand.Run(e.Args, SingleInstanceMutexName));
                    return;
                }
                if (Services.TuningCommand.IsCliInvocation(e.Args))
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    Shutdown(Services.TuningCommandExecution.Run(e.Args, SingleInstanceMutexName));
                    return;
                }

                StartApplication(e);
            }
            catch (Exception ex)
            {
                ShowStartupFailure(ex);
                Shutdown(1);
            }
        }

        private bool _failureReported;
        private void ShowStartupFailure(Exception exception)
        {
            if (_failureReported) return;
            _failureReported = true;
            string report = Services.StartupDiagnostics.CreateReport(exception);
            try { MessageBox.Show(report, "PreySense could not start", MessageBoxButton.OK, MessageBoxImage.Error); }
            catch { /* Logging must still work when Windows cannot display a dialog. */ }
        }

        private void StartApplication(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Deactivated += (_, _) =>
            {
                if (MainWindow is MainWindow mainWindow) mainWindow.QueueAutoHide();
            };

            // After a self-update, wait for the previous process to release the mutex and clean up its files.
            Services.UpdateCheckService.CompletePendingUpdate(e.Args);

            // Single instance Mutex check
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            _ownsSingleInstanceMutex = createdNew;
            if (!createdNew)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting("PreySense_Show_App_Event");
                    ev.Set();
                }
                catch { }

                Shutdown(0);
                return;
            }

            Services.LocalizationService.Initialize();
            Services.ThemeManager.LoadAndApply();
            // Focus rings show only during keyboard navigation, not after mouse clicks.
            Services.DashboardNavigationFocus.Initialize();

            // Start cross-process show event listener
            try
            {
                _showAppEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "PreySense_Show_App_Event");
                _showAppThread = new Thread(() =>
                {
                    while (!_exiting)
                    {
                        try
                        {
                            _showAppEvent.WaitOne();
                            if (_exiting || Dispatcher.HasShutdownStarted) break;
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (MainWindow is MainWindow mw)
                                {
                                    mw.ShowAndRestore();
                                }
                            });
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (ThreadAbortException) { break; }
                        catch (Exception ex)
                        {
                            AppLogger.Error($"Show-app listener stopped: {ex}");
                            break;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "PreySense_ShowAppListener"
                };
                _showAppThread.Start();
            }
            catch { }

            bool startMinimized = e.Args.Any(arg =>
                arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-minimized", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-hidden", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--hidden", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/minimized", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/hidden", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--tray", StringComparison.OrdinalIgnoreCase));

            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            // Hidden launches must initialize without waiting for WPF Loaded.
            var viewModel = (ViewModels.MainViewModel)mainWindow.DataContext;
            viewModel.NotifyApplicationReady();
            Services.OverlayBridge.StartIfNeeded();

            if (PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent().General.CheckForUpdatesAtStartup)
                _ = CheckForUpdatesAfterStartupAsync(_startupBackgroundCts.Token);

            if (startMinimized)
            {
                // Ensure HWND/tray exist without a taskbar button; stay tray-only until opened.
                mainWindow.ShowInTaskbar = false;
                mainWindow.WindowState = WindowState.Normal;
                mainWindow.Hide();
            }
            else
            {
                mainWindow.ShowAndRestore();
            }
            _startupCompleted = true;
        }

        // Leave the first seconds to startup work (hardware init, first telemetry, window paint) before going to the network.
        private static async Task CheckForUpdatesAfterStartupAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(StartupUpdateCheckDelay, cancellationToken);
                if (_exiting) return;
                // The same update would be offered again right away; explain what happened instead.
                if (Services.UpdateCheckService.TakeBlockedUpdateNotice())
                    await Services.UpdateCheckService.ShowBlockedUpdateAsync();
                else
                    await Services.UpdateCheckService.CheckForUpdatesAsync();
            }
            catch (OperationCanceledException) { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _exiting = true;
            try { _startupBackgroundCts.Cancel(); } catch (ObjectDisposedException) { }
            try { _showAppEvent?.Set(); } catch (ObjectDisposedException) { }
            try
            {
                if (MainWindow is MainWindow mw)
                    mw.DisposeSessionResources();
                else if (MainWindow?.DataContext is ViewModels.MainViewModel vm)
                    vm.PersistSessionSettings(includeLighting: false);
                Views.ModeToastWindow.Shutdown();
            }
            catch (Exception ex) { AppLogger.Error($"Application exit cleanup failed: {ex}"); }
            finally
            {
                _showAppEvent?.Dispose();
                if (_ownsSingleInstanceMutex) _singleInstanceMutex?.ReleaseMutex();
                _singleInstanceMutex?.Dispose();
            }

            Services.UpdateCheckService.LaunchPendingRestart();

            base.OnExit(e);
        }
    }
}
