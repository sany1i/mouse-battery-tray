using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("外设电量")]
[assembly: AssemblyProduct("外设电量")]
[assembly: AssemblyDescription("无线鼠标、键盘与耳机电量监视器")]
[assembly: AssemblyVersion("2.6.0.0")]
[assembly: AssemblyFileVersion("2.6.0.0")]

internal enum DeviceKind
{
    Keyboard,
    Mouse,
    Headset
}

internal sealed class DeviceBattery
{
    public string Id;
    public DeviceKind Kind;
    public string Name;
    public int? Percent;
    public bool Charging;
    public bool Present;
}

internal sealed class DeviceRoute
{
    public string Protocol;
    public string Path;
    public byte Slot;
    public string Id;
    public string Name;
    public DeviceKind Kind;
    public bool IsWired;
    public bool NeedsNameResolve;
    public CustomDeviceRule CustomRule;
}

internal sealed class RouteMatch
{
    public DeviceRoute Route;
    public DeviceBattery Battery;
}

internal static partial class Receiver
{
    private const int ReadTimeoutMs = 650;
    private const int SlotProbeTimeoutMs = 150;
    private const int LogiQueryTimeoutMs = 1300;
    private const int VgnQueryTimeoutMs = 1100;
    private static readonly int[] LogiBatteryFeatures = { 0x1004, 0x1000, 0x1001 };
    private static string lastLogiPath;
    private static DeviceRoute cachedKeyboardRoute;
    private static DeviceRoute cachedMouseRoute;
    private static DeviceRoute cachedHeadsetRoute;

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out int size, ref Guid guid, string id, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(ref Guid guid, string id, [Out] char[] list, int size, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, int share, IntPtr security, int mode, int flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] private static extern bool HidD_GetProductString(SafeFileHandle handle, StringBuilder buffer, int length);

    public static async Task<DeviceBattery[]> ReadAllAsync(bool readKeyboard = true, bool readMouse = true, bool readHeadset = true, bool discover = true)
    {
        string[] paths = EnumerateHidPaths();
        DeviceBattery keyboard = null;
        DeviceBattery mouse = null;
        DeviceBattery headset = null;

        if (!discover)
        {
            var kbdTask = readKeyboard
                ? (cachedKeyboardRoute != null
                    ? QueryRouteAsync(paths, cachedKeyboardRoute)
                    : (standardKeyboard != null ? Task.FromResult(ReadStandardBattery(standardKeyboard)) : Task.FromResult<DeviceBattery>(null)))
                : Task.FromResult<DeviceBattery>(null);
            var mouseTask = readMouse
                ? (cachedMouseRoute != null
                    ? QueryRouteAsync(paths, cachedMouseRoute)
                    : (standardMouse != null ? Task.FromResult(ReadStandardBattery(standardMouse)) : Task.FromResult<DeviceBattery>(null)))
                : Task.FromResult<DeviceBattery>(null);
            var hsTask = readHeadset
                ? (cachedHeadsetRoute != null
                    ? QueryRouteAsync(paths, cachedHeadsetRoute)
                    : Task.FromResult<DeviceBattery>(null))
                : Task.FromResult<DeviceBattery>(null);
            await Task.WhenAll(kbdTask, mouseTask, hsTask).ConfigureAwait(false);
            keyboard = kbdTask.Result;
            mouse = mouseTask.Result;
            headset = hsTask.Result;
            if (readKeyboard && keyboard == null)
            {
                cachedKeyboardRoute = null;
                standardKeyboard = null;
            }
            if (readMouse && mouse == null)
            {
                cachedMouseRoute = null;
                standardMouse = null;
            }
            if (readHeadset && headset == null)
            {
                cachedHeadsetRoute = null;
            }
        }
        else
        {
            DeviceRoute prevKbdRoute = cachedKeyboardRoute;
            DeviceRoute prevMouseRoute = cachedMouseRoute;
            DeviceRoute prevHsRoute = cachedHeadsetRoute;
            DeviceRoute kbdRoute = null;
            DeviceRoute mouseRoute = null;
            DeviceRoute hsRoute = null;
            CustomDeviceRule[] rules = LoadCustomRules();

            if (rules.Length > 0)
            {
                if (readKeyboard)
                {
                    RouteMatch customKbd = await DiscoverCustomRuleAsync(paths, rules, DeviceKind.Keyboard).ConfigureAwait(false);
                    if (customKbd != null)
                    {
                        kbdRoute = customKbd.Route;
                        keyboard = customKbd.Battery;
                    }
                }
                if (readMouse)
                {
                    RouteMatch customMouse = await DiscoverCustomRuleAsync(paths, rules, DeviceKind.Mouse).ConfigureAwait(false);
                    if (customMouse != null)
                    {
                        mouseRoute = customMouse.Route;
                        mouse = customMouse.Battery;
                    }
                }
                if (readHeadset)
                {
                    RouteMatch customHs = await DiscoverCustomRuleAsync(paths, rules, DeviceKind.Headset).ConfigureAwait(false);
                    if (customHs != null)
                    {
                        hsRoute = customHs.Route;
                        headset = customHs.Battery;
                    }
                }
            }

            bool needLogiKbd = readKeyboard && (keyboard == null || !keyboard.Percent.HasValue);
            bool needLogiMouse = readMouse && (mouse == null || !mouse.Percent.HasValue);
            bool needEvisionKbd = needLogiKbd;
            bool needVendorKbd = needLogiKbd;
            bool needVendorMouse = needLogiMouse;
            bool needVendorHs = readHeadset && (headset == null || !headset.Percent.HasValue);

            var logiTask = (needLogiKbd || needLogiMouse)
                ? DiscoverLogiDevicesAsync(paths, needLogiKbd, needLogiMouse)
                : Task.FromResult<RouteMatch[]>(new RouteMatch[0]);
            var evisionTask = needEvisionKbd
                ? DiscoverEvisionKeyboardAsync(paths)
                : Task.FromResult<RouteMatch>(null);
            var vendorKbdTask = needVendorKbd
                ? DiscoverVendorSlotAsync(paths, DeviceKind.Keyboard)
                : Task.FromResult<RouteMatch>(null);
            var vendorMouseTask = needVendorMouse
                ? DiscoverVendorSlotAsync(paths, DeviceKind.Mouse)
                : Task.FromResult<RouteMatch>(null);
            var vendorHsTask = needVendorHs
                ? DiscoverVendorSlotAsync(paths, DeviceKind.Headset)
                : Task.FromResult<RouteMatch>(null);

            await Task.WhenAll(logiTask, evisionTask, vendorKbdTask, vendorMouseTask, vendorHsTask).ConfigureAwait(false);

            RouteMatch logiKbd = null;
            RouteMatch logiMouse = null;
            RouteMatch[] logiMatches = logiTask.Result;
            for (int i = 0; i < logiMatches.Length; i++)
            {
                if (logiMatches[i].Battery.Kind == DeviceKind.Keyboard && logiKbd == null)
                    logiKbd = logiMatches[i];
                else if (logiMatches[i].Battery.Kind == DeviceKind.Mouse && logiMouse == null)
                    logiMouse = logiMatches[i];
            }

            if (readKeyboard && (keyboard == null || !keyboard.Percent.HasValue))
            {
                RouteMatch chosenKbd = PickBetterMatch(evisionTask.Result, vendorKbdTask.Result);
                chosenKbd = PickBetterMatch(chosenKbd, logiKbd);
                if (chosenKbd != null && (keyboard == null || chosenKbd.Battery.Percent.HasValue))
                {
                    kbdRoute = chosenKbd.Route;
                    keyboard = chosenKbd.Battery;
                }
            }

            if (readMouse && (mouse == null || !mouse.Percent.HasValue))
            {
                RouteMatch chosenMouse = PickBetterMatch(logiMouse, vendorMouseTask.Result);
                if (chosenMouse != null && (mouse == null || chosenMouse.Battery.Percent.HasValue))
                {
                    mouseRoute = chosenMouse.Route;
                    mouse = chosenMouse.Battery;
                }
            }

            if (readHeadset && (headset == null || !headset.Percent.HasValue))
            {
                RouteMatch chosenHs = vendorHsTask.Result;
                if (chosenHs != null && (headset == null || chosenHs.Battery.Percent.HasValue))
                {
                    hsRoute = chosenHs.Route;
                    headset = chosenHs.Battery;
                }
            }

            if (readKeyboard && (keyboard == null || !keyboard.Percent.HasValue))
            {
                DeviceBattery btKeyboard = ReadBluetoothBattery(paths, DeviceKind.Keyboard);
                if (btKeyboard != null)
                {
                    keyboard = btKeyboard;
                    kbdRoute = new DeviceRoute { Protocol = "bluetooth", Kind = DeviceKind.Keyboard, Id = btKeyboard.Id, Name = btKeyboard.Name };
                }
            }
            if (readMouse && (mouse == null || !mouse.Percent.HasValue))
            {
                DeviceBattery btMouse = ReadBluetoothBattery(paths, DeviceKind.Mouse);
                if (btMouse != null)
                {
                    mouse = btMouse;
                    mouseRoute = new DeviceRoute { Protocol = "bluetooth", Kind = DeviceKind.Mouse, Id = btMouse.Id, Name = btMouse.Name };
                }
            }
            if (readHeadset && (headset == null || !headset.Percent.HasValue))
            {
                DeviceBattery btHs = ReadBluetoothBattery(paths, DeviceKind.Headset);
                if (btHs != null)
                {
                    headset = btHs;
                    hsRoute = new DeviceRoute { Protocol = "bluetooth", Kind = DeviceKind.Headset, Id = btHs.Id, Name = btHs.Name };
                }
            }

            var previousKeyboard = standardKeyboard;
            var previousMouse = standardMouse;
            standardKeyboard = standardMouse = null;
            bool needStdKeyboard = readKeyboard && (keyboard == null || !keyboard.Percent.HasValue);
            bool needStdMouse = readMouse && (mouse == null || !mouse.Percent.HasValue);
            if (needStdKeyboard || needStdMouse)
            {
                foreach (var device in FindStandardBatteries(paths))
                {
                    if (device.Kind == DeviceKind.Keyboard ? !needStdKeyboard : !needStdMouse)
                        continue;
                    var battery = ReadStandardBattery(device);
                    if (battery == null)
                        continue;
                    if (!battery.Percent.HasValue)
                    {
                        var previous = device.Kind == DeviceKind.Keyboard ? previousKeyboard : previousMouse;
                        if (previous != null && String.Equals(previous.Path, device.Path, StringComparison.OrdinalIgnoreCase))
                        {
                            if (device.Kind == DeviceKind.Keyboard && keyboard == null)
                            {
                                keyboard = battery;
                                standardKeyboard = device;
                                kbdRoute = null;
                            }
                            else if (device.Kind == DeviceKind.Mouse && mouse == null)
                            {
                                mouse = battery;
                                standardMouse = device;
                                mouseRoute = null;
                            }
                        }
                        continue;
                    }
                    if (device.Kind == DeviceKind.Keyboard)
                    {
                        keyboard = battery;
                        standardKeyboard = device;
                        kbdRoute = null;
                        needStdKeyboard = false;
                    }
                    else
                    {
                        mouse = battery;
                        standardMouse = device;
                        mouseRoute = null;
                        needStdMouse = false;
                    }
                    if (!needStdKeyboard && !needStdMouse)
                        break;
                }
            }

            if (readKeyboard && keyboard == null && prevKbdRoute != null
                && prevKbdRoute.Protocol != "bluetooth" && FindMatchingPath(paths, prevKbdRoute.Path) != null)
            {
                kbdRoute = prevKbdRoute;
                keyboard = new DeviceBattery
                {
                    Id = prevKbdRoute.Id,
                    Kind = DeviceKind.Keyboard,
                    Name = prevKbdRoute.Name,
                    Percent = null,
                    Charging = false,
                    Present = true
                };
            }
            if (readMouse && mouse == null && prevMouseRoute != null
                && prevMouseRoute.Protocol != "bluetooth" && FindMatchingPath(paths, prevMouseRoute.Path) != null)
            {
                mouseRoute = prevMouseRoute;
                mouse = new DeviceBattery
                {
                    Id = prevMouseRoute.Id,
                    Kind = DeviceKind.Mouse,
                    Name = prevMouseRoute.Name,
                    Percent = null,
                    Charging = false,
                    Present = true
                };
            }

            if (readHeadset && headset == null && prevHsRoute != null
                && prevHsRoute.Protocol != "bluetooth" && FindMatchingPath(paths, prevHsRoute.Path) != null)
            {
                hsRoute = prevHsRoute;
                headset = new DeviceBattery
                {
                    Id = prevHsRoute.Id,
                    Kind = DeviceKind.Headset,
                    Name = prevHsRoute.Name,
                    Percent = null,
                    Charging = false,
                    Present = true
                };
            }

            if (readKeyboard) cachedKeyboardRoute = kbdRoute;
            if (readMouse) cachedMouseRoute = mouseRoute;
            if (readHeadset) cachedHeadsetRoute = hsRoute;
        }

        var result = new List<DeviceBattery>(3);
        if (keyboard != null)
            result.Add(keyboard);
        if (mouse != null)
            result.Add(mouse);
        if (headset != null)
            result.Add(headset);
        return result.ToArray();
    }

    private static RouteMatch PickBetterMatch(RouteMatch first, RouteMatch second)
    {
        if (first == null) return second;
        if (second == null) return first;
        if (first.Battery.Percent.HasValue) return first;
        if (second.Battery.Percent.HasValue) return second;
        return first;
    }

    private static async Task<DeviceBattery> QueryRouteAsync(string[] paths, DeviceRoute route)
    {
        if (route == null) return null;
        if (route.Protocol == "bluetooth")
            return ReadBluetoothBattery(paths, route.Kind);

        string activePath = FindMatchingPath(paths, route.Path);
        if (activePath == null)
            return null;
        route.Path = activePath;

        DeviceBattery battery = null;
        try
        {
            if (route.Protocol == "logitech")
                battery = await QueryLogiRouteAsync(route).ConfigureAwait(false);
            else if (route.Protocol == "evision")
                battery = await QueryEvisionPathAsync(route.Path, route.IsWired, route.Name).ConfigureAwait(false);
            else if (route.Protocol == "custom")
                battery = await QueryCustomRuleAsync(route.Path, route.CustomRule).ConfigureAwait(false);
            else
                battery = await QueryVendorByProtocolAsync(route.Protocol, route.Path, route.Kind, route.Name).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (UnauthorizedAccessException) { }
        catch (TimeoutException) { }

        if (battery != null)
            return battery;

        return new DeviceBattery
        {
            Id = route.Id,
            Kind = route.Kind,
            Name = route.Name,
            Percent = null,
            Charging = false,
            Present = true
        };
    }

    private static string FindMatchingPath(string[] paths, string target)
    {
        if (paths == null || String.IsNullOrEmpty(target)) return null;
        for (int i = 0; i < paths.Length; i++)
        {
            if (String.Equals(paths[i], target, StringComparison.OrdinalIgnoreCase))
                return paths[i];
        }
        return null;
    }

    private static async Task<RouteMatch> DiscoverCustomRuleAsync(string[] paths, CustomDeviceRule[] rules, DeviceKind kind)
    {
        RouteMatch pending = null;
        for (int r = 0; r < rules.Length; r++)
        {
            CustomDeviceRule rule = rules[r];
            if (rule.Kind != kind) continue;
            for (int p = 0; p < paths.Length; p++)
            {
                string path = paths[p];
                if (String.IsNullOrEmpty(path)) continue;
                string lower = path.ToLowerInvariant();
                if (!rule.Matches(lower)) continue;

                DeviceBattery bat = null;
                try
                {
                    if (rule.Protocol == "custom")
                        bat = await QueryCustomRuleAsync(path, rule).ConfigureAwait(false);
                    else if (rule.Protocol == "logitech")
                    {
                        RouteMatch[] matches = await DiscoverLogiDevicesAsync(new[] { path }, kind == DeviceKind.Keyboard, kind == DeviceKind.Mouse).ConfigureAwait(false);
                        for (int m = 0; m < matches.Length; m++)
                        {
                            if (matches[m].Battery.Kind == kind)
                            {
                                if (!String.IsNullOrWhiteSpace(rule.Name))
                                {
                                    matches[m].Battery.Name = rule.Name;
                                    matches[m].Route.Name = rule.Name;
                                }
                                return matches[m];
                            }
                        }
                    }
                    else if (rule.Protocol == "evision")
                        bat = await QueryEvisionPathAsync(path, lower.Contains("pid_5055"), rule.Name).ConfigureAwait(false);
                    else
                        bat = await QueryVendorByProtocolAsync(rule.Protocol, path, kind, rule.Name).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                catch (UnauthorizedAccessException) { }

                if (bat == null) continue;
                var match = new RouteMatch
                {
                    Route = new DeviceRoute
                    {
                        Protocol = rule.Protocol,
                        Path = path,
                        Id = bat.Id,
                        Name = bat.Name,
                        Kind = kind,
                        IsWired = lower.Contains("pid_5055"),
                        CustomRule = rule.Protocol == "custom" ? rule : null
                    },
                    Battery = bat
                };
                if (bat.Percent.HasValue) return match;
                if (pending == null) pending = match;
            }
        }
        return pending;
    }

    private static string[] EnumerateHidPaths()
    {
        Guid guid;
        int size;
        HidD_GetHidGuid(out guid);
        if (CM_Get_Device_Interface_List_SizeW(out size, ref guid, null, 0) != 0)
            throw new IOException("无法枚举 HID 设备");
        var list = new char[size];
        if (CM_Get_Device_Interface_ListW(ref guid, null, list, size, 0) != 0)
            throw new IOException("无法读取 HID 设备列表");
        return new string(list).Split('\0');
    }

    private static int RemainingQueryTime(Stopwatch elapsed, int timeoutMs)
    {
        long remaining = timeoutMs - elapsed.ElapsedMilliseconds;
        if (remaining <= 0)
            throw new TimeoutException();
        return (int)remaining;
    }

    private static void ObserveIoFailure(Task operation)
    {
        operation.ContinueWith(failed => failed.Exception.Handle(error => true),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private static async Task WaitForIoAsync(Task operation, int waitMs)
    {
        if (!operation.IsCompleted && await Task.WhenAny(operation, Task.Delay(waitMs)).ConfigureAwait(false) != operation)
        {
            ObserveIoFailure(operation);
            throw new TimeoutException();
        }
        await operation.ConfigureAwait(false);
    }

    private static async Task WriteReportAsync(FileStream stream, byte[] report, Stopwatch elapsed, int timeoutMs)
    {
        int remaining = RemainingQueryTime(elapsed, timeoutMs);
        await WaitForIoAsync(stream.WriteAsync(report, 0, report.Length), remaining).ConfigureAwait(false);
    }

    private static async Task<byte[]> QueryLogiAsync(FileStream stream, int length, byte devIndex, int feature, int function, int arg, Stopwatch elapsed, int maxReadMs)
    {
        var packet = new byte[length];
        packet[0] = (byte)(length == 20 ? 17 : 16);
        packet[1] = devIndex;
        packet[2] = (byte)feature;
        packet[3] = (byte)(function * 16 + 13);
        packet[4] = (byte)(arg >> 8);
        packet[5] = (byte)arg;
        await WriteReportAsync(stream, packet, elapsed, LogiQueryTimeoutMs).ConfigureAwait(false);

        while (true)
        {
            int waitMs = Math.Min(maxReadMs, RemainingQueryTime(elapsed, LogiQueryTimeoutMs));
            var reply = new byte[length];
            var read = stream.ReadAsync(reply, 0, length);
            await WaitForIoAsync(read, waitMs).ConfigureAwait(false);

            if (await read.ConfigureAwait(false) < 7)
                throw new IOException();

            if (reply[1] != devIndex)
                continue;
            if (reply[2] == feature && reply[3] == packet[3])
                return reply;
            if ((reply[2] == 255 || reply[2] == 143) && reply[3] == feature && reply[4] == packet[3])
                return null;
        }
    }

    private static int LogiVoltageToPercent(int mv)
    {
        if (mv >= 2500)
        {
            if (mv <= 3400) return 1;
            if (mv >= 4180) return 100;
            return Math.Max(1, Math.Min(100, (int)Math.Round((mv - 3400) * 100.0 / 780.0)));
        }
        if (mv >= 900)
        {
            if (mv <= 1050) return 1;
            if (mv >= 1500) return 100;
            return Math.Max(1, Math.Min(100, (int)Math.Round((mv - 1050) * 100.0 / 450.0)));
        }
        return -1;
    }

    private static async Task<DeviceBattery> QueryLogiBatteryOnStreamAsync(FileStream stream, int length, byte devIndex, DeviceKind kind, string name, string id, Stopwatch elapsed)
    {
        for (int i = 0; i < LogiBatteryFeatures.Length; i++)
        {
            int feature = LogiBatteryFeatures[i];
            byte[] found = await QueryLogiAsync(stream, length, devIndex, 0, 0, feature, elapsed, ReadTimeoutMs).ConfigureAwait(false);
            if (found == null || found[4] == 0)
                continue;

            int func = feature == 0x1004 ? 1 : 0;
            byte[] state = await QueryLogiAsync(stream, length, devIndex, found[4], func, 0, elapsed, ReadTimeoutMs).ConfigureAwait(false);
            if (state == null)
                continue;

            if (feature == 0x1001)
            {
                int mv = (state[4] << 8) | state[5];
                int pct = LogiVoltageToPercent(mv);
                if (pct < 0) continue;
                bool charging = (state[6] & 0x80) != 0;
                return new DeviceBattery
                {
                    Id = id,
                    Kind = kind,
                    Name = name,
                    Percent = pct,
                    Charging = charging,
                    Present = true
                };
            }
            else if (state[4] <= 100)
            {
                int chargeCode = state[6];
                return new DeviceBattery
                {
                    Id = id,
                    Kind = kind,
                    Name = name,
                    Percent = state[4],
                    Charging = chargeCode == 1 || chargeCode == 2 || chargeCode == 4,
                    Present = true
                };
            }
        }
        return null;
    }

    private static async Task<string> TryReadLogiNameAsync(FileStream stream, int length, byte devIndex, Stopwatch elapsed)
    {
        byte[] nameFeat = await QueryLogiAsync(stream, length, devIndex, 0, 0, 0x0005, elapsed, ReadTimeoutMs).ConfigureAwait(false);
        if (nameFeat == null || nameFeat[4] == 0)
            return null;

        byte[] lenResp = await QueryLogiAsync(stream, length, devIndex, nameFeat[4], 0, 0, elapsed, ReadTimeoutMs).ConfigureAwait(false);
        if (lenResp == null || lenResp[4] == 0)
            return null;

        int nameLen = Math.Min(48, (int)lenResp[4]);
        var nameBytes = new List<byte>(nameLen);
        int chunkMax = length - 4;
        for (int offset = 0; offset < nameLen; offset += chunkMax)
        {
            byte[] chunk = await QueryLogiAsync(stream, length, devIndex, nameFeat[4], 1, offset << 8, elapsed, ReadTimeoutMs).ConfigureAwait(false);
            if (chunk == null) break;
            for (int b = 4; b < length && nameBytes.Count < nameLen; b++)
            {
                if (chunk[b] == 0) break;
                nameBytes.Add(chunk[b]);
            }
        }
        return nameBytes.Count > 0 ? Encoding.UTF8.GetString(nameBytes.ToArray()).Trim() : null;
    }

    private static async Task<DeviceBattery> QueryLogiRouteAsync(DeviceRoute route)
    {
        var elapsed = Stopwatch.StartNew();
        using (var handle = CreateFile(route.Path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        {
            IntPtr data;
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                return null;
            var caps = new ushort[32];
            int capsResult;
            try { capsResult = HidP_GetCaps(data, caps); }
            finally { HidD_FreePreparsedData(data); }
            if (capsResult < 0)
                return null;
            int length = caps[3];
            if (caps[1] != 0xFF00 || caps[2] != length || (length != 7 && length != 20))
                return null;

            using (var stream = new FileStream(handle, FileAccess.ReadWrite, length, true))
            {
                try
                {
                    DeviceBattery bat = await QueryLogiBatteryOnStreamAsync(stream, length, route.Slot, route.Kind, route.Name, route.Id, elapsed).ConfigureAwait(false);
                    if (bat != null && route.NeedsNameResolve)
                    {
                        try
                        {
                            string resolvedName = await TryReadLogiNameAsync(stream, length, route.Slot, elapsed).ConfigureAwait(false);
                            if (!String.IsNullOrEmpty(resolvedName))
                            {
                                route.Name = resolvedName;
                                bat.Name = resolvedName;
                            }
                            route.NeedsNameResolve = false;
                        }
                        catch (TimeoutException) { CancelIoEx(handle, IntPtr.Zero); }
                        catch (IOException) { }
                    }
                    return bat;
                }
                catch (TimeoutException) { CancelIoEx(handle, IntPtr.Zero); }
                catch (IOException) { }
            }
        }
        return new DeviceBattery { Id = route.Id, Kind = route.Kind, Name = route.Name, Percent = null, Present = true };
    }

    private static async Task<RouteMatch[]> DiscoverLogiDevicesAsync(string[] paths, bool needKeyboard, bool needMouse)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!String.IsNullOrEmpty(lastLogiPath))
        {
            string matched = FindMatchingPath(paths, lastLogiPath);
            if (matched != null && seen.Add(matched))
                candidates.Add(matched);
        }
        for (int p = 0; p < paths.Length; p++)
        {
            string path = paths[p];
            if (String.IsNullOrEmpty(path) || path.IndexOf("vid_046d&pid_", StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            if (seen.Add(path))
                candidates.Add(path);
        }

        var results = new List<RouteMatch>(2);
        bool haveKbd = !needKeyboard;
        bool haveMouse = !needMouse;
        var caps = new ushort[32];
        var elapsed = Stopwatch.StartNew();

        // Probe long (20-byte) HID++ collections before short (7-byte) collections.
        var orderedPaths = new List<string>(candidates.Count);
        var shortPaths = new List<string>();
        for (int i = 0; i < candidates.Count && elapsed.ElapsedMilliseconds < LogiQueryTimeoutMs; i++)
        {
            string path = candidates[i];
            using (var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                IntPtr data;
                if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                    continue;
                int capsResult;
                try { capsResult = HidP_GetCaps(data, caps); }
                finally { HidD_FreePreparsedData(data); }
                if (capsResult < 0) continue;
                int length = caps[3];
                if (caps[1] != 0xFF00 || caps[2] != length) continue;
                if (length == 20) orderedPaths.Add(path);
                else if (length == 7) shortPaths.Add(path);
            }
        }
        orderedPaths.AddRange(shortPaths);
        string sleepingLogiPath = null;
        string sleepingLogiFallbackName = null;

        for (int p = 0; p < orderedPaths.Count && elapsed.ElapsedMilliseconds < LogiQueryTimeoutMs && !(haveKbd && haveMouse); p++)
        {
            string path = orderedPaths[p];
            using (var handle = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
            {
                IntPtr data;
                if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                    continue;
                int capsResult;
                try { capsResult = HidP_GetCaps(data, caps); }
                finally { HidD_FreePreparsedData(data); }
                if (capsResult < 0) continue;
                int length = caps[3];
                if (caps[1] != 0xFF00 || caps[2] != length || (length != 7 && length != 20))
                    continue;

                string usbFallbackName = CleanProductName(ReadProductName(handle), "罗技外设");
                if (sleepingLogiPath == null)
                {
                    sleepingLogiPath = path;
                    sleepingLogiFallbackName = usbFallbackName;
                }
                using (var stream = new FileStream(handle, FileAccess.ReadWrite, length, true))
                {
                    byte[] slotsToProbe = { 1, 2, 3, 4, 5, 6, 0xFF };
                    bool anySlotResponded = false;
                    for (int s = 0; s < slotsToProbe.Length && elapsed.ElapsedMilliseconds < LogiQueryTimeoutMs && !(haveKbd && haveMouse); s++)
                    {
                        byte devIndex = slotsToProbe[s];
                        if (devIndex == 0xFF && anySlotResponded) break;
                        int probeMs = devIndex == 1 ? ReadTimeoutMs : SlotProbeTimeoutMs;
                        try
                        {
                            DeviceKind? devKind = null;
                            string devName = null;
                            bool slotAlive = false;

                            byte[] nameFeat = await QueryLogiAsync(stream, length, devIndex, 0, 0, 0x0005, elapsed, probeMs).ConfigureAwait(false);
                            if (nameFeat != null)
                            {
                                slotAlive = true;
                                anySlotResponded = true;
                                if (nameFeat[4] != 0)
                                {
                                    byte[] typeResp = await QueryLogiAsync(stream, length, devIndex, nameFeat[4], 2, 0, elapsed, ReadTimeoutMs).ConfigureAwait(false);
                                    if (typeResp != null)
                                    {
                                        byte dt = typeResp[4];
                                        if (dt == 0 || dt == 2) devKind = DeviceKind.Keyboard;
                                        else if (dt == 3 || dt == 4 || dt == 5) devKind = DeviceKind.Mouse;
                                        else continue;
                                    }

                                    byte[] lenResp = await QueryLogiAsync(stream, length, devIndex, nameFeat[4], 0, 0, elapsed, ReadTimeoutMs).ConfigureAwait(false);
                                    if (lenResp != null && lenResp[4] > 0)
                                    {
                                        int nameLen = Math.Min(48, (int)lenResp[4]);
                                        var nameBytes = new List<byte>(nameLen);
                                        int chunkMax = length - 4;
                                        for (int offset = 0; offset < nameLen; offset += chunkMax)
                                        {
                                            byte[] chunk = await QueryLogiAsync(stream, length, devIndex, nameFeat[4], 1, offset << 8, elapsed, ReadTimeoutMs).ConfigureAwait(false);
                                            if (chunk == null) break;
                                            for (int b = 4; b < length && nameBytes.Count < nameLen; b++)
                                            {
                                                if (chunk[b] == 0) break;
                                                nameBytes.Add(chunk[b]);
                                            }
                                        }
                                        if (nameBytes.Count > 0)
                                            devName = Encoding.UTF8.GetString(nameBytes.ToArray()).Trim();
                                    }
                                }
                            }

                            if (!devKind.HasValue)
                            {
                                string hint = !String.IsNullOrEmpty(devName) ? devName : usbFallbackName;
                                if (hint.IndexOf("Keyboard", StringComparison.OrdinalIgnoreCase) >= 0 || hint.IndexOf("Keys", StringComparison.OrdinalIgnoreCase) >= 0 || hint.IndexOf("G915", StringComparison.OrdinalIgnoreCase) >= 0)
                                    devKind = DeviceKind.Keyboard;
                                else
                                    devKind = DeviceKind.Mouse;
                            }

                            if (devKind.Value == DeviceKind.Keyboard && haveKbd) continue;
                            if (devKind.Value == DeviceKind.Mouse && haveMouse) continue;

                            string finalName = !String.IsNullOrEmpty(devName)
                                ? devName
                                : (!String.IsNullOrEmpty(usbFallbackName) && usbFallbackName != "USB Receiver" ? usbFallbackName : (devKind.Value == DeviceKind.Keyboard ? "罗技键盘" : "罗技鼠标"));
                            string devId = "logi:" + ShortVidPid(path) + ":" + devIndex + ":" + devKind.Value;

                            DeviceBattery bat = await QueryLogiBatteryOnStreamAsync(stream, length, devIndex, devKind.Value, finalName, devId, elapsed).ConfigureAwait(false);
                            if (bat == null && slotAlive)
                                bat = new DeviceBattery { Id = devId, Kind = devKind.Value, Name = finalName, Percent = null, Present = true };

                            if (bat != null)
                            {
                                lastLogiPath = path;
                                var route = new DeviceRoute
                                {
                                    Protocol = "logitech",
                                    Path = path,
                                    Slot = devIndex,
                                    Id = devId,
                                    Name = finalName,
                                    Kind = devKind.Value
                                };
                                results.Add(new RouteMatch { Route = route, Battery = bat });
                                if (devKind.Value == DeviceKind.Keyboard) haveKbd = true;
                                else haveMouse = true;
                            }
                        }
                        catch (TimeoutException)
                        {
                            CancelIoEx(handle, IntPtr.Zero);
                            if (devIndex >= 2 && !anySlotResponded)
                                break;
                        }
                        catch (IOException) { break; }
                    }
                }
            }
        }

        if (needMouse && !haveMouse && sleepingLogiPath != null)
        {
            string devId = "logi:" + ShortVidPid(sleepingLogiPath) + ":1:Mouse";
            string fallbackName = sleepingLogiPath.IndexOf("pid_c547", StringComparison.OrdinalIgnoreCase) >= 0
                ? "G502 X LIGHTSPEED"
                : (!String.IsNullOrEmpty(sleepingLogiFallbackName) && sleepingLogiFallbackName != "USB Receiver"
                    ? sleepingLogiFallbackName
                    : "罗技无线鼠标");
            var route = new DeviceRoute
            {
                Protocol = "logitech",
                Path = sleepingLogiPath,
                Slot = 1,
                Id = devId,
                Name = fallbackName,
                Kind = DeviceKind.Mouse,
                NeedsNameResolve = true
            };
            results.Add(new RouteMatch
            {
                Route = route,
                Battery = new DeviceBattery
                {
                    Id = devId,
                    Kind = DeviceKind.Mouse,
                    Name = fallbackName,
                    Percent = null,
                    Charging = false,
                    Present = true
                }
            });
        }

        return results.ToArray();
    }

    // EVision / Weisheng (VGN etc.) wireless & wired keyboards: VID 0x320F
    // Interface: UsagePage 0xFF1C, Usage 0x0092, ReportID 0x04, 64-byte interrupt OUT/IN
    // Command: [0x04, 0x20, 0x00, 0x1A, 0x06, 0x00...] -> Response: r[3]==0x1A, level=r[8], charging=r[9]
    private static async Task<RouteMatch> DiscoverEvisionKeyboardAsync(string[] paths)
    {
        RouteMatch pending = null;
        var caps = new ushort[32];

        for (int p = 0; p < paths.Length; p++)
        {
            string path = paths[p];
            if (String.IsNullOrEmpty(path) || path.IndexOf("vid_320f&pid_", StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            bool isWired = path.IndexOf("pid_5055", StringComparison.OrdinalIgnoreCase) >= 0;
            using (var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                IntPtr data;
                if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data)) continue;
                int capsResult;
                try { capsResult = HidP_GetCaps(data, caps); }
                finally { HidD_FreePreparsedData(data); }
                if (capsResult < 0) continue;
                if (caps[1] != 0xFF1C || caps[0] != 0x0092 || caps[2] < 16 || caps[3] < 16)
                    continue;
            }

            DeviceBattery bat = await QueryEvisionPathAsync(path, isWired, null).ConfigureAwait(false);
            if (bat == null) continue;
            var match = new RouteMatch
            {
                Route = new DeviceRoute
                {
                    Protocol = "evision",
                    Path = path,
                    Id = bat.Id,
                    Name = bat.Name,
                    Kind = DeviceKind.Keyboard,
                    IsWired = isWired
                },
                Battery = bat
            };
            if (bat.Percent.HasValue)
                return match;
            if (pending == null)
                pending = match;
        }
        return pending;
    }

    private static async Task<DeviceBattery> QueryEvisionPathAsync(string path, bool isWired, string overrideName)
    {
        var caps = new ushort[32];
        var elapsed = Stopwatch.StartNew();

        using (var handle = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        {
            IntPtr data;
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                return null;
            int capsResult;
            try { capsResult = HidP_GetCaps(data, caps); }
            finally { HidD_FreePreparsedData(data); }
            if (capsResult < 0)
                return null;

            if (caps[1] != 0xFF1C || caps[0] != 0x0092 || caps[2] < 16 || caps[3] < 16)
                return null;

            string rawName = ReadProductName(handle);
            bool wired = isWired || (rawName != null
                && rawName.IndexOf("2.4G", StringComparison.OrdinalIgnoreCase) < 0
                && rawName.IndexOf("Dongle", StringComparison.OrdinalIgnoreCase) < 0
                && rawName.IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) < 0
                && rawName.IndexOf("Wireless", StringComparison.OrdinalIgnoreCase) < 0
                && path.IndexOf("pid_5088", StringComparison.OrdinalIgnoreCase) < 0);
            string detectedName = !String.IsNullOrWhiteSpace(overrideName) ? overrideName : CleanProductName(rawName, "VGN 键盘");
            string devId = "evision:" + ShortVidPid(path);

            int inLen = caps[2];
            int outLen = caps[3];
            using (var stream = new FileStream(handle, FileAccess.ReadWrite, Math.Max(inLen, outLen), true))
            {
                Task<int> readTask = null;
                try
                {
                    var pkt = new byte[outLen];
                    pkt[0] = 0x04;
                    pkt[1] = 0x20;
                    pkt[2] = 0x00;
                    pkt[3] = 0x1A;
                    pkt[4] = 0x06;

                    var reply = new byte[inLen];
                    readTask = stream.ReadAsync(reply, 0, inLen);
                    bool flushed = false;

                    await WriteReportAsync(stream, pkt, elapsed, VgnQueryTimeoutMs).ConfigureAwait(false);

                    while (true)
                    {
                        int remaining = RemainingQueryTime(elapsed, VgnQueryTimeoutMs);
                        int waitMs = flushed ? remaining : Math.Min(120, remaining);
                        if (await Task.WhenAny(readTask, Task.Delay(waitMs)).ConfigureAwait(false) != readTask)
                        {
                            if (!flushed)
                            {
                                flushed = true;
                                await WriteReportAsync(stream, pkt, elapsed, VgnQueryTimeoutMs).ConfigureAwait(false);
                                continue;
                            }
                            break;
                        }

                        int n = await readTask.ConfigureAwait(false);
                        if (n >= 10 && reply[0] == 0x04)
                        {
                            if (reply[3] == 0x1A && reply[8] <= 100)
                            {
                                bool charging = wired || reply[9] == 1;
                                return new DeviceBattery
                                {
                                    Id = devId,
                                    Kind = DeviceKind.Keyboard,
                                    Name = detectedName,
                                    Percent = reply[8],
                                    Charging = charging,
                                    Present = true
                                };
                            }
                            if (reply[3] == 0xFF && flushed)
                                break;
                        }

                        reply = new byte[inLen];
                        readTask = stream.ReadAsync(reply, 0, inLen);
                        if (!flushed)
                        {
                            flushed = true;
                            await WriteReportAsync(stream, pkt, elapsed, VgnQueryTimeoutMs).ConfigureAwait(false);
                        }
                    }
                }
                catch (TimeoutException) { CancelIoEx(handle, IntPtr.Zero); }
                catch (IOException) { }
                finally
                {
                    if (readTask != null)
                    {
                        if (!readTask.IsCompleted)
                            CancelIoEx(handle, IntPtr.Zero);
                        ObserveIoFailure(readTask);
                    }
                }
            }

            return new DeviceBattery
            {
                Id = devId,
                Kind = DeviceKind.Keyboard,
                Name = detectedName,
                Percent = null,
                Charging = false,
                Present = true
            };
        }
    }

    private static string ReadProductName(SafeFileHandle handle)
    {
        var sb = new StringBuilder(128);
        return HidD_GetProductString(handle, sb, sb.Capacity * 2) ? sb.ToString().Trim() : null;
    }

    private static string CleanProductName(string raw, string fallback)
    {
        if (String.IsNullOrWhiteSpace(raw))
            return fallback;
        string cleaned = raw.Replace("2.4G Dongle", "").Replace("2.4G Receiver", "")
            .Replace("Wireless Receiver", "").Replace("Wireless Dongle", "").Trim();
        return cleaned.Length > 0 ? cleaned : fallback;
    }

    private static string ShortVidPid(string path)
    {
        if (String.IsNullOrEmpty(path)) return "hid";
        string lower = path.ToLowerInvariant();
        int v = lower.IndexOf("vid_", StringComparison.Ordinal);
        if (v >= 0 && v + 17 <= lower.Length)
            return lower.Substring(v, 17);
        string[] parts = lower.Split('#');
        return parts.Length > 1 ? parts[1] : lower;
    }
}
