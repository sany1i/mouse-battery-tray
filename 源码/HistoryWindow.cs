using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class HistoryWindow : Form
{
    private const float BaseWidth = 680f;
    private const float BaseHeight = 456f;
    private static readonly int[] RangeDays14 = new int[] { 1, 3, 7, 14 };
    private static readonly string[] RangeLabels14 = new string[] { "24时", "3天", "7天", "14天" };
    private static readonly int[] RangeDaysAll = new int[] { 1, 3, 7, 0 };
    private static readonly string[] RangeLabelsAll = new string[] { "24时", "3天", "7天", "全部" };

    private sealed class HitRegion
    {
        public RectangleF Rect;
        public string Kind;
        public int Index;
    }

    private struct PlotSample
    {
        public long UtcTicks;
        public int Percent;
        public bool Charging;
        public float X;
        public float Y;
    }

    private DeviceHistorySnapshot[] snapshots = new DeviceHistorySnapshot[0];
    private string selectedDeviceId = "";
    private int selectedRangeDays = 7;
    private bool userPickedRange;
    private bool dark = true;
    private float scale = 1f;

    private readonly List<HitRegion> hitRegions = new List<HitRegion>();
    private readonly List<PlotSample> plottedSamples = new List<PlotSample>();
    private RectangleF chartPlotRect = RectangleF.Empty;
    private int hoverSampleIdx = -1;
    private string hoverKey = "";

    public event EventHandler RefreshRequested;
    public event EventHandler ClearHistoryRequested;

    public HistoryWindow()
    {
        Text = "外设电量统计";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = true;

        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);

        try
        {
            Icon appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (appIcon != null)
                Icon = appIcon;
        }
        catch { }

        ApplyTheme();
    }

    public void UpdateData(DeviceHistorySnapshot[] next)
    {
        snapshots = next ?? new DeviceHistorySnapshot[0];
        bool found = false;
        if (!String.IsNullOrEmpty(selectedDeviceId))
        {
            for (int i = 0; i < snapshots.Length; i++)
            {
                if (String.Equals(snapshots[i].Id, selectedDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
        }
        if (!found && snapshots.Length > 0)
        {
            selectedDeviceId = snapshots[0].Id;
            if (!userPickedRange)
                AutoSelectRange(snapshots[0]);
        }
        else if (!userPickedRange && snapshots.Length > 0)
        {
            DeviceHistorySnapshot cur = GetSelectedSnapshot();
            if (cur != null)
                AutoSelectRange(cur);
        }

        hoverSampleIdx = -1;
        Invalidate();
    }

    public void ApplyTheme()
    {
        ThemeState.Refresh();
        dark = ThemeState.DarkApps;
        scale = ComputeScale();
        BackColor = dark ? Color.FromArgb(28, 29, 32) : Color.FromArgb(245, 246, 249);
        ForeColor = dark ? Color.FromArgb(242, 242, 245) : Color.FromArgb(22, 24, 28);

        int targetW = (int)Math.Round(BaseWidth * scale);
        int targetH = (int)Math.Round(BaseHeight * scale);
        if (ClientSize.Width != targetW || ClientSize.Height != targetH)
            ClientSize = new Size(targetW, targetH);

        if (IsHandleCreated)
            ApplyDwmStyle();
        Invalidate();
    }

    private void AutoSelectRange(DeviceHistorySnapshot snap)
    {
        if (snap == null || snap.AllPoints == null || snap.AllPoints.Length < 2)
        {
            selectedRangeDays = 1;
            return;
        }
        long endTicks = DateTime.UtcNow.Ticks;
        if (snap.AllPoints[snap.AllPoints.Length - 1].UtcTicks > endTicks)
            endTicks = snap.AllPoints[snap.AllPoints.Length - 1].UtcTicks;
        double spanDays = TimeSpan.FromTicks(Math.Max(0L, endTicks - snap.AllPoints[0].UtcTicks)).TotalDays;
        if (spanDays < 1.2)
            selectedRangeDays = 1;
        else if (spanDays < 3.5)
            selectedRangeDays = 3;
        else if (spanDays < 8.5)
            selectedRangeDays = 7;
        else
            selectedRangeDays = BatteryHistory.KeepForever ? 0 : 14;
    }

    private DeviceHistorySnapshot GetSelectedSnapshot()
    {
        if (snapshots.Length == 0) return null;
        for (int i = 0; i < snapshots.Length; i++)
        {
            if (String.Equals(snapshots[i].Id, selectedDeviceId, StringComparison.OrdinalIgnoreCase))
                return snapshots[i];
        }
        return snapshots[0];
    }

    private float ComputeScale()
    {
        uint dpi = IsHandleCreated ? GetDpiForWindow(Handle) : 0;
        if (dpi < 96)
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero))
                dpi = (uint)Math.Round(g.DpiX);
        }
        return Math.Max(1f, dpi / 96f);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
    }

    private void ApplyDwmStyle()
    {
        try
        {
            int darkAttr = dark ? 1 : 0;
            DwmSetWindowAttribute(Handle, 20, ref darkAttr, sizeof(int));
            int corner = 2;
            DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int));
        }
        catch { }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            Close();
            return;
        }
        if (e.KeyCode == Keys.F5)
        {
            if (RefreshRequested != null)
                RefreshRequested(this, EventArgs.Empty);
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        string nextHoverKey = "";
        bool overClickable = false;

        for (int i = 0; i < hitRegions.Count; i++)
        {
            if (hitRegions[i].Rect.Contains(e.X, e.Y))
            {
                nextHoverKey = hitRegions[i].Kind + ":" + hitRegions[i].Index;
                overClickable = true;
                break;
            }
        }
        Cursor = overClickable ? Cursors.Hand : Cursors.Default;

        int nextSample = -1;
        if (plottedSamples.Count > 0 && chartPlotRect.Contains(e.X, e.Y))
        {
            float bestDist = float.MaxValue;
            for (int i = 0; i < plottedSamples.Count; i++)
            {
                float d = Math.Abs(plottedSamples[i].X - e.X);
                if (d < bestDist)
                {
                    bestDist = d;
                    nextSample = i;
                }
            }
        }

        if (nextHoverKey != hoverKey || nextSample != hoverSampleIdx)
        {
            hoverKey = nextHoverKey;
            hoverSampleIdx = nextSample;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverKey != "" || hoverSampleIdx != -1)
        {
            hoverKey = "";
            hoverSampleIdx = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;

        for (int i = 0; i < hitRegions.Count; i++)
        {
            HitRegion hr = hitRegions[i];
            if (!hr.Rect.Contains(e.X, e.Y)) continue;

            if (hr.Kind == "dev" && hr.Index >= 0 && hr.Index < snapshots.Length)
            {
                selectedDeviceId = snapshots[hr.Index].Id;
                hoverSampleIdx = -1;
                if (!userPickedRange)
                    AutoSelectRange(snapshots[hr.Index]);
                Invalidate();
            }
            else if (hr.Kind == "range")
            {
                int[] opts = BatteryHistory.KeepForever ? RangeDaysAll : RangeDays14;
                if (hr.Index >= 0 && hr.Index < opts.Length)
                {
                    selectedRangeDays = opts[hr.Index];
                    userPickedRange = true;
                    hoverSampleIdx = -1;
                    Invalidate();
                }
            }
            else if (hr.Kind == "toggle_forever")
            {
                bool nextForever = !BatteryHistory.KeepForever;
                BatteryHistory.KeepForever = nextForever;
                if (!nextForever && selectedRangeDays == 0)
                    selectedRangeDays = 14;
                Invalidate();
            }
            else if (hr.Kind == "btn_refresh")
            {
                if (RefreshRequested != null)
                    RefreshRequested(this, EventArgs.Empty);
            }
            else if (hr.Kind == "btn_open")
            {
                BatteryHistory.OpenHistoryFolder();
            }
            else if (hr.Kind == "btn_clear")
            {
                if (ClearHistoryRequested != null)
                    ClearHistoryRequested(this, EventArgs.Empty);
            }
            return;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        PaintSurface(e.Graphics, ClientSize, dark, scale);
    }

    internal void PaintSurface(Graphics g, Size size, bool isDark, float s)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        hitRegions.Clear();
        plottedSamples.Clear();
        chartPlotRect = RectangleF.Empty;

        Color bg = isDark ? Color.FromArgb(28, 29, 32) : Color.FromArgb(245, 246, 249);
        Color cardBg = isDark ? Color.FromArgb(39, 41, 46) : Color.FromArgb(255, 255, 255);
        Color cardBorder = isDark ? Color.FromArgb(56, 59, 66) : Color.FromArgb(224, 228, 235);
        Color primaryText = isDark ? Color.FromArgb(244, 246, 249) : Color.FromArgb(20, 22, 26);
        Color mutedText = isDark ? Color.FromArgb(148, 154, 165) : Color.FromArgb(100, 108, 120);
        Color subtleText = isDark ? Color.FromArgb(118, 124, 136) : Color.FromArgb(128, 136, 148);

        using (var bgBrush = new SolidBrush(bg))
            g.FillRectangle(bgBrush, 0, 0, size.Width, size.Height);

        float pad = 16f * s;
        float contentW = size.Width - pad * 2f;

        DeviceHistorySnapshot active = GetSelectedSnapshot();
        Color accent = ResolveAccent(active, isDark, mutedText);

        // 1. Top bar: device pills (left) + time range switcher (right)
        DrawTopBar(g, pad, 14f * s, contentW, isDark, s, cardBg, cardBorder, primaryText, mutedText, accent);

        if (active == null)
        {
            var emptyRect = new RectangleF(pad, 58f * s, contentW, 336f * s);
            DrawCardShell(g, emptyRect, 10f * s, cardBg, cardBorder);
            using (var font = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(mutedText))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString("暂无外设电量历史记录\n连接支持的无线键鼠后将自动开始记录", font, brush, emptyRect, fmt);
            }
            DrawBottomBar(g, pad, 406f * s, contentW, isDark, s, cardBg, cardBorder, primaryText, mutedText);
            return;
        }

        // 2. Four KPI cards
        float kpiY = 56f * s;
        float kpiH = 70f * s;
        float kpiGap = 8f * s;
        float kpiW = (contentW - kpiGap * 3f) / 4f;

        DrawPercentKpiCard(g, new RectangleF(pad, kpiY, kpiW, kpiH), active, accent, isDark, s, cardBg, cardBorder, primaryText, mutedText);
        DrawTextKpiCard(g, new RectangleF(pad + (kpiW + kpiGap), kpiY, kpiW, kpiH),
            active.SinceChargeTitle, active.SinceChargeValue, active.SinceChargeSub,
            active.Charging && active.Online ? accent : primaryText,
            s, cardBg, cardBorder, mutedText);
        DrawTextKpiCard(g, new RectangleF(pad + (kpiW + kpiGap) * 2f, kpiY, kpiW, kpiH),
            "预计剩余续航", active.RemainingValue, active.DailyDrainSub,
            primaryText, s, cardBg, cardBorder, mutedText);
        DrawTextKpiCard(g, new RectangleF(pad + (kpiW + kpiGap) * 3f, kpiY, kpiW, kpiH),
            "充电统计", active.ChargeCountValue, active.LongestRunSub,
            primaryText, s, cardBg, cardBorder, mutedText);

        // 3. Large interactive trend chart card
        var chartCard = new RectangleF(pad, 138f * s, contentW, 256f * s);
        DrawChartCard(g, chartCard, active, accent, isDark, s, cardBg, cardBorder, primaryText, mutedText, subtleText);

        // 4. Bottom toolbar
        DrawBottomBar(g, pad, 406f * s, contentW, isDark, s, cardBg, cardBorder, primaryText, mutedText);
    }

    private void DrawTopBar(Graphics g, float x, float y, float totalW, bool isDark, float s, Color cardBg, Color cardBorder, Color primaryText, Color mutedText, Color accent)
    {
        float barH = 30f * s;
        float segW = 176f * s;
        float segH = 28f * s;
        float segX = x + totalW - segW;
        float segY = y + (barH - segH) * 0.5f;

        // Device pills on the left
        float pillMaxRight = segX - 10f * s;
        float px = x;
        int pillCount = Math.Max(1, snapshots.Length);
        float maxPillW = Math.Min(190f * s, Math.Max(78f * s, (pillMaxRight - x - 6f * s * (pillCount - 1)) / pillCount));
        using (var pillFont = new Font("Segoe UI", 10.0f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var pctFont = new Font("Segoe UI", 9.6f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            for (int i = 0; i < snapshots.Length; i++)
            {
                DeviceHistorySnapshot snap = snapshots[i];
                bool isSel = String.Equals(snap.Id, selectedDeviceId, StringComparison.OrdinalIgnoreCase);
                bool isHover = hoverKey == ("dev:" + i);
                string shortPct = snap.CurrentPercent.HasValue ? (" " + snap.CurrentPercent.Value + "%") : "";
                float nameW = g.MeasureString(snap.Name ?? "", pillFont, 200, fmt).Width;
                float pctW = shortPct.Length > 0 ? g.MeasureString(shortPct, pctFont, 60, fmt).Width : 0f;
                float pillW = Math.Min(maxPillW, 27f * s + nameW + pctW + 14f * s);
                if (px + pillW > pillMaxRight && i > 0)
                    break;
                if (px + pillW > pillMaxRight)
                    pillW = Math.Max(60f * s, pillMaxRight - px);

                var pillRect = new RectangleF(px, y, pillW, barH);
                Color pillFill = isSel
                    ? cardBg
                    : isHover
                        ? (isDark ? Color.FromArgb(46, 48, 54) : Color.FromArgb(234, 237, 243))
                        : Color.Transparent;
                Color pillBorder = isSel
                    ? (isDark ? Color.FromArgb(88, 255, 255, 255) : Color.FromArgb(196, 202, 212))
                    : (isDark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0));

                using (var path = BatteryRenderer.RoundedRect(pillRect, 7f * s))
                {
                    if (pillFill != Color.Transparent)
                    {
                        using (var fb = new SolidBrush(pillFill))
                            g.FillPath(fb, path);
                    }
                    using (var bp = new Pen(isSel ? Color.FromArgb(isDark ? 120 : 140, accent) : pillBorder, 1f))
                        g.DrawPath(bp, path);
                }

                Color glyphCol = isSel ? (snap.Online ? accent : primaryText) : mutedText;
                float gw = snap.Kind == DeviceKind.Keyboard ? 13.5f * s : snap.Kind == DeviceKind.Headset ? 12.2f * s : 9.2f * s;
                float gh = snap.Kind == DeviceKind.Keyboard ? 9.4f * s : snap.Kind == DeviceKind.Headset ? 11.8f * s : 13.2f * s;
                var glyphRect = new RectangleF(pillRect.X + 8.5f * s, pillRect.Y + (barH - gh) * 0.5f, gw, gh);
                BatteryRenderer.DrawDeviceGlyph(g, snap.Kind, glyphRect, glyphCol, snap.Charging && snap.Online, s * 0.78f);

                float tx = glyphRect.Right + 5.5f * s;
                float availW = Math.Max(16f * s, pillRect.Right - 8f * s - tx - pctW);
                using (var tb = new SolidBrush(isSel ? primaryText : mutedText))
                    g.DrawString(snap.Name ?? "", pillFont, tb, new RectangleF(tx, pillRect.Y, availW, barH), fmt);

                if (pctW > 0f)
                {
                    using (var pb = new SolidBrush(isSel ? (snap.Online ? accent : mutedText) : Color.FromArgb(170, mutedText)))
                        g.DrawString(shortPct, pctFont, pb, new RectangleF(pillRect.Right - 8f * s - pctW, pillRect.Y, pctW + 2f * s, barH), fmt);
                }

                hitRegions.Add(new HitRegion { Rect = pillRect, Kind = "dev", Index = i });
                px += pillW + 6f * s;
            }
        }

        // Right segmented range switcher
        int[] rangeOpts = BatteryHistory.KeepForever ? RangeDaysAll : RangeDays14;
        string[] rangeLbls = BatteryHistory.KeepForever ? RangeLabelsAll : RangeLabels14;
        var trackRect = new RectangleF(segX, segY, segW, segH);
        using (var tp = BatteryRenderer.RoundedRect(trackRect, 7f * s))
        using (var tb = new SolidBrush(isDark ? Color.FromArgb(39, 41, 46) : Color.FromArgb(232, 235, 241)))
        using (var border = new Pen(isDark ? Color.FromArgb(56, 59, 66) : Color.FromArgb(216, 221, 230), 1f))
        {
            g.FillPath(tb, tp);
            g.DrawPath(border, tp);
        }

        float cellW = (segW - 4f * s) / rangeOpts.Length;
        using (var font = new Font("Microsoft YaHei UI", 9.6f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fontBold = new Font("Microsoft YaHei UI", 9.6f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            for (int i = 0; i < rangeOpts.Length; i++)
            {
                bool active = rangeOpts[i] == selectedRangeDays;
                bool hovered = hoverKey == ("range:" + i);
                var r = new RectangleF(segX + 2f * s + i * cellW, segY + 2f * s, cellW, segH - 4f * s);

                if (active || hovered)
                {
                    Color fill = active
                        ? (isDark ? Color.FromArgb(62, 66, 74) : Color.White)
                        : (isDark ? Color.FromArgb(50, 53, 60) : Color.FromArgb(242, 244, 248));
                    using (var cp = BatteryRenderer.RoundedRect(r, 5f * s))
                    using (var cb = new SolidBrush(fill))
                        g.FillPath(cb, cp);
                }

                using (var fb = new SolidBrush(active ? primaryText : mutedText))
                    g.DrawString(rangeLbls[i], active ? fontBold : font, fb, r, fmt);

                hitRegions.Add(new HitRegion { Rect = r, Kind = "range", Index = i });
            }
        }
    }

    private static void DrawCardShell(Graphics g, RectangleF rect, float radius, Color bg, Color border)
    {
        using (var path = BatteryRenderer.RoundedRect(rect, radius))
        using (var fb = new SolidBrush(bg))
        using (var bp = new Pen(border, 1f))
        {
            g.FillPath(fb, path);
            g.DrawPath(bp, path);
        }
    }

    private static void DrawPercentKpiCard(Graphics g, RectangleF rect, DeviceHistorySnapshot snap, Color accent, bool isDark, float s, Color cardBg, Color cardBorder, Color primaryText, Color mutedText)
    {
        DrawCardShell(g, rect, 9f * s, cardBg, cardBorder);
        float ix = rect.X + 12f * s;
        float iw = rect.Width - 24f * s;

        using (var lblFont = new Font("Microsoft YaHei UI", 9.4f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var valFont = new Font("Segoe UI", 18.5f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var subFont = new Font("Microsoft YaHei UI", 8.8f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var lb = new SolidBrush(mutedText))
        using (var vb = new SolidBrush((snap.Charging || (snap.CurrentPercent.HasValue && snap.CurrentPercent.Value <= 20)) ? accent : primaryText))
        using (var sb = new SolidBrush(snap.Charging && snap.Online ? accent : mutedText))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString("当前电量", lblFont, lb, new RectangleF(ix, rect.Y + 9f * s, iw, 13f * s), fmt);
            string pctText = snap.CurrentPercent.HasValue ? (snap.CurrentPercent.Value + "%") : "--";
            g.DrawString(pctText, valFont, vb, new RectangleF(ix, rect.Y + 21f * s, iw, 24f * s), fmt);

            float barY = rect.Y + 46f * s;
            float barH = Math.Max(3.5f, 3.8f * s);
            using (var tp = BatteryRenderer.RoundedRect(new RectangleF(ix, barY, iw, barH), barH * 0.5f))
            using (var tb = new SolidBrush(isDark ? Color.FromArgb(62, 65, 72) : Color.FromArgb(222, 226, 234)))
                g.FillPath(tb, tp);
            if (snap.CurrentPercent.HasValue && snap.CurrentPercent.Value > 0)
            {
                float fw = Math.Max(barH, Math.Min(iw, iw * (snap.CurrentPercent.Value / 100f)));
                using (var fp = BatteryRenderer.RoundedRect(new RectangleF(ix, barY, fw, barH), barH * 0.5f))
                using (var fb = new SolidBrush(accent))
                    g.FillPath(fb, fp);
            }

            g.DrawString(snap.Subtitle ?? "", subFont, sb, new RectangleF(ix, rect.Y + 53.5f * s, iw, 13f * s), fmt);
        }
    }

    private static void DrawTextKpiCard(Graphics g, RectangleF rect, string title, string value, string sub, Color valueColor, float s, Color cardBg, Color cardBorder, Color mutedText)
    {
        DrawCardShell(g, rect, 9f * s, cardBg, cardBorder);
        float ix = rect.X + 12f * s;
        float iw = rect.Width - 24f * s;

        using (var lblFont = new Font("Microsoft YaHei UI", 9.4f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var valFont = new Font("Microsoft YaHei UI", 15f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var subFont = new Font("Microsoft YaHei UI", 9f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var lb = new SolidBrush(mutedText))
        using (var vb = new SolidBrush(valueColor))
        using (var sb = new SolidBrush(mutedText))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString(title ?? "", lblFont, lb, new RectangleF(ix, rect.Y + 9f * s, iw, 13f * s), fmt);
            g.DrawString(value ?? "--", valFont, vb, new RectangleF(ix, rect.Y + 26f * s, iw, 22f * s), fmt);
            g.DrawString(sub ?? "", subFont, sb, new RectangleF(ix, rect.Y + 51f * s, iw, 13f * s), fmt);
        }
    }

    private void DrawChartCard(Graphics g, RectangleF cardRect, DeviceHistorySnapshot snap, Color accent, bool isDark, float s, Color cardBg, Color cardBorder, Color primaryText, Color mutedText, Color subtleText)
    {
        DrawCardShell(g, cardRect, 10f * s, cardBg, cardBorder);

        long endTicks = DateTime.UtcNow.Ticks;
        if (snap.AllPoints != null && snap.AllPoints.Length > 0 && snap.AllPoints[snap.AllPoints.Length - 1].UtcTicks > endTicks)
            endTicks = snap.AllPoints[snap.AllPoints.Length - 1].UtcTicks;
        long startTicks;
        if (selectedRangeDays == 0)
        {
            if (snap.AllPoints != null && snap.AllPoints.Length > 0)
                startTicks = snap.AllPoints[0].UtcTicks;
            else
                startTicks = new DateTime(endTicks, DateTimeKind.Utc).AddDays(-1).Ticks;
            if (endTicks - startTicks < TimeSpan.TicksPerHour)
                startTicks = endTicks - TimeSpan.TicksPerHour;
        }
        else
        {
            startTicks = new DateTime(endTicks, DateTimeKind.Utc).AddDays(-selectedRangeDays).Ticks;
        }
        long spanTicks = Math.Max(1L, endTicks - startTicks);

        // Filter points inside selected window + carry left boundary anchor if earlier point exists
        var windowPoints = new List<HistoryPoint>();
        if (snap.AllPoints != null && snap.AllPoints.Length > 0)
        {
            int firstInside = -1;
            for (int i = 0; i < snap.AllPoints.Length; i++)
            {
                if (snap.AllPoints[i].UtcTicks >= startTicks)
                {
                    firstInside = i;
                    break;
                }
            }
            if (firstInside > 0)
            {
                HistoryPoint before = snap.AllPoints[firstInside - 1];
                windowPoints.Add(new HistoryPoint { UtcTicks = startTicks, Percent = before.Percent, Charging = before.Charging });
            }
            else if (firstInside < 0)
            {
                HistoryPoint last = snap.AllPoints[snap.AllPoints.Length - 1];
                windowPoints.Add(new HistoryPoint { UtcTicks = startTicks, Percent = last.Percent, Charging = last.Charging });
            }

            if (firstInside >= 0)
            {
                for (int i = firstInside; i < snap.AllPoints.Length; i++)
                    windowPoints.Add(snap.AllPoints[i]);
            }
        }

        // Card header
        string rightMeta;
        if (windowPoints.Count >= 2)
        {
            int minP = 100;
            int maxP = 0;
            for (int i = 0; i < windowPoints.Count; i++)
            {
                int p = Math.Max(0, Math.Min(100, windowPoints[i].Percent));
                if (p < minP) minP = p;
                if (p > maxP) maxP = p;
            }
            rightMeta = "区间 " + windowPoints[0].Percent + "% → " + windowPoints[windowPoints.Count - 1].Percent + "%  ·  最低 " + minP + "%  ·  最高 " + maxP + "%";
        }
        else
        {
            rightMeta = "持续记录中";
        }

        using (var titleFont = new Font("Microsoft YaHei UI", 11f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var metaFont = new Font("Microsoft YaHei UI", 9.4f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var tb = new SolidBrush(primaryText))
        using (var mb = new SolidBrush(mutedText))
        using (var fmtRight = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString("电量变化趋势", titleFont, tb, cardRect.X + 14f * s, cardRect.Y + 11f * s);
            g.DrawString(rightMeta, metaFont, mb, new RectangleF(cardRect.X + 110f * s, cardRect.Y + 12f * s, cardRect.Width - 124f * s, 16f * s), fmtRight);
        }

        // Plot coordinate bounds
        float left = cardRect.X + 44f * s;
        float right = cardRect.Right - 18f * s;
        float top = cardRect.Y + 40f * s;
        float bottom = cardRect.Bottom - 28f * s;
        float pw = Math.Max(20f, right - left);
        float ph = Math.Max(20f, bottom - top);
        chartPlotRect = new RectangleF(left - 4f * s, top - 6f * s, pw + 10f * s, ph + 12f * s);

        // Y-axis ticks & gridlines (100% / 75% / 50% / 25% / 0%)
        using (var axisFont = new Font("Segoe UI", 8.8f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var axisBrush = new SolidBrush(subtleText))
        using (var gridPen = new Pen(isDark ? Color.FromArgb(20, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0), 1f))
        using (var fmtR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        {
            int[] yTicks = new int[] { 100, 75, 50, 25, 0 };
            for (int i = 0; i < yTicks.Length; i++)
            {
                float y = bottom - (yTicks[i] / 100f) * ph;
                g.DrawLine(gridPen, left, y, right, y);
                g.DrawString(yTicks[i] + "%", axisFont, axisBrush, new RectangleF(cardRect.X + 4f * s, y - 7f * s, 34f * s, 14f * s), fmtR);
            }

            // X-axis 5 ticks
            using (var fmtC = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center })
            {
                for (int i = 0; i <= 4; i++)
                {
                    double frac = i / 4.0;
                    float tx = (float)(left + frac * pw);
                    string label;
                    if (i == 4)
                    {
                        label = "现在";
                    }
                    else
                    {
                        DateTime dt = new DateTime(startTicks + (long)(spanTicks * frac), DateTimeKind.Utc).ToLocalTime();
                        double spanDays = TimeSpan.FromTicks(spanTicks).TotalDays;
                        label = spanDays <= 1.5 ? dt.ToString("HH:mm") : spanDays <= 90.0 ? dt.ToString("M/d") : dt.ToString("yy/M/d");
                    }
                    g.DrawString(label, axisFont, axisBrush, new RectangleF(tx - 24f * s, bottom + 7f * s, 48f * s, 14f * s), fmtC);
                }
            }
        }

        if (windowPoints.Count == 0)
            return;

        // Charging background bands
        using (var chargeBand = new SolidBrush(isDark ? Color.FromArgb(26, 52, 211, 153) : Color.FromArgb(22, 22, 163, 74)))
        {
            int bandStart = -1;
            for (int i = 0; i < windowPoints.Count; i++)
            {
                if (windowPoints[i].Charging && bandStart < 0)
                {
                    bandStart = i;
                }
                else if (!windowPoints[i].Charging && bandStart >= 0)
                {
                    float x0 = TimeToX(windowPoints[bandStart].UtcTicks, startTicks, spanTicks, left, pw);
                    float x1 = TimeToX(windowPoints[i].UtcTicks, startTicks, spanTicks, left, pw);
                    if (x1 - x0 >= 1f)
                        g.FillRectangle(chargeBand, x0, top, x1 - x0, ph);
                    bandStart = -1;
                }
            }
            if (bandStart >= 0)
            {
                float x0 = TimeToX(windowPoints[bandStart].UtcTicks, startTicks, spanTicks, left, pw);
                float x1 = TimeToX(windowPoints[windowPoints.Count - 1].UtcTicks, startTicks, spanTicks, left, pw);
                if (x1 - x0 < 3f * s)
                    x0 = Math.Max(left, x1 - 3f * s);
                g.FillRectangle(chargeBand, x0, top, Math.Max(2f, x1 - x0), ph);
            }
        }

        // Convert to plot samples for hover hit-testing + decimation for curve drawing
        var rawPts = new PointF[windowPoints.Count];
        var keepFlag = new bool[windowPoints.Count];
        for (int i = 0; i < windowPoints.Count; i++)
        {
            HistoryPoint hp = windowPoints[i];
            float sx = TimeToX(hp.UtcTicks, startTicks, spanTicks, left, pw);
            float pct = Math.Max(0f, Math.Min(100f, hp.Percent));
            float sy = bottom - (pct / 100f) * ph;
            rawPts[i] = new PointF(sx, sy);
            plottedSamples.Add(new PlotSample
            {
                UtcTicks = hp.UtcTicks,
                Percent = hp.Percent,
                Charging = hp.Charging,
                X = sx,
                Y = sy
            });

            if (i == 0 || i == windowPoints.Count - 1)
            {
                keepFlag[i] = true;
            }
            else
            {
                bool chargeToggle = hp.Charging != windowPoints[i - 1].Charging;
                int dPrev = hp.Percent - windowPoints[i - 1].Percent;
                int dNext = windowPoints[i + 1].Percent - hp.Percent;
                bool isExtremum = (dPrev > 0 && dNext < 0) || (dPrev < 0 && dNext > 0);
                keepFlag[i] = chargeToggle || isExtremum;
            }
        }

        // Decimate dense points so monotone cubic Bezier stays crisp
        float minGap = 2.5f * s;
        var filtered = new List<PointF>(rawPts.Length);
        for (int i = 0; i < rawPts.Length; i++)
        {
            if (i == 0)
            {
                filtered.Add(rawPts[i]);
                continue;
            }
            PointF prev = filtered[filtered.Count - 1];
            PointF curr = rawPts[i];
            bool isLast = (i == rawPts.Length - 1);
            if (isLast)
            {
                if (filtered.Count > 1 && curr.X - prev.X < 1.2f * s)
                    filtered[filtered.Count - 1] = curr;
                else if (curr.X > prev.X + 0.01f)
                    filtered.Add(curr);
                else
                    filtered[filtered.Count - 1] = curr;
                continue;
            }
            if (curr.X - prev.X >= minGap)
            {
                filtered.Add(curr);
            }
            else if (keepFlag[i] && curr.X > prev.X + 0.4f)
            {
                if (filtered.Count > 1 && curr.X - filtered[filtered.Count - 2].X >= minGap * 0.6f)
                    filtered[filtered.Count - 1] = curr;
                else
                    filtered.Add(curr);
            }
        }

        PointF[] curvePts = filtered.ToArray();
        if (curvePts.Length >= 2)
        {
            using (GraphicsPath linePath = BuildMonotoneCurvePath(curvePts, top, bottom))
            using (GraphicsPath areaPath = (GraphicsPath)linePath.Clone())
            {
                PointF firstPt = curvePts[0];
                PointF lastPt = curvePts[curvePts.Length - 1];
                areaPath.AddLine(lastPt.X, lastPt.Y, lastPt.X, bottom);
                areaPath.AddLine(lastPt.X, bottom, firstPt.X, bottom);
                areaPath.CloseFigure();

                int topAlpha = isDark ? 68 : 48;
                using (var areaBrush = new LinearGradientBrush(
                    new PointF(left, top),
                    new PointF(left, bottom + 1f),
                    Color.FromArgb(topAlpha, accent),
                    Color.FromArgb(0, accent)))
                    g.FillPath(areaBrush, areaPath);

                using (var linePen = new Pen(accent, Math.Max(1.8f, 2.1f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawPath(linePen, linePath);

                // Endpoint marker
                float haloR = 5.2f * s;
                float dotR = 2.8f * s;
                float coreR = 1.2f * s;
                using (var hb = new SolidBrush(Color.FromArgb(56, accent)))
                    g.FillEllipse(hb, lastPt.X - haloR, lastPt.Y - haloR, haloR * 2f, haloR * 2f);
                using (var db = new SolidBrush(accent))
                    g.FillEllipse(db, lastPt.X - dotR, lastPt.Y - dotR, dotR * 2f, dotR * 2f);
                using (var cb = new SolidBrush(Color.White))
                    g.FillEllipse(cb, lastPt.X - coreR, lastPt.Y - coreR, coreR * 2f, coreR * 2f);
            }
        }
        else
        {
            PointF only = rawPts[0];
            using (var hb = new SolidBrush(Color.FromArgb(56, accent)))
                g.FillEllipse(hb, only.X - 6f * s, only.Y - 6f * s, 12f * s, 12f * s);
            using (var db = new SolidBrush(accent))
                g.FillEllipse(db, only.X - 3f * s, only.Y - 3f * s, 6f * s, 6f * s);
        }

        // Hover crosshair & tooltip
        if (hoverSampleIdx >= 0 && hoverSampleIdx < plottedSamples.Count)
        {
            PlotSample hs = plottedSamples[hoverSampleIdx];
            using (var crossPen = new Pen(isDark ? Color.FromArgb(88, 255, 255, 255) : Color.FromArgb(88, 0, 0, 0), 1f))
            {
                crossPen.DashStyle = DashStyle.Dash;
                g.DrawLine(crossPen, hs.X, top, hs.X, bottom);
            }

            using (var ringBg = new SolidBrush(cardBg))
            using (var ringPen = new Pen(accent, Math.Max(1.8f, 2f * s)))
            {
                float r = 4.2f * s;
                g.FillEllipse(ringBg, hs.X - r, hs.Y - r, r * 2f, r * 2f);
                g.DrawEllipse(ringPen, hs.X - r, hs.Y - r, r * 2f, r * 2f);
            }

            DateTime localDt = new DateTime(hs.UtcTicks, DateTimeKind.Utc).ToLocalTime();
            string tipText = localDt.ToString("M/d HH:mm") + "  " + hs.Percent + "%" + (hs.Charging ? " · 充电中" : "");
            using (var tipFont = new Font("Microsoft YaHei UI", 9.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                SizeF sz = g.MeasureString(tipText, tipFont);
                float tw = sz.Width + 16f * s;
                float th = 22f * s;
                float tx = hs.X + 10f * s;
                if (tx + tw > right)
                    tx = hs.X - tw - 10f * s;
                if (tx < left)
                    tx = left;
                float ty = hs.Y - th - 8f * s;
                if (ty < top)
                    ty = hs.Y + 10f * s;

                var tipRect = new RectangleF(tx, ty, tw, th);
                using (var tp = BatteryRenderer.RoundedRect(tipRect, 6f * s))
                using (var tb = new SolidBrush(isDark ? Color.FromArgb(242, 24, 25, 29) : Color.FromArgb(246, 255, 255, 255)))
                using (var border = new Pen(isDark ? Color.FromArgb(88, 92, 102) : Color.FromArgb(204, 210, 220), 1f))
                using (var textBrush = new SolidBrush(primaryText))
                using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillPath(tb, tp);
                    g.DrawPath(border, tp);
                    g.DrawString(tipText, tipFont, textBrush, tipRect, fmt);
                }
            }
        }
    }

    private void DrawBottomBar(Graphics g, float x, float y, float totalW, bool isDark, float s, Color cardBg, Color cardBorder, Color primaryText, Color mutedText)
    {
        float h = 32f * s;
        bool forever = BatteryHistory.KeepForever;
        bool toggleHover = hoverKey == "toggle_forever:0";

        float swW = 30f * s;
        float swH = 16f * s;
        float swY = y + (h - swH) * 0.5f;
        var hitToggle = new RectangleF(x, y + 2f * s, 168f * s, h - 4f * s);
        if (toggleHover)
        {
            using (var hp = BatteryRenderer.RoundedRect(new RectangleF(x - 4f * s, y + 2f * s, 174f * s, h - 4f * s), 6f * s))
            using (var hb = new SolidBrush(isDark ? Color.FromArgb(46, 48, 54) : Color.FromArgb(234, 237, 243)))
                g.FillPath(hb, hp);
        }

        // Toggle switch matching FluentMenu style
        var track = new RectangleF(x + 2f * s, swY, swW, swH);
        using (var path = BatteryRenderer.RoundedRect(track, swH * 0.5f))
        {
            if (forever)
            {
                Color accent = isDark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(22, 163, 74);
                using (var fill = new SolidBrush(accent))
                    g.FillPath(fill, path);
            }
            else
            {
                using (var fill = new SolidBrush(isDark ? Color.FromArgb(54, 56, 62) : Color.FromArgb(220, 224, 232)))
                    g.FillPath(fill, path);
                using (var border = new Pen(isDark ? Color.FromArgb(118, 122, 132) : Color.FromArgb(156, 162, 172), 1f))
                    g.DrawPath(border, path);
            }
        }
        float knob = swH * 0.64f;
        float kPad = (swH - knob) * 0.5f;
        float kx = forever ? track.Right - knob - kPad : track.X + kPad;
        Color knobCol = forever
            ? (isDark ? Color.FromArgb(16, 24, 20) : Color.White)
            : (isDark ? Color.FromArgb(208, 210, 216) : Color.FromArgb(95, 100, 110));
        using (var kb = new SolidBrush(knobCol))
            g.FillEllipse(kb, kx, track.Y + kPad, knob, knob);

        using (var lblFont = new Font("Microsoft YaHei UI", 10.2f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var subFont = new Font("Microsoft YaHei UI", 9.0f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var lb = new SolidBrush(primaryText))
        using (var sb = new SolidBrush(forever ? (isDark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(22, 163, 74)) : mutedText))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
        {
            g.DrawString("永久留存", lblFont, lb, new RectangleF(track.Right + 8f * s, y, 54f * s, h), fmt);
            g.DrawString(forever ? "· 不自动清理" : "· 14天滚动", subFont, sb, new RectangleF(track.Right + 54f * s, y, 80f * s, h), fmt);
        }
        hitRegions.Add(new HitRegion { Rect = hitToggle, Kind = "toggle_forever", Index = 0 });

        float btnGap = 8f * s;
        float btnClearW = 76f * s;
        float btnOpenW = 76f * s;
        float btnRefreshW = 60f * s;

        float bxClear = x + totalW - btnClearW;
        float bxOpen = bxClear - btnGap - btnOpenW;
        float bxRefresh = bxOpen - btnGap - btnRefreshW;

        DrawActionButton(g, new RectangleF(bxRefresh, y, btnRefreshW, h), "刷新", "btn_refresh", false, isDark, s, cardBg, cardBorder, primaryText);
        DrawActionButton(g, new RectangleF(bxOpen, y, btnOpenW, h), "打开目录", "btn_open", false, isDark, s, cardBg, cardBorder, primaryText);
        DrawActionButton(g, new RectangleF(bxClear, y, btnClearW, h), "清除历史", "btn_clear", true, isDark, s, cardBg, cardBorder, primaryText);
    }

    private void DrawActionButton(Graphics g, RectangleF rect, string text, string key, bool danger, bool isDark, float s, Color cardBg, Color cardBorder, Color primaryText)
    {
        bool hovered = hoverKey == (key + ":0");
        Color fill;
        Color border;
        Color fg;
        if (hovered && danger)
        {
            fill = isDark ? Color.FromArgb(68, 239, 68, 68) : Color.FromArgb(26, 220, 38, 38);
            border = isDark ? Color.FromArgb(140, 239, 68, 68) : Color.FromArgb(120, 220, 38, 38);
            fg = isDark ? Color.FromArgb(252, 165, 165) : Color.FromArgb(185, 28, 28);
        }
        else if (hovered)
        {
            fill = isDark ? Color.FromArgb(54, 57, 64) : Color.FromArgb(236, 239, 245);
            border = isDark ? Color.FromArgb(80, 84, 94) : Color.FromArgb(196, 202, 212);
            fg = primaryText;
        }
        else
        {
            fill = cardBg;
            border = cardBorder;
            fg = primaryText;
        }

        using (var path = BatteryRenderer.RoundedRect(rect, 6f * s))
        using (var fb = new SolidBrush(fill))
        using (var bp = new Pen(border, 1f))
        using (var font = new Font("Microsoft YaHei UI", 10.2f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var tb = new SolidBrush(fg))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.FillPath(fb, path);
            g.DrawPath(bp, path);
            g.DrawString(text, font, tb, rect, fmt);
        }

        hitRegions.Add(new HitRegion { Rect = rect, Kind = key, Index = 0 });
    }

    private static float TimeToX(long ticks, long startTicks, long spanTicks, float left, float width)
    {
        double frac = (double)(ticks - startTicks) / spanTicks;
        if (frac < 0.0) frac = 0.0;
        if (frac > 1.0) frac = 1.0;
        return (float)(left + frac * width);
    }

    private static Color ResolveAccent(DeviceHistorySnapshot snap, bool isDark, Color fallback)
    {
        if (snap == null || !snap.CurrentPercent.HasValue)
            return fallback;
        if (!snap.Online)
            return isDark ? Color.FromArgb(128, 138, 154) : Color.FromArgb(116, 126, 140);
        if (snap.Charging)
            return isDark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(22, 163, 74);
        if (snap.CurrentPercent.Value <= 10)
            return isDark ? Color.FromArgb(255, 82, 82) : Color.FromArgb(220, 38, 38);
        if (snap.CurrentPercent.Value <= 20)
            return isDark ? Color.FromArgb(251, 191, 36) : Color.FromArgb(217, 119, 6);
        return isDark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(16, 163, 100);
    }

    private static GraphicsPath BuildMonotoneCurvePath(PointF[] pts, float minY, float maxY)
    {
        var path = new GraphicsPath();
        int n = pts.Length;
        if (n < 2)
            return path;

        if (n == 2)
        {
            path.AddLine(pts[0], pts[1]);
            return path;
        }

        // Fritsch-Carlson monotone cubic Hermite tangents (smooth, zero overshoot)
        var dx = new float[n - 1];
        var dy = new float[n - 1];
        var slope = new float[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            dx[i] = Math.Max(0.001f, pts[i + 1].X - pts[i].X);
            dy[i] = pts[i + 1].Y - pts[i].Y;
            slope[i] = dy[i] / dx[i];
        }

        var tangent = new float[n];
        tangent[0] = slope[0];
        tangent[n - 1] = slope[n - 2];
        for (int i = 1; i < n - 1; i++)
        {
            if (slope[i - 1] * slope[i] <= 0f)
                tangent[i] = 0f;
            else
                tangent[i] = (slope[i - 1] + slope[i]) * 0.5f;
        }

        for (int i = 0; i < n - 1; i++)
        {
            if (Math.Abs(slope[i]) < 1e-6f)
            {
                tangent[i] = 0f;
                tangent[i + 1] = 0f;
            }
            else
            {
                float alpha = tangent[i] / slope[i];
                float beta = tangent[i + 1] / slope[i];
                float sumSq = alpha * alpha + beta * beta;
                if (sumSq > 9f)
                {
                    float tau = 3f / (float)Math.Sqrt(sumSq);
                    tangent[i] = tau * alpha * slope[i];
                    tangent[i + 1] = tau * beta * slope[i];
                }
            }
        }

        for (int i = 0; i < n - 1; i++)
        {
            PointF p0 = pts[i];
            PointF p1 = pts[i + 1];
            float third = dx[i] / 3f;

            float c1y = p0.Y + tangent[i] * third;
            float c2y = p1.Y - tangent[i + 1] * third;
            if (c1y < minY) c1y = minY;
            if (c1y > maxY) c1y = maxY;
            if (c2y < minY) c2y = minY;
            if (c2y > maxY) c2y = maxY;

            var c1 = new PointF(p0.X + third, c1y);
            var c2 = new PointF(p1.X - third, c2y);
            path.AddBezier(p0, c1, c2, p1);
        }

        return path;
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
