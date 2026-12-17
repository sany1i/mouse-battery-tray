using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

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

internal static class BatteryHistory
{
    private const int RetentionDays = 14;
    private const int SparklineDays = 7;
    private const int MaxPointsPerDevice = 400;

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

    private static void EnsureLoaded()
    {
        if (loaded) return;
        loaded = true;
        if (!File.Exists(HistoryFile)) return;

        try
        {
            string[] lines = File.ReadAllLines(HistoryFile, Encoding.UTF8);
            long cutoff = DateTime.UtcNow.AddDays(-RetentionDays).Ticks;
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
            long cutoff = new DateTime(nowTicks, DateTimeKind.Utc).AddDays(-RetentionDays).Ticks;
            var lines = new List<string>(records.Count * 16);

            foreach (DeviceRecord rec in records.Values)
            {
                int removeCount = 0;
                while (removeCount < rec.Points.Count && rec.Points[removeCount].UtcTicks < cutoff)
                    removeCount++;
                if (removeCount > 0)
                    rec.Points.RemoveRange(0, removeCount);
                if (rec.Points.Count > MaxPointsPerDevice)
                    rec.Points.RemoveRange(0, rec.Points.Count - MaxPointsPerDevice);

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
                else if (rec != null && rec.ChargeStartTicks > 0 && currentPercent.HasValue && currentPercent.Value > rec.ChargeStartPercent)
                {
                    double gained = currentPercent.Value - rec.ChargeStartPercent;
                    double elapsedMins = TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.ChargeStartTicks)).TotalMinutes;
                    if (elapsedMins >= 1.0 && gained >= 2.0)
                    {
                        double remMins = Math.Max(1.0, Math.Min(600.0, elapsedMins * (100 - currentPercent.Value) / gained));
                        line1 = "充电中 · 约 " + FormatShortMinutes(remMins) + "充满";
                    }
                    else
                    {
                        line1 = "充电中 · 正在估算充满时间";
                    }
                }
                else
                {
                    line1 = "充电中 · 正在估算充满时间";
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

            int count = rec != null ? rec.ChargeCount : 0;
            double curRun = (rec != null && !charging && rec.LastChargeEndTicks > 0)
                ? TimeSpan.FromTicks(Math.Max(0, nowTicks - rec.LastChargeEndTicks)).TotalMinutes
                : 0.0;
            double bestMins = Math.Max(rec != null ? rec.LongestRunMinutes : 0.0, curRun);
            string line2 = bestMins >= 60.0
                ? "累计充电 " + count + "次 · 最长续航 " + FormatDuration(TimeSpan.FromTicks((long)(bestMins * TimeSpan.TicksPerMinute)))
                : "累计充电 " + count + "次 · 最长续航 记录中";

            HistoryPoint[] spark = BuildSparkline(rec, currentPercent, charging, nowTicks);
            return new HistorySummary
            {
                StatLine1 = line1,
                StatLine2 = line2,
                Sparkline = spark
            };
        }
    }

    private static string EstimateDischargeSegment(DeviceRecord rec, int? currentPercent, long nowTicks)
    {
        if (rec == null || !currentPercent.HasValue || rec.Points.Count < 2)
            return null;

        long windowStart = new DateTime(nowTicks, DateTimeKind.Utc).AddDays(-SparklineDays).Ticks;
        int anchorIdx = -1;
        int prevPct = currentPercent.Value;

        for (int i = rec.Points.Count - 1; i >= 0; i--)
        {
            HistoryPoint pt = rec.Points[i];
            if (pt.UtcTicks < windowStart) break;
            if (pt.Charging) break;
            if (pt.Percent + 5 <= prevPct) break;
            anchorIdx = i;
            prevPct = pt.Percent;
        }

        if (anchorIdx < 0)
            return null;

        HistoryPoint anchor = rec.Points[anchorIdx];
        double drop = anchor.Percent - currentPercent.Value;
        double hours = TimeSpan.FromTicks(Math.Max(0, nowTicks - anchor.UtcTicks)).TotalHours;
        if (!((drop >= 3.0 && hours >= 1.0) || (drop >= 2.0 && hours >= 2.0)))
            return null;

        double pctPerHour = drop / hours;
        double pctPerDay = pctPerHour * 24.0;
        if (pctPerDay < 0.1 || pctPerDay > 400.0)
            return null;

        double remHours = currentPercent.Value / pctPerHour;
        return FormatRemaining(remHours) + " · " + FormatDrain(pctPerDay);
    }

    private static HistoryPoint[] BuildSparkline(DeviceRecord rec, int? currentPercent, bool charging, long nowTicks)
    {
        long startTicks = new DateTime(nowTicks, DateTimeKind.Utc).AddDays(-SparklineDays).Ticks;
        var list = new List<HistoryPoint>();

        if (rec != null && rec.Points.Count > 0)
        {
            int firstInside = -1;
            for (int i = 0; i < rec.Points.Count; i++)
            {
                if (rec.Points[i].UtcTicks >= startTicks)
                {
                    firstInside = i;
                    break;
                }
            }
            if (firstInside > 0)
            {
                HistoryPoint before = rec.Points[firstInside - 1];
                list.Add(new HistoryPoint { UtcTicks = startTicks, Percent = before.Percent, Charging = before.Charging });
            }
            else if (firstInside < 0)
            {
                HistoryPoint last = rec.Points[rec.Points.Count - 1];
                list.Add(new HistoryPoint { UtcTicks = startTicks, Percent = last.Percent, Charging = last.Charging });
            }

            if (firstInside >= 0)
            {
                for (int i = firstInside; i < rec.Points.Count; i++)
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
