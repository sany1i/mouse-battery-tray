using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class ThemeState
{
    public static bool DarkTaskbar { get; private set; }
    public static bool DarkApps { get; private set; }
    public static bool HighContrast { get; private set; }

    static ThemeState() { Refresh(); }

    public static void Refresh()
    {
        HighContrast = SystemInformation.HighContrast;
        if (HighContrast)
        {
            DarkTaskbar = SystemColors.Window.GetBrightness() < 0.5f;
            DarkApps = DarkTaskbar;
            return;
        }
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
        {
            object sys = key != null ? key.GetValue("SystemUsesLightTheme") : null;
            object app = key != null ? key.GetValue("AppsUseLightTheme") : null;
            DarkTaskbar = !Object.Equals(sys, 1);
            DarkApps = !Object.Equals(app, 1);
        }
    }
}

internal struct DisplayDevice
{
    public string Id;
    public DeviceKind Kind;
    public string Name;
    public int? Percent;
    public bool Charging;
    public bool Asleep;
    public string Subtitle;
    public string StatLine1;
    public string StatLine2;
    public HistoryPoint[] Sparkline;

    public bool VisualEquals(DisplayDevice other)
    {
        return Kind == other.Kind && Percent == other.Percent && Charging == other.Charging && Asleep == other.Asleep;
    }
}

internal struct BatteryPalette
{
    public Color Icon;
    public Color Text;
    public Color Accent;

    public static BatteryPalette Resolve(int? percent, bool charging, bool asleep, bool dark)
    {
        if (!percent.HasValue)
        {
            return dark
                ? new BatteryPalette
                {
                    Icon = Color.FromArgb(145, 255, 255, 255),
                    Text = Color.FromArgb(155, 255, 255, 255),
                    Accent = Color.FromArgb(148, 163, 184)
                }
                : new BatteryPalette
                {
                    Icon = Color.FromArgb(135, 24, 24, 24),
                    Text = Color.FromArgb(145, 24, 24, 24),
                    Accent = Color.FromArgb(100, 116, 139)
                };
        }

        int alpha = asleep ? 175 : 255;
        int value = percent.Value;
        if (charging)
        {
            return dark
                ? new BatteryPalette
                {
                    Icon = Color.FromArgb(alpha, 74, 222, 128),
                    Text = Color.FromArgb(alpha, 248, 250, 252),
                    Accent = Color.FromArgb(255, 52, 211, 153)
                }
                : new BatteryPalette
                {
                    Icon = Color.FromArgb(alpha, 22, 163, 74),
                    Text = Color.FromArgb(alpha, 20, 20, 20),
                    Accent = Color.FromArgb(255, 22, 163, 74)
                };
        }

        if (value <= 10)
        {
            return dark
                ? new BatteryPalette
                {
                    Icon = Color.FromArgb(alpha, 255, 82, 82),
                    Text = Color.FromArgb(alpha, 255, 82, 82),
                    Accent = Color.FromArgb(255, 255, 77, 79)
                }
                : new BatteryPalette
                {
                    Icon = Color.FromArgb(alpha, 220, 38, 38),
                    Text = Color.FromArgb(alpha, 220, 38, 38),
                    Accent = Color.FromArgb(255, 220, 38, 38)
                };
        }

        if (value <= 20)
        {
            return dark
                ? new BatteryPalette
                {
                    Icon = Color.FromArgb(alpha, 251, 191, 36),
                    Text = Color.FromArgb(alpha, 253, 224, 71),
                    Accent = Color.FromArgb(255, 245, 158, 11)
                }
                : new BatteryPalette
                {
                    Icon = Color.FromArgb(alpha, 217, 119, 6),
                    Text = Color.FromArgb(alpha, 180, 83, 9),
                    Accent = Color.FromArgb(255, 217, 119, 6)
                };
        }

        return dark
            ? new BatteryPalette
            {
                Icon = Color.FromArgb(asleep ? 165 : 242, 255, 255, 255),
                Text = Color.FromArgb(alpha, 255, 255, 255),
                Accent = Color.FromArgb(255, 52, 211, 153)
            }
            : new BatteryPalette
            {
                Icon = Color.FromArgb(asleep ? 155 : 232, 24, 24, 24),
                Text = Color.FromArgb(alpha, 20, 20, 20),
                Accent = Color.FromArgb(255, 22, 163, 74)
            };
    }
}

internal static class BatteryRenderer
{
    private static readonly string[] MicroDigits = {
        "111101101101111", "010110010010111", "111001111100111", "111001111001111",
        "101101111001001", "111100111001111", "111100111101111", "111001010010010",
        "111101111101111", "111101111001111", "000000111000000"
    };

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0)
            return path;
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.1f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class WidthMeasurement
    {
        public DisplayDevice[] Items;
        public float Dpi;
        public int Width;

        public bool Matches(DisplayDevice[] items, float dpi)
        {
            if (dpi != Dpi || items.Length != Items.Length) return false;
            for (int i = 0; i < items.Length; i++)
                if (items[i].Kind != Items[i].Kind || items[i].Percent != Items[i].Percent)
                    return false;
            return true;
        }
    }

    // The UI thread and the placement worker share only the last completed measurement.
    private static volatile WidthMeasurement lastWidth;

    public static int MeasureTaskbarWidth(DisplayDevice[] items, float dpi)
    {
        if (items == null || items.Length == 0)
            return (int)Math.Round(60 * dpi);
        var cached = lastWidth;
        if (cached != null && cached.Matches(items, dpi))
            return cached.Width;

        float padX = 4.5f * dpi;
        float itemGap = 12.5f * dpi;
        float iconTextGap = 5.5f * dpi;
        float fontPx = 14.5f * dpi;
        float total = padX * 2f;

        using (var bmp = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(bmp))
        using (var font = new Font("Segoe UI Semibold", fontPx, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < items.Length; i++)
            {
                if (i > 0) total += itemGap;
                float iconW = items[i].Kind == DeviceKind.Keyboard ? 18.5f * dpi : items[i].Kind == DeviceKind.Headset ? 15.5f * dpi : 12.0f * dpi;
                string text = items[i].Percent.HasValue ? items[i].Percent.Value + "%" : "--";
                float textW = g.MeasureString(text, font, 200, fmt).Width;
                total += iconW + iconTextGap + textW;
            }
        }
        int width = (int)Math.Ceiling(total);
        lastWidth = new WidthMeasurement { Items = (DisplayDevice[])items.Clone(), Dpi = dpi, Width = width };
        return width;
    }

    // Horizontal Windows 11 taskbar strip matching reference: [Keyboard] 85%   [Mouse] 60%
    public static void DrawTaskbarStrip(Graphics g, Size size, DisplayDevice[] items,
        bool darkTaskbar, bool hovered, float dpi)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        if (items == null || items.Length == 0)
            return;

        // Fill with 1/255 alpha (invisible) so the entire pill area is 100% hit-testable for hover & clicks.
        var pillRect = new RectangleF(1f, 1f, size.Width - 2f, size.Height - 2f);
        using (var hp = RoundedRect(pillRect, 5f * dpi))
        using (var hb = new SolidBrush(hovered
            ? (darkTaskbar ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0))
            : Color.FromArgb(1, 0, 0, 0)))
            g.FillPath(hb, hp);

        // Ultra-compact fallback if forced into tiny gap between QuickSettings & Clock
        if (size.Width < 46f * dpi)
        {
            var primary = items[items.Length - 1];
            var pal = BatteryPalette.Resolve(primary.Percent, primary.Charging, primary.Asleep, darkTaskbar);
            string txt = primary.Percent.HasValue ? primary.Percent.Value + "%" : "--";
            float compactFont = Math.Min(size.Height * 0.62f, (txt.Length >= 4 ? 11.5f : 13f) * dpi);
            using (var font = new Font("Segoe UI Semibold", compactFont, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(pal.Text))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            })
                g.DrawString(txt, font, brush, new RectangleF(0, 0, size.Width, size.Height), fmt);
            return;
        }

        float fontPx = 14.5f * dpi;
        float itemGap = 12.5f * dpi;
        float iconTextGap = 5.5f * dpi;

        using (var font = new Font("Segoe UI Semibold", fontPx, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        })
        {
            var widths = new float[items.Length];
            var texts = new string[items.Length];
            float contentW = 0f;

            for (int i = 0; i < items.Length; i++)
            {
                texts[i] = items[i].Percent.HasValue ? items[i].Percent.Value + "%" : "--";
                widths[i] = g.MeasureString(texts[i], font, 200, fmt).Width;
                float iconW = items[i].Kind == DeviceKind.Keyboard ? 18.5f * dpi : items[i].Kind == DeviceKind.Headset ? 15.5f * dpi : 12.0f * dpi;
                if (i > 0) contentW += itemGap;
                contentW += iconW + iconTextGap + widths[i];
            }

            float x = (size.Width - contentW) / 2f;
            for (int i = 0; i < items.Length; i++)
            {
                var dev = items[i];
                var pal = BatteryPalette.Resolve(dev.Percent, dev.Charging, dev.Asleep, darkTaskbar);
                float iconW = dev.Kind == DeviceKind.Keyboard ? 18.5f * dpi : dev.Kind == DeviceKind.Headset ? 15.5f * dpi : 12.0f * dpi;
                float iconH = dev.Kind == DeviceKind.Keyboard ? 12.8f * dpi : dev.Kind == DeviceKind.Headset ? 15.2f * dpi : 16.8f * dpi;
                float iconY = (size.Height - iconH) / 2f;

                DrawDeviceGlyph(g, dev.Kind, new RectangleF(x, iconY, iconW, iconH), pal.Icon, dev.Charging, dpi);

                using (var textBrush = new SolidBrush(pal.Text))
                {
                    var textRect = new RectangleF(x + iconW + iconTextGap, 0.2f * dpi, widths[i] + 4f * dpi, size.Height);
                    g.DrawString(texts[i], font, textBrush, textRect, fmt);
                }

                x += iconW + iconTextGap + widths[i] + itemGap;
            }
        }
    }

    public static void DrawDeviceGlyph(Graphics g, DeviceKind kind, RectangleF rect, Color color, bool charging, float dpi)
    {
        if (kind == DeviceKind.Keyboard)
            DrawKeyboardGlyph(g, rect, color, charging, dpi);
        else if (kind == DeviceKind.Headset)
            DrawHeadsetGlyph(g, rect, color, charging, dpi);
        else
            DrawMouseGlyph(g, rect, color, charging, dpi);
    }

    private static void DrawHeadsetGlyph(Graphics g, RectangleF rect, Color color, bool charging, float dpi)
    {
        float stroke = Math.Max(1.3f, 1.5f * dpi);
        float bandPadX = stroke * 0.65f + rect.Width * 0.06f;
        float bandW = Math.Max(4f, rect.Width - bandPadX * 2f);
        float bandH = Math.Max(4f, rect.Height * 0.90f);
        float bandX = rect.X + bandPadX;
        float bandY = rect.Y + stroke * 0.55f;

        float cupW = Math.Max(2.8f, rect.Width * 0.25f);
        float cupH = Math.Max(4.2f, rect.Height * 0.44f);
        float cupY = rect.Bottom - cupH - stroke * 0.25f;
        float stemEndY = cupY + cupH * 0.30f;

        using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(pen, bandX, bandY, bandW, bandH, 180f, 180f);
            float archMidY = bandY + bandH * 0.50f;
            if (stemEndY > archMidY)
            {
                g.DrawLine(pen, bandX, archMidY, bandX, stemEndY);
                g.DrawLine(pen, bandX + bandW, archMidY, bandX + bandW, stemEndY);
            }
        }

        float rad = Math.Max(1.3f, cupW * 0.45f);
        using (var brush = new SolidBrush(color))
        using (var leftCup = RoundedRect(new RectangleF(rect.X + 0.1f, cupY, cupW, cupH), rad))
        using (var rightCup = RoundedRect(new RectangleF(rect.Right - cupW - 0.1f, cupY, cupW, cupH), rad))
        {
            g.FillPath(brush, leftCup);
            g.FillPath(brush, rightCup);
        }

        if (charging)
        {
            DrawMiniBolt(g, rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.62f,
                rect.Width * 0.34f, rect.Height * 0.48f, color);
        }
    }

    private static void DrawMouseGlyph(Graphics g, RectangleF rect, Color color, bool charging, float dpi)
    {
        float stroke = Math.Max(1.3f, 1.5f * dpi);
        float radius = rect.Width * 0.48f;
        using (var path = RoundedRect(rect, radius))
        using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawPath(pen, path);

            float cx = rect.X + rect.Width / 2f;
            if (charging)
            {
                DrawMiniBolt(g, cx, rect.Y + rect.Height / 2f, rect.Width * 0.44f, rect.Height * 0.50f, color);
            }
            else
            {
                g.DrawLine(pen, cx, rect.Y + rect.Height * 0.20f, cx, rect.Y + rect.Height * 0.42f);
            }
        }
    }

    private static void DrawKeyboardGlyph(Graphics g, RectangleF rect, Color color, bool charging, float dpi)
    {
        float stroke = Math.Max(1.3f, 1.5f * dpi);
        float radius = Math.Max(2.2f, 2.6f * dpi);
        using (var path = RoundedRect(rect, radius))
        using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawPath(pen, path);

            if (charging)
            {
                DrawMiniBolt(g, rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f,
                    rect.Width * 0.30f, rect.Height * 0.62f, color);
            }
            else
            {
                // Minimalist key dots + spacebar line matching Win11 Fluent icon weight
                float dot = Math.Max(1.35f, 1.65f * dpi);
                float row1Y = rect.Y + rect.Height * 0.30f - dot / 2f;
                float row2Y = rect.Y + rect.Height * 0.52f - dot / 2f;
                float leftPad = rect.X + rect.Width * 0.19f;
                float span = rect.Width * 0.62f - dot;

                using (var br = new SolidBrush(color))
                {
                    for (int c = 0; c < 4; c++)
                    {
                        float dx = leftPad + (span * c / 3f);
                        g.FillRectangle(br, dx, row1Y, dot, dot);
                        g.FillRectangle(br, dx, row2Y, dot, dot);
                    }
                }
                float sbY = rect.Y + rect.Height * 0.74f;
                using (var sbPen = new Pen(color, Math.Max(1.2f, 1.35f * dpi)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLine(sbPen, rect.X + rect.Width * 0.28f, sbY, rect.X + rect.Width * 0.72f, sbY);
            }
        }
    }

    private static void DrawMiniBolt(Graphics g, float cx, float cy, float bw, float bh, Color color)
    {
        float top = cy - bh / 2f;
        var bolt = new[]
        {
            new PointF(cx + bw * 0.22f, top),
            new PointF(cx - bw * 0.54f, top + bh * 0.54f),
            new PointF(cx + bw * 0.04f, top + bh * 0.54f),
            new PointF(cx - bw * 0.22f, top + bh),
            new PointF(cx + bw * 0.54f, top + bh * 0.44f),
            new PointF(cx - bw * 0.04f, top + bh * 0.44f)
        };
        using (var fill = new SolidBrush(color))
            g.FillPolygon(fill, bolt);
    }

    public static Icon CreateTrayIcon(DeviceKind kind, int? percent, bool charging, bool asleep, bool darkTaskbar)
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            DrawTrayBitmap(g, size, kind, percent, charging, asleep, darkTaskbar);
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using (var temp = Icon.FromHandle(hIcon))
                    return (Icon)temp.Clone();
            }
            finally { DestroyIcon(hIcon); }
        }
    }

    // Two-tier square tray icon: minimalist Keyboard/Mouse glyph on top + crisp digits + sleek bottom progress bar.
    public static void DrawTrayBitmap(Graphics g, int size, DeviceKind kind, int? percent, bool charging, bool asleep, bool darkTaskbar)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        var pal = BatteryPalette.Resolve(percent, charging, asleep, darkTaskbar);
        string text = percent.HasValue ? percent.Value.ToString() : "--";

        // 1. Bottom progress bar
        float barH = Math.Max(1.6f, size * 0.085f);
        float barPad = Math.Max(1f, size * 0.08f);
        float barW = size - barPad * 2f;
        float barY = size - barH - Math.Max(0.5f, size * 0.02f);

        using (var trackPath = RoundedRect(new RectangleF(barPad, barY, barW, barH), barH * 0.5f))
        using (var trackBrush = new SolidBrush(darkTaskbar
            ? Color.FromArgb(62, 255, 255, 255)
            : Color.FromArgb(46, 0, 0, 0)))
            g.FillPath(trackBrush, trackPath);

        if (percent.HasValue && percent.Value > 0)
        {
            float fillW = Math.Max(barH, barW * (percent.Value / 100f));
            using (var fillPath = RoundedRect(new RectangleF(barPad, barY, Math.Min(barW, fillW), barH), barH * 0.5f))
            using (var fillBrush = new SolidBrush(pal.Accent))
                g.FillPath(fillBrush, fillPath);
        }

        // 2. Top minimalist device glyph (Keyboard vs Mouse, instantly distinguishable)
        float glyphTop = Math.Max(0.5f, size * 0.03f);
        float glyphAreaH = size * 0.35f;
        float glyphStroke = Math.Max(1.0f, size * 0.048f);

        if (kind == DeviceKind.Keyboard)
        {
            float kw = Math.Min(size - 3f, size * 0.62f);
            float kh = Math.Max(4.5f, glyphAreaH * 0.86f);
            var kr = new RectangleF((size - kw) / 2f, glyphTop + (glyphAreaH - kh) / 2f, kw, kh);
            DrawMiniKeyboardIcon(g, kr, pal.Icon, charging, glyphStroke);
        }
        else if (kind == DeviceKind.Headset)
        {
            float hw = Math.Max(5.6f, glyphAreaH * 1.05f);
            float hh = Math.Max(5.2f, glyphAreaH * 0.96f);
            var hr = new RectangleF((size - hw) / 2f, glyphTop + (glyphAreaH - hh) / 2f, hw, hh);
            DrawMiniHeadsetIcon(g, hr, pal.Icon, charging, glyphStroke);
        }
        else
        {
            float mh = Math.Max(5.2f, glyphAreaH * 0.96f);
            float mw = Math.Max(4.0f, mh * 0.72f);
            var mr = new RectangleF((size - mw) / 2f, glyphTop + (glyphAreaH - mh) / 2f, mw, mh);
            DrawMiniMouseIcon(g, mr, pal.Icon, charging, glyphStroke);
        }

        // 3. Crisp bold battery number right below the device glyph
        float numTop = glyphTop + glyphAreaH;
        float numH = Math.Max(6f, barY - numTop);
        var numRect = new RectangleF(0f, numTop, size, numH);

        if (size <= 18 && (text.Length >= 3 || numH < 8f))
        {
            DrawMicroDigits(g, numRect, text, pal.Text);
        }
        else
        {
            float scaleFactor = text.Length >= 3 ? 0.78f : 0.96f;
            float px = Math.Max(7.5f, numH * scaleFactor);
            using (var font = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(pal.Text))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            })
                g.DrawString(text, font, brush, new RectangleF(0f, numTop - 0.3f, size, numH + 0.6f), fmt);
        }
    }

    private static void DrawMiniHeadsetIcon(Graphics g, RectangleF rect, Color color, bool charging, float stroke)
    {
        float bandPadX = stroke * 0.6f + rect.Width * 0.05f;
        float bandW = Math.Max(3f, rect.Width - bandPadX * 2f);
        float bandH = Math.Max(3f, rect.Height * 0.88f);
        float cupW = Math.Max(1.6f, rect.Width * 0.27f);
        float cupH = Math.Max(2.6f, rect.Height * 0.46f);
        float cupY = rect.Bottom - cupH;
        using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(pen, rect.X + bandPadX, rect.Y + stroke * 0.5f, bandW, bandH, 180f, 180f);
        using (var brush = new SolidBrush(color))
        using (var l = RoundedRect(new RectangleF(rect.X, cupY, cupW, cupH), cupW * 0.4f))
        using (var r = RoundedRect(new RectangleF(rect.Right - cupW, cupY, cupW, cupH), cupW * 0.4f))
        {
            g.FillPath(brush, l);
            g.FillPath(brush, r);
        }
        if (charging)
            DrawMiniBolt(g, rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.62f, rect.Width * 0.36f, rect.Height * 0.52f, color);
    }

    private static void DrawMiniMouseIcon(Graphics g, RectangleF rect, Color color, bool charging, float stroke)
    {
        using (var path = RoundedRect(rect, rect.Width * 0.48f))
        using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawPath(pen, path);
            float cx = rect.X + rect.Width / 2f;
            if (charging)
                DrawMiniBolt(g, cx, rect.Y + rect.Height / 2f, rect.Width * 0.50f, rect.Height * 0.56f, color);
            else
                g.DrawLine(pen, cx, rect.Y + rect.Height * 0.22f, cx, rect.Y + rect.Height * 0.46f);
        }
    }

    private static void DrawMiniKeyboardIcon(Graphics g, RectangleF rect, Color color, bool charging, float stroke)
    {
        using (var path = RoundedRect(rect, Math.Max(1.4f, rect.Height * 0.24f)))
        using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawPath(pen, path);
            if (charging)
            {
                DrawMiniBolt(g, rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f,
                    rect.Width * 0.30f, rect.Height * 0.66f, color);
            }
            else if (rect.Height >= 7f)
            {
                float dot = Math.Max(1.0f, stroke * 0.95f);
                float y1 = rect.Y + rect.Height * 0.35f - dot / 2f;
                float left = rect.X + rect.Width * 0.20f;
                float span = rect.Width * 0.60f - dot;
                using (var br = new SolidBrush(color))
                {
                    for (int c = 0; c < 3; c++)
                        g.FillRectangle(br, left + span * c / 2f, y1, dot, dot);
                }
                float sbY = rect.Y + rect.Height * 0.70f;
                using (var sbPen = new Pen(color, Math.Max(0.95f, stroke * 0.85f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLine(sbPen, rect.X + rect.Width * 0.28f, sbY, rect.X + rect.Width * 0.72f, sbY);
            }
            else
            {
                float midY = rect.Y + rect.Height * 0.52f;
                using (var sbPen = new Pen(color, Math.Max(0.9f, stroke * 0.8f)))
                    g.DrawLine(sbPen, rect.X + rect.Width * 0.25f, midY, rect.X + rect.Width * 0.75f, midY);
            }
        }
    }

    private static void DrawMicroDigits(Graphics g, RectangleF rect, string text, Color color)
    {
        var oldSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.None;
        int cols = 4 * text.Length - 1;
        int scale = Math.Max(1, (int)Math.Floor(Math.Min(rect.Width / cols, (rect.Height - 1f) / 5f)));
        int x0 = (int)Math.Round(rect.X + (rect.Width - cols * scale) / 2f);
        int y0 = (int)Math.Round(rect.Y + (rect.Height - 5 * scale) / 2f);
        using (var brush = new SolidBrush(color))
        {
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                string glyph = MicroDigits[ch >= '0' && ch <= '9' ? ch - '0' : 10];
                for (int j = 0; j < glyph.Length; j++)
                {
                    if (glyph[j] != '1') continue;
                    g.FillRectangle(brush, x0 + (i * 4 + j % 3) * scale, y0 + (j / 3) * scale, scale, scale);
                }
            }
        }
        g.SmoothingMode = oldSmooth;
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
