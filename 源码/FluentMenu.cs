using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal enum MenuActionKind { Refresh, MoveRight, Startup, OpenHistory, ClearHistory, Exit }

internal sealed class FluentMenu : ContextMenuStrip
{
    private readonly DeviceCardsItem cardsItem;
    private readonly FluentActionItem refreshItem;
    private readonly FluentActionItem moveRightItem;
    private readonly FluentActionItem startupItem;
    private readonly FluentActionItem openHistoryItem;
    private readonly FluentActionItem clearHistoryItem;
    private readonly FluentActionItem exitItem;
    private readonly FluentMenuRenderer renderer;
    private bool dark = true;

    public event EventHandler RefreshRequested;
    public event EventHandler MoveRightToggled;
    public event EventHandler StartupToggled;
    public event EventHandler OpenHistoryRequested;
    public event EventHandler ClearHistoryRequested;
    public event EventHandler ExitRequested;

    public FluentMenu()
    {
        ShowImageMargin = false;
        ShowCheckMargin = false;
        LayoutStyle = ToolStripLayoutStyle.VerticalStackWithOverflow;
        AutoSize = false;
        DropShadowEnabled = true;

        renderer = new FluentMenuRenderer(() => dark);
        Renderer = renderer;

        cardsItem = new DeviceCardsItem(() => dark);
        refreshItem = new FluentActionItem("立即刷新", MenuActionKind.Refresh);
        moveRightItem = new FluentActionItem("移到 ^ 右侧（托盘区）", MenuActionKind.MoveRight);
        startupItem = new FluentActionItem("登录 Windows 时启动", MenuActionKind.Startup);
        openHistoryItem = new FluentActionItem("打开历史记录目录", MenuActionKind.OpenHistory);
        clearHistoryItem = new FluentActionItem("清除历史记录", MenuActionKind.ClearHistory);
        exitItem = new FluentActionItem("退出", MenuActionKind.Exit);

        refreshItem.Click += (s, e) => { if (RefreshRequested != null) RefreshRequested(this, EventArgs.Empty); };
        moveRightItem.Click += (s, e) => { if (MoveRightToggled != null) MoveRightToggled(this, EventArgs.Empty); };
        startupItem.Click += (s, e) => { if (StartupToggled != null) StartupToggled(this, EventArgs.Empty); };
        openHistoryItem.Click += (s, e) => { if (OpenHistoryRequested != null) OpenHistoryRequested(this, EventArgs.Empty); };
        clearHistoryItem.Click += (s, e) => { if (ClearHistoryRequested != null) ClearHistoryRequested(this, EventArgs.Empty); };
        exitItem.Click += (s, e) => { if (ExitRequested != null) ExitRequested(this, EventArgs.Empty); };

        Items.Add(cardsItem);
        Items.Add(new ToolStripSeparator());
        Items.Add(refreshItem);
        Items.Add(moveRightItem);
        Items.Add(startupItem);
        Items.Add(new ToolStripSeparator());
        Items.Add(openHistoryItem);
        Items.Add(clearHistoryItem);
        Items.Add(new ToolStripSeparator());
        Items.Add(exitItem);

        ApplyTheme();
    }

    public void UpdateDevices(DisplayDevice[] devices, bool busy)
    {
        bool countChanged = cardsItem.UpdateDevices(devices);
        refreshItem.Enabled = !busy;
        refreshItem.Text = busy ? "正在刷新…" : "立即刷新";
        if (countChanged)
            UpdateLayoutSize();
        if (Visible)
            Invalidate(true);
    }

    public void SetMoveRightChecked(bool rightOfChevron)
    {
        moveRightItem.Checked = rightOfChevron;
        if (Visible)
            Invalidate(true);
    }

    public void SetStartupChecked(bool enabled)
    {
        startupItem.Checked = enabled;
        if (Visible)
            Invalidate(true);
    }

    public void ApplyTheme()
    {
        ThemeState.Refresh();
        dark = ThemeState.DarkApps;

        BackColor = dark ? Color.FromArgb(36, 36, 36) : Color.FromArgb(249, 249, 249);
        ForeColor = dark ? Color.FromArgb(242, 242, 242) : Color.FromArgb(26, 26, 26);

        UpdateLayoutSize();
        if (IsHandleCreated)
            ApplyDwmStyle();
    }

    private void UpdateLayoutSize()
    {
        float scale = GetScale();
        int pad = Math.Max(4, (int)Math.Round(6 * scale));
        Padding = new Padding(pad, pad, pad, pad);

        cardsItem.Scale = scale;
        int itemW = (int)Math.Round(288 * scale);
        int cardsH = cardsItem.ComputeHeight();
        int itemH = (int)Math.Round(32 * scale);
        int sepH = (int)Math.Round(9 * scale);

        cardsItem.AutoSize = false;
        cardsItem.Size = new Size(itemW, cardsH);
        refreshItem.AutoSize = false;
        moveRightItem.AutoSize = false;
        startupItem.AutoSize = false;
        openHistoryItem.AutoSize = false;
        clearHistoryItem.AutoSize = false;
        exitItem.AutoSize = false;
        refreshItem.Size = new Size(itemW, itemH);
        moveRightItem.Size = new Size(itemW, itemH);
        startupItem.Size = new Size(itemW, itemH);
        openHistoryItem.Size = new Size(itemW, itemH);
        clearHistoryItem.Size = new Size(itemW, itemH);
        exitItem.Size = new Size(itemW, itemH);

        foreach (ToolStripItem item in Items)
        {
            item.Margin = Padding.Empty;
            if (item is ToolStripSeparator)
            {
                item.AutoSize = false;
                item.Size = new Size(itemW, sepH);
            }
        }
        Size = new Size(itemW + pad * 2, cardsH + itemH * 6 + sepH * 3 + pad * 2);
    }

    private float GetScale()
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
        ApplyDwmStyle();
    }

    protected override void OnOpening(System.ComponentModel.CancelEventArgs e)
    {
        ApplyTheme();
        base.OnOpening(e);
        ApplyDwmStyle();
    }

    private void ApplyDwmStyle()
    {
        try
        {
            int corner = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int));
            int darkAttr = dark ? 1 : 0;
            DwmSetWindowAttribute(Handle, 20, ref darkAttr, sizeof(int));
            int borderColor = dark ? 0x00464646 : 0x00D6D6D6;
            DwmSetWindowAttribute(Handle, 34, ref borderColor, sizeof(int));
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            renderer.Dispose();
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

internal sealed class FluentActionItem : ToolStripMenuItem
{
    public MenuActionKind Kind { get; private set; }

    public FluentActionItem(string text, MenuActionKind kind) : base(text)
    {
        Kind = kind;
    }
}

internal sealed class DeviceCardsItem : ToolStripItem
{
    private readonly Func<bool> isDark;
    private DisplayDevice[] devices = new DisplayDevice[0];
    public float Scale = 1f;

    public DeviceCardsItem(Func<bool> darkProvider)
    {
        isDark = darkProvider;
        Enabled = false;
        Margin = Padding.Empty;
    }

    public override bool CanSelect { get { return false; } }

    public bool UpdateDevices(DisplayDevice[] next)
    {
        int oldLen = devices.Length;
        devices = next ?? new DisplayDevice[0];
        return oldLen != devices.Length;
    }

    public int ComputeHeight()
    {
        float gap = 6f * Scale;
        float padY = 3f * Scale;
        if (devices.Length == 0)
            return (int)Math.Round(padY * 2f + 68f * Scale);
        float cardH = 126f * Scale;
        return (int)Math.Round(padY * 2f + devices.Length * cardH + (devices.Length - 1) * gap);
    }

    public override Size GetPreferredSize(Size constrainingSize)
    {
        return new Size((int)Math.Round(288 * Scale), ComputeHeight());
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        bool dark = isDark();
        float s = Scale;
        float gap = 6f * s;
        float y = 3f * s;

        if (devices.Length == 0)
        {
            var placeholder = new DisplayDevice
            {
                Kind = DeviceKind.Mouse,
                Name = "未检测到外设接收器",
                Percent = null,
                Subtitle = "请连接支持的无线鼠标或键盘"
            };
            DrawCard(g, new RectangleF(4f * s, y, Width - 8f * s, 68f * s), placeholder, dark, s, false);
            return;
        }

        float cardH = 126f * s;
        for (int i = 0; i < devices.Length; i++)
        {
            DrawCard(g, new RectangleF(4f * s, y, Width - 8f * s, cardH), devices[i], dark, s, true);
            y += cardH + gap;
        }
    }

    private static void DrawCard(Graphics g, RectangleF cardRect, DisplayDevice dev, bool dark, float s, bool showDetails)
    {
        using (var cardPath = BatteryRenderer.RoundedRect(cardRect, 8f * s))
        {
            using (var cardBrush = new SolidBrush(dark
                ? Color.FromArgb(47, 47, 47)
                : Color.FromArgb(240, 242, 245)))
                g.FillPath(cardBrush, cardPath);
            using (var cardBorder = new Pen(dark
                ? Color.FromArgb(64, 64, 64)
                : Color.FromArgb(222, 226, 232), 1f))
                g.DrawPath(cardBorder, cardPath);
        }

        Color primaryText = dark ? Color.FromArgb(245, 245, 245) : Color.FromArgb(22, 24, 28);
        Color mutedText = dark ? Color.FromArgb(164, 168, 176) : Color.FromArgb(100, 108, 118);
        Color subtleText = dark ? Color.FromArgb(142, 146, 155) : Color.FromArgb(116, 124, 134);
        Color accent = dev.Percent.HasValue
            ? (dev.Charging ? (dark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(22, 163, 74))
                : dev.Percent.Value <= 10 ? (dark ? Color.FromArgb(255, 82, 82) : Color.FromArgb(220, 38, 38))
                : dev.Percent.Value <= 20 ? (dark ? Color.FromArgb(251, 191, 36) : Color.FromArgb(217, 119, 6))
                : (dark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(16, 163, 100)))
            : mutedText;
        bool isLow = !dev.Charging && dev.Percent.HasValue && dev.Percent.Value <= 10;

        // Device glyph badge on left
        float badgeSize = 26f * s;
        float bx = cardRect.X + 10f * s;
        float by = cardRect.Y + 9f * s;
        using (var bp = BatteryRenderer.RoundedRect(new RectangleF(bx, by, badgeSize, badgeSize), 7f * s))
        using (var bb = new SolidBrush(isLow
            ? (dark ? Color.FromArgb(72, 239, 68, 68) : Color.FromArgb(30, 220, 38, 38))
            : (dark ? Color.FromArgb(62, 64, 70) : Color.FromArgb(226, 231, 238))))
            g.FillPath(bb, bp);

        float gw = dev.Kind == DeviceKind.Keyboard ? 15.5f * s : 10.5f * s;
        float gh = dev.Kind == DeviceKind.Keyboard ? 10.8f * s : 15.0f * s;
        var glyphRect = new RectangleF(bx + (badgeSize - gw) / 2f, by + (badgeSize - gh) / 2f, gw, gh);
        BatteryRenderer.DrawDeviceGlyph(g, dev.Kind, glyphRect, (dev.Charging || isLow) ? accent : primaryText, dev.Charging, s * 0.88f);

        // Percentage readout on right
        string pctText = dev.Percent.HasValue ? dev.Percent.Value + "%" : "--";
        Color pctColor = (dev.Charging || (dev.Percent.HasValue && dev.Percent.Value <= 20)) ? accent : primaryText;
        float pctWidth;
        using (var pctFont = new Font("Segoe UI", 15.5f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var pctBrush = new SolidBrush(pctColor))
        using (var fmtRight = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        {
            pctWidth = g.MeasureString(pctText, pctFont, 100, fmtRight).Width + 4f * s;
            var pctRect = new RectangleF(cardRect.Right - 10f * s - pctWidth, by - 1f * s, pctWidth, 22f * s);
            g.DrawString(pctText, pctFont, pctBrush, pctRect, fmtRight);
        }

        // Device name + subtitle
        float textLeft = bx + badgeSize + 9f * s;
        float textMaxW = Math.Max(40f * s, cardRect.Right - 12f * s - pctWidth - textLeft);
        using (var titleFont = new Font("Segoe UI", 11.5f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var subFont = new Font("Microsoft YaHei UI", 10f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var titleBrush = new SolidBrush(primaryText))
        using (var subBrush = new SolidBrush((dev.Charging || isLow) ? accent : mutedText))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString(dev.Name ?? "", titleFont, titleBrush, new RectangleF(textLeft, by - 0.5f * s, textMaxW, 15f * s), fmt);
            g.DrawString(dev.Subtitle ?? "", subFont, subBrush, new RectangleF(textLeft, by + 14.5f * s, textMaxW + pctWidth * 0.45f, 14f * s), fmt);
        }

        // Progress bar
        float barX = cardRect.X + 10f * s;
        float barY = showDetails ? cardRect.Y + 42f * s : cardRect.Bottom - 13f * s;
        float barW = cardRect.Width - 20f * s;
        float barH = Math.Max(4.5f, 4.8f * s);
        using (var trackPath = BatteryRenderer.RoundedRect(new RectangleF(barX, barY, barW, barH), barH * 0.5f))
        using (var trackBrush = new SolidBrush(dark
            ? Color.FromArgb(68, 70, 76)
            : Color.FromArgb(216, 221, 228)))
            g.FillPath(trackBrush, trackPath);

        if (dev.Percent.HasValue && dev.Percent.Value > 0)
        {
            float fillW = Math.Max(barH, barW * (dev.Percent.Value / 100f));
            var fillRect = new RectangleF(barX, barY, Math.Min(barW, fillW), barH);
            using (var fillPath = BatteryRenderer.RoundedRect(fillRect, barH * 0.5f))
            using (var fillBrush = new LinearGradientBrush(
                new PointF(fillRect.Left, fillRect.Top),
                new PointF(fillRect.Right + 1f, fillRect.Top),
                accent,
                ControlPaint.Light(accent, 0.12f)))
                g.FillPath(fillBrush, fillPath);
        }

        if (!showDetails) return;

        // History stats lines
        using (var statFont1 = new Font("Microsoft YaHei UI", 9.8f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var statFont2 = new Font("Microsoft YaHei UI", 9.2f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var statBrush1 = new SolidBrush(dev.Charging ? accent : (dark ? Color.FromArgb(214, 218, 226) : Color.FromArgb(52, 58, 68))))
        using (var statBrush2 = new SolidBrush(subtleText))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            if (!String.IsNullOrEmpty(dev.StatLine1))
                g.DrawString(dev.StatLine1, statFont1, statBrush1, new RectangleF(barX, cardRect.Y + 52f * s, barW, 14f * s), fmt);
            if (!String.IsNullOrEmpty(dev.StatLine2))
                g.DrawString(dev.StatLine2, statFont2, statBrush2, new RectangleF(barX, cardRect.Y + 67f * s, barW, 13f * s), fmt);
        }

        // 7-day mini sparkline chart
        var chartRect = new RectangleF(barX, cardRect.Y + 84f * s, barW, 33f * s);
        DrawSparkline(g, chartRect, dev.Sparkline, dev.Percent, accent, dark, s);
    }

    private static void DrawSparkline(Graphics g, RectangleF chartRect, HistoryPoint[] points, int? currentPercent, Color accent, bool dark, float s)
    {
        using (var bgPath = BatteryRenderer.RoundedRect(chartRect, 5f * s))
        using (var bgBrush = new SolidBrush(dark ? Color.FromArgb(38, 40, 44) : Color.FromArgb(230, 234, 240)))
            g.FillPath(bgBrush, bgPath);

        float midY = chartRect.Y + chartRect.Height * 0.55f;
        using (var refPen = new Pen(dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0), 1f))
            g.DrawLine(refPen, chartRect.X + 6f * s, midY, chartRect.Right - 6f * s, midY);

        Color labelCol = dark ? Color.FromArgb(115, 120, 130) : Color.FromArgb(132, 140, 150);
        using (var lblFont = new Font("Microsoft YaHei UI", 8.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var lblBrush = new SolidBrush(labelCol))
        {
            g.DrawString("7天趋势", lblFont, lblBrush, chartRect.X + 6f * s, chartRect.Y + 2f * s);
            if (points == null || points.Length < 2)
            {
                using (var fmtR = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far })
                    g.DrawString("记录中", lblFont, lblBrush, new RectangleF(chartRect.Right - 66f * s, chartRect.Y + 2f * s, 60f * s, 12f * s), fmtR);
            }
        }

        float px = chartRect.X + 6f * s;
        float py = chartRect.Y + 13f * s;
        float pw = Math.Max(10f, chartRect.Width - 12f * s);
        float ph = Math.Max(6f, chartRect.Height - 17f * s);

        if (points != null && points.Length >= 2)
        {
            long endTicks = DateTime.UtcNow.Ticks;
            long startTicks = new DateTime(endTicks, DateTimeKind.Utc).AddDays(-7).Ticks;
            if (points[points.Length - 1].UtcTicks > endTicks)
                endTicks = points[points.Length - 1].UtcTicks;
            long span = Math.Max(1L, endTicks - startTicks);

            var coords = new PointF[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                double tx = (double)(points[i].UtcTicks - startTicks) / span;
                if (tx < 0.0) tx = 0.0;
                if (tx > 1.0) tx = 1.0;
                int pct = Math.Max(0, Math.Min(100, points[i].Percent));
                coords[i] = new PointF((float)(px + tx * pw), py + ph * (1f - pct / 100f));
            }

            var poly = new PointF[coords.Length + 2];
            poly[0] = new PointF(coords[0].X, py + ph);
            for (int i = 0; i < coords.Length; i++) poly[i + 1] = coords[i];
            poly[poly.Length - 1] = new PointF(coords[coords.Length - 1].X, py + ph);

            using (var areaBrush = new LinearGradientBrush(
                new PointF(px, py),
                new PointF(px, py + ph + 1f),
                Color.FromArgb(48, accent),
                Color.FromArgb(0, accent)))
                g.FillPolygon(areaBrush, poly);

            using (var linePen = new Pen(accent, Math.Max(1.3f, 1.5f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLines(linePen, coords);

            PointF lastPt = coords[coords.Length - 1];
            float r = 2.5f * s;
            using (var dotBrush = new SolidBrush(accent))
                g.FillEllipse(dotBrush, lastPt.X - r, lastPt.Y - r, r * 2f, r * 2f);
        }
        else if (currentPercent.HasValue)
        {
            int pct = Math.Max(0, Math.Min(100, currentPercent.Value));
            float lineY = py + ph * (1f - pct / 100f);
            using (var flatPen = new Pen(Color.FromArgb(140, accent), Math.Max(1.2f, 1.3f * s)))
                g.DrawLine(flatPen, px, lineY, px + pw, lineY);
            float r = 2.5f * s;
            using (var dotBrush = new SolidBrush(accent))
                g.FillEllipse(dotBrush, px + pw - r, lineY - r, r * 2f, r * 2f);
        }
    }
}

internal sealed class FluentMenuRenderer : ToolStripRenderer, IDisposable
{
    private readonly Func<bool> isDark;

    public FluentMenuRenderer(Func<bool> darkProvider) { isDark = darkProvider; }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        bool dark = isDark();
        using (var brush = new SolidBrush(dark ? Color.FromArgb(36, 36, 36) : Color.FromArgb(249, 249, 249)))
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        bool dark = isDark();
        int y = e.Item.Height / 2;
        int inset = 10;
        using (var pen = new Pen(dark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(228, 228, 228), 1f))
            e.Graphics.DrawLine(pen, inset, y, e.Item.Width - inset, y);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var item = e.Item as FluentActionItem;
        if (item == null || !item.Selected || !item.Enabled)
            return;

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool dark = isDark();
        float scale = item.Height / 32f;
        var rect = new RectangleF(4f * scale, 1.5f * scale, item.Width - 8f * scale, item.Height - 3f * scale);

        Color hoverBg;
        if (item.Kind == MenuActionKind.Exit)
            hoverBg = dark ? Color.FromArgb(72, 239, 68, 68) : Color.FromArgb(28, 220, 38, 38);
        else if (item.Kind == MenuActionKind.ClearHistory)
            hoverBg = dark ? Color.FromArgb(52, 245, 158, 11) : Color.FromArgb(24, 217, 119, 6);
        else
            hoverBg = dark ? Color.FromArgb(56, 56, 56) : Color.FromArgb(234, 236, 240);

        using (var path = BatteryRenderer.RoundedRect(rect, 6f * scale))
        using (var brush = new SolidBrush(hoverBg))
            g.FillPath(brush, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var item = e.Item as FluentActionItem;
        if (item == null)
        {
            base.OnRenderItemText(e);
            return;
        }

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        bool dark = isDark();
        float s = item.Height / 32f;

        Color fg;
        if (!item.Enabled)
            fg = dark ? Color.FromArgb(115, 115, 115) : Color.FromArgb(160, 160, 160);
        else if (item.Kind == MenuActionKind.Exit && item.Selected)
            fg = dark ? Color.FromArgb(252, 165, 165) : Color.FromArgb(185, 28, 28);
        else if (item.Kind == MenuActionKind.ClearHistory && item.Selected)
            fg = dark ? Color.FromArgb(253, 224, 71) : Color.FromArgb(180, 83, 9);
        else
            fg = dark ? Color.FromArgb(242, 242, 242) : Color.FromArgb(26, 28, 32);

        float iconCenterX = 22f * s;
        float iconCenterY = item.Height / 2f;
        DrawActionIcon(g, item.Kind, iconCenterX, iconCenterY, s, fg);

        bool hasToggle = item.Kind == MenuActionKind.Startup || item.Kind == MenuActionKind.MoveRight;
        using (var font = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(fg))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
        {
            float textX = 38f * s;
            float rightReserve = hasToggle ? 46f * s : 12f * s;
            var rect = new RectangleF(textX, 0f, Math.Max(20f, item.Width - textX - rightReserve), item.Height);
            g.DrawString(item.Text, font, brush, rect, fmt);
        }

        if (hasToggle)
            DrawToggleSwitch(g, item.Width - 42f * s, (item.Height - 16f * s) / 2f, 30f * s, 16f * s, item.Checked, dark);
    }

    private static void DrawActionIcon(Graphics g, MenuActionKind kind, float cx, float cy, float s, Color color)
    {
        float r = 6.2f * s;
        using (var pen = new Pen(color, Math.Max(1.3f, 1.45f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            if (kind == MenuActionKind.Refresh)
            {
                // Classic clockwise refresh arrow: sweeps 290° from 4 o'clock around bottom-left-top to 2 o'clock
                g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, 35f, 290f);
                float tipX = cx + r * 0.82f;
                float tipY = cy - r * 0.57f;
                float wing = 3.2f * s;
                g.DrawLines(pen, new[] {
                    new PointF(tipX - wing, tipY),
                    new PointF(tipX, tipY),
                    new PointF(tipX, tipY - wing)
                });
            }
            else if (kind == MenuActionKind.MoveRight)
            {
                // Clean horizontal position swap arrows (left <-> right)
                float topY = cy - r * 0.42f;
                float botY = cy + r * 0.42f;
                g.DrawLine(pen, cx - r * 0.85f, topY, cx + r * 0.85f, topY);
                g.DrawLines(pen, new[] {
                    new PointF(cx + r * 0.40f, topY - r * 0.38f),
                    new PointF(cx + r * 0.85f, topY),
                    new PointF(cx + r * 0.40f, topY + r * 0.38f)
                });
                g.DrawLine(pen, cx + r * 0.85f, botY, cx - r * 0.85f, botY);
                g.DrawLines(pen, new[] {
                    new PointF(cx - r * 0.40f, botY - r * 0.38f),
                    new PointF(cx - r * 0.85f, botY),
                    new PointF(cx - r * 0.40f, botY + r * 0.38f)
                });
            }
            else if (kind == MenuActionKind.Startup)
            {
                g.DrawArc(pen, cx - r * 0.92f, cy - r * 0.86f, r * 1.84f, r * 1.84f, -52, 284);
                g.DrawLine(pen, cx, cy - r * 1.05f, cx, cy - r * 0.15f);
            }
            else if (kind == MenuActionKind.OpenHistory)
            {
                float fx = cx - r * 0.96f;
                float fy = cy - r * 0.72f;
                float fw = r * 1.92f;
                float fh = r * 1.48f;
                g.DrawLines(pen, new[] {
                    new PointF(fx, fy + fh),
                    new PointF(fx, fy),
                    new PointF(fx + fw * 0.42f, fy),
                    new PointF(fx + fw * 0.56f, fy + fh * 0.22f),
                    new PointF(fx + fw, fy + fh * 0.22f),
                    new PointF(fx + fw, fy + fh),
                    new PointF(fx, fy + fh)
                });
            }
            else if (kind == MenuActionKind.ClearHistory)
            {
                float bx = cx - r * 0.65f;
                float bw = r * 1.30f;
                float topY = cy - r * 0.56f;
                float botY = cy + r * 0.86f;
                g.DrawLine(pen, cx - r * 0.88f, topY, cx + r * 0.88f, topY);
                g.DrawLine(pen, cx - r * 0.30f, cy - r * 0.86f, cx + r * 0.30f, cy - r * 0.86f);
                g.DrawLines(pen, new[] {
                    new PointF(bx, topY),
                    new PointF(bx + r * 0.12f, botY),
                    new PointF(bx + bw - r * 0.12f, botY),
                    new PointF(bx + bw, topY)
                });
                g.DrawLine(pen, cx - r * 0.22f, topY + r * 0.35f, cx - r * 0.20f, botY - r * 0.28f);
                g.DrawLine(pen, cx + r * 0.22f, topY + r * 0.35f, cx + r * 0.20f, botY - r * 0.28f);
            }
            else
            {
                float bx = cx - r * 0.92f;
                float by = cy - r * 0.92f;
                float bw = r * 1.15f;
                float bh = r * 1.84f;
                g.DrawLines(pen, new[] {
                    new PointF(bx + bw, by),
                    new PointF(bx, by),
                    new PointF(bx, by + bh),
                    new PointF(bx + bw, by + bh)
                });
                g.DrawLine(pen, cx - r * 0.15f, cy, cx + r * 0.98f, cy);
                g.DrawLines(pen, new[] {
                    new PointF(cx + r * 0.48f, cy - r * 0.46f),
                    new PointF(cx + r * 0.98f, cy),
                    new PointF(cx + r * 0.48f, cy + r * 0.46f)
                });
            }
        }
    }

    private static void DrawToggleSwitch(Graphics g, float x, float y, float w, float h, bool on, bool dark)
    {
        var track = new RectangleF(x, y, w, h);
        using (var path = BatteryRenderer.RoundedRect(track, h * 0.5f))
        {
            if (on)
            {
                Color accent = dark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(22, 163, 74);
                using (var fill = new SolidBrush(accent))
                    g.FillPath(fill, path);
            }
            else
            {
                using (var fill = new SolidBrush(dark ? Color.FromArgb(54, 54, 54) : Color.FromArgb(222, 224, 228)))
                    g.FillPath(fill, path);
                using (var border = new Pen(dark ? Color.FromArgb(128, 128, 128) : Color.FromArgb(156, 162, 172), 1f))
                    g.DrawPath(border, path);
            }
        }

        float knob = h * 0.64f;
        float pad = (h - knob) / 2f;
        float kx = on ? x + w - knob - pad : x + pad;
        Color knobColor = on
            ? (dark ? Color.FromArgb(16, 24, 20) : Color.White)
            : (dark ? Color.FromArgb(208, 208, 208) : Color.FromArgb(95, 100, 110));
        using (var kb = new SolidBrush(knobColor))
            g.FillEllipse(kb, kx, y + pad, knob, knob);
    }

    public void Dispose() { }
}
