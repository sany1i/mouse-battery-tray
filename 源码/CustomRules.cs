using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal sealed class CustomDeviceRule
{
    public string Vid;
    public string Pid;
    public DeviceKind Kind;
    public string Name;
    public string Protocol;
    public string Mode;
    public ushort UsagePage;
    public ushort Usage;
    public int ReportLength;
    public byte[] TxBytes;
    public byte PadByte;
    public byte XorMask;
    public int SkipBytes;
    public int MatchOffset;
    public byte MatchValue;
    public int LevelOffset;
    public int LevelScale;
    public int ChargeOffset;
    public byte ChargeMask;
    public int DelayMs;

    public bool Matches(string lowerPath)
    {
        if (String.IsNullOrEmpty(lowerPath) || String.IsNullOrEmpty(Vid))
            return false;
        if (lowerPath.IndexOf("vid_" + Vid, StringComparison.Ordinal) < 0)
            return false;
        if (!String.IsNullOrEmpty(Pid) && lowerPath.IndexOf("pid_" + Pid, StringComparison.Ordinal) < 0)
            return false;
        return true;
    }
}

internal static partial class Receiver
{
    private static readonly object customRulesLock = new object();
    private static string cachedRulesPath;
    private static DateTime cachedRulesWriteUtc = DateTime.MinValue;
    private static CustomDeviceRule[] cachedRules = new CustomDeviceRule[0];

    private static CustomDeviceRule[] LoadCustomRules()
    {
        string file;
        try { file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "devices.txt"); }
        catch { return new CustomDeviceRule[0]; }

        lock (customRulesLock)
        {
            if (!File.Exists(file))
            {
                cachedRulesPath = null;
                cachedRulesWriteUtc = DateTime.MinValue;
                cachedRules = new CustomDeviceRule[0];
                return cachedRules;
            }

            DateTime writeUtc;
            try { writeUtc = File.GetLastWriteTimeUtc(file); }
            catch { return cachedRules; }

            if (cachedRulesPath == file && cachedRulesWriteUtc == writeUtc)
                return cachedRules;

            var list = new List<CustomDeviceRule>();
            try
            {
                string[] lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    CustomDeviceRule rule = ParseCustomRuleLine(lines[i]);
                    if (rule != null)
                        list.Add(rule);
                }
            }
            catch { }

            cachedRulesPath = file;
            cachedRulesWriteUtc = writeUtc;
            cachedRules = list.ToArray();
            return cachedRules;
        }
    }

    private static CustomDeviceRule ParseCustomRuleLine(string rawLine)
    {
        if (String.IsNullOrWhiteSpace(rawLine)) return null;
        string line = rawLine.Trim();
        if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
            return null;

        var rule = new CustomDeviceRule
        {
            Kind = DeviceKind.Mouse,
            Mode = "feature",
            MatchOffset = -1,
            LevelOffset = -1,
            LevelScale = 100,
            ChargeOffset = -1,
            ChargeMask = 0xFF,
            DelayMs = 25
        };

        string[] parts = line.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i].Trim();
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part.Substring(0, eq).Trim().ToLowerInvariant();
            string v = part.Substring(eq + 1).Trim();

            if (k == "vid")
            {
                string h = NormalizeHex4(v);
                if (h != null) rule.Vid = h;
            }
            else if (k == "pid")
            {
                string h = NormalizeHex4(v);
                if (h != null) rule.Pid = h;
            }
            else if (k == "kind")
            {
                if (String.Equals(v, "keyboard", StringComparison.OrdinalIgnoreCase) || String.Equals(v, "kbd", StringComparison.OrdinalIgnoreCase))
                    rule.Kind = DeviceKind.Keyboard;
                else if (String.Equals(v, "headset", StringComparison.OrdinalIgnoreCase) || String.Equals(v, "headphone", StringComparison.OrdinalIgnoreCase) || v == "耳机")
                    rule.Kind = DeviceKind.Headset;
                else if (String.Equals(v, "mouse", StringComparison.OrdinalIgnoreCase))
                    rule.Kind = DeviceKind.Mouse;
            }
            else if (k == "name")
                rule.Name = v;
            else if (k == "protocol")
                rule.Protocol = v.ToLowerInvariant();
            else if (k == "mode")
                rule.Mode = v.ToLowerInvariant();
            else if (k == "usage_page" || k == "usagepage")
            {
                ushort u;
                if (TryParseHexUShort(v, out u)) rule.UsagePage = u;
            }
            else if (k == "usage")
            {
                ushort u;
                if (TryParseHexUShort(v, out u)) rule.Usage = u;
            }
            else if (k == "len" || k == "report_len" || k == "report_length")
            {
                int n;
                if (Int32.TryParse(v, out n) && n > 0 && n <= 1024) rule.ReportLength = n;
            }
            else if (k == "tx")
            {
                byte[] bytes;
                if (TryParseHexBytes(v, out bytes)) rule.TxBytes = bytes;
            }
            else if (k == "pad")
            {
                byte b;
                if (TryParseHexByte(v, out b)) rule.PadByte = b;
            }
            else if (k == "xor")
            {
                byte b;
                if (TryParseHexByte(v, out b)) rule.XorMask = b;
            }
            else if (k == "skip")
            {
                int n;
                if (Int32.TryParse(v, out n) && n >= 0 && n < 256) rule.SkipBytes = n;
            }
            else if (k == "match")
            {
                int colon = v.IndexOf(':');
                if (colon > 0)
                {
                    int off;
                    byte val;
                    if (Int32.TryParse(v.Substring(0, colon).Trim(), out off) && off >= 0
                        && TryParseHexByte(v.Substring(colon + 1).Trim(), out val))
                    {
                        rule.MatchOffset = off;
                        rule.MatchValue = val;
                    }
                }
            }
            else if (k == "level")
            {
                int n;
                if (Int32.TryParse(v, out n) && n >= 0) rule.LevelOffset = n;
            }
            else if (k == "scale")
            {
                int n;
                if (Int32.TryParse(v, out n) && (n == 100 || n == 255)) rule.LevelScale = n;
            }
            else if (k == "charge")
            {
                int colon = v.IndexOf(':');
                if (colon > 0)
                {
                    int off;
                    byte mask;
                    if (Int32.TryParse(v.Substring(0, colon).Trim(), out off) && off >= 0
                        && TryParseHexByte(v.Substring(colon + 1).Trim(), out mask))
                    {
                        rule.ChargeOffset = off;
                        rule.ChargeMask = mask;
                    }
                }
                else
                {
                    int off;
                    if (Int32.TryParse(v, out off) && off >= 0)
                    {
                        rule.ChargeOffset = off;
                        rule.ChargeMask = 0xFF;
                    }
                }
            }
            else if (k == "delay")
            {
                int n;
                if (Int32.TryParse(v, out n) && n >= 5 && n <= 500) rule.DelayMs = n;
            }
        }

        if (String.IsNullOrEmpty(rule.Vid) || String.IsNullOrEmpty(rule.Protocol))
            return null;

        if (rule.Protocol == "custom")
        {
            if (rule.UsagePage == 0 || rule.LevelOffset < 0 || rule.TxBytes == null || rule.TxBytes.Length == 0)
                return null;
            if (rule.Mode != "feature" && rule.Mode != "interrupt")
                return null;
            return rule;
        }

        if (rule.Protocol == "logitech" || rule.Protocol == "compx17" || rule.Protocol == "compx_kbd"
            || rule.Protocol == "razer" || rule.Protocol == "evision" || rule.Protocol == "realtek5253"
            || rule.Protocol == "rapoo" || rule.Protocol == "bykeyboard" || rule.Protocol == "ff60"
            || rule.Protocol == "rongyuan_f7" || rule.Protocol == "k99v3")
            return rule;

        return null;
    }

    private static string NormalizeHex4(string text)
    {
        if (String.IsNullOrWhiteSpace(text)) return null;
        string s = text.Trim().ToLowerInvariant();
        if (s.StartsWith("0x", StringComparison.Ordinal)) s = s.Substring(2);
        if (s.Length != 4) return null;
        for (int i = 0; i < 4; i++)
        {
            char c = s[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!ok) return null;
        }
        return s;
    }

    private static bool TryParseHexUShort(string text, out ushort value)
    {
        value = 0;
        if (String.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return UInt16.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out value);
    }

    private static bool TryParseHexByte(string text, out byte value)
    {
        value = 0;
        if (String.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return Byte.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out value);
    }

    private static bool TryParseHexBytes(string text, out byte[] bytes)
    {
        bytes = null;
        if (String.IsNullOrWhiteSpace(text)) return false;
        string clean = text.Replace("0x", "").Replace("0X", "").Replace(" ", "").Replace("-", "").Replace(":", "").Trim();
        if (clean.Length == 0 || (clean.Length % 2) != 0) return false;
        var result = new byte[clean.Length / 2];
        for (int i = 0; i < result.Length; i++)
        {
            byte b;
            if (!Byte.TryParse(clean.Substring(i * 2, 2), System.Globalization.NumberStyles.HexNumber, null, out b))
                return false;
            result[i] = b;
        }
        bytes = result;
        return true;
    }

    private static async Task<DeviceBattery> QueryCustomRuleAsync(string path, CustomDeviceRule rule)
    {
        if (rule == null) return null;
        bool isFeature = rule.Mode == "feature";
        uint access = isFeature ? 0u : 0xC0000000u;
        int flags = isFeature ? 0 : 0x40000000;

        using (var h = CreateFile(path, access, 3, IntPtr.Zero, 3, flags, IntPtr.Zero))
        {
            IntPtr data;
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out data)) return null;
            var caps = new ushort[32];
            try { if (HidP_GetCaps(data, caps) < 0) return null; }
            finally { HidD_FreePreparsedData(data); }

            if (rule.UsagePage != 0 && caps[1] != rule.UsagePage) return null;
            if (rule.Usage != 0 && caps[0] != rule.Usage) return null;

            string fallbackName = rule.Kind == DeviceKind.Mouse ? "自定义鼠标" : "自定义键盘";
            string name = !String.IsNullOrWhiteSpace(rule.Name) ? rule.Name : CleanProductName(ReadProductName(h), fallbackName);
            string id = "custom:" + ShortVidPid(path) + ":" + rule.Kind;

            if (isFeature)
            {
                int len = rule.ReportLength > 0 ? rule.ReportLength : caps[4];
                if (len <= 0 || len > 1024) return null;

                var req = new byte[len];
                for (int i = 0; i < req.Length; i++) req[i] = rule.PadByte;
                Array.Copy(rule.TxBytes, 0, req, 0, Math.Min(rule.TxBytes.Length, req.Length));

                if (!HidD_SetFeature(h, req, req.Length))
                    return null;

                await Task.Delay(Math.Max(5, Math.Min(500, rule.DelayMs))).ConfigureAwait(false);
                var resp = new byte[len];
                if (rule.TxBytes.Length > 0)
                    resp[0] = rule.TxBytes[0];
                if (!HidD_GetFeature(h, resp, resp.Length))
                    return null;

                return DecodeCustomPayload(resp, resp.Length, rule, id, name, path);
            }
            else
            {
                int inLen = rule.ReportLength > 0 ? rule.ReportLength : caps[2];
                int outLen = rule.ReportLength > 0 ? rule.ReportLength : caps[3];
                if (inLen <= 0 || outLen <= 0 || inLen > 1024 || outLen > 1024) return null;

                var req = new byte[outLen];
                for (int i = 0; i < req.Length; i++) req[i] = rule.PadByte;
                Array.Copy(rule.TxBytes, 0, req, 0, Math.Min(rule.TxBytes.Length, req.Length));

                using (var stream = new FileStream(h, FileAccess.ReadWrite, Math.Max(inLen, outLen), true))
                using (var stop = new CancellationTokenSource(1000))
                using (stop.Token.Register(() => CancelIoEx(h, IntPtr.Zero)))
                {
                    var b = new byte[inLen];
                    var readTask = stream.ReadAsync(b, 0, inLen, stop.Token);
                    await stream.WriteAsync(req, 0, req.Length, stop.Token).ConfigureAwait(false);
                    for (int i = 0; i < 4 && !stop.IsCancellationRequested; i++)
                    {
                        int n = await readTask.ConfigureAwait(false);
                        if (n <= 0) break;
                        DeviceBattery parsed = DecodeCustomPayload(b, n, rule, id, name, path);
                        if (parsed != null)
                            return parsed;
                        if (i + 1 < 4)
                            readTask = stream.ReadAsync(b, 0, inLen, stop.Token);
                    }
                }
            }
        }
        return null;
    }

    private static DeviceBattery DecodeCustomPayload(byte[] rawBuf, int len, CustomDeviceRule rule, string id, string name, string path)
    {
        int skip = Math.Max(0, rule.SkipBytes);
        if (len <= skip) return null;

        int payloadLen = len - skip;
        var payload = new byte[payloadLen];
        for (int i = 0; i < payloadLen; i++)
            payload[i] = (byte)(rawBuf[i + skip] ^ rule.XorMask);

        if (DiagnosticLines != null)
            DiagnosticLines.Add(ShortHidId(path) + " · custom decoded: " + BitConverter.ToString(payload, 0, Math.Min(payloadLen, 24)));

        if (rule.MatchOffset >= 0 && (rule.MatchOffset >= payloadLen || payload[rule.MatchOffset] != rule.MatchValue))
            return null;

        if (rule.LevelOffset < 0 || rule.LevelOffset >= payloadLen)
            return null;

        int raw = payload[rule.LevelOffset];
        if (raw == 0)
            return new DeviceBattery { Id = id, Kind = rule.Kind, Name = name, Percent = null, Present = true };

        int pct = rule.LevelScale == 255 ? (int)Math.Round(raw * 100.0 / 255.0) : raw;
        if (pct < 1 || pct > 100)
            return null;

        bool charging = rule.ChargeOffset >= 0 && rule.ChargeOffset < payloadLen
            && (payload[rule.ChargeOffset] & rule.ChargeMask) != 0;

        return new DeviceBattery
        {
            Id = id,
            Kind = rule.Kind,
            Name = name,
            Percent = pct,
            Charging = charging,
            Present = true
        };
    }
}
