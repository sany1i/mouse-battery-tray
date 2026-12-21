using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

internal struct HistoryPoint
{
    public long UtcTicks;
    public int Percent;
    public bool Charging;
}

internal struct HistorySummary
{
    public string StatLine1;
    public string StatLine2;
    public HistoryPoint[] Sparkline;
}

internal sealed class DeviceHistorySnapshot
{
    public string Id;
    public string Name;
    public DeviceKind Kind;
    public bool Online;
    public int? CurrentPercent;
    public bool Charging;
    public bool Asleep;
    public string Subtitle;
    public string SinceChargeTitle;
    public string SinceChargeValue;
    public string SinceChargeSub;
    public string RemainingValue;
    public string DailyDrainSub;
    public string ChargeCountValue;
    public string LongestRunSub;
    public HistoryPoint[] AllPoints;
}

internal static class BatteryHistory
{
    private const int RetentionDays = 14;
    private const int SparklineDays = 7;
    private const int DischargeLookbackDays = 21;
    private const double DischargeHalfLifeDays = 7.0;
    private const int MaxPointsPerDevice = 400;
    private const int MaxForeverPointsPerDevice = 20000;
    private const string PrefKey = @"Software\MouseBatteryTray";
    private const string PrefKeepForever = "KeepHistoryForever";

    internal static readonly string HistoryDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MouseBatteryTray");
    internal static readonly string HistoryFile = Path.Combine(HistoryDir, "history.txt");

    private sealed class DeviceRecord
    {
        public string Id;
        public string Name;
        public long FirstSeenTicks;
        public long LastChargeEndTicks;
        public int LastChargeEndPercent;
        public int ChargeCount;
        public double LongestRunMinutes;
        public long ChargeStartTicks;
        public int ChargeStartPercent;
        public int LastPercent = -1;
        public bool LastCharging;
        public long LastTicks;
        public readonly List<HistoryPoint> Points = new List<HistoryPoint>();
    }

    private static readonly object sync = new object();
    private static readonly Dictionary<string, DeviceRecord> records =
        new Dictionary<string, DeviceRecord>(StringComparer.OrdinalIgnoreCase);
    private static bool loaded;
    private static bool? keepForeverCache;

    public static bool KeepForever
    {
        get
        {
            lock (sync)
            {
                if (!keepForeverCache.HasValue)
                    keepForeverCache = LoadKeepForeverPref();
                return keepForeverCache.Value;
            }
        }
        set
        {
            lock (sync)
            {
                keepForeverCache = value;
                SaveKeepForeverPref(value);
            }
        }
    }

    private static bool LoadKeepForeverPref()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(PrefKey))
                return key != null && Object.Equals(key.GetValue(PrefKeepForever), 1);
        }
        catch { return false; }
    }

    private static void SaveKeepForeverPref(bool value)
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(PrefKey))
                key.SetValue(PrefKeepForever, value ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static void EnsureLoaded()
    {
        if (loaded) return;
        loaded = true;
        if (!File.Exists(HistoryFile)) return;

        try
        {
            string[] lines = File.ReadAllLines(HistoryFile, Encoding.UTF8);
            bool keepForever = keepForeverCache.HasValue ? keepForeverCache.Value : (keepForeverCache = LoadKeepForeverPref()).Value;
            long cutoff = keepForever ? 0L : DateTime.UtcNow.AddDays(-RetentionDays).Ticks;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (String.IsNullOrWhiteSpace(line)) continue;
                string[] parts = line.Split('|');
                if (parts.Length < 5) continue;

                if (parts[0] == "S" && parts.Length >= 13)
                {
                    string id = parts[1];
                    if (String.IsNullOrEmpty(id)) continue;
                    var rec = new DeviceRecord { Id = id, Name = parts[12] };
                    Int64.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.FirstSeenTicks);
                    Int64.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.LastChargeEndTicks);
                    Int32.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.LastChargeEndPercent);
                    Int32.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.ChargeCount);
                    Double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out rec.LongestRunMinutes);
                    Int64.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.ChargeStartTicks);
                    Int32.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.ChargeStartPercent);
                    Int32.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.LastPercent);
                    rec.LastCharging = parts[10] == "1";
                    Int64.TryParse(parts[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out rec.LastTicks);
                    records[id] = rec;
                }
                else if (parts[0] == "P" && parts.Length >= 5)
                {
                    string id = parts[1];
                    DeviceRecord rec;
                    if (!records.TryGetValue(id, out rec)) continue;
                    long ticks;
                    int pct;
                    if (!Int64.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks)) continue;
                    if (!Int32.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out pct)) continue;
                    if (ticks < cutoff || pct < 0 || pct > 100) continue;
                    rec.Points.Add(new HistoryPoint
                    {
                        UtcTicks = ticks,
                        Percent = pct,
                        Charging = parts[4] == "1"
                    });
                }
            }
        }
        catch { }
    }

    public static void Record(string id, string name, int percent, bool charging)
    {
        if (String.IsNullOrEmpty(id) || percent < 0 || percent > 100)
            return;

        lock (sync)
        {
            EnsureLoaded();
            string cleanId = SanitizeField(id);
            string cleanName = SanitizeField(name ?? "");
            long nowTicks = DateTime.UtcNow.Ticks;

            DeviceRecord rec;
            bool isNew = !records.TryGetValue(cleanId, out rec);
            if (isNew)
            {
                rec = new DeviceRecord
                {
                    Id = cleanId,
                    Name = cleanName,
                    FirstSeenTicks = nowTicks,
                    LastPercent = -1
                };
                records[cleanId] = rec;
            }
            else if (!String.IsNullOrEmpty(cleanName))
            {
                rec.Name = cleanName;
            }

            bool stateChanged = isNew || rec.LastPercent != percent || rec.LastCharging != charging;
            bool heartbeatDue = rec.LastTicks > 0 && (nowTicks - rec.LastTicks) >= TimeSpan.FromHours(6).Ticks;

            if (!isNew)
            {
                if (!rec.LastCharging && charging)
                {
                    if (rec.LastChargeEndTicks > 0)
                    {
                        double minsSinceLast = TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.LastChargeEndTicks)).TotalMinutes;
                        if (minsSinceLast >= 30.0 && (rec.LastChargeEndPercent - percent >= 3 || rec.LastChargeEndPercent == 0))
                            rec.LongestRunMinutes = Math.Max(rec.LongestRunMinutes, minsSinceLast);
                        if (minsSinceLast >= 30.0 || rec.ChargeCount == 0)
                            rec.ChargeCount++;
                    }
                    else
                    {
                        rec.ChargeCount++;
                    }
                    rec.ChargeStartTicks = nowTicks;
                    rec.ChargeStartPercent = percent;
                    rec.LastChargeEndTicks = nowTicks;
                    rec.LastChargeEndPercent = percent;
                }
                else if (charging)
                {
                    rec.LastChargeEndTicks = nowTicks;
                    rec.LastChargeEndPercent = percent;
                    if (rec.ChargeStartTicks <= 0)
                    {
                        rec.ChargeStartTicks = nowTicks;
                        rec.ChargeStartPercent = percent;
                    }
                }
                else if (rec.LastCharging && !charging)
                {
                    rec.LastChargeEndTicks = nowTicks;
                    rec.LastChargeEndPercent = percent;
                    rec.ChargeStartTicks = 0;
                }
                else if (rec.LastPercent >= 0 && percent >= rec.LastPercent + 5)
                {
                    // Offline charging detected via >=5% jump while disconnected/asleep.
                    if (rec.LastChargeEndTicks > 0 && rec.LastTicks > rec.LastChargeEndTicks)
                    {
                        double prevRun = TimeSpan.FromTicks(rec.LastTicks - rec.LastChargeEndTicks).TotalMinutes;
                        if (prevRun >= 30.0)
                            rec.LongestRunMinutes = Math.Max(rec.LongestRunMinutes, prevRun);
                    }
                    rec.ChargeCount++;
                    rec.LastChargeEndTicks = nowTicks;
                    rec.LastChargeEndPercent = percent;
                    rec.ChargeStartTicks = 0;
                }
            }
            else if (charging)
            {
                rec.ChargeCount = 1;
                rec.ChargeStartTicks = nowTicks;
                rec.ChargeStartPercent = percent;
                rec.LastChargeEndTicks = nowTicks;
                rec.LastChargeEndPercent = percent;
            }

            if (!stateChanged && !heartbeatDue)
                return;

            rec.LastPercent = percent;
            rec.LastCharging = charging;
            rec.LastTicks = nowTicks;
            rec.Points.Add(new HistoryPoint
            {
                UtcTicks = nowTicks,
                Percent = percent,
                Charging = charging
            });

            SaveLocked(nowTicks);
        }
    }

    private static void SaveLocked(long nowTicks)
    {
        try
        {
            Directory.CreateDirectory(HistoryDir);
            bool keepForever = keepForeverCache.HasValue ? keepForeverCache.Value : (keepForeverCache = LoadKeepForeverPref()).Value;
            long cutoff = keepForever ? 0L : new DateTime(nowTicks, DateTimeKind.Utc).AddDays(-RetentionDays).Ticks;
            int maxPts = keepForever ? MaxForeverPointsPerDevice : MaxPointsPerDevice;
            var lines = new List<string>(records.Count * 16);

            foreach (DeviceRecord rec in records.Values)
            {
                if (!keepForever)
                {
                    int removeCount = 0;
                    while (removeCount < rec.Points.Count && rec.Points[removeCount].UtcTicks < cutoff)
                        removeCount++;
                    if (removeCount > 0)
                        rec.Points.RemoveRange(0, removeCount);
                }
                if (rec.Points.Count > maxPts)
                    rec.Points.RemoveRange(0, rec.Points.Count - maxPts);

                lines.Add(String.Join("|", new[]
                {
                    "S",
                    rec.Id,
                    rec.FirstSeenTicks.ToString(CultureInfo.InvariantCulture),
                    rec.LastChargeEndTicks.ToString(CultureInfo.InvariantCulture),
                    rec.LastChargeEndPercent.ToString(CultureInfo.InvariantCulture),
                    rec.ChargeCount.ToString(CultureInfo.InvariantCulture),
                    rec.LongestRunMinutes.ToString("0.##", CultureInfo.InvariantCulture),
                    rec.ChargeStartTicks.ToString(CultureInfo.InvariantCulture),
                    rec.ChargeStartPercent.ToString(CultureInfo.InvariantCulture),
                    rec.LastPercent.ToString(CultureInfo.InvariantCulture),
                    rec.LastCharging ? "1" : "0",
                    rec.LastTicks.ToString(CultureInfo.InvariantCulture),
                    rec.Name ?? ""
                }));

                for (int i = 0; i < rec.Points.Count; i++)
                {
                    HistoryPoint pt = rec.Points[i];
                    lines.Add(String.Join("|", new[]
                    {
                        "P",
                        rec.Id,
                        pt.UtcTicks.ToString(CultureInfo.InvariantCulture),
                        pt.Percent.ToString(CultureInfo.InvariantCulture),
                        pt.Charging ? "1" : "0"
                    }));
                }
            }

            string tmp = HistoryFile + ".tmp";
            File.WriteAllLines(tmp, lines.ToArray(), Encoding.UTF8);
            if (File.Exists(HistoryFile))
                File.Replace(tmp, HistoryFile, null);
            else
                File.Move(tmp, HistoryFile);
        }
        catch { }
    }

    public static HistorySummary BuildSummary(string id, int? currentPercent, bool charging)
    {
        var empty = new HistorySummary { StatLine1 = "", StatLine2 = "", Sparkline = new HistoryPoint[0] };
        if (String.IsNullOrEmpty(id))
            return empty;

        lock (sync)
        {
            EnsureLoaded();
            long nowTicks = DateTime.UtcNow.Ticks;
            DeviceRecord rec;
            records.TryGetValue(SanitizeField(id), out rec);

            string line1;
            if (charging)
            {
                if (currentPercent.HasValue && currentPercent.Value >= 100)
                {
                    line1 = "已充满 · 可拔下充电线";
                }
                else if (currentPercent.HasValue)
                {
                    double remMins = EstimateChargingMinutes(rec, currentPercent.Value, nowTicks);
                    if (remMins > 0.0)
                        line1 = "约 " + FormatShortMinutes(remMins) + "后充满";
                    else
                        line1 = "正在估算充满时间";
                }
                else
                {
                    line1 = "正在估算充满时间";
                }
            }
            else
            {
                string part1;
                if (rec != null && rec.LastChargeEndTicks > 0)
                    part1 = "距上次充电 " + FormatDuration(TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.LastChargeEndTicks)));
                else if (rec != null && rec.FirstSeenTicks > 0)
                    part1 = "已记录 " + FormatDuration(TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.FirstSeenTicks)));
                else
                    part1 = "暂无充电记录";

                string part2 = EstimateDischargeSegment(rec, currentPercent, nowTicks);
                if (part2 == null)
                {
                    if (rec != null && rec.LastChargeEndTicks > 0 && rec.LastChargeEndPercent > 0)
                        part2 = "上次充至 " + rec.LastChargeEndPercent + "%";
                    else
                        part2 = "样本积累中";
                }
                line1 = part1 + " · " + part2;
            }

            return new HistorySummary
            {
                StatLine1 = line1,
                StatLine2 = "",
                Sparkline = new HistoryPoint[0]
            };
        }
    }

    public static DeviceHistorySnapshot[] GetAllSnapshots(DisplayDevice[] liveDevices)
    {
        lock (sync)
        {
            EnsureLoaded();
            long nowTicks = DateTime.UtcNow.Ticks;
            var result = new List<DeviceHistorySnapshot>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (liveDevices != null)
            {
                for (int i = 0; i < liveDevices.Length; i++)
                {
                    DisplayDevice dev = liveDevices[i];
                    string cleanId = SanitizeField(dev.Id ?? "");
                    if (String.IsNullOrEmpty(cleanId)) continue;
                    seen.Add(cleanId);

                    DeviceRecord rec;
                    records.TryGetValue(cleanId, out rec);
                    result.Add(BuildSnapshotLocked(
                        cleanId,
                        dev.Name ?? (rec != null ? rec.Name : cleanId),
                        dev.Kind,
                        true,
                        dev.Percent,
                        dev.Charging,
                        dev.Asleep,
                        dev.Subtitle ?? (dev.Charging ? "充电中" : dev.Asleep ? "休眠中" : "无线连接"),
                        rec,
                        nowTicks));
                }
            }

            foreach (DeviceRecord rec in records.Values)
            {
                if (seen.Contains(rec.Id)) continue;
                int? lastPct = rec.LastPercent >= 0 ? (int?)rec.LastPercent : null;
                result.Add(BuildSnapshotLocked(
                    rec.Id,
                    String.IsNullOrEmpty(rec.Name) ? rec.Id : rec.Name,
                    InferKind(rec.Id),
                    false,
                    lastPct,
                    false,
                    false,
                    "历史记录 · 未连接",
                    rec,
                    nowTicks));
            }

            return result.ToArray();
        }
    }

    private static DeviceHistorySnapshot BuildSnapshotLocked(
        string id,
        string name,
        DeviceKind kind,
        bool online,
        int? currentPercent,
        bool charging,
        bool asleep,
        string subtitle,
        DeviceRecord rec,
        long nowTicks)
    {
        string sinceTitle;
        string sinceValue;
        string sinceSub;

        if (online && charging)
        {
            sinceTitle = "预计充满";
            if (currentPercent.HasValue && currentPercent.Value >= 100)
            {
                sinceValue = "已充满";
                sinceSub = "可拔下充电线";
            }
            else if (currentPercent.HasValue)
            {
                double remMins = EstimateChargingMinutes(rec, currentPercent.Value, nowTicks);
                if (remMins > 0.0)
                {
                    sinceValue = "约 " + FormatShortMinutes(remMins);
                    sinceSub = (rec != null && rec.ChargeStartTicks > 0 && currentPercent.Value > rec.ChargeStartPercent)
                        ? ("已从 " + rec.ChargeStartPercent + "% 充起")
                        : "当前充电中";
                }
                else
                {
                    sinceValue = "估算中";
                    sinceSub = "当前充电中";
                }
            }
            else
            {
                sinceValue = "估算中";
                sinceSub = "当前充电中";
            }
        }
        else if (rec != null && rec.LastChargeEndTicks > 0)
        {
            sinceTitle = "距上次充电";
            sinceValue = FormatDuration(TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.LastChargeEndTicks)));
            sinceSub = rec.LastChargeEndPercent > 0 ? ("上次充至 " + rec.LastChargeEndPercent + "%") : "实时监测中";
        }
        else if (rec != null && rec.FirstSeenTicks > 0)
        {
            sinceTitle = "已持续记录";
            sinceValue = FormatDuration(TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.FirstSeenTicks)));
            sinceSub = online ? "实时监测中" : "历史记录";
        }
        else
        {
            sinceTitle = "距上次充电";
            sinceValue = "--";
            sinceSub = "暂无充电记录";
        }

        string remText;
        string drainText;
        string remainingValue;
        string dailyDrainSub;
        if (online && charging)
        {
            remainingValue = "充电中";
            dailyDrainSub = "暂停估算耗电";
        }
        else if (EstimateDischargeParts(rec, currentPercent, nowTicks, out remText, out drainText))
        {
            remainingValue = remText;
            dailyDrainSub = drainText;
        }
        else
        {
            remainingValue = "估算中";
            dailyDrainSub = "样本积累中";
        }

        int count = rec != null ? rec.ChargeCount : 0;
        double curRun = (rec != null && !charging && rec.LastChargeEndTicks > 0)
            ? TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.LastChargeEndTicks)).TotalMinutes
            : 0.0;
        double bestMins = Math.Max(rec != null ? rec.LongestRunMinutes : 0.0, curRun);
        string chargeCountValue = count + " 次";
        string longestRunSub = bestMins >= 60.0
            ? ("最长续航 " + FormatDuration(TimeSpan.FromTicks((long)(bestMins * TimeSpan.TicksPerMinute))))
            : "最长续航 记录中";

        return new DeviceHistorySnapshot
        {
            Id = id,
            Name = name,
            Kind = kind,
            Online = online,
            CurrentPercent = currentPercent,
            Charging = charging,
            Asleep = asleep,
            Subtitle = subtitle,
            SinceChargeTitle = sinceTitle,
            SinceChargeValue = sinceValue,
            SinceChargeSub = sinceSub,
            RemainingValue = remainingValue,
            DailyDrainSub = dailyDrainSub,
            ChargeCountValue = chargeCountValue,
            LongestRunSub = longestRunSub,
            AllPoints = BuildAllPoints(rec, online ? currentPercent : null, charging, nowTicks)
        };
    }

    private static DeviceKind InferKind(string id)
    {
        if (String.IsNullOrEmpty(id))
            return DeviceKind.Mouse;
        string lower = id.ToLowerInvariant();
        if (lower.StartsWith("mchose_hs:") || lower.Contains("headset") || lower.Contains("headphone") ||
            lower.Contains("v9") && !lower.Contains("v98") || lower.Contains("x9"))
            return DeviceKind.Headset;
        if (lower.StartsWith("bykbd:") || lower.StartsWith("evision:") || lower.StartsWith("ff60:") ||
            lower.StartsWith("compx_kbd:") || lower.Contains("rongyuan") || lower.Contains("keyboard"))
            return DeviceKind.Keyboard;
        return DeviceKind.Mouse;
    }

    private static double EstimateChargingMinutes(DeviceRecord rec, int currentPercent, long nowTicks)
    {
        if (rec == null || currentPercent >= 100)
            return -1.0;

        double gained = 0.0;
        double elapsedMins = 0.0;
        bool found = false;

        if (rec.Points.Count > 0)
        {
            var rev = new List<HistoryPoint>();
            long maxGapTicks = TimeSpan.FromMinutes(90).Ticks;
            long prevTicks = nowTicks;
            for (int i = rec.Points.Count - 1; i >= 0; i--)
            {
                HistoryPoint pt = rec.Points[i];
                if (!pt.Charging) break;
                if (prevTicks - pt.UtcTicks > maxGapTicks) break;
                rev.Add(pt);
                prevTicks = pt.UtcTicks;
            }

            if (rev.Count > 0)
            {
                rev.Reverse();
                if (rev[rev.Count - 1].UtcTicks < nowTicks)
                {
                    rev.Add(new HistoryPoint
                    {
                        UtcTicks = nowTicks,
                        Percent = currentPercent,
                        Charging = true
                    });
                }

                // Ascending staircase: keeps the last timestamp at start% to ignore initial plug-in delay.
                var steps = new List<HistoryPoint>();
                steps.Add(rev[0]);
                for (int i = 1; i < rev.Count; i++)
                {
                    HistoryPoint pt = rev[i];
                    if (steps.Count == 1 && pt.Percent <= steps[0].Percent)
                        steps[0] = pt;
                    else if (pt.Percent > steps[steps.Count - 1].Percent)
                        steps.Add(pt);
                }

                if (steps.Count >= 2)
                {
                    long winCutoff = nowTicks - TimeSpan.FromMinutes(30).Ticks;
                    int anchorIdx = Math.Max(0, steps.Count - 5);
                    while (anchorIdx < steps.Count - 1 && steps[anchorIdx].UtcTicks < winCutoff)
                        anchorIdx++;

                    double gWin = currentPercent - steps[anchorIdx].Percent;
                    double tWin = TimeSpan.FromTicks(Math.Max(0L, nowTicks - steps[anchorIdx].UtcTicks)).TotalMinutes;
                    if (gWin >= 2.0 && tWin >= 1.0)
                    {
                        gained = gWin;
                        elapsedMins = tWin;
                        found = true;
                    }
                    else
                    {
                        double gAll = currentPercent - steps[0].Percent;
                        double tAll = TimeSpan.FromTicks(Math.Max(0L, nowTicks - steps[0].UtcTicks)).TotalMinutes;
                        if (gAll >= 2.0 && tAll >= 1.0)
                        {
                            gained = gAll;
                            elapsedMins = tAll;
                            found = true;
                        }
                    }
                }
            }
        }

        if (!found && rec.ChargeStartTicks > 0 && currentPercent > rec.ChargeStartPercent)
        {
            double gFallback = currentPercent - rec.ChargeStartPercent;
            double tFallback = TimeSpan.FromTicks(Math.Max(0L, nowTicks - rec.ChargeStartTicks)).TotalMinutes;
            if (gFallback >= 2.0 && tFallback >= 1.0)
            {
                gained = gFallback;
                elapsedMins = tFallback;
                found = true;
            }
        }

        if (!found)
            return -1.0;

        double ratePerMin = gained / elapsedMins;
        if (ratePerMin < 0.01 || ratePerMin > 20.0)
            return -1.0;

        // Lithium CC/CV taper model: slower trickle above 80%.
        double effRemaining;
        if (currentPercent < 80)
            effRemaining = (80 - currentPercent) + 1.8 * 20.0;
        else
            effRemaining = (100 - currentPercent) * 1.15;

        double remMins = effRemaining / ratePerMin;
        return Math.Max(1.0, Math.Min(600.0, remMins));
    }

    private static bool EstimateDischargeParts(DeviceRecord rec, int? currentPercent, long nowTicks, out string remText, out string drainText)
    {
        remText = null;
        drainText = null;
        if (rec == null || !currentPercent.HasValue || rec.Points.Count < 2)
            return false;

        long windowStart = new DateTime(nowTicks, DateTimeKind.Utc).AddDays(-DischargeLookbackDays).Ticks;
        var series = new List<HistoryPoint>(rec.Points.Count + 1);
        for (int i = 0; i < rec.Points.Count; i++)
        {
            HistoryPoint pt = rec.Points[i];
            if (pt.UtcTicks >= windowStart)
                series.Add(pt);
        }

        if (series.Count == 0 || series[series.Count - 1].UtcTicks < nowTicks)
        {
            series.Add(new HistoryPoint
            {
                UtcTicks = nowTicks,
                Percent = currentPercent.Value,
                Charging = false
            });
        }

        if (series.Count < 2)
            return false;

        double wDrop = 0.0;
        double wHours = 0.0;
        double totalDrop = 0.0;
        double totalHours = 0.0;

        int segStart = -1;
        for (int i = 0; i < series.Count; i++)
        {
            HistoryPoint pt = series[i];
            if (pt.Charging)
            {
                if (segStart >= 0 && i - 1 > segStart)
                    AccumulateDischargeSegment(series[segStart], series[i - 1], nowTicks, ref wDrop, ref wHours, ref totalDrop, ref totalHours);
                segStart = -1;
            }
            else if (segStart < 0)
            {
                segStart = i;
            }
            else if (pt.Percent >= series[i - 1].Percent + 5)
            {
                // Offline charge jump ends previous discharging segment and starts a fresh one.
                if (i - 1 > segStart)
                    AccumulateDischargeSegment(series[segStart], series[i - 1], nowTicks, ref wDrop, ref wHours, ref totalDrop, ref totalHours);
                segStart = i;
            }
        }
        if (segStart >= 0 && series.Count - 1 > segStart)
            AccumulateDischargeSegment(series[segStart], series[series.Count - 1], nowTicks, ref wDrop, ref wHours, ref totalDrop, ref totalHours);

        if (!((totalDrop >= 3.0 && totalHours >= 4.0) || (totalDrop >= 2.0 && totalHours >= 12.0)))
            return false;
        if (wHours <= 0.0 || wDrop <= 0.0)
            return false;

        double pctPerHour = wDrop / wHours;
        double pctPerDay = pctPerHour * 24.0;
        if (pctPerDay < 0.1 || pctPerDay > 400.0)
            return false;

        double remHours = currentPercent.Value / pctPerHour;
        remText = FormatRemaining(remHours);
        drainText = FormatDrain(pctPerDay) + (totalHours < 24.0 ? "(初估)" : "");
        return true;
    }

    private static void AccumulateDischargeSegment(
        HistoryPoint startPt,
        HistoryPoint endPt,
        long nowTicks,
        ref double wDrop,
        ref double wHours,
        ref double totalDrop,
        ref double totalHours)
    {
        double drop = startPt.Percent - endPt.Percent;
        double hours = TimeSpan.FromTicks(Math.Max(0L, endPt.UtcTicks - startPt.UtcTicks)).TotalHours;
        if (hours < 1.5 || drop < 1.0)
            return;
        if (hours < 3.0 && drop < 2.0)
            return;

        double segPerDay = (drop / hours) * 24.0;
        if (segPerDay < 0.05 || segPerDay > 400.0)
            return;

        long midTicks = startPt.UtcTicks + (endPt.UtcTicks - startPt.UtcTicks) / 2L;
        double ageDays = Math.Max(0.0, TimeSpan.FromTicks(Math.Max(0L, nowTicks - midTicks)).TotalDays);
        double decay = Math.Pow(0.5, ageDays / DischargeHalfLifeDays);
        double shortScale = Math.Min(1.0, hours / 24.0);
        double w = decay * shortScale;

        wDrop += w * drop;
        wHours += w * hours;
        totalDrop += drop;
        totalHours += hours;
    }

    private static string EstimateDischargeSegment(DeviceRecord rec, int? currentPercent, long nowTicks)
    {
        string remText;
        string drainText;
        if (!EstimateDischargeParts(rec, currentPercent, nowTicks, out remText, out drainText))
            return null;
        return remText + " · " + drainText;
    }

    private static HistoryPoint[] BuildAllPoints(DeviceRecord rec, int? currentPercent, bool charging, long nowTicks)
    {
        bool keepForever = keepForeverCache.HasValue ? keepForeverCache.Value : (keepForeverCache = LoadKeepForeverPref()).Value;
        long cutoff = keepForever ? 0L : new DateTime(nowTicks, DateTimeKind.Utc).AddDays(-RetentionDays).Ticks;
        var list = new List<HistoryPoint>();
        if (rec != null && rec.Points.Count > 0)
        {
            for (int i = 0; i < rec.Points.Count; i++)
            {
                if (keepForever || rec.Points[i].UtcTicks >= cutoff)
                    list.Add(rec.Points[i]);
            }
        }
        if (currentPercent.HasValue)
        {
            if (list.Count == 0 || list[list.Count - 1].UtcTicks < nowTicks)
            {
                list.Add(new HistoryPoint
                {
                    UtcTicks = nowTicks,
                    Percent = currentPercent.Value,
                    Charging = charging
                });
            }
        }
        return list.ToArray();
    }

    public static void OpenHistoryFolder()
    {
        try
        {
            Directory.CreateDirectory(HistoryDir);
            if (File.Exists(HistoryFile))
                Process.Start("explorer.exe", "/select,\"" + HistoryFile + "\"");
            else
                Process.Start("explorer.exe", "\"" + HistoryDir + "\"");
        }
        catch { }
    }

    public static void ClearHistory()
    {
        lock (sync)
        {
            records.Clear();
            loaded = true;
            try
            {
                if (File.Exists(HistoryFile)) File.Delete(HistoryFile);
                string tmp = HistoryFile + ".tmp";
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
        }
    }

    private static string SanitizeField(string s)
    {
        return s.Replace("|", "_").Replace("\r", "").Replace("\n", "").Trim();
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalMinutes < 1.0)
            return "不足1分钟";
        if (ts.TotalHours < 1.0)
            return (int)ts.TotalMinutes + "分钟";
        if (ts.TotalDays < 1.0)
            return ts.Hours + "时" + (ts.Minutes > 0 ? ts.Minutes + "分" : "");
        int days = (int)ts.TotalDays;
        return days + "天" + (ts.Hours > 0 ? ts.Hours + "时" : "");
    }

    private static string FormatShortMinutes(double mins)
    {
        int m = Math.Max(1, (int)Math.Round(mins));
        if (m < 60) return m + "分钟";
        int h = m / 60;
        int rem = m % 60;
        return h + "时" + (rem > 0 ? rem + "分" : "");
    }

    private static string FormatRemaining(double hours)
    {
        if (hours >= 48.0)
            return "约剩 " + (int)Math.Round(hours / 24.0) + "天";
        if (hours >= 24.0)
        {
            int d = (int)(hours / 24.0);
            int h = (int)Math.Round(hours - d * 24.0);
            return "约剩 " + d + "天" + (h > 0 ? h + "时" : "");
        }
        return "约剩 " + Math.Max(1, (int)Math.Round(hours)) + "时";
    }

    private static string FormatDrain(double pctPerDay)
    {
        if (pctPerDay >= 10.0)
            return "日均 " + Math.Round(pctPerDay) + "%";
        return "日均 " + pctPerDay.ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }
}
