using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using PreySense;

namespace PreySense.Helpers
{
    public static class DeviceHelper
    {
        private static readonly DisplayPowerStateCache PowerStateCache =
            new(FindDisplayInstanceId, ReadPowerStateByInstanceId, TimeProvider.System);

        private const uint DIGCF_PRESENT = 0x00000002;
        private const int CR_SUCCESS = 0;

        private static readonly Guid DisplayClassGuid = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
        // DEVPKEY_Device_PowerData from devpkey.h.
        private static readonly DevicePropertyKey PowerDataKey =
            new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 32);

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct DevicePropertyKey(Guid format, uint id)
        {
            public readonly Guid Format = format;
            public readonly uint Id = id;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid classGuid;
            public int devInst;
            public IntPtr reserved;
        }

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, int memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, int property, out int propertyRegDataType, StringBuilder propertyBuffer, int propertyBufferSize, out int requiredSize);

        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)]
        private static extern bool ReadDeviceProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
            int property, out int dataType, byte[] buffer, int bufferSize, out int requiredSize);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CM_Get_Device_IDW(int devInst, [Out] char[] instanceId, int length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int CM_Locate_DevNodeW(out int devInst, string instanceId, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern int CM_Get_DevNode_PropertyW(int devInst, in DevicePropertyKey key, out uint propertyType,
            ref byte buffer, ref uint length, uint flags);

        /// <summary>Reads Windows-maintained CM_POWER_DATA; does not query the GPU driver.</summary>
        public static int? GetDisplayDevicePowerState(string hardwareIdSubstring) =>
            PowerStateCache.Read(hardwareIdSubstring);

        public static void InvalidateDisplayDevicePowerStateCache() => PowerStateCache.Invalidate();

        internal sealed class DisplayPowerStateCache(
            Func<string, string?> findInstanceId,
            Func<string, (bool Present, int? State)> readPowerState,
            TimeProvider time)
        {
            private readonly object _gate = new();
            private readonly Dictionary<string, (string? InstanceId, int? State, long Timestamp)> _entries =
                new(StringComparer.OrdinalIgnoreCase);

            public int? Read(string hardwareId)
            {
                lock (_gate)
                {
                    if (_entries.TryGetValue(hardwareId, out var cached) &&
                        time.GetElapsedTime(cached.Timestamp) < TimeSpan.FromSeconds(cached.InstanceId is null ? 30 : 1))
                        return cached.State;

                    string? instanceId = cached.InstanceId;
                    var reading = instanceId is null ? default : readPowerState(instanceId);
                    if (!reading.Present)
                    {
                        instanceId = findInstanceId(hardwareId);
                        reading = instanceId is null ? default : readPowerState(instanceId);
                    }

                    // An unreadable PowerData property can recover without rediscovering a present device.
                    _entries[hardwareId] = (reading.Present ? instanceId : null, reading.State, time.GetTimestamp());
                    return reading.State;
                }
            }

            public void Invalidate()
            {
                lock (_gate) _entries.Clear();
            }
        }

        private static string? FindDisplayInstanceId(string hardwareIdSubstring)
        {
            Guid displayGuid = DisplayClassGuid;
            IntPtr devices = SetupDiGetClassDevs(ref displayGuid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (devices == IntPtr.Zero || devices == new IntPtr(-1)) return null;
            try
            {
                var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                var ids = new byte[4096];
                for (int index = 0; SetupDiEnumDeviceInfo(devices, index, ref info); index++)
                {
                    if (!ReadDeviceProperty(devices, ref info, 1, out _, ids, ids.Length, out int size)) continue;
                    if (!Encoding.Unicode.GetString(ids, 0, size).Contains(hardwareIdSubstring, StringComparison.OrdinalIgnoreCase)) continue;
                    var instanceId = new char[512];
                    if (CM_Get_Device_IDW(info.devInst, instanceId, instanceId.Length, 0) != CR_SUCCESS) return null;
                    int end = Array.IndexOf(instanceId, '\0');
                    return end > 0 ? new string(instanceId, 0, end) : null;
                }
                return null;
            }
            finally { SetupDiDestroyDeviceInfoList(devices); }
        }

        private static (bool Present, int? State) ReadPowerStateByInstanceId(string instanceId)
        {
            if (CM_Locate_DevNodeW(out int devInst, instanceId, 0) != CR_SUCCESS)
                return (false, null);

            Span<byte> power = stackalloc byte[256];
            uint length = (uint)power.Length;
            int result = CM_Get_DevNode_PropertyW(devInst, in PowerDataKey, out _,
                ref MemoryMarshal.GetReference(power), ref length, 0);
            return (true, result == CR_SUCCESS && length <= power.Length
                ? DecodeDisplayDevicePowerState(power[..(int)length]) : null);
        }

        public static int? DecodeDisplayDevicePowerState(ReadOnlySpan<byte> powerData)
        {
            if (powerData.Length < 8) return null;
            uint size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(powerData);
            if (size < 8 || size > powerData.Length) return null;
            int state = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(powerData.Slice(4));
            return state is >= 1 and <= 4 ? state : null;
        }

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, int devInst, uint flags);

        private const uint DN_STARTED = 0x00000008;

        /// <summary>
        /// True when NVIDIA is the running display adapter and the Intel or AMD GPU is not.
        /// A BIOS dGPU-only boot leaves the iGPU present but not started. Reads Configuration Manager devnode
        /// status (no WMI, no driver query), so a sleeping dGPU is not woken.
        /// </summary>
        public static bool IsDiscreteGpuOnlyDisplay()
        {
            Guid displayGuid = DisplayClassGuid;
            IntPtr devices = SetupDiGetClassDevs(ref displayGuid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (devices == IntPtr.Zero || devices == new IntPtr(-1)) return false;
            try
            {
                var adapters = new System.Collections.Generic.List<(bool Integrated, bool Discrete, bool Started)>();
                var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                var ids = new byte[4096];
                for (int index = 0; SetupDiEnumDeviceInfo(devices, index, ref info); index++)
                {
                    if (!ReadDeviceProperty(devices, ref info, 1, out _, ids, ids.Length, out int size)) continue;
                    string id = Encoding.Unicode.GetString(ids, 0, size);
                    bool integrated = id.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ||
                                      id.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase);
                    bool discrete = !integrated && id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase);
                    if (!integrated && !discrete) continue;
                    bool started = CM_Get_DevNode_Status(out uint status, out uint problem, info.devInst, 0) == 0 &&
                                   problem == 0 && (status & DN_STARTED) != 0;
                    adapters.Add((integrated, discrete, started));
                }
                return IsDiscreteOnly(adapters);
            }
            catch (Exception ex)
            {
                AppLogger.Log($"IsDiscreteGpuOnlyDisplay failed: {ex.Message}");
                return false;
            }
            finally { SetupDiDestroyDeviceInfoList(devices); }
        }

        /// <summary>NVIDIA started and no integrated GPU started; with nothing started, NVIDIA present and no iGPU.</summary>
        internal static bool IsDiscreteOnly(System.Collections.Generic.IEnumerable<(bool Integrated, bool Discrete, bool Started)> adapters)
        {
            bool integratedStarted = false, discreteStarted = false, hasIntegrated = false, hasDiscrete = false;
            foreach (var (integrated, discrete, started) in adapters)
            {
                hasIntegrated |= integrated;
                hasDiscrete |= discrete;
                integratedStarted |= integrated && started;
                discreteStarted |= discrete && started;
            }
            if (integratedStarted || discreteStarted) return discreteStarted && !integratedStarted;
            return hasDiscrete && !hasIntegrated;
        }

        public static bool HasPresentDisplayDevice(string hardwareIdSubstring)
        {
            Guid displayGuid = DisplayClassGuid;
            IntPtr devInfoSet = SetupDiGetClassDevs(ref displayGuid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (devInfoSet == IntPtr.Zero || devInfoSet.ToInt64() == -1)
                return false;

            try
            {
                SP_DEVINFO_DATA devInfoData = new SP_DEVINFO_DATA();
                devInfoData.cbSize = Marshal.SizeOf(devInfoData);

                int memberIndex = 0;
                while (SetupDiEnumDeviceInfo(devInfoSet, memberIndex, ref devInfoData))
                {
                    memberIndex++;

                    StringBuilder buffer = new StringBuilder(1000);
                    if (SetupDiGetDeviceRegistryProperty(devInfoSet, ref devInfoData, 1, out _, buffer, buffer.Capacity, out _))
                    {
                        string hwId = buffer.ToString().ToUpperInvariant();
                        if (hwId.Contains(hardwareIdSubstring.ToUpperInvariant()))
                            return true;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"HasPresentDisplayDevice failed: {ex.Message}");
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }

            return false;
        }

    }
}
