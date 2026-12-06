using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32.SafeHandles;
using PreySense.Core.Configuration;
using PreySense.Helpers;

namespace PreySense.Frontend.Services
{
    /// <summary>
    /// Checks this fork's latest GitHub release and installs it in place:
    /// download, verify against GitHub's SHA-256, swap the executable, restart.
    /// </summary>
    public static class UpdateCheckService
    {
        public static string CurrentVersion => typeof(UpdateCheckService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        public static string DisplayVersion => "v" + CurrentVersion;
        private const string ReleaseRepository = "kaiizu/PreySense";
        private const string LatestReleaseApi = $"https://api.github.com/repos/{ReleaseRepository}/releases/latest";
        private const string ReleasesUrl = $"https://github.com/{ReleaseRepository}/releases";
        internal const string AssetName = "PreySense.exe";

        /// <summary>Passed to the new executable with the old process id so it waits for that process to exit.</summary>
        internal const string AfterUpdateArgument = "--after-update";
        internal const string UpdateBlockedArgument = "--update-blocked";
        internal const string UpdateBlockedMessage =
            "The new version could not start, so PreySense kept the current one. Windows may have blocked it (Smart App Control or another app control policy).";
        private static bool _updateBlocked;
        internal const string StagedFileName = "PreySense.update.exe";
        internal const string PreviousFileName = "PreySense.old.exe";

        private static readonly HttpClient SharedClient = CreateClient(TimeSpan.FromSeconds(8));
        private static readonly HttpClient DownloadClient = CreateClient(TimeSpan.FromMinutes(3));
        private static int _busy;

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            var client = new HttpClient { Timeout = timeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PreySense");
            return client;
        }

        internal sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, Uri? AssetUrl, long AssetSize, string? Sha256);

        /// <summary>Startup check: silent unless a newer, not skipped version exists and the main window is visible.</summary>
        public static Task CheckForUpdatesAsync() => CheckAsync(manual: false, owner: null);

        /// <summary>User-requested check: always reports the outcome, including "already up to date" and errors.</summary>
        public static Task CheckForUpdatesManuallyAsync(Window? owner) => CheckAsync(manual: true, owner);

        private static async Task CheckAsync(bool manual, Window? owner)
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;
            try
            {
                ReleaseInfo? release;
                try
                {
                    release = ParseRelease(await SharedClient.GetStringAsync(LatestReleaseApi));
                }
                catch (Exception ex)
                {
                    LogFailure("Update check", ex);
                    if (manual)
                        await ShowMessageAsync(owner, LocalizationService.Translate("Could not check for updates.") + "\n\n" + ex.Message);
                    return;
                }

                if (release is null || !Version.TryParse(CurrentVersion, out Version? current))
                {
                    if (manual) await ShowMessageAsync(owner, LocalizationService.Translate("Could not check for updates."));
                    return;
                }

                if (release.Version <= current)
                {
                    if (manual)
                        await ShowMessageAsync(owner, LocalizationService.Format("PreySense {0} is the latest version.", DisplayVersion));
                    return;
                }

                var settings = ConfigurationService.Instance;
                if (!manual && Version.TryParse(settings.GetCurrent().General.SkippedUpdateVersion, out var skipped) && release.Version <= skipped)
                    return;

                bool canInstall = release.AssetUrl is not null && release.Sha256 is not null && TryGetInstallPaths(out _);
                string message = LocalizationService.Format("Version {0} of PreySense is available.", release.Tag);
                if (canInstall)
                    message += "\n\n" + LocalizationService.Translate("PreySense will download the update, restart and keep your settings.");

                bool? answer = await ShowDialogAsync(owner, requireVisibleMainWindow: !manual, new Views.CustomModalDialog
                {
                    Title = "PreySense — Update Available",
                    HeaderSubtitle = " — Update Available",
                    Message = message,
                    ConfirmText = LocalizationService.Translate(canInstall ? "Update now" : "Download"),
                    CancelText = LocalizationService.Translate(manual ? "Not now" : "Skip this version"),
                    ShowCancelButton = true
                });

                if (answer == false && !manual)
                    settings.Update(cfg => cfg.General.SkippedUpdateVersion = release.Version.ToString());
                if (answer != true) return;

                if (!canInstall)
                {
                    OpenReleasePage(release.PageUrl);
                    return;
                }

                try
                {
                    await InstallAsync(release);
                }
                catch (Exception ex)
                {
                    LogFailure("Update install", ex);
                    await ShowMessageAsync(owner, LocalizationService.Translate("The update could not be installed.") + "\n\n" + ex.Message);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Update check failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        /// <summary>Reads tag, page and the PreySense.exe asset from a GitHub "latest release" response.</summary>
        internal static ReleaseInfo? ParseRelease(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("tag_name", out var tagProperty) || tagProperty.GetString() is not { Length: > 0 } tag)
                return null;
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out Version? version))
                return null;

            string pageUrl = ReleasesUrl;
            if (root.TryGetProperty("html_url", out var htmlUrl) && IsGitHubUrl(htmlUrl.GetString(), out var page))
                pageUrl = page.AbsoluteUri;

            Uri? assetUrl = null;
            long size = 0;
            string? sha256 = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (!asset.TryGetProperty("name", out var name) || !string.Equals(name.GetString(), AssetName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (asset.TryGetProperty("browser_download_url", out var url) && IsGitHubUrl(url.GetString(), out var download))
                        assetUrl = download;
                    if (asset.TryGetProperty("size", out var sizeProperty) && sizeProperty.TryGetInt64(out long s))
                        size = s;
                    if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } d
                        && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        && d.Length == 7 + 64 && d[7..].All(Uri.IsHexDigit))
                        sha256 = d[7..].ToLowerInvariant();
                    break;
                }
            }
            if (size <= 0) assetUrl = null;

            return new ReleaseInfo(version, tag, pageUrl, assetUrl, size, sha256);
        }

        private static bool IsGitHubUrl(string? value, out Uri uri)
        {
            uri = null!;
            if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
                return false;
            if (!parsed.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && !parsed.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase))
                return false;
            uri = parsed;
            return true;
        }

        /// <summary>Running as a published PreySense.exe (not through dotnet), so the file can be swapped.</summary>
        private static bool TryGetInstallPaths(out (string Exe, string Staged, string Previous) paths)
        {
            paths = default;
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                return false;
            string? dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir)) return false;
            paths = (exe, Path.Combine(dir, StagedFileName), Path.Combine(dir, PreviousFileName));
            return true;
        }

        private static async Task InstallAsync(ReleaseInfo release)
        {
            if (!TryGetInstallPaths(out var paths) || release.AssetUrl is null || release.Sha256 is null)
                throw new InvalidOperationException("This copy of PreySense cannot update itself.");

            byte[] data;
            var dispatcher = Application.Current?.Dispatcher;
            dispatcher?.Invoke(() => Mouse.OverrideCursor = Cursors.Wait);
            try
            {
                data = await DownloadClient.GetByteArrayAsync(release.AssetUrl);
            }
            finally
            {
                dispatcher?.Invoke(() => Mouse.OverrideCursor = null);
            }

            VerifyDownload(data, release.AssetSize, release.Sha256);
            await File.WriteAllBytesAsync(paths.Staged, data);
            ApplyStagedUpdate(paths.Exe, paths.Staged, paths.Previous);
            // Started from App.OnExit once the single-instance mutex is released, so any version
            // (including ones that do not wait for this process) starts as the only instance.
            _pendingRestart = paths;
            AppLogger.Log($"Updated PreySense {DisplayVersion} -> {release.Tag}; restarting.");

            dispatcher?.Invoke(() =>
            {
                if (Application.Current?.MainWindow is MainWindow main) main.QuitApplication();
                else Application.Current?.Shutdown();
            });
        }

        internal static void VerifyDownload(byte[] data, long expectedSize, string expectedSha256)
        {
            if (data.Length != expectedSize)
                throw new InvalidDataException($"Downloaded {data.Length} bytes, expected {expectedSize}.");
            if (data.Length < 2 || data[0] != 'M' || data[1] != 'Z')
                throw new InvalidDataException("The download is not a Windows executable.");
            string actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            if (actual != expectedSha256)
                throw new InvalidDataException("The download does not match GitHub's SHA-256 checksum.");
        }

        private static (string Exe, string Staged, string Previous)? _pendingRestart;

        private const uint FilePersistentAcls = 0x00000008;

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName,
            uint volumeNameSize, IntPtr serialNumber, IntPtr maximumComponentLength, out uint fileSystemFlags,
            IntPtr fileSystemName, uint fileSystemNameSize);

        private static void CopyExecutableAccessRules(string exe, string staged)
        {
            using var handle = File.OpenHandle(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out uint flags, IntPtr.Zero, 0))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if ((flags & FilePersistentAcls) == 0) return;

            const AccessControlSections access = AccessControlSections.Access;
            var stagedFile = new FileInfo(staged);
            var original = new FileInfo(exe).GetAccessControl(access);
            var candidate = stagedFile.GetAccessControl(access);
            if (candidate.GetSecurityDescriptorSddlForm(access) == original.GetSecurityDescriptorSddlForm(access)) return;

            candidate.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), access);
            stagedFile.SetAccessControl(candidate);
        }

        /// <summary>
        /// Renames the running executable aside (Windows allows that, not overwriting it) and moves the
        /// staged build into its place. A failed move restores the original.
        /// </summary>
        internal static void ApplyStagedUpdate(string exe, string staged, string previous)
        {
            // Apply the original access rules before moving either executable. A failure here only loses custom
            // permissions (the new file keeps the folder's inherited ones), so it must not block the update.
            try { CopyExecutableAccessRules(exe, staged); }
            catch (Exception ex) { AppLogger.Error($"Update: could not copy the executable's access rules: {ex.Message}"); }
            if (File.Exists(previous)) File.Delete(previous);
            File.Move(exe, previous);
            try
            {
                File.Move(staged, exe);
            }
            catch
            {
                File.Move(previous, exe);
                throw;
            }
        }

        /// <summary>Called by App.OnExit after the single-instance mutex is released.</summary>
        public static void LaunchPendingRestart()
        {
            if (_pendingRestart is not { } paths) return;
            _pendingRestart = null;
            try
            {
                StartUpdated(paths.Exe, paths.Staged, paths.Previous, Environment.ProcessId, StartProcess);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Updated PreySense did not start; restored the previous version: {ex.Message}");
                RestartPreviousAfterFailedUpdate(paths.Exe, Environment.ProcessId, StartProcess);
            }
        }

        /// <summary>This process is already exiting: start the restored version so PreySense does not just disappear.</summary>
        internal static void RestartPreviousAfterFailedUpdate(string exe, int currentProcessId, Action<string, string[]> start)
        {
            try
            {
                start(exe, [AfterUpdateArgument, currentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    UpdateBlockedArgument]);
            }
            catch (Exception ex) { AppLogger.Error($"Could not restart the previous PreySense: {ex.Message}"); }
        }

        /// <summary>True once, at startup, when the previous run restored this version after a blocked update.</summary>
        internal static bool TakeBlockedUpdateNotice()
        {
            bool blocked = _updateBlocked;
            _updateBlocked = false;
            return blocked;
        }

        internal static Task ShowBlockedUpdateAsync() =>
            ShowMessageAsync(null, LocalizationService.Translate(UpdateBlockedMessage));

        /// <summary>Starts the swapped-in build; if it cannot start, the previous executable goes back in place.</summary>
        internal static void StartUpdated(string exe, string staged, string previous, int currentProcessId,
            Action<string, string[]> start)
        {
            try
            {
                start(exe, [AfterUpdateArgument, currentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }
            catch
            {
                File.Move(exe, staged, overwrite: true);
                File.Move(previous, exe);
                throw;
            }
        }

        private static void StartProcess(string exe, string[] args)
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, // inherit this process's elevation; no second UAC prompt
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            using var _ = Process.Start(info) ?? throw new InvalidOperationException("The updated PreySense did not start.");
        }

        /// <summary>
        /// Called at startup. After an update, waits for the previous process to exit (it holds the
        /// single-instance mutex), then removes the old executable and any leftover download.
        /// </summary>
        internal static void CompletePendingUpdate(string[] args)
        {
            _updateBlocked = Array.Exists(args, a => a.Equals(UpdateBlockedArgument, StringComparison.OrdinalIgnoreCase));
            int index = Array.FindIndex(args, a => a.Equals(AfterUpdateArgument, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int pid) && pid != Environment.ProcessId)
            {
                try
                {
                    using var previous = Process.GetProcessById(pid);
                    if (!previous.WaitForExit(TimeSpan.FromSeconds(60)))
                        AppLogger.Log("Previous PreySense did not exit within 60 s after the update.");
                }
                catch (ArgumentException) { } // already gone
                catch (Exception ex) { AppLogger.Log($"Waiting for the previous PreySense failed: {ex.Message}"); }
            }

            if (!TryGetInstallPaths(out var paths)) return;
            foreach (string leftover in new[] { paths.Previous, paths.Staged })
            {
                for (int attempt = 0; attempt < 10 && File.Exists(leftover); attempt++)
                {
                    try { File.Delete(leftover); }
                    catch (IOException) { Thread.Sleep(300); }
                    catch (UnauthorizedAccessException) { Thread.Sleep(300); }
                }
            }
        }

        private static void OpenReleasePage(string url) =>
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

        private static Task ShowMessageAsync(Window? owner, string message) =>
            ShowDialogAsync(owner, requireVisibleMainWindow: false, new Views.CustomModalDialog
            {
                Title = "PreySense",
                HeaderSubtitle = " — " + LocalizationService.Translate("Updates"),
                Message = message,
                ConfirmText = LocalizationService.Translate("OK"),
                ShowCancelButton = false
            });

        /// <summary>Shows a dialog over the given window, the main window, or (from the tray) on its own.</summary>
        private static async Task<bool?> ShowDialogAsync(Window? owner, bool requireVisibleMainWindow, Views.CustomModalDialog dialog)
        {
            var app = Application.Current;
            if (app?.Dispatcher == null || app.Dispatcher.HasShutdownStarted) return null;
            return await app.Dispatcher.InvokeAsync(() =>
            {
                Window? host = owner is { IsVisible: true } ? owner
                    : app.MainWindow is { IsVisible: true } main ? main : null;
                if (host is null && requireVisibleMainWindow) return (bool?)null;

                if (host is not null) dialog.Owner = host;
                else
                {
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    dialog.Topmost = true;
                }

                bool previousSuppression = App.SuppressAutoHide;
                App.SuppressAutoHide = true;
                try { return dialog.ShowDialog(); }
                finally { App.SuppressAutoHide = previousSuppression; }
            });
        }

        private static void LogFailure(string what, Exception ex)
        {
            string msg = ex is HttpRequestException or System.Net.Sockets.SocketException or TaskCanceledException
                ? $"{what} skipped (network unreachable: {ex.Message})"
                : $"{what} failed: {ex.Message}";
            AppLogger.Log(msg);
        }
    }
}
