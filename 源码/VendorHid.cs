using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static partial class Receiver
{
    internal static List<string> DiagnosticLines;
    private static readonly Dictionary<string, byte> razerTxCache = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

    private static bool IsZ75(string path) { return path.Contains("vid_258a&pid_01bb") && path.Contains("&mi_01&col01"); }
    private static bool IsVT9(string path) { return path.Contains("vid_24ae&pid_185a") && path.Contains("&mi_01"); }
    private static bool IsMchose5253(string path) { return path.Contains("vid_5253&pid_"); }
    private static bool IsMchoseHeadsetPath(string path) { return path.Contains("vid_3837&pid_") || path.Contains("vid_291d&pid_385d"); }
    private static bool IsCompx17Path(string path) { return path.Contains("vid_3554&pid_") || path.Contains("vid_3710&pid_"); }
    private static bool IsRazerPath(string path) { return path.Contains("vid_1532&pid_"); }
    private static bool IsByKeyboardPath(string path) { return path.Contains("vid_391d&pid_"); }
    private static bool IsFf60Dongle(string path) { return path.Contains("vid_05ac&pid_024f") && !path.Contains("&mi_00") && !path.Contains("&mi_01"); }
    private static bool IsRongyuan374A(string path) { return path.Contains("vid_374a&pid_"); }
    private static bool IsVk75(string path) { return path.Contains("vid_05ac&pid_024f") && (path.Contains("&mi_04") || path.Contains("&mi_02&col05")); }
    private static string ShortHidId(string path) { var parts = path.Split('#'); return parts.Length > 1 ? parts[1] : path; }

    private static readonly string[] RapooPids = { "1215", "1244", "3102", "1417", "3103", "185a" };
    private static readonly string[] RapooNames = { "VT3 Pro", "VT3 Pro Max", "VT3 Max Gen-2", "VT9 Pro", "VT9 Pro Mini", "VT9 Pro" };

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct SimpleValueCaps { [FieldOffset(2)] public byte ReportId; }

    [DllImport("hid.dll")] private static extern bool HidD_GetManufacturerString(SafeFileHandle h, [Out] byte[] value, int size);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] report, int length);
    [DllImport("hid.dll")] private static extern int HidP_GetValueCaps(int reportType, [Out] SimpleValueCaps[] caps, ref ushort length, IntPtr data);

    private static async Task<RouteMatch> DiscoverVendorSlotAsync(string[] paths, DeviceKind kind)
    {
        bool mouse = kind == DeviceKind.Mouse;
        const string key = @"HKEY_CURRENT_USER\Software\MouseBatteryTray\Interfaces";
        RouteMatch pending = null;
        string saved = null;
        try { saved = Registry.GetValue(key, kind.ToString(), null) as string; }
        catch (System.Security.SecurityException) { }

        string[] lowerPaths = paths.Select(p => p.ToLowerInvariant()).ToArray();

        if (kind == DeviceKind.Headset)
        {
            foreach (string path in lowerPaths.Where(IsMchoseHeadsetPath).OrderByDescending(p => p == saved).ThenByDescending(p => p.Contains("&col05")))
            {
                RouteMatch m = await TryVendorProbeAsync("mchose_headset", path, kind, saved, key).ConfigureAwait(false);
                if (m != null)
                {
                    if (m.Battery.Percent.HasValue) return m;
                    if (pending == null) pending = m;
                }
            }
            return pending;
        }

        if (mouse)
        {
            // 1. Realtek 5253 (MCHOSE A7 / L7 / M7 etc.)
            foreach (string path in lowerPaths.Where(IsMchose5253).OrderByDescending(p => p == saved).ThenByDescending(p => p.Contains("&col02")))
            {
                RouteMatch m = await TryVendorProbeAsync("realtek5253", path, kind, saved, key).ConfigureAwait(false);
                if (m != null)
                {
                    if (m.Battery.Percent.HasValue) return m;
                    if (pending == null) pending = m;
                }
            }

            // 2. CompX 17-byte mouse family (VID 3554 / VXE / ATK / VGN Dragonfly / Lamzu / Pulsar / Scyrox / Darmoshark)
            foreach (string path in lowerPaths.Where(IsCompx17Path).OrderByDescending(p => p == saved).ThenByDescending(p => p.Contains("&col02")))
            {
                RouteMatch m = await TryVendorProbeAsync("compx17", path, kind, saved, key).ConfigureAwait(false);
                if (m != null)
                {
                    if (m.Battery.Percent.HasValue) return m;
                    if (pending == null) pending = m;
                }
            }
        }

        // 3. Razer 90-byte Feature Report family (VID 1532, mice & keyboards)
        foreach (string path in lowerPaths.Where(IsRazerPath).OrderByDescending(p => p == saved).ThenByDescending(p => p.Contains("&mi_00")))
        {
            RouteMatch m = await TryVendorProbeAsync("razer", path, kind, saved, key).ConfigureAwait(false);
            if (m != null)
            {
                if (m.Battery.Percent.HasValue) return m;
                if (pending == null) pending = m;
                break;
            }
        }

        // 4. Rongyuan 374A (Valkyrie VK 75 Air/Pro/Max etc., mice & keyboards)
        foreach (string path in lowerPaths.Where(IsRongyuan374A).OrderByDescending(p => p == saved))
        {
            RouteMatch m = await TryVendorProbeAsync("rongyuan_f7", path, kind, saved, key).ConfigureAwait(false);
            if (m != null)
            {
                if (m.Battery.Percent.HasValue) return m;
                if (pending == null) pending = m;
            }
        }

        // 5. bykeyboard (VID_391D VGN V98Pro V4 etc., 64-byte FF60:0061) & 05AC:024F FF60:0061 33-byte 2.4G keyboards
        if (!mouse)
        {
            foreach (string path in lowerPaths.Where(IsByKeyboardPath).OrderByDescending(p => p == saved).ThenByDescending(p => p.Contains("&col02")))
            {
                RouteMatch m = await TryVendorProbeAsync("bykeyboard", path, kind, saved, key).ConfigureAwait(false);
                if (m != null)
                {
                    if (m.Battery.Percent.HasValue) return m;
                    if (pending == null) pending = m;
                }
            }
            foreach (string path in lowerPaths.Where(IsFf60Dongle).OrderByDescending(p => p == saved).ThenByDescending(p => p.Contains("&mi_03")))
            {
                RouteMatch m = await TryVendorProbeAsync("ff60", path, kind, saved, key).ConfigureAwait(false);
                if (m != null)
                {
                    if (m.Battery.Percent.HasValue) return m;
                    if (pending == null) pending = m;
                }
            }
        }

        // 6. Rapoo mice (24AE), CompX 20-byte keyboards (Z75S / K99), and K99 V3 (3837:3033)
        foreach (string path in lowerPaths.OrderByDescending(p => p == saved).ThenByDescending(p => IsVT9(p) && p.Contains("&col05")))
        {
            if (!mouse && DiagnosticLines != null && IsVk75(path))
                await TraceVk75ReadOnlyAsync(path).ConfigureAwait(false);
            if (!mouse && !path.Contains("&mi_01")) continue;

            bool z75 = IsZ75(path);
            bool compxKbd = path.Contains("vid_05ac&pid_024f") || z75;
            bool k99v3 = path.Contains("vid_3837&pid_3033");
            bool rapoo = path.Contains("vid_24ae&pid_");
            if (mouse ? !rapoo : (!compxKbd && !k99v3)) continue;

            if ((mouse && IsVT9(path)) || (!mouse && z75))
            {
                if (pending == null)
                {
                    string fallbackName = mouse ? "雷柏 VT9 Pro" : "迈从 Z75S";
                    string fallbackId = mouse ? "rapoo:185a" : "mchose:01bb";
                    pending = new RouteMatch
                    {
                        Route = new DeviceRoute
                        {
                            Protocol = mouse ? "rapoo" : "compx_kbd",
                            Path = path,
                            Id = fallbackId,
                            Name = fallbackName,
                            Kind = kind
                        },
                        Battery = new DeviceBattery { Id = fallbackId, Kind = kind, Name = fallbackName, Percent = null, Present = true }
                    };
                }
            }

            string proto = mouse ? "rapoo" : (compxKbd ? "compx_kbd" : "k99v3");
            RouteMatch m = await TryVendorProbeAsync(proto, path, kind, saved, key).ConfigureAwait(false);
            if (m != null)
            {
                if (m.Battery.Percent.HasValue) return m;
                if (pending == null) pending = m;
            }
        }

        return pending;
    }

    private static async Task<RouteMatch> TryVendorProbeAsync(string protocol, string path, DeviceKind kind, string saved, string regKey)
    {
        try
        {
            DeviceBattery result = await QueryVendorByProtocolAsync(protocol, path, kind, null).ConfigureAwait(false);
            if (result == null) return null;
            if (result.Percent.HasValue && saved != path)
            {
                try { Registry.SetValue(regKey, kind.ToString(), path); }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
                catch (IOException) { }
            }
            return new RouteMatch
            {
                Route = new DeviceRoute
                {
                    Protocol = protocol,
                    Path = path,
                    Id = result.Id,
                    Name = result.Name,
                    Kind = kind
                },
                Battery = result
            };
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static Task<DeviceBattery> QueryVendorByProtocolAsync(string protocol, string path, DeviceKind kind, string overrideName)
    {
        string lower = path.ToLowerInvariant();
        if (protocol == "realtek5253") return QueryMchose5253Async(path, overrideName);
        if (protocol == "mchose_headset") return QueryMchoseHeadsetAsync(path, overrideName);
        if (protocol == "compx17") return QueryCompx17MouseAsync(path, overrideName);
        if (protocol == "razer") return QueryRazerAsync(path, kind, overrideName);
        if (protocol == "rongyuan_f7") return QueryRongyuan374AAsync(path, kind, overrideName);
        if (protocol == "bykeyboard") return QueryByKeyboardAsync(path, overrideName);
        if (protocol == "ff60") return QueryFf60KeyboardAsync(path, overrideName);
        if (protocol == "rapoo")
        {
            int model = Array.FindIndex(RapooPids, id => lower.Contains("vid_24ae&pid_" + id));
            return QueryVendor(path, true, false, model, overrideName);
        }
        if (protocol == "compx_kbd")
            return QueryVendor(path, false, true, -1, overrideName);
        if (protocol == "k99v3")
            return QueryVendor(path, false, false, -1, overrideName);
        return Task.FromResult<DeviceBattery>(null);
    }

    private static async Task<DeviceBattery> QueryMchoseHeadsetAsync(string path, string overrideName)
    {
        string name;
        string devId = "mchose_hs:" + ShortVidPid(path);
        using (var probe = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr data;
            if (probe.IsInvalid || !HidD_GetPreparsedData(probe, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }
            if (caps[1] != 0xFF90 || caps[2] != 64 || caps[3] != 64) return null;
            name = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(ReadProductName(probe), "MCHOSE 无线耳机");
        }

        using (var hr = CreateFile(path, 0x80000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        using (var hw = CreateFile(path, 0x40000000u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (hr.IsInvalid || hw.IsInvalid) return null;

            var req = new byte[64];
            req[0] = 0x55;
            req[1] = 0x65;
            req[2] = 0x01;

            using (var fsr = new FileStream(hr, FileAccess.Read, 64, true))
            using (var fsw = new FileStream(hw, FileAccess.Write, 64, false))
            using (var stop = new CancellationTokenSource(900))
            using (stop.Token.Register(() => CancelIoEx(hr, IntPtr.Zero)))
            {
                var reply = new byte[64];
                Task<int> readTask = null;
                try
                {
                    readTask = fsr.ReadAsync(reply, 0, 64, stop.Token);
                    fsw.Write(req, 0, req.Length);
                    fsw.Flush();

                    for (int i = 0; i < 6 && !stop.IsCancellationRequested; i++)
                    {
                        int n = await readTask.ConfigureAwait(false);
                        readTask = null;
                        if (n <= 0) break;
                        if (DiagnosticLines != null)
                            DiagnosticLines.Add(ShortHidId(path) + " · mchose_hs[" + i + "]: " + BitConverter.ToString(reply, 0, Math.Min(n, 16)));

                        if (n >= 4 && reply[0] == 0x55 && reply[1] == 0x65)
                        {
                            byte pct = reply[2];
                            byte state = reply[3];
                            if (state == 0x1A || pct > 100 || (state == 0x00 && pct == 0))
                                return new DeviceBattery { Id = devId, Kind = DeviceKind.Headset, Name = name, Percent = null, Charging = false, Present = true };
                            if (state == 0x04)
                                return new DeviceBattery { Id = devId, Kind = DeviceKind.Headset, Name = name, Percent = 100, Charging = true, Present = true };
                            if (state == 0x01 || state == 0x03)
                                return new DeviceBattery { Id = devId, Kind = DeviceKind.Headset, Name = name, Percent = pct, Charging = true, Present = true };
                            return new DeviceBattery { Id = devId, Kind = DeviceKind.Headset, Name = name, Percent = pct, Charging = false, Present = true };
                        }

                        if (i + 1 < 6)
                            readTask = fsr.ReadAsync(reply, 0, 64, stop.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                finally
                {
                    if (readTask != null)
                    {
                        if (!readTask.IsCompleted)
                            CancelIoEx(hr, IntPtr.Zero);
                        ObserveIoFailure(readTask);
                    }
                }
            }
        }
        return new DeviceBattery { Id = devId, Kind = DeviceKind.Headset, Name = name, Percent = null, Charging = false, Present = true };
    }

    private static async Task<DeviceBattery> QueryCompx17MouseAsync(string path, string overrideName)
    {
        using (var h = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }

            if (caps[1] != 0xFF02 || caps[2] != 17 || caps[3] != 17)
                return null;

            string name = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(ReadProductName(h), "CompX 无线鼠标");
            string devId = "compx17:" + ShortVidPid(path);

            var req = new byte[17];
            req[0] = 0x08;
            req[1] = 0x04;
            req[16] = 0x49;

            using (var stream = new FileStream(h, FileAccess.ReadWrite, 17, true))
            using (var stop = new CancellationTokenSource(900))
            using (stop.Token.Register(() => CancelIoEx(h, IntPtr.Zero)))
            {
                var b = new byte[17];
                var readTask = stream.ReadAsync(b, 0, 17, stop.Token);
                await stream.WriteAsync(req, 0, req.Length, stop.Token).ConfigureAwait(false);
                for (int i = 0; i < 6 && !stop.IsCancellationRequested; i++)
                {
                    int n = await readTask.ConfigureAwait(false);
                    if (n <= 0) break;
                    if (DiagnosticLines != null)
                        DiagnosticLines.Add(ShortHidId(path) + " · compx17[" + i + "]: " + BitConverter.ToString(b, 0, n));

                    if (n >= 17 && b[0] == 0x08 && b[1] == 0x04 && b[2] == 0x00)
                    {
                        int sum = 0;
                        for (int k = 0; k < 17; k++) sum += b[k];
                        if ((sum & 0xFF) == 0x55)
                        {
                            bool awake = b[5] != 0;
                            int level = b[6];
                            bool charging = b[7] != 0;
                            if (awake && level >= 1 && level <= 100)
                            {
                                return new DeviceBattery
                                {
                                    Id = devId,
                                    Kind = DeviceKind.Mouse,
                                    Name = name,
                                    Percent = level,
                                    Charging = charging,
                                    Present = true
                                };
                            }
                            return new DeviceBattery { Id = devId, Kind = DeviceKind.Mouse, Name = name, Percent = null, Present = true };
                        }
                    }
                    if (i + 1 < 6)
                        readTask = stream.ReadAsync(b, 0, 17, stop.Token);
                }
            }
            return new DeviceBattery { Id = devId, Kind = DeviceKind.Mouse, Name = name, Percent = null, Present = true };
        }
    }

    private static async Task<DeviceBattery> QueryRazerAsync(string path, DeviceKind targetKind, string overrideName)
    {
        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }

            if (caps[4] != 90 && caps[4] != 91)
                return null;

            int len = caps[4];
            int off = len >= 91 ? 1 : 0;
            string rawName = ReadProductName(h);
            bool looksKeyboard = !String.IsNullOrEmpty(rawName) && (
                rawName.IndexOf("BlackWidow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawName.IndexOf("DeathStalker", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawName.IndexOf("Huntsman", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawName.IndexOf("Ornata", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawName.IndexOf("Pro Type", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawName.IndexOf("Joro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawName.IndexOf("Keyboard", StringComparison.OrdinalIgnoreCase) >= 0);

            if (String.IsNullOrWhiteSpace(overrideName))
            {
                DeviceKind detected = looksKeyboard ? DeviceKind.Keyboard : DeviceKind.Mouse;
                if (detected != targetKind) return null;
            }

            string name = !String.IsNullOrWhiteSpace(overrideName)
                ? overrideName
                : CleanProductName(rawName, targetKind == DeviceKind.Keyboard ? "Razer 键盘" : "Razer 鼠标");
            string devId = "razer:" + ShortVidPid(path) + ":" + targetKind;

            byte[] txList;
            byte cachedTx;
            if (razerTxCache.TryGetValue(path, out cachedTx))
                txList = new[] { cachedTx };
            else
                txList = new byte[] { 0x1F, 0x3F, 0x80 };

            for (int t = 0; t < txList.Length; t++)
            {
                byte tx = txList[t];
                byte[] req = BuildRazerFeature(len, off, tx, 0x07, 0x80, 0x02);
                if (!HidD_SetFeature(h, req, req.Length))
                    continue;

                await Task.Delay(35).ConfigureAwait(false);
                var resp = new byte[len];
                if (!HidD_GetFeature(h, resp, resp.Length))
                    continue;

                if (DiagnosticLines != null)
                    DiagnosticLines.Add(ShortHidId(path) + " · razer[tx=" + tx.ToString("X2") + "]: " + BitConverter.ToString(resp, off, 12));

                if (resp[off + 6] != 0x07 || resp[off + 7] != 0x80)
                    continue;

                if (resp[off + 0] == 0x04)
                {
                    razerTxCache[path] = tx;
                    return new DeviceBattery { Id = devId, Kind = targetKind, Name = name, Percent = null, Present = true };
                }

                if (resp[off + 0] == 0x02)
                {
                    razerTxCache[path] = tx;
                    int raw = resp[off + 9];
                    if (raw == 0)
                        return new DeviceBattery { Id = devId, Kind = targetKind, Name = name, Percent = null, Present = true };

                    int pct = Math.Max(1, Math.Min(100, (int)Math.Round(raw * 100.0 / 255.0)));
                    bool charging = false;
                    byte[] cReq = BuildRazerFeature(len, off, tx, 0x07, 0x84, 0x02);
                    if (HidD_SetFeature(h, cReq, cReq.Length))
                    {
                        await Task.Delay(30).ConfigureAwait(false);
                        var cResp = new byte[len];
                        if (HidD_GetFeature(h, cResp, cResp.Length)
                            && cResp[off + 0] == 0x02 && cResp[off + 6] == 0x07 && cResp[off + 7] == 0x84)
                            charging = cResp[off + 9] == 1;
                    }
                    return new DeviceBattery
                    {
                        Id = devId,
                        Kind = targetKind,
                        Name = name,
                        Percent = pct,
                        Charging = charging,
                        Present = true
                    };
                }
            }
        }
        return null;
    }

    private static byte[] BuildRazerFeature(int len, int off, byte txId, byte cmdClass, byte cmdId, byte dataSize)
    {
        var report = new byte[len];
        report[off + 1] = txId;
        report[off + 5] = dataSize;
        report[off + 6] = cmdClass;
        report[off + 7] = cmdId;
        byte crc = 0;
        for (int i = 2; i <= 87; i++)
            crc ^= report[off + i];
        report[off + 88] = crc;
        return report;
    }

    private static async Task<DeviceBattery> QueryByKeyboardAsync(string path, string overrideName)
    {
        byte reportId = 0x09;
        string name;
        string devId = "bykbd:" + ShortVidPid(path);

        using (var probe = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr data;
            if (probe.IsInvalid || !HidD_GetPreparsedData(probe, out data)) return null;
            var caps = new ushort[32];
            try
            {
                if (HidP_GetCaps(data, caps) < 0) return null;
                if (caps[1] != 0xFF60 || caps[0] != 0x0061 || caps[2] != 64 || caps[3] != 64) return null;
                ushort vcLen = caps[27];
                if (vcLen > 0)
                {
                    var vcs = new SimpleValueCaps[vcLen];
                    if (HidP_GetValueCaps(1, vcs, ref vcLen, data) >= 0 && vcLen > 0 && vcs[0].ReportId != 0)
                        reportId = vcs[0].ReportId;
                }
            }
            finally { HidD_FreePreparsedData(data); }

            name = !String.IsNullOrWhiteSpace(overrideName)
                ? overrideName
                : CleanProductName(ReadProductName(probe), "VGN V98Pro V4");
        }

        using (var hr = CreateFile(path, 0x80000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        using (var hw = CreateFile(path, 0x40000000u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (hr.IsInvalid || hw.IsInvalid) return null;

            var req = new byte[64];
            req[0] = reportId;
            req[1] = 0x87;
            req[2] = 0x00;
            req[3] = 0x00;
            req[4] = 0x01;
            req[5] = 0x00;
            req[6] = 0x00;
            int sum = 0;
            for (int i = 0; i < 63; i++) sum += req[i];
            req[63] = (byte)(255 - (sum % 256));

            using (var fsr = new FileStream(hr, FileAccess.Read, 64, true))
            using (var fsw = new FileStream(hw, FileAccess.Write, 64, false))
            using (var stop = new CancellationTokenSource(1200))
            using (stop.Token.Register(() => CancelIoEx(hr, IntPtr.Zero)))
            {
                Task<int> readTask = null;
                try
                {
                    var reply = new byte[64];
                    readTask = fsr.ReadAsync(reply, 0, 64, stop.Token);
                    fsw.Write(req, 0, 64);
                    fsw.Flush();

                    for (int i = 0; i < 8 && !stop.IsCancellationRequested; i++)
                    {
                        int n = await readTask.ConfigureAwait(false);
                        if (n <= 0) break;
                        if (DiagnosticLines != null)
                            DiagnosticLines.Add(ShortHidId(path) + " · bykbd[" + i + "]: " + BitConverter.ToString(reply, 0, Math.Min(n, 16)));

                        if (n >= 64 && reply[0] == reportId && reply[1] == 0x87 && reply[2] == 0x00)
                        {
                            int rSum = 0;
                            for (int k = 0; k < 63; k++) rSum += reply[k];
                            bool crcOk = (byte)(255 - (rSum % 256)) == reply[63];
                            if (crcOk && reply[6] >= 2)
                            {
                                int level = reply[7];
                                int status = reply[8];
                                bool charging = ((status & 0xF0) >> 4) != 0;
                                if (level >= 1 && level <= 100)
                                    return new DeviceBattery { Id = devId, Kind = DeviceKind.Keyboard, Name = name, Percent = level, Charging = charging, Present = true };
                                if (level == 0 && !charging)
                                    return new DeviceBattery { Id = devId, Kind = DeviceKind.Keyboard, Name = name, Percent = null, Charging = false, Present = true };
                            }
                        }

                        if (n >= 5 && reply[0] == reportId && reply[1] == 0xFE && reply[2] == 0x05)
                        {
                            int level = reply[3];
                            bool charging = ((reply[4] & 0xF0) >> 4) != 0;
                            if (level >= 1 && level <= 100)
                                return new DeviceBattery { Id = devId, Kind = DeviceKind.Keyboard, Name = name, Percent = level, Charging = charging, Present = true };
                        }

                        if (i + 1 < 8)
                            readTask = fsr.ReadAsync(reply, 0, 64, stop.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                finally
                {
                    if (readTask != null)
                    {
                        if (!readTask.IsCompleted)
                            CancelIoEx(hr, IntPtr.Zero);
                        ObserveIoFailure(readTask);
                    }
                }
            }
        }
        return new DeviceBattery { Id = devId, Kind = DeviceKind.Keyboard, Name = name, Percent = null, Charging = false, Present = true };
    }

    private static async Task<DeviceBattery> QueryFf60KeyboardAsync(string path, string overrideName)
    {
        using (var h = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }
            if (caps[1] != 0xFF60 || caps[0] != 0x0061 || caps[2] != 33 || caps[3] != 33) return null;

            string name = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(ReadProductName(h), "VK 75");
            var req = new byte[33];
            req[0] = 0x00;
            req[1] = 0x20;
            req[2] = 0x01;
            req[32] = 0x21;

            using (var stream = new FileStream(h, FileAccess.ReadWrite, 33, true))
            using (var stop = new CancellationTokenSource(1200))
            using (stop.Token.Register(() => CancelIoEx(h, IntPtr.Zero)))
            {
                var b = new byte[33];
                var readTask = stream.ReadAsync(b, 0, 33, stop.Token);
                await stream.WriteAsync(req, 0, req.Length, stop.Token).ConfigureAwait(false);
                for (int i = 0; i < 6 && !stop.IsCancellationRequested; i++)
                {
                    int n = await readTask.ConfigureAwait(false);
                    if (n <= 0) break;
                    if (DiagnosticLines != null)
                        DiagnosticLines.Add(ShortHidId(path) + " · ff60 reply[" + i + "]: " + BitConverter.ToString(b, 0, n));
                    if (n >= 33 && b[1] == 0xFF)
                        break;
                    if (n >= 33 && b[1] == 0x20)
                    {
                        int sum = 0;
                        for (int k = 1; k <= 31; k++) sum += b[k];
                        bool sumOk = (sum & 0xFF) == b[32];
                        if (sumOk || b[2] == 0x01)
                        {
                            int level = b[4];
                            bool charging = b[5] == 1;
                            return new DeviceBattery
                            {
                                Id = "ff60:05ac:024f",
                                Kind = DeviceKind.Keyboard,
                                Name = name,
                                Percent = (level >= 1 && level <= 100) ? (int?)level : null,
                                Charging = level >= 1 && level <= 100 && charging,
                                Present = true
                            };
                        }
                    }
                    if (i + 1 < 6)
                        readTask = stream.ReadAsync(b, 0, 33, stop.Token);
                }
            }
        }
        return null;
    }

    private static async Task<DeviceBattery> QueryRongyuan374AAsync(string path, DeviceKind kind, string overrideName)
    {
        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }
            if (caps[1] != 0xFFFF || caps[0] != 0x0002 || caps[4] < 64) return null;

            int off = caps[4] >= 65 ? 1 : 0;
            var req = new byte[caps[4]];
            req[off] = 0xF7;
            if (!HidD_SetFeature(h, req, req.Length)) return null;

            await Task.Delay(20).ConfigureAwait(false);
            var resp = new byte[caps[4]];
            if (!HidD_GetFeature(h, resp, resp.Length)) return null;

            if (DiagnosticLines != null)
                DiagnosticLines.Add(ShortHidId(path) + " · ryF7: " + BitConverter.ToString(resp, 0, Math.Min(resp.Length, 16)));

            byte mask = resp[off + 6];
            if (kind == DeviceKind.Keyboard && (mask & 1) != 0)
            {
                bool online = resp[off + 3] == 0;
                int level = resp[off + 1];
                return new DeviceBattery
                {
                    Id = "ry:374a:kbd",
                    Kind = DeviceKind.Keyboard,
                    Name = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(ReadProductName(h), "VK 75"),
                    Percent = (online && level >= 1 && level <= 100) ? (int?)level : null,
                    Present = true
                };
            }
            if (kind == DeviceKind.Mouse && (mask & 2) != 0)
            {
                bool online = resp[off + 4] == 0;
                int level = resp[off + 2];
                return new DeviceBattery
                {
                    Id = "ry:374a:mouse",
                    Kind = DeviceKind.Mouse,
                    Name = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(ReadProductName(h), "VK 鼠标"),
                    Percent = (online && level >= 1 && level <= 100) ? (int?)level : null,
                    Present = true
                };
            }
        }
        return null;
    }

    private static async Task<DeviceBattery> QueryMchose5253Async(string path, string overrideName)
    {
        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }
            if (caps[1] != 0xFF01 || caps[4] != 65) return null;

            string fallback = path.IndexOf("pid_1021", StringComparison.OrdinalIgnoreCase) >= 0 ? "MCHOSE A7" : "迈从无线鼠标";
            string name = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(ReadProductName(h), fallback);
            string devId = "mchose:" + ShortVidPid(path);

            var req = new byte[65];
            req[0] = 0x11;
            req[1] = 0xF9;
            for (int i = 2; i < req.Length; i++) req[i] = 0xFF;

            if (!HidD_SetFeature(h, req, req.Length))
            {
                if (DiagnosticLines != null)
                    DiagnosticLines.Add(ShortHidId(path) + " · 0x11 SetFeature failed");
                return new DeviceBattery { Id = devId, Kind = DeviceKind.Mouse, Name = name, Percent = null, Present = true };
            }

            var dec = new byte[63];
            bool hasPayload = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await Task.Delay(attempt == 0 ? 25 : 35).ConfigureAwait(false);
                var resp = new byte[65];
                resp[0] = 0x11;
                if (!HidD_GetFeature(h, resp, resp.Length))
                {
                    if (DiagnosticLines != null)
                        DiagnosticLines.Add(ShortHidId(path) + " · 0x11 GetFeature failed");
                    continue;
                }
                for (int i = 0; i < 63; i++)
                    dec[i] = (byte)(resp[i + 2] ^ 0xFF);
                if (DiagnosticLines != null)
                    DiagnosticLines.Add(ShortHidId(path) + " · 0x11 decoded[" + attempt + "]: " + BitConverter.ToString(dec, 0, 20));
                for (int i = 0; i < 16; i++)
                {
                    if (dec[i] != 0x00 && dec[i] != 0xFF)
                    {
                        hasPayload = true;
                        break;
                    }
                }
                if (hasPayload) break;
            }

            int level = -1;
            bool charging = false;
            if (hasPayload)
            {
                if (dec[11] > 1 && dec[11] <= 100 && dec[10] <= 1)
                {
                    level = dec[11];
                    charging = dec[10] == 1;
                }
                else if (dec[10] >= 1 && dec[10] <= 100)
                {
                    level = dec[10];
                    charging = dec[9] == 1 || dec[11] == 1;
                }
                else if (dec[11] >= 1 && dec[11] <= 100)
                {
                    level = dec[11];
                    charging = dec[10] == 1 || dec[12] == 1;
                }
            }
            return new DeviceBattery
            {
                Id = devId,
                Kind = DeviceKind.Mouse,
                Name = name,
                Percent = level >= 1 ? (int?)level : null,
                Charging = level >= 1 && charging,
                Present = true
            };
        }
    }

    private static async Task TraceVk75ReadOnlyAsync(string path)
    {
        try
        {
            using (var h = CreateFile(path, 0x80000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
            {
                IntPtr data;
                if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return;
                var caps = new ushort[32];
                try { if (HidP_GetCaps(data, caps) < 0) return; }
                finally { HidD_FreePreparsedData(data); }
                int size = caps[2];
                if (size <= 0 || size > 512) return;

                using (var stream = new FileStream(h, FileAccess.Read, size, true))
                using (var stop = new CancellationTokenSource(500))
                using (stop.Token.Register(() => CancelIoEx(h, IntPtr.Zero)))
                {
                    DiagnosticLines.Add(ShortHidId(path) + " · vk75 passive opened");
                    var b = new byte[size];
                    for (int i = 0; i < 4 && !stop.IsCancellationRequested; i++)
                    {
                        int n = await stream.ReadAsync(b, 0, size, stop.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        DiagnosticLines.Add(ShortHidId(path) + " · vk75[" + i + "]: " + BitConverter.ToString(b, 0, n));
                    }
                }
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<DeviceBattery> QueryVendor(string path, bool mouse, bool legacy, int model, string overrideName)
    {
        string lower = path.ToLowerInvariant();
        using (var h = CreateFile(path, mouse ? 0x80000000u : 0xc0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }
            int size = caps[2];
            if (mouse && (caps[1] < 0xff00 || size < 7 || size > 512)) return null;
            if (!mouse && (legacy ? caps[1] != 0xff02 || size < 20 || caps[3] < 20 :
                caps[1] != 1 || caps[0] != 0 || size != 65 || caps[3] != 65)) return null;
            if (IsZ75(lower) && (caps[0] != 2 || caps[1] != 0xff02 || size != 20 || caps[3] != 20)) return null;
            if (legacy && !IsZ75(lower) && String.IsNullOrWhiteSpace(overrideName))
            {
                var maker = new byte[256];
                if (!HidD_GetManufacturerString(h, maker, maker.Length) ||
                    System.Text.Encoding.Unicode.GetString(maker).IndexOf("Compx", StringComparison.OrdinalIgnoreCase) < 0 ||
                    (ReadProductName(h) ?? "").IndexOf("2.4G", StringComparison.OrdinalIgnoreCase) < 0) return null;
            }
            using (var stream = new FileStream(h, mouse ? FileAccess.Read : FileAccess.ReadWrite, size, true))
            using (var stop = new CancellationTokenSource(mouse ? 2000 : 1500))
            using (stop.Token.Register(() => CancelIoEx(h, IntPtr.Zero)))
            {
                if (!mouse)
                {
                    var request = new byte[caps[3]];
                    byte[] prefix = legacy ? new byte[] { 0x13, 0x4a, 1 } : new byte[] { 0, 0x55, 3, 0, 0x38, 0x38 };
                    prefix.CopyTo(request, 0);
                    if (legacy) request[19] = 0x5e;
                    await stream.WriteAsync(request, 0, request.Length, stop.Token).ConfigureAwait(false);
                }
                bool trace = DiagnosticLines != null && (IsZ75(lower) || IsVT9(lower));
                int traced = 0;
                if (trace) DiagnosticLines.Add(ShortHidId(path) + " · opened");
                var b = new byte[size];
                while (!stop.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(b, 0, size, stop.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    if (trace && traced++ < 12) DiagnosticLines.Add(BitConverter.ToString(b, 0, n));
                    int level; bool charging; string name;
                    if (mouse)
                    {
                        if (n < 7 || b[0] != 0xbb || b[1] != 0xb0 || (b[5] != 1 && b[5] != 2)) continue;
                        level = b[6]; charging = b[5] == 2; name = model >= 0 ? "雷柏 " + RapooNames[model] : "雷柏无线鼠标";
                    }
                    else if (legacy)
                    {
                        if (n < 20 || b[0] != 0x13 || b[1] != 0x4a || b[2] != 1 || b[4] != 2 || (b.Take(19).Sum(v => (int)v) & 255) != b[19]) continue;
                        level = b[5]; charging = (b[6] & 16) != 0; name = IsZ75(lower) ? "迈从 Z75S" : "迈从 K99";
                    }
                    else
                    {
                        if (n < 10 || b[0] != 0 || b[1] != 0xaa || b[2] != 3) continue;
                        level = b[9]; charging = false; name = "迈从 K99 V3";
                    }
                    if (!String.IsNullOrWhiteSpace(overrideName)) name = overrideName;
                    if (level <= 100)
                        return new DeviceBattery
                        {
                            Id = IsZ75(lower) ? "mchose:01bb" : IsVT9(lower) ? "rapoo:185a" : (mouse ? "rapoo:" : "kbd:") + ShortVidPid(path),
                            Kind = mouse ? DeviceKind.Mouse : DeviceKind.Keyboard,
                            Percent = level,
                            Charging = charging,
                            Name = name,
                            Present = true
                        };
                }
            }
        }
        return null;
    }
}
