using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;

internal static partial class Receiver
{
    [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out int length,string filter,uint flags);
    [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string filter,[Out] char[] buffer,int length,uint flags);
    [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint node,ref PropertyKey key,out int type,[Out] byte[] bytes,ref int length,uint flags);

    private static DeviceBattery ReadBluetoothBattery(string[] paths, DeviceKind targetKind)
    {
        var btKinds = CollectBluetoothHidKinds(paths);
        var batteryKey = new PropertyKey { Format = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), Id = 2 };
        var nameKey = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        var appearanceKey = new PropertyKey { Format = new Guid("656A3BB3-ECC0-43FD-8477-4AE0404A96CD"), Id = 16385 };
        foreach (string bus in new[] { "BTHLE", "BTHENUM" })
        {
            int length;
            const uint flags = 0x101; // Present devices belonging to the specified enumerator.
            if (CM_Get_Device_ID_List_SizeW(out length, bus, flags) != 0 || length < 2) continue;
            var ids = new char[length];
            if (CM_Get_Device_ID_ListW(bus, ids, length, flags) != 0) continue;
            foreach (string id in new string(ids).Split(new char[] { (char)0 }, StringSplitOptions.RemoveEmptyEntries))
            {
                uint node;
                if (CM_Locate_DevNodeW(out node, id, 0) != 0) continue;
                var bytes = new byte[512];
                int type, size = bytes.Length;
                if (CM_Get_DevNode_PropertyW(node, ref batteryKey, out type, bytes, ref size, 0) != 0 || type != 3 || size != 1 || bytes[0] > 100) continue;
                int percent = bytes[0];

                size = bytes.Length;
                string name = CM_Get_DevNode_PropertyW(node, ref nameKey, out type, bytes, ref size, 0) == 0 && type == 18
                    ? Encoding.Unicode.GetString(bytes, 0, size).TrimEnd((char)0)
                    : "";

                ushort appearance = 0;
                size = bytes.Length;
                if (CM_Get_DevNode_PropertyW(node, ref appearanceKey, out type, bytes, ref size, 0) == 0 && type == 5 && size == 2)
                    appearance = BitConverter.ToUInt16(bytes, 0);

                DeviceKind? resolved = ClassifyBluetoothDevice(id, name, appearance, btKinds);
                if (!resolved.HasValue || resolved.Value != targetKind) continue;
                if (String.IsNullOrWhiteSpace(name))
                    name = targetKind == DeviceKind.Mouse ? "蓝牙鼠标" : targetKind == DeviceKind.Headset ? "蓝牙耳机" : "蓝牙键盘";
                return new DeviceBattery { Id = "bt:" + id, Kind = targetKind, Name = name, Percent = percent, Present = true };
            }
        }
        return null;
    }

    private static Dictionary<string, int> CollectBluetoothHidKinds(string[] paths)
    {
        var kinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (paths == null) return kinds;
        foreach (string path in paths)
        {
            if (String.IsNullOrEmpty(path)) continue;
            if (path.IndexOf("00001124-", StringComparison.OrdinalIgnoreCase) < 0
                && path.IndexOf("00001812-", StringComparison.OrdinalIgnoreCase) < 0
                && path.IndexOf("bth", StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            string devId = GetUsbDeviceId(path);
            if (String.IsNullOrEmpty(devId)) continue;
            using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                IntPtr data;
                if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) continue;
                try
                {
                    var caps = new ushort[32];
                    if (HidP_GetCaps(data, caps) < 0) continue;
                    int bit = (caps[1] == 1 && caps[0] == 2) ? 1 : (caps[1] == 1 && caps[0] == 6) ? 2 : 0;
                    if (bit == 0) continue;
                    AddKindMask(kinds, devId.ToUpperInvariant(), bit);
                    string mac = ExtractBluetoothMac(devId);
                    if (mac != null) AddKindMask(kinds, mac, bit);
                }
                finally { HidD_FreePreparsedData(data); }
            }
        }
        return kinds;
    }

    private static void AddKindMask(Dictionary<string, int> kinds, string key, int bit)
    {
        int existing;
        kinds.TryGetValue(key, out existing);
        kinds[key] = existing | bit;
    }

    private static string ExtractBluetoothMac(string id)
    {
        if (String.IsNullOrEmpty(id)) return null;
        string upper = id.ToUpperInvariant();
        int idx = upper.IndexOf("DEV_", StringComparison.Ordinal);
        if (idx >= 0)
        {
            string candidate = ExtractHex12(upper, idx + 4);
            if (candidate != null) return candidate;
        }
        int lastUnderscore = upper.LastIndexOf('_');
        if (lastUnderscore >= 0)
            return ExtractHex12(upper, lastUnderscore + 1);
        return null;
    }

    private static string ExtractHex12(string text, int start)
    {
        if (start + 12 > text.Length) return null;
        for (int i = 0; i < 12; i++)
        {
            char c = text[start + i];
            bool hex = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F');
            if (!hex) return null;
        }
        return text.Substring(start, 12);
    }

    private static DeviceKind? ClassifyBluetoothDevice(string id, string name, ushort appearance, Dictionary<string, int> btKinds)
    {
        if (appearance == 961) return DeviceKind.Keyboard;
        if (appearance == 962) return DeviceKind.Mouse;
        if (appearance == 0x0401 || appearance == 0x0402 || appearance == 0x0403 || appearance == 0x0404) return DeviceKind.Headset;

        string n = name ?? "";
        if (ContainsAny(n, "Z75", "VK 75", "VK75", "K99", "V98", "G87", "F75", "AK820", "Keyboard", "键盘"))
            return DeviceKind.Keyboard;
        if (ContainsAny(n, "Headset", "Headphone", "V9", "X9", "S9", "G9", "AirPods", "WH-", "Buds", "耳机"))
            return DeviceKind.Headset;
        if (ContainsAny(n, "MCHOSE A", "MCHOSE L", "MCHOSE M", "MCHOSE G", "VT9", "VT3", "G502", "Mouse", "鼠标"))
            return DeviceKind.Mouse;

        int mask = 0;
        if (!btKinds.TryGetValue(id.ToUpperInvariant(), out mask))
        {
            string mac = ExtractBluetoothMac(id);
            if (mac == null || !btKinds.TryGetValue(mac, out mask))
                return null;
        }
        if (mask == 1) return DeviceKind.Mouse;
        if (mask == 2 || mask == 3) return DeviceKind.Keyboard;
        return null;
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        for (int i = 0; i < terms.Length; i++)
        {
            if (text.IndexOf(terms[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    internal static IEnumerable<string> HidInventory()
    {
        foreach(string path in EnumerateHidPaths())
        {
            var parts=path.Split('#');
            if(parts.Length<2) continue;
            string row=parts[1];
            using(var h=CreateFile(path,0,3,IntPtr.Zero,3,0,IntPtr.Zero))
            {
                IntPtr data;
                if(!h.IsInvalid && HidD_GetPreparsedData(h,out data))
                {
                    var caps=new ushort[32];
                    try { if(HidP_GetCaps(data,caps)>=0) row+=String.Format("  usage={0:X4}:{1:X4}  in/out/feature={2}/{3}/{4}  {5}",caps[1],caps[0],caps[2],caps[3],caps[4],ReadProductName(h)); }
                    finally { HidD_FreePreparsedData(data); }
                }
            }
            yield return row;
        }
    }
}
