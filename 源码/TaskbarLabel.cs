using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal struct TaskbarSnapshot
{
    public IntPtr BarHandle;
    public Rectangle BarRect;
    public float Dpi;
    public bool Visible;
}

internal sealed class TaskbarLabel : NativeWindow, IDisposable
{
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MOUSELEAVE = 0x02A3;
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private const uint TME_LEAVE = 0x00000002;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint GW_CHILD = 5;
    private const int GWL_STYLE = -16;
    private const int WS_CHILD = 0x40000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_POPUP = unchecked((int)0x80000000);

    private sealed class BroadcastListener : NativeWindow, IDisposable
    {
        private readonly int wmTaskbarCreated;
        public event Action TaskbarRestarted;
        public event Action DevicesChanged;

        public BroadcastListener()
        {
            wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");
            CreateHandle(new CreateParams { Style = WS_POPUP, ExStyle = 0x00000080 });
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == wmTaskbarCreated && wmTaskbarCreated != 0)
            {
                if (TaskbarRestarted != null) TaskbarRestarted();
            }
            else if (m.Msg == WM_DEVICECHANGE && m.WParam.ToInt32() == DBT_DEVNODES_CHANGED)
            {
                if (DevicesChanged != null) DevicesChanged();
            }
            base.WndProc(ref m);
        }

        public void Dispose() { DestroyHandle(); }
    }

    private readonly BroadcastListener listener;
    private readonly WinEventProc layoutCallback;
    private readonly Timer layoutTimer = new Timer { Interval = 100 };
    private IntPtr watchedBar, geometryHook, structureHook;
    public event Action LayoutChanged;
    private IntPtr attachedBar;
    private Rectangle lastBounds;
    private DisplayDevice[] lastItems = new DisplayDevice[0];
    private bool lastDark;
    private bool lastHovered;
    private float lastDpi = 1f;
    private bool visible;
    private bool hovered;
    private bool trackingMouse;

    public event Action<Rectangle> MenuRequested;
    public event Action TaskbarRestarted;
    public event Action DevicesChanged;

    public bool IsVisible { get { return visible; } }
    public Rectangle CurrentBounds { get { return lastBounds; } }

    public TaskbarLabel()
    {
        layoutCallback = OnLayoutEvent;
        layoutTimer.Tick += (s, e) =>
        {
            layoutTimer.Stop();
            if (LayoutChanged != null) LayoutChanged();
        };
        listener = new BroadcastListener();
        listener.TaskbarRestarted += () =>
        {
            WatchTaskbar(IntPtr.Zero);
            attachedBar = IntPtr.Zero;
            visible = false;
            if (TaskbarRestarted != null) TaskbarRestarted();
        };
        listener.DevicesChanged += () => { if (DevicesChanged != null) DevicesChanged(); };
        EnsureHandleCreated();
    }

    private void EnsureHandleCreated()
    {
        if (Handle != IntPtr.Zero && IsWindow(Handle))
            return;
        if (Handle != IntPtr.Zero)
            ReleaseHandle();
        CreateHandle(new CreateParams
        {
            Style = WS_POPUP,
            // Layered + tool window + no-activate; NOT topmost because it embeds as a real WS_CHILD of Shell_TrayWnd.
            ExStyle = 0x08080080
        });
        attachedBar = IntPtr.Zero;
        visible = false;
    }

    public static TaskbarSnapshot InspectTaskbar()
    {
        var snap = new TaskbarSnapshot { Dpi = 1f };
        IntPtr bar = FindWindow("Shell_TrayWnd", null);
        snap.BarHandle = bar;
        if (bar == IntPtr.Zero || !IsWindowVisible(bar))
            return snap;

        RECT native;
        if (!GetWindowRect(bar, out native))
            return snap;

        var rect = Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
        if (rect.Width < rect.Height * 3 || rect.Width <= 0 || rect.Height <= 0)
            return snap;

        uint rawDpi = GetDpiForWindow(bar);
        snap.BarRect = rect;
        snap.Dpi = Math.Max(96u, rawDpi) / 96f;
        snap.Visible = !IsTaskbarAutoHiddenOffscreen(bar, rect);
        return snap;
    }

    private static bool IsTaskbarAutoHiddenOffscreen(IntPtr bar, Rectangle barRect)
    {
        IntPtr mon = MonitorFromWindow(bar, MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero)
            return false;
        var info = new MONITORINFO { Size = Marshal.SizeOf(typeof(MONITORINFO)) };
        if (!GetMonitorInfo(mon, ref info))
            return false;

        var screen = Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
        var inter = Rectangle.Intersect(screen, barRect);
        return inter.Height < 12;
    }

    public void WatchTaskbar(IntPtr bar)
    {
        if (bar == watchedBar && (bar == IntPtr.Zero || (geometryHook != IntPtr.Zero && structureHook != IntPtr.Zero))) return;
        if (geometryHook != IntPtr.Zero) UnhookWinEvent(geometryHook);
        if (structureHook != IntPtr.Zero) UnhookWinEvent(structureHook);
        geometryHook = structureHook = IntPtr.Zero;
        layoutTimer.Stop();
        watchedBar = bar;
        if (bar == IntPtr.Zero) return;
        uint process;
        uint thread = GetWindowThreadProcessId(bar, out process);
        if (thread == 0) return;
        // Out-of-context notifications from the Explorer taskbar thread only.
        geometryHook = SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, layoutCallback, process, thread, 2);
        structureHook = SetWinEventHook(0x8000, 0x8004, IntPtr.Zero, layoutCallback, process, thread, 2);
    }

    private void OnLayoutEvent(IntPtr hook, uint kind, IntPtr window, int objectId,
        int childId, uint thread, uint time)
    {
        if (watchedBar == IntPtr.Zero || window == IntPtr.Zero || childId != 0) return;
        if (objectId != 0 && !(kind == 0x8004 && objectId == -4)) return;
        if (window != watchedBar && GetParent(window) != watchedBar) return;
        if (!layoutTimer.Enabled) layoutTimer.Start();
    }

    public static Rectangle Locate(TaskbarSnapshot snap, DisplayDevice[] items)
    {
        RECT tray, apps;
        if (!snap.Visible || !ChildBounds(snap.BarHandle, "TrayNotifyWnd", out tray)
            || !ChildBounds(snap.BarHandle, "ReBarWindow32", out apps))
            return Rectangle.Empty;

        int width = BatteryRenderer.MeasureTaskbarWidth(items, snap.Dpi);
        int gap = (int)Math.Ceiling(3 * snap.Dpi);
        int left = tray.Left - gap - width;
        int height = Math.Min(snap.BarRect.Height - (int)Math.Round(8 * snap.Dpi), (int)Math.Round(34 * snap.Dpi));
        int occupiedRight = Math.Max(snap.BarRect.Left, apps.Right);
        RECT start;
        if (ChildBounds(snap.BarHandle, "Start", out start))
            occupiedRight = Math.Max(occupiedRight, start.Right);
        if (height <= 0 || tray.Left >= snap.BarRect.Right || left < occupiedRight + gap)
            return Rectangle.Empty;
        return new Rectangle(left, snap.BarRect.Top + (snap.BarRect.Height - height) / 2, width, height);
    }

    private static bool ChildBounds(IntPtr bar, string name, out RECT bounds)
    {
        bounds = new RECT();
        IntPtr child = FindWindowEx(bar, IntPtr.Zero, name, null);
        return child != IntPtr.Zero && IsWindowVisible(child) && GetWindowRect(child, out bounds)
            && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    private bool EnsureAttachedToTaskbar(IntPtr bar)
    {
        if (bar == IntPtr.Zero)
            return false;
        EnsureHandleCreated();
        if (attachedBar == bar && GetParent(Handle) == bar)
            return true;

        int style = GetWindowLong(Handle, GWL_STYLE);
        style = (style & ~WS_POPUP) | WS_CHILD | WS_CLIPSIBLINGS;
        SetWindowLong(Handle, GWL_STYLE, style);
        SetParent(Handle, bar);

        if (GetParent(Handle) == bar)
        {
            attachedBar = bar;
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0037); // SWP_NOSIZE|SWP_NOMOVE|SWP_NOACTIVATE|SWP_FRAMECHANGED
            return true;
        }
        attachedBar = IntPtr.Zero;
        return false;
    }

    public bool Display(Rectangle screenBounds, DisplayDevice[] items, bool darkTaskbar, float dpi)
    {
        if (screenBounds.Width <= 0 || screenBounds.Height <= 0 || items == null || items.Length == 0)
        {
            Hide();
            return false;
        }

        IntPtr bar = FindWindow("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero || !EnsureAttachedToTaskbar(bar))
        {
            Hide();
            return false;
        }

        if (visible && screenBounds == lastBounds && darkTaskbar == lastDark
            && hovered == lastHovered && Math.Abs(dpi - lastDpi) < 0.01f && SameVisual(lastItems, items))
        {
            EnsureTopInsideTaskbar();
            return true;
        }

        using (var image = new Bitmap(screenBounds.Width, screenBounds.Height, PixelFormat.Format32bppPArgb))
        using (var graphics = Graphics.FromImage(image))
        {
            BatteryRenderer.DrawTaskbarStrip(graphics, image.Size, items, darkTaskbar, hovered, dpi);
            if (!PaintChildLayer(image, screenBounds, bar))
            {
                Hide();
                return false;
            }
        }

        if (!visible)
            ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
        visible = true;
        EnsureTopInsideTaskbar();
        lastBounds = screenBounds;
        lastItems = (DisplayDevice[])items.Clone();
        lastDark = darkTaskbar;
        lastHovered = hovered;
        lastDpi = dpi;
        return true;
    }

    // Keeps our WS_CHILD on top of the XAML surface *inside* Shell_TrayWnd (never floats above fullscreen apps!).
    public void EnsureTopInsideTaskbar()
    {
        if (!visible || attachedBar == IntPtr.Zero) return;
        if (GetWindow(attachedBar, GW_CHILD) != Handle)
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0053); // HWND_TOP inside Shell_TrayWnd
    }

    private static bool SameVisual(DisplayDevice[] a, DisplayDevice[] b)
    {
        if (a == null || b == null || a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!a[i].VisualEquals(b[i]))
                return false;
        }
        return true;
    }

    private void RepaintHover()
    {
        if (visible && !lastBounds.IsEmpty && lastItems.Length > 0)
            Display(lastBounds, lastItems, lastDark, lastDpi);
    }

    private bool PaintChildLayer(Bitmap image, Rectangle screenBounds, IntPtr bar)
    {
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return false;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr saved = IntPtr.Zero;
        try
        {
            var info = new BITMAPINFOHEADER { Size = 40, Width = image.Width, Height = -image.Height, Planes = 1, Bits = 32 };
            IntPtr pixels;
            bitmap = CreateDIBSection(dc, ref info, 0, out pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero)
                return false;
            saved = SelectObject(dc, bitmap);
            if (saved == IntPtr.Zero || saved == new IntPtr(-1))
                return false;

            var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, image.PixelFormat);
            try
            {
                int rowLength = image.Width * 4;
                var row = new byte[rowLength];
                for (int y = 0; y < image.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowLength);
                    Marshal.Copy(row, 0, IntPtr.Add(pixels, y * rowLength), rowLength);
                }
            }
            finally { image.UnlockBits(data); }

            // Convert screen coordinates to Shell_TrayWnd client coordinates for WS_CHILD UpdateLayeredWindow.
            var position = new POINT { X = screenBounds.Left, Y = screenBounds.Top };
            ScreenToClient(bar, ref position);
            var size = new POINT { X = screenBounds.Width, Y = screenBounds.Height };
            var source = new POINT();
            var blend = new BLEND { Alpha = 255, Format = 1 };
            return UpdateLayeredWindow(Handle, IntPtr.Zero, ref position, ref size, dc, ref source, 0, ref blend, 2);
        }
        finally
        {
            if (saved != IntPtr.Zero && saved != new IntPtr(-1))
                SelectObject(dc, saved);
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    public void Hide()
    {
        hovered = false;
        trackingMouse = false;
        if (visible)
            ShowWindow(Handle, 0);
        visible = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }

        if (m.Msg == WM_MOUSEMOVE)
        {
            if (!trackingMouse)
            {
                var tme = new TRACKMOUSEEVENT
                {
                    cbSize = Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),
                    dwFlags = TME_LEAVE,
                    hwndTrack = Handle
                };
                TrackMouseEvent(ref tme);
                trackingMouse = true;
            }
            if (!hovered)
            {
                hovered = true;
                RepaintHover();
            }
        }
        else if (m.Msg == WM_MOUSELEAVE)
        {
            trackingMouse = false;
            if (hovered)
            {
                hovered = false;
                RepaintHover();
            }
        }
        else if (m.Msg == WM_RBUTTONUP || m.Msg == WM_LBUTTONUP)
        {
            if (MenuRequested != null)
                MenuRequested(lastBounds);
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        WatchTaskbar(IntPtr.Zero);
        layoutTimer.Dispose();
        listener.Dispose();
        if (Handle != IntPtr.Zero && IsWindow(Handle))
        {
            if (attachedBar != IntPtr.Zero)
            {
                SetParent(Handle, IntPtr.Zero);
                attachedBar = IntPtr.Zero;
            }
            DestroyHandle();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct BLEND { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT
    {
        public int cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
        WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT pt);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screenDc,
        ref POINT position, ref POINT size, IntPtr sourceDc, ref POINT source, int key, ref BLEND blend, int flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info,
        uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
}
