using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using PreySense.Core.Services;

namespace PreySense.Frontend.Services
{
    /// <summary>One tray menu entry: an action, a check/radio state, a submenu, or a separator.</summary>
    public sealed record TrayMenuItem(
        string Text,
        Action? Invoke = null,
        bool Checked = false,
        bool Enabled = true,
        bool Radio = false,
        IReadOnlyList<TrayMenuItem>? Children = null,
        bool IsSeparator = false)
    {
        public static TrayMenuItem Separator { get; } = new(string.Empty, IsSeparator: true);
    }

    public sealed partial class TrayIconManager : IDisposable
    {
        private const int WM_USER = 0x0400;
        public const int WM_TRAY_CALLBACK = WM_USER + 2048;

        private const int NIM_ADD = 0x00000000;
        private const int NIM_MODIFY = 0x00000001;
        private const int NIM_DELETE = 0x00000002;
        private const int NIM_SETVERSION = 0x00000004;

        private const int NIF_MESSAGE = 0x00000001;
        private const int NIF_ICON = 0x00000002;
        private const int NIF_TIP = 0x00000004;
        private const int NIF_SHOWTIP = 0x00000080; // version 4 hides the standard tooltip without it

        private const int NOTIFYICON_VERSION_4 = 4;
        private const uint MSGFLT_ALLOW = 1;
        private const int NIN_SELECT = WM_USER;
        private const int NIN_KEYSELECT = WM_USER + 1;

        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_CONTEXTMENU = 0x007B;

        private const uint TPM_RETURNCMD = 0x0100;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint MF_STRING = 0x00000000;
        private const uint MF_GRAYED = 0x00000001;
        private const uint MF_CHECKED = 0x00000008;
        private const uint MF_POPUP = 0x00000010;
        private const uint MF_SEPARATOR = 0x00000800;
        private const uint MIIM_FTYPE = 0x00000100;
        private const uint MIIM_BITMAP = 0x00000080;
        private const uint MFT_RADIOCHECK = 0x00000200;
        private const uint DIB_RGB_COLORS = 0;
        private const uint DI_NORMAL = 0x0003;

        private const uint CMD_OPEN = 2001;
        private const uint FirstItemCommand = 3000;

        private const int IDI_APPLICATION = 32512;

        /// <summary>How long the tooltip keeps telemetry awake after the pointer last moved over the icon.</summary>
        private static readonly TimeSpan HoverDemandDuration = TimeSpan.FromSeconds(6);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public int uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MENUITEMINFO
        {
            public uint cbSize;
            public uint fMask;
            public uint fType;
            public uint fState;
            public uint wID;
            public IntPtr hSubMenu;
            public IntPtr hbmpChecked;
            public IntPtr hbmpUnchecked;
            public UIntPtr dwItemData;
            public IntPtr dwTypeData;
            public uint cch;
            public IntPtr hbmpItem;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr CreateIconFromResourceEx(byte[] data, uint size, bool icon, uint version, int width, int height, uint flags);

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern uint ExtractIconEx(string szFileName, int nIconIndex, IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

        [DllImport("user32.dll")]
        private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr changeInfo);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
        private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

        [DllImport("user32.dll")]
        private static extern bool SetMenuItemInfo(IntPtr hMenu, uint item, bool fByPosition, ref MENUITEMINFO lpmii);

        [DllImport("user32.dll")]
        private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lpTPMParams);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
        private static extern int SetPreferredAppMode(int appMode);

        [DllImport("uxtheme.dll", EntryPoint = "#136")]
        private static extern void FlushMenuThemes();

        internal static void ApplyMenuTheme(bool isLight)
        {
            try
            {
                SetPreferredAppMode(isLight ? 3 : 2); // ForceLight / ForceDark, matching the app rather than Windows.
                FlushMenuThemes();
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private readonly IntPtr _hWnd;
        private readonly Action _onOpen;
        private readonly Func<IReadOnlyList<TrayMenuItem>> _buildMenu;
        private readonly uint _taskbarCreatedMsg;
        private readonly object _nidLock = new();
        private NOTIFYICONDATA _nid;
        private IntPtr _hIcon = IntPtr.Zero;
        private bool _ownsIcon = false;
        private bool _isCreated = false;
        private volatile bool _disposed = false;

        private readonly Timer _hoverTimer;
        private int _hoverActive;

        /// <param name="buildMenu">Entries shown below the "PreySense" header, built each time the menu opens.</param>
        public TrayIconManager(IntPtr hWnd, Action onOpen, Func<IReadOnlyList<TrayMenuItem>> buildMenu)
        {
            _hWnd = hWnd;
            _onOpen = onOpen;
            _buildMenu = buildMenu;
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
            _hoverTimer = new Timer(_ => EndHover(), null, Timeout.Infinite, Timeout.Infinite);

            ApplyMenuTheme(ThemeManager.IsLightTheme);

            // Explorer runs at medium integrity even when the startup task runs PreySense elevated, so both its
            // icon callbacks and its "TaskbarCreated" broadcast (sent after Explorer restarts, to re-add icons)
            // must be let through UIPI.
            foreach (uint message in TrayMessagesToAllow(WM_TRAY_CALLBACK, _taskbarCreatedMsg))
                if (_hWnd != IntPtr.Zero && !ChangeWindowMessageFilterEx(_hWnd, message, MSGFLT_ALLOW, IntPtr.Zero))
                    PreySense.AppLogger.Error($"Failed to allow tray message 0x{message:X}: {Marshal.GetLastWin32Error()}");

            InitTrayIcon();
            TelemetryCoordinator.SnapshotAvailable += OnSnapshotAvailable;
        }

        /// <summary>Messages Explorer sends that an elevated PreySense must accept (0 = not registered).</summary>
        internal static uint[] TrayMessagesToAllow(int callback, uint taskbarCreated) =>
            taskbarCreated == 0 ? [(uint)callback] : [(uint)callback, taskbarCreated];

        private void InitTrayIcon()
        {
            _hIcon = LoadTrayIcon(out _ownsIcon);

            _nid = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hWnd,
                uID = 1001,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
                uCallbackMessage = WM_TRAY_CALLBACK,
                hIcon = _hIcon,
                szTip = "PreySense"
            };

            AddIcon();
        }

        private void AddIcon()
        {
            lock (_nidLock)
            {
                _isCreated = Shell_NotifyIcon(NIM_ADD, ref _nid);
                if (_isCreated)
                {
                    _nid.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
                    Shell_NotifyIcon(NIM_SETVERSION, ref _nid);
                }
            }
        }

        private static IntPtr LoadTrayIcon(out bool ownsIcon)
        {
            try
            {
                using var stream = typeof(TrayIconManager).Assembly.GetManifestResourceStream("PreySense.TrayIcon.png");
                if (stream != null)
                {
                    byte[] data = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(data);
                    IntPtr h = CreateIconFromResourceEx(data, (uint)data.Length, true, 0x30000, 16, 16, 0);
                    if (h != IntPtr.Zero)
                    {
                        ownsIcon = true;
                        return h;
                    }
                }
            }
            catch { }

            try
            {
                string? exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    ExtractIconEx(exePath, 0, IntPtr.Zero, out IntPtr hSmall, 1);
                    if (hSmall != IntPtr.Zero)
                    {
                        ownsIcon = true;
                        return hSmall;
                    }
                }
            }
            catch { }

            ownsIcon = false;
            return LoadIcon(IntPtr.Zero, (IntPtr)IDI_APPLICATION);
        }

        public IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_disposed) return IntPtr.Zero;

            if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
            {
                AddIcon();
                ReAddTemperatureIcons();
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_TRAY_CALLBACK)
            {
                uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
                if (evt is WM_LBUTTONUP or WM_LBUTTONDBLCLK or NIN_SELECT or NIN_KEYSELECT)
                {
                    _onOpen?.Invoke();
                    handled = true;
                }
                else if (evt == WM_RBUTTONUP || evt == WM_CONTEXTMENU)
                {
                    ShowContextMenu(hwnd);
                    handled = true;
                }
                else if (evt == WM_MOUSEMOVE)
                {
                    BeginHover();
                    handled = true;
                }
            }

            return IntPtr.Zero;
        }

        // ---- Tooltip: usage and temperatures, read only while the pointer is over the icon ----

        private void BeginHover()
        {
            _hoverTimer.Change(HoverDemandDuration, Timeout.InfiniteTimeSpan);
            if (Interlocked.Exchange(ref _hoverActive, 1) == 1) return;

            // Show the last reading at once (if recent), then refresh as new readings arrive.
            if (!TelemetryCoordinator.IsSnapshotExpired())
                UpdateTooltip(FormatTooltip(TelemetryCoordinator.CurrentSnapshot));
            TelemetryCoordinator.SetDemand(TelemetryDemand.TrayTooltip, true);
        }

        private void EndHover()
        {
            if (Interlocked.Exchange(ref _hoverActive, 0) == 0) return;
            TelemetryCoordinator.SetDemand(TelemetryDemand.TrayTooltip, false);
        }

        private void OnSnapshotAvailable(TelemetrySnapshot snapshot)
        {
            if (Volatile.Read(ref _hoverActive) == 1 && !_disposed)
                UpdateTooltip(FormatTooltip(snapshot));
            OnTemperatureSnapshot(snapshot);
        }

        /// <summary>"PreySense", then one line per device: usage · temperature ("—" when unknown).</summary>
        internal static string FormatTooltip(TelemetrySnapshot snapshot)
        {
            if (!snapshot.IsValid) return "PreySense";
            static string Part(int? value, string unit) =>
                value is { } v ? v.ToString(CultureInfo.InvariantCulture) + unit : "—";
            return $"PreySense\nCPU  {Part(snapshot.CpuUsage, "%")} · {Part(snapshot.CpuTemp, "°C")}\n"
                 + $"GPU  {Part(snapshot.GpuUsage, "%")} · {Part(snapshot.GpuTemp, "°C")}";
        }

        private void UpdateTooltip(string text)
        {
            lock (_nidLock)
            {
                if (_disposed || !_isCreated || _nid.szTip == text) return;
                _nid.szTip = text.Length > 127 ? text[..127] : text;
                _nid.uFlags = NIF_TIP | NIF_SHOWTIP;
                Shell_NotifyIcon(NIM_MODIFY, ref _nid);
                _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
            }
        }

        // ---- Context menu ----

        private static IntPtr CreateAlphaMenuBitmap(IntPtr icon)
        {
            const int size = 16;
            var bitmapInfo = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32
                }
            };

            IntPtr bitmap = CreateDIBSection(IntPtr.Zero, ref bitmapInfo, DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;

            Marshal.Copy(new byte[size * size * 4], 0, bits, size * size * 4);
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero)
            {
                DeleteObject(bitmap);
                return IntPtr.Zero;
            }

            IntPtr previous = SelectObject(dc, bitmap);
            bool drawn = DrawIconEx(dc, 0, 0, icon, size, size, 0, IntPtr.Zero, DI_NORMAL);
            SelectObject(dc, previous);
            DeleteDC(dc);

            if (!drawn)
            {
                DeleteObject(bitmap);
                return IntPtr.Zero;
            }

            return bitmap;
        }

        /// <summary>Appends entries (recursively for submenus) and records the action behind each command id.</summary>
        private static void AppendItems(IntPtr menu, IReadOnlyList<TrayMenuItem> items, Dictionary<uint, Action> actions, ref uint nextId)
        {
            foreach (var item in items)
            {
                if (item.IsSeparator)
                {
                    AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, string.Empty);
                    continue;
                }

                uint flags = MF_STRING | (item.Checked ? MF_CHECKED : 0) | (item.Enabled ? 0 : MF_GRAYED);
                if (item.Children is { Count: > 0 } children)
                {
                    IntPtr submenu = CreatePopupMenu();
                    if (submenu == IntPtr.Zero) continue;
                    AppendItems(submenu, children, actions, ref nextId);
                    // The parent menu owns the submenu from here and destroys it with itself.
                    AppendMenu(menu, flags | MF_POPUP, (UIntPtr)(ulong)submenu, item.Text);
                    continue;
                }

                uint id = nextId++;
                AppendMenu(menu, flags, (UIntPtr)id, item.Text);
                if (item.Radio)
                {
                    var info = new MENUITEMINFO
                    {
                        cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(),
                        fMask = MIIM_FTYPE,
                        fType = MFT_RADIOCHECK
                    };
                    SetMenuItemInfo(menu, id, false, ref info);
                }
                if (item.Invoke != null && item.Enabled)
                    actions[id] = item.Invoke;
            }
        }

        private void ShowContextMenu(IntPtr hwnd)
        {
            ApplyMenuTheme(ThemeManager.IsLightTheme);
            GetCursorPos(out POINT pt);
            SetForegroundWindow(hwnd);

            IntPtr hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return;

            AppendMenu(hMenu, MF_STRING, (UIntPtr)CMD_OPEN, "PreySense");
            AppendMenu(hMenu, MF_SEPARATOR, UIntPtr.Zero, string.Empty);

            var actions = new Dictionary<uint, Action>();
            uint nextId = FirstItemCommand;
            try
            {
                AppendItems(hMenu, _buildMenu(), actions, ref nextId);
            }
            catch (Exception ex)
            {
                PreySense.AppLogger.Error($"Tray menu could not be built: {ex.Message}");
            }

            IntPtr menuBitmap = _hIcon != IntPtr.Zero ? CreateAlphaMenuBitmap(_hIcon) : IntPtr.Zero;
            if (menuBitmap != IntPtr.Zero)
            {
                var menuItem = new MENUITEMINFO
                {
                    cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(),
                    fMask = MIIM_BITMAP,
                    hbmpItem = menuBitmap
                };
                SetMenuItemInfo(hMenu, CMD_OPEN, false, ref menuItem);
            }

            uint cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, hwnd, IntPtr.Zero);
            DestroyMenu(hMenu);
            if (menuBitmap != IntPtr.Zero) DeleteObject(menuBitmap);
            PostMessage(hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);

            if (cmd == CMD_OPEN)
            {
                _onOpen?.Invoke();
            }
            else if (actions.TryGetValue(cmd, out var action))
            {
                try { action(); }
                catch (Exception ex) { PreySense.AppLogger.Error($"Tray menu action failed: {ex}"); }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            TelemetryCoordinator.SnapshotAvailable -= OnSnapshotAvailable;
            _hoverTimer.Dispose();
            EndHover();
            RemoveTemperatureIcons();

            lock (_nidLock)
            {
                if (_isCreated)
                {
                    Shell_NotifyIcon(NIM_DELETE, ref _nid);
                    _isCreated = false;
                }
            }

            if (_hIcon != IntPtr.Zero)
            {
                if (_ownsIcon)
                    DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
                _ownsIcon = false;
            }
        }
    }
}
