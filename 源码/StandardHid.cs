using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static partial class Receiver
{
    private const int FeatureReport = 2;
    private const ushort BatteryPage = 0x06;
    private const ushort BatteryStrength = 0x20;
    private const int DevPropTypeString = 0x12;
    private static readonly PropertyKey InstanceIdKey = new PropertyKey
    {
        Format = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"),
        Id = 256
    };

    private sealed class StandardBattery
    {
        public string Path, UsbId, Name;
        public DeviceKind Kind;
        public int ReportType;
        public ushort ReportLength;
        public BatteryValueCaps Value;
    }

    private static StandardBattery standardKeyboard, standardMouse;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    // HIDP_VALUE_CAPS uses one-byte BOOLEANs and a 16-byte usage union.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct BatteryValueCaps
    {
        [FieldOffset(2)] public byte ReportId;
        [FieldOffset(6)] public ushort LinkCollection;
        [FieldOffset(15)] public byte IsAbsolute;
        [FieldOffset(18)] public ushort BitSize;
        [FieldOffset(20)] public ushort ReportCount;
        [FieldOffset(40)] public int LogicalMin;
        [FieldOffset(44)] public int LogicalMax;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_Interface_PropertyW(string path, ref PropertyKey key, out int type,
        [Out] byte[] value, ref int size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint node, string instanceId, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_IDW(uint node, StringBuilder buffer, int length, uint flags);
    [DllImport("hid.dll")]
    private static extern int HidP_GetSpecificValueCaps(int reportType, ushort page, ushort collection, ushort usage,
        [Out] BatteryValueCaps[] values, ref ushort count, IntPtr data);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] report, int length);
    [DllImport("hid.dll")]
    private static extern int HidP_GetUsageValue(int reportType, ushort page, ushort collection, ushort usage,
        out uint value, IntPtr data, byte[] report, int length);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetInputReport(SafeFileHandle handle, [In, Out] byte[] report, int length);

    private static IEnumerable<StandardBattery> FindStandardBatteries(string[] paths)
    {
        var kinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var primaryKinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var unclassified = new List<StandardBattery>();
        foreach (string path in paths)
        {
            if (!path.StartsWith(@"\\?\hid#", StringComparison.OrdinalIgnoreCase))
                continue;
            string usbId = GetUsbDeviceId(path);
            if (usbId == null)
                continue;

            using (var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                IntPtr data;
                if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                    continue;
                try
                {
                    var caps = new ushort[32];
                    if (HidP_GetCaps(data, caps) < 0)
                        continue;
                    bool mouse = caps[1] == 1 && caps[0] == 2;
                    bool keyboard = caps[1] == 1 && caps[0] == 6;
                    if (mouse || keyboard)
                    {
                        int existing;
                        kinds.TryGetValue(usbId, out existing);
                        kinds[usbId] = existing | (mouse ? 1 : 2);
                        if (path.IndexOf("&mi_00", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            int pExisting;
                            primaryKinds.TryGetValue(usbId, out pExisting);
                            primaryKinds[usbId] = pExisting | (mouse ? 1 : 2);
                        }
                    }

                    foreach (int reportType in new[] { FeatureReport, 0 })
                    {
                        ushort count = caps[reportType == FeatureReport ? 30 : 24];
                        if (caps[reportType == FeatureReport ? 4 : 2] == 0 || count == 0)
                            continue;
                        var values = new BatteryValueCaps[count];
                        if (HidP_GetSpecificValueCaps(reportType, BatteryPage, 0, BatteryStrength, values, ref count, data) < 0)
                            continue;
                        for (int i = 0; i < count; i++)
                        {
                            var value = values[i];
                            if (value.IsAbsolute == 0 || value.ReportCount != 1 || value.BitSize == 0
                                || value.BitSize > 32 || value.LogicalMax <= value.LogicalMin)
                                continue;
                            var device = new StandardBattery
                            {
                                Path = path, UsbId = usbId, Name = ReadProductName(handle),
                                ReportType = reportType, ReportLength = caps[reportType == FeatureReport ? 4 : 2], Value = value,
                                Kind = mouse ? DeviceKind.Mouse : DeviceKind.Keyboard
                            };
                            if (mouse || keyboard)
                                yield return device;
                            else
                                unclassified.Add(device);
                        }
                    }
                }
                finally { HidD_FreePreparsedData(data); }
            }
        }

        // Separate battery collections can be assigned when their USB receiver has only one device kind.
        foreach (var device in unclassified)
        {
            int kind;
            if (!kinds.TryGetValue(device.UsbId, out kind))
                continue;
            if (kind == 3)
                primaryKinds.TryGetValue(device.UsbId, out kind);
            if (kind != 1 && kind != 2)
                continue;
            device.Kind = kind == 1 ? DeviceKind.Mouse : DeviceKind.Keyboard;
            yield return device;
        }
    }

    private static string GetUsbDeviceId(string path)
    {
        var key = InstanceIdKey;
        var bytes = new byte[512];
        int size = bytes.Length, type;
        if (CM_Get_Device_Interface_PropertyW(path, ref key, out type, bytes, ref size, 0) != 0 || type != DevPropTypeString)
            return null;

        uint node;
        string instance = Encoding.Unicode.GetString(bytes, 0, size).TrimEnd('\0');
        if (CM_Locate_DevNodeW(out node, instance, 0) != 0)
            return null;
        var name = new StringBuilder(256);
        for (int depth = 0; depth < 8; depth++)
        {
            if (CM_Get_Device_IDW(node, name, name.Capacity, 0) != 0)
                break;
            string id = name.ToString();
            if (id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase))
                return id;
            if (id.StartsWith(@"USB\ROOT", StringComparison.OrdinalIgnoreCase))
                break;
            if (id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase)
                && id.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0)
                return id;
            if (CM_Get_Parent(out node, node, 0) != 0)
                break;
        }
        return null;
    }

    private static int? BatteryPercent(uint raw, BatteryValueCaps value)
    {
        long signed = raw;
        if (value.LogicalMin < 0 && (raw & (1u << (value.BitSize - 1))) != 0)
            signed -= 1L << value.BitSize;
        if (signed < value.LogicalMin || signed > value.LogicalMax)
            return null;
        return (int)Math.Round((signed - value.LogicalMin) * 100.0 / ((long)value.LogicalMax - value.LogicalMin));
    }

    private static DeviceBattery ReadStandardBattery(StandardBattery device)
    {
        using (var handle = CreateFile(device.Path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr data;
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                return null;
            int? percent = null;
            try
            {
                var report = new byte[device.ReportLength];
                report[0] = device.Value.ReportId;
                uint raw;
                bool received = device.ReportType == FeatureReport ? HidD_GetFeature(handle, report, report.Length) : HidD_GetInputReport(handle, report, report.Length);
                if (received &&
                    HidP_GetUsageValue(device.ReportType, BatteryPage, device.Value.LinkCollection, BatteryStrength,
                        out raw, data, report, report.Length) >= 0)
                    percent = BatteryPercent(raw, device.Value);
            }
            finally { HidD_FreePreparsedData(data); }
            return new DeviceBattery
            {
                Id = "standard-hid:" + device.UsbId + ":" + device.Kind,
                Kind = device.Kind,
                Name = CleanProductName(device.Name, device.Kind == DeviceKind.Mouse ? "USB 鼠标" : "USB 键盘"),
                Percent = percent,
                Present = true
            };
        }
    }
}
