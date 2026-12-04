using System;
using System.Runtime.InteropServices;

namespace PreySense.Helpers
{
    public static partial class DisplayManager
    {
        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, int dwflags, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        private const int DM_DISPLAYFREQUENCY = 0x400000;

        public static string? GetPrimaryDeviceName()
        {
            var dispDev = new DISPLAY_DEVICE();
            dispDev.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            uint devIdx = 0;
            while (EnumDisplayDevices(null, devIdx, ref dispDev, 0))
            {
                if ((dispDev.StateFlags & 4) != 0) // DISPLAY_DEVICE_PRIMARY_DEVICE
                {
                    return dispDev.DeviceName;
                }
                devIdx++;
            }
            return null;
        }

        /// <summary>Windows' active primary-display adapter; this does not open a vendor GPU client.</summary>
        public static string? GetPrimaryDisplayGpuName()
        {
            for (uint index = 0; ; index++)
            {
                var device = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, index, ref device, 0)) return null;
                // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP | DISPLAY_DEVICE_PRIMARY_DEVICE
                if ((device.StateFlags & 5) == 5)
                    return string.IsNullOrWhiteSpace(device.DeviceString) ? null : device.DeviceString.Trim();
            }
        }

        // Windows display path API (CCD): lets refresh-rate control target the laptop panel only,
        // never an external monitor that happens to be primary.
        private const uint QdcOnlyActivePaths = 0x2;
        private const uint DisplayConfigDeviceInfoGetSourceName = 1;
        private const int ErrorSuccess = 0;
        private const int ErrorInsufficientBuffer = 122;

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathSourceInfo { public Luid AdapterId; public uint Id; public uint ModeInfoIdx; public uint StatusFlags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathTargetInfo
        {
            public Luid AdapterId; public uint Id; public uint ModeInfoIdx; public uint OutputTechnology;
            public uint Rotation; public uint Scaling; public uint RefreshNumerator; public uint RefreshDenominator;
            public uint ScanLineOrdering; public int TargetAvailable; public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathInfo { public DisplayConfigPathSourceInfo SourceInfo; public DisplayConfigPathTargetInfo TargetInfo; public uint Flags; }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct DisplayConfigModeInfo { [FieldOffset(0)] public uint InfoType; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayConfigSourceDeviceName
        {
            public uint Type; public uint Size; public Luid AdapterId; public uint Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayConfigPathInfo[] paths,
            ref uint modeCount, [Out] DisplayConfigModeInfo[] modes, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName request);

        private const uint DisplayConfigDeviceInfoGetTargetName = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayConfigTargetDeviceName
        {
            public uint Type; public uint Size; public Luid AdapterId; public uint Id;
            public uint Flags; public uint OutputTechnology; public ushort EdidManufactureId; public ushort EdidProductCodeId;
            public uint ConnectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string MonitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath;
        }

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetTargetName(ref DisplayConfigTargetDeviceName request);

        /// <summary>
        /// An active display. <see cref="Id"/> is the current monitor device path.
        /// <see cref="GdiName"/> (\\.\DISPLAYn) is only valid for this snapshot.
        /// </summary>
        public sealed record DisplayTargetInfo(string Id, string GdiName, string Name, bool IsBuiltIn);

        /// <summary>Active displays from the Windows display path API, built-in panel first.</summary>
        public static System.Collections.Generic.List<DisplayTargetInfo> GetActiveDisplays()
        {
            var displays = new System.Collections.Generic.List<DisplayTargetInfo>();
            try
            {
                var routes = ReadPanelRoutes();
                var panel = FindBuiltInPanel(routes);
                foreach (var route in routes)
                {
                    if (string.IsNullOrEmpty(route.Source)) continue;
                    bool builtIn = route == panel;
                    string id = !string.IsNullOrEmpty(route.MonitorPath) ? route.MonitorPath : route.Source;
                    // Clone/duplicate mode: several targets share one source; one entry per source.
                    int existing = displays.FindIndex(d => d.GdiName.Equals(route.Source, StringComparison.OrdinalIgnoreCase));
                    var display = new DisplayTargetInfo(id, route.Source, route.Name ?? string.Empty, builtIn);
                    if (existing < 0)
                        displays.Add(display);
                    else if (builtIn && !displays[existing].IsBuiltIn)
                        displays[existing] = display;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"DisplayManager: display enumeration failed: {ex.Message}");
            }
            displays.Sort((a, b) => b.IsBuiltIn.CompareTo(a.IsBuiltIn));
            return displays;
        }

        private static DisplayConfigPathInfo[] QueryPaths(uint flags)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int status = GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount);
                if (status != ErrorSuccess) break;
                var paths = new DisplayConfigPathInfo[pathCount];
                var modes = new DisplayConfigModeInfo[modeCount];
                status = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (status == ErrorInsufficientBuffer) continue;
                if (status != ErrorSuccess) break;
                Array.Resize(ref paths, (int)pathCount);
                return paths;
            }
            return [];
        }

        /// <summary>GDI name for a display id; null id means the built-in panel.</summary>
        private static string? ResolveDeviceName(string? displayId, bool requireExclusivePanelSource = false)
        {
            if (displayId is null) return GetBuiltInPanelDeviceName(requireExclusivePanelSource);
            foreach (var display in GetActiveDisplays())
                if (display.Id.Equals(displayId, StringComparison.OrdinalIgnoreCase)) return display.GdiName;
            return null;
        }

        /// <summary>Internal, LVDS, embedded DisplayPort and embedded UDI are built-in panels.</summary>
        internal static bool IsBuiltInOutputTechnology(uint technology) =>
            technology is 0x80000000u or 6u or 11u or 13u;

        private static bool TryGetTargetName(DisplayConfigPathTargetInfo path, out DisplayConfigTargetDeviceName target)
        {
            target = new DisplayConfigTargetDeviceName
            {
                Type = DisplayConfigDeviceInfoGetTargetName,
                Size = (uint)Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                AdapterId = path.AdapterId,
                Id = path.Id
            };
            return DisplayConfigGetTargetName(ref target) == ErrorSuccess;
        }

        /// <summary>
        /// GDI name (e.g. \\.\DISPLAY1) of the active built-in panel, or null when the panel is off
        /// (lid closed, external-only projection). The name changes with Advanced Optimus, so look it up per call.
        /// </summary>
        public static string? GetBuiltInPanelDeviceName() => GetBuiltInPanelDeviceName(requireExclusiveSource: false);

        private static string? GetBuiltInPanelDeviceName(bool requireExclusiveSource)
        {
            try
            {
                var routes = ReadPanelRoutes();
                var panel = FindBuiltInPanel(routes);
                return requireExclusiveSource ? GetExclusiveSource(routes, panel) : panel?.Source;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"DisplayManager: built-in panel lookup failed: {ex.Message}");
            }
            return null;
        }

        public static bool IsBuiltInPanelActive => GetBuiltInPanelDeviceName() != null;

        /// <summary>
        /// Graphics adapter currently driving a display (null id = built-in panel, or the primary display
        /// while the panel is off). With NVIDIA Advanced Optimus this changes live, e.g. Intel → NVIDIA.
        /// </summary>
        public static string? GetDisplayGpuName(string? displayId)
        {
            // The dashboard asks every second. Display changes and resume clear the cache; the time limit only
            // covers a missed notification.
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (DisplayGpuNameGate)
            {
                if (_displayGpuNameTicks != 0 && now - _displayGpuNameTicks < DisplayGpuNameCacheTicks &&
                    string.Equals(_displayGpuNameKey, displayId, StringComparison.OrdinalIgnoreCase))
                    return _displayGpuName;
            }
            string? name = QueryDisplayGpuName(displayId);
            lock (DisplayGpuNameGate)
            {
                (_displayGpuNameKey, _displayGpuName, _displayGpuNameTicks) = (displayId, name, now);
            }
            return name;
        }

        private static readonly object DisplayGpuNameGate = new();
        private static readonly long DisplayGpuNameCacheTicks = System.Diagnostics.Stopwatch.Frequency * 5;
        private static string? _displayGpuNameKey, _displayGpuName;
        private static long _displayGpuNameTicks;

        /// <summary>Drops the cached adapter name after a display, GPU mode or resume change.</summary>
        public static void InvalidateDisplayGpuNameCache()
        {
            lock (DisplayGpuNameGate) _displayGpuNameTicks = 0;
        }

        private static string? QueryDisplayGpuName(string? displayId)
        {
            string? gdi = ResolveDeviceName(displayId);
            if (gdi is null)
                return displayId is null ? GetPrimaryDisplayGpuName() : null;
            for (uint index = 0; ; index++)
            {
                var device = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, index, ref device, 0)) return null;
                if (string.Equals(device.DeviceName, gdi, StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrWhiteSpace(device.DeviceString) ? null : device.DeviceString.Trim();
            }
        }

        public static System.Collections.Generic.List<int> GetSupportedRefreshRates() => GetSupportedRefreshRates(null);

        /// <summary>Rates the display offers at its current resolution (only those can be switched to).</summary>
        public static System.Collections.Generic.List<int> GetSupportedRefreshRates(string? displayId)
        {
            var rates = new System.Collections.Generic.List<int>();
            string? devName = ResolveDeviceName(displayId);
            if (devName is null) return rates;
            DEVMODE current = new();
            current.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            bool haveCurrent = EnumDisplaySettings(devName, -1, ref current);
            DEVMODE dm = new();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            int modeNum = 0;
            while (EnumDisplaySettings(devName, modeNum, ref dm))
            {
                bool sameResolution = !haveCurrent
                    || (dm.dmPelsWidth == current.dmPelsWidth && dm.dmPelsHeight == current.dmPelsHeight);
                if (sameResolution && dm.dmDisplayFrequency > 1 && !rates.Contains(dm.dmDisplayFrequency))
                {
                    rates.Add(dm.dmDisplayFrequency);
                }
                modeNum++;
            }
            rates.Sort();
            return rates;
        }

        public static int GetCurrentRefreshRate() => GetCurrentRefreshRate(null);

        public static int GetCurrentRefreshRate(string? displayId)
        {
            string? devName = ResolveDeviceName(displayId);
            if (devName is null) return 0;
            DEVMODE dm = new();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (EnumDisplaySettings(devName, -1, ref dm))
            {
                return dm.dmDisplayFrequency;
            }
            return 0;
        }

        public static bool SetRefreshRate(int hz) => SetRefreshRate(hz, null);

        /// <summary>Retimes one display; null id is the built-in panel. Other displays are never touched.</summary>
        public static bool SetRefreshRate(int hz, string? displayId)
        {
            try
            {
                string? devName = ResolveDeviceName(displayId, requireExclusivePanelSource: true);
                if (devName is null)
                {
                    AppLogger.Log("DisplayManager: selected display is inactive or shares the panel source; refresh rate was not changed.");
                    return false;
                }
                DEVMODE currentDm = new();
                currentDm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                if (!EnumDisplaySettings(devName, -1, ref currentDm))
                {
                    AppLogger.Log($"DisplayManager: Failed to get current display settings for {devName ?? "primary"}");
                    return false;
                }

                if (currentDm.dmDisplayFrequency == hz)
                {
                    AppLogger.Log($"DisplayManager: {hz}Hz is already active on {devName ?? "primary"}.");
                    return true;
                }

                DEVMODE targetDm = new();
                targetDm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                DEVMODE fallbackDm = new();
                bool foundExact = false;
                bool foundFallback = false;
                int modeNum = 0;
                while (EnumDisplaySettings(devName, modeNum, ref targetDm))
                {
                    if (targetDm.dmPelsWidth == currentDm.dmPelsWidth &&
                        targetDm.dmPelsHeight == currentDm.dmPelsHeight &&
                        targetDm.dmDisplayFrequency == hz)
                    {
                        if (!foundFallback)
                        {
                            fallbackDm = targetDm;
                            foundFallback = true;
                        }
                        if (targetDm.dmBitsPerPel == currentDm.dmBitsPerPel &&
                            targetDm.dmDisplayOrientation == currentDm.dmDisplayOrientation &&
                            targetDm.dmDisplayFixedOutput == currentDm.dmDisplayFixedOutput)
                        {
                            foundExact = true;
                            break;
                        }
                    }
                    modeNum++;
                }

                if (!foundExact)
                {
                    if (foundFallback)
                    {
                        targetDm = fallbackDm;
                    }
                    else
                    {
                        targetDm = currentDm;
                        targetDm.dmDisplayFrequency = hz;
                        targetDm.dmFields = DM_DISPLAYFREQUENCY | 0x80000 | 0x100000;
                    }
                }

                int result = ChangeDisplaySettingsEx(devName, ref targetDm, IntPtr.Zero, 0, IntPtr.Zero);

                AppLogger.Log($"DisplayManager: Set refresh rate on {devName} to {hz}Hz, result={result}");
                return result == 0;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"DisplayManager: Failed to set refresh rate to {hz}Hz: {ex.Message}");
            }
            return false;
        }
    }
}
