using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PreySense.Helpers;

public static partial class DisplayManager
{
    private const uint QdcAllPaths = 1;
    private const uint ExternalDisplayPort = 10;
    private const uint DisplayConfigDeviceInfoGetTargetBaseType = 6;
    private static readonly object PanelIdentityGate = new();
    private static string? _embeddedPanelPath;
    private static string? _verifiedDisplayPortPath;

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigTargetBaseType
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
        public uint OutputTechnology;
    }

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetTargetBaseType(ref DisplayConfigTargetBaseType request);

    internal readonly record struct PanelRoute(
        string? Source, string? MonitorPath, string? Name, uint Technology, uint BaseTechnology)
    {
        public bool IsEmbedded => IsBuiltInOutputTechnology(Technology)
            || Technology == ExternalDisplayPort && IsBuiltInOutputTechnology(BaseTechnology);
    }

    private static PanelRoute[] ReadPanelRoutes(bool active = true)
    {
        var paths = QueryPaths(active ? QdcOnlyActivePaths : QdcAllPaths);
        var routes = new PanelRoute[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            var source = new DisplayConfigSourceDeviceName
            {
                Type = DisplayConfigDeviceInfoGetSourceName,
                Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                AdapterId = path.SourceInfo.AdapterId,
                Id = path.SourceInfo.Id
            };
            string? sourceName = active && DisplayConfigGetDeviceInfo(ref source) == ErrorSuccess &&
                !string.IsNullOrEmpty(source.ViewGdiDeviceName)
                ? source.ViewGdiDeviceName : null;

            var targetPath = path.TargetInfo;
            bool named = TryGetTargetName(targetPath, out var target);
            uint technology = targetPath.OutputTechnology;
            // Inactive paths have incomplete path data. The target name supplies its reported connector.
            if (!active && named) technology = target.OutputTechnology;
            var baseType = new DisplayConfigTargetBaseType
            {
                Type = DisplayConfigDeviceInfoGetTargetBaseType,
                Size = (uint)Marshal.SizeOf<DisplayConfigTargetBaseType>(),
                AdapterId = targetPath.AdapterId,
                Id = targetPath.Id
            };
            uint baseTechnology = technology == ExternalDisplayPort && DisplayConfigGetTargetBaseType(ref baseType) == ErrorSuccess
                ? baseType.OutputTechnology : technology;
            routes[i] = new PanelRoute(sourceName, named ? target.MonitorDevicePath : null,
                named ? target.MonitorFriendlyDeviceName?.Trim() : null, technology, baseTechnology);
        }
        return routes;
    }

    private static PanelRoute? FindBuiltInPanel(IReadOnlyList<PanelRoute> active)
    {
        lock (PanelIdentityGate)
            return SelectBuiltInPanel(active, () => ReadPanelRoutes(active: false), ReadMonitorEdid,
                ref _embeddedPanelPath, ref _verifiedDisplayPortPath);
    }

    internal static PanelRoute? SelectBuiltInPanel(IReadOnlyList<PanelRoute> active,
        Func<IReadOnlyList<PanelRoute>> readAll, Func<string, string?> readEdid,
        ref string? embeddedPath, ref string? verifiedDisplayPortPath)
    {
        var embedded = active.Where(route => route.IsEmbedded).ToArray();
        if (embedded.Length > 1) return null;
        if (embedded is [var panel])
        {
            if (!string.IsNullOrWhiteSpace(panel.MonitorPath) && !SamePath(panel.MonitorPath, embeddedPath))
            {
                embeddedPath = panel.MonitorPath;
                verifiedDisplayPortPath = null;
            }
            return panel;
        }

        var displayPort = active.Where(route => route.Technology == ExternalDisplayPort).ToArray();
        if (displayPort.Length == 0) return null;
        string? knownAlias = verifiedDisplayPortPath;
        string? knownEmbedded = embeddedPath;
        var known = displayPort.Where(route => !string.IsNullOrWhiteSpace(route.MonitorPath)
            && (SamePath(route.MonitorPath, knownAlias) || SamePath(route.MonitorPath, knownEmbedded))).ToArray();
        if (known.Length > 0) return known is [var match] ? match : null;

        // At cold startup an inactive embedded target can establish the panel's identity.
        string?[] references = embeddedPath != null ? [embeddedPath] : readAll().Where(route => route.IsEmbedded)
            .Select(route => route.MonitorPath).Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (references is not [string reference] || readEdid(reference) is not { } expectedEdid)
            return null;

        PanelRoute? candidate = null;
        foreach (var route in displayPort)
        {
            if (string.IsNullOrWhiteSpace(route.MonitorPath) || readEdid(route.MonitorPath) is not { } actualEdid)
                return null;
            if (!string.Equals(actualEdid, expectedEdid, StringComparison.Ordinal)) continue;
            if (candidate.HasValue) return null;
            candidate = route;
        }
        if (candidate is { MonitorPath: { } alias } && !SamePath(alias, reference))
            verifiedDisplayPortPath = alias;
        return candidate;
    }

    internal static string? GetExclusiveSource(IReadOnlyList<PanelRoute> routes, PanelRoute? panel)
    {
        if (panel?.Source is not { Length: > 0 } source || routes.Any(route => string.IsNullOrEmpty(route.Source)))
            return null;
        // In clone mode a source-mode change would also retime the other target.
        return routes.Count(route => SamePath(route.Source, source)) == 1 ? source : null;
    }

    private static bool SamePath(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string? ReadMonitorEdid(string path)
    {
        if (!path.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase)) return null;
        int separator = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (separator <= 4) return null;
        string instance = path[4..separator].Replace('#', '\\');
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}\Device Parameters");
            if (key?.GetValue("EDID") is not byte[] edid || edid.Length < 128 ||
                !edid.AsSpan(0, 8).SequenceEqual(new byte[] { 0, 255, 255, 255, 255, 255, 255, 0 }))
                return null;
            // The final two base-block bytes vary with the extension count and its checksum.
            return Convert.ToHexString(edid.AsSpan(0, 126));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return null;
        }
    }
}
