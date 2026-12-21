using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (Path.GetFileNameWithoutExtension(Application.ExecutablePath) == "电量诊断" || (args.Length == 2 && args[0] == "--trace"))
        {
            bool desktop = args.Length == 0;
            string output = desktop ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"电量诊断.txt") : args[1];
            Receiver.DiagnosticLines = new List<string>();
            Receiver.DiagnosticLines.Add("=== HID Inventory ===");
            try { Receiver.DiagnosticLines.AddRange(Receiver.HidInventory()); }
            catch (Exception ex) { Receiver.DiagnosticLines.Add(ex.Message); }
            Receiver.DiagnosticLines.Add("=== Battery Trace ===");
            try
            {
                foreach (var dev in Receiver.ReadAllAsync().GetAwaiter().GetResult())
                    Receiver.DiagnosticLines.Add(BatteryTray.Describe(dev));
            }
            catch(Exception ex) { Receiver.DiagnosticLines.Add(ex.Message); }
            File.WriteAllLines(output, Receiver.DiagnosticLines, System.Text.Encoding.UTF8);
            if (desktop) MessageBox.Show(output, "电量诊断已保存");
            return 0;
        }
        if (args.Length == 2 && args[0] == "--inventory")
        {
            File.WriteAllLines(args[1], Receiver.HidInventory(), System.Text.Encoding.UTF8);
            return 0;
        }
        if (args.Length == 2 && args[0] == "--check")
            return CheckConnection(args[1]);

        using (var singleInstance = new Mutex(false, @"Local\GHubMouseBatteryTray"))
        {
            try { if (!singleInstance.WaitOne(0)) return 0; }
            catch (AbandonedMutexException) { }
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var app = new BatteryTray())
                    Application.Run(app);
                return 0;
            }
            finally { singleInstance.ReleaseMutex(); }
        }
    }

    private static int CheckConnection(string file)
    {
        try
        {
            var devices = Receiver.ReadAllAsync().GetAwaiter().GetResult();
            var lines = devices.Select(BatteryTray.Describe).ToArray();
            File.WriteAllLines(file, lines.Length == 0 ? new[] { "未找到支持电量查询的外设" } : lines);
            return devices.Any(dev => dev.Percent.HasValue) ? 0 : 1;
        }
        catch (Exception error)
        {
            File.WriteAllText(file, error.GetBaseException().Message);
            return 2;
        }
    }
}

internal sealed class CachedReading
{
    public int Percent;
    public bool Charging;
    public DateTime UpdatedAt;
}

internal sealed class BatteryTray : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "GHubMouseBatteryTray";
    private const string PrefKey = @"Software\MouseBatteryTray";
    private const string PrefPositionRight = "PositionRight";

    private sealed class TraySlot : IDisposable
    {
        public readonly NotifyIcon Notify = new NotifyIcon();
        public Icon Icon;
        public DeviceKind Kind;
        public int? Percent;
        public bool Charging;
        public bool Asleep;
        public bool Dark;
        public bool HasIcon;

        public void Render(DeviceKind kind, int? percent, bool charging, bool asleep, bool dark, string tooltip)
        {
            if (!HasIcon || Kind != kind || Percent != percent || Charging != charging || Asleep != asleep || Dark != dark)
            {
                Icon updated = BatteryRenderer.CreateTrayIcon(kind, percent, charging, asleep, dark);
                Notify.Icon = updated;
                if (Icon != null)
                    Icon.Dispose();
                Icon = updated;
                Kind = kind;
                Percent = percent;
                Charging = charging;
                Asleep = asleep;
                Dark = dark;
                HasIcon = true;
            }
            Notify.Text = tooltip.Length > 63 ? tooltip.Substring(0, 60) + "…" : tooltip;
            if (!Notify.Visible)
                Notify.Visible = true;
        }

        public void Hide()
        {
            if (Notify.Visible)
                Notify.Visible = false;
        }

        public void Dispose()
        {
            Notify.Visible = false;
            Notify.Dispose();
            if (Icon != null)
                Icon.Dispose();
        }
    }

    private readonly TraySlot mouseTray = new TraySlot();
    private readonly TraySlot keyboardTray = new TraySlot();
    private readonly TraySlot headsetTray = new TraySlot();
    private readonly FluentMenu menu = new FluentMenu();
    private readonly TaskbarLabel label = new TaskbarLabel();
    private HistoryWindow historyWindow;
    private readonly WindowsFormsSynchronizationContext uiContext = new WindowsFormsSynchronizationContext();
    private readonly System.Windows.Forms.Timer batteryTimer = new System.Windows.Forms.Timer { Interval = 60000 };
    private readonly System.Windows.Forms.Timer deviceDebounceTimer = new System.Windows.Forms.Timer { Interval = 900 };
    private readonly System.Windows.Forms.Timer trimTimer = new System.Windows.Forms.Timer { Interval = 4000 };

    private readonly Dictionary<string, CachedReading> readingCache = new Dictionary<string, CachedReading>();
    private DisplayDevice[] displayDevices = new DisplayDevice[0];
    private bool placeRightOfChevron;

    private bool refreshing;
    private bool fullRefreshPending;
    private bool retrySleepingOnNextTick;
    private bool exiting;
    private bool initialTrimDone;

    public BatteryTray()
    {
        placeRightOfChevron = LoadPositionRight();

        menu.Opening += (s, e) =>
        {
            EnrichDisplayHistory();
            menu.SetStartupChecked(StartupEnabled());
            menu.SetMoveRightChecked(placeRightOfChevron);
            menu.UpdateDevices(displayDevices, refreshing);
        };
        menu.RefreshRequested += (s, e) => RefreshBattery();
        menu.StatsRequested += (s, e) => ShowHistoryWindow();
        menu.MoveRightToggled += (s, e) => TogglePositionRight();
        menu.StartupToggled += (s, e) => ToggleStartup();
        menu.ExitRequested += (s, e) => ExitThread();

        BindTraySlot(mouseTray);
        BindTraySlot(keyboardTray);
        BindTraySlot(headsetTray);

        label.MenuRequested += ShowMenuAboveLabel;
        label.TaskbarRestarted += OnTaskbarRestarted;
        label.DevicesChanged += OnDevicesChanged;

        batteryTimer.Tick += (s, e) => OnBatteryTick();
        label.LayoutChanged += UpdateDisplay;
        deviceDebounceTimer.Tick += (s, e) =>
        {
            deviceDebounceTimer.Stop();
            RefreshBattery();
        };
        trimTimer.Tick += (s, e) =>
        {
            TrimMemory();
            if (!initialTrimDone)
            {
                initialTrimDone = true;
                trimTimer.Interval = 600000;
            }
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        UpdateDisplay();

        trimTimer.Start();

        var start = new System.Windows.Forms.Timer { Interval = 1 };
        start.Tick += (s, e) =>
        {
            start.Dispose();
            RefreshBattery();
        };
        start.Start();
    }

    private void BindTraySlot(TraySlot slot)
    {
        slot.Notify.ContextMenuStrip = menu;
        slot.Notify.MouseDoubleClick += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
                RefreshBattery();
        };
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (exiting) return;
        SafeInvoke(() =>
        {
            ThemeState.Refresh();
            menu.ApplyTheme();
            if (historyWindow != null && !historyWindow.IsDisposed)
                historyWindow.ApplyTheme();
            UpdateDisplay();
        });
    }

    private void OnDisplaySettingsChanged(object sender, EventArgs e)
    {
        if (exiting) return;
        SafeInvoke(() =>
        {
            UpdateDisplay();
        });
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (exiting || e.Mode != PowerModes.Resume) return;
        SafeInvoke(() =>
        {
            UpdateDisplay();
            RefreshBattery();
        });
    }

    private void OnTaskbarRestarted()
    {
        if (exiting) return;
        mouseTray.Hide();
        keyboardTray.Hide();
        headsetTray.Hide();
        UpdateDisplay();
    }

    private void OnDevicesChanged()
    {
        if (exiting) return;
        deviceDebounceTimer.Stop();
        deviceDebounceTimer.Start();
    }

    private void SafeInvoke(Action action)
    {
        if (exiting) return;
        try
        {
            uiContext.Post(_ => { if (!exiting) action(); }, null);
        }
        catch { }
    }

    private void OnBatteryTick()
    {
        if (refreshing || exiting) return;
        bool chargingInterval = batteryTimer.Interval == 30000;
        bool retrySleeping = !chargingInterval || retrySleepingOnNextTick;
        retrySleepingOnNextTick = chargingInterval && !retrySleepingOnNextTick;
        RefreshBattery(scanAll: displayDevices.Length == 0, retrySleeping: retrySleeping);
    }

    private async void RefreshBattery(bool scanAll = true, bool retrySleeping = false)
    {
        if (exiting)
            return;
        if (refreshing)
        {
            fullRefreshPending |= scanAll;
            return;
        }

        DisplayDevice? keyboard = FindByKind(DeviceKind.Keyboard);
        DisplayDevice? mouse = FindByKind(DeviceKind.Mouse);
        DisplayDevice? headset = FindByKind(DeviceKind.Headset);
        bool readKeyboard = scanAll || (keyboard.HasValue && (retrySleeping || !keyboard.Value.Asleep));
        bool readMouse = scanAll || (mouse.HasValue && (retrySleeping || !mouse.Value.Asleep));
        bool readHeadset = scanAll || (headset.HasValue && (retrySleeping || !headset.Value.Asleep));
        if (!readKeyboard && !readMouse && !readHeadset)
            return;

        refreshing = true;
        menu.UpdateDevices(displayDevices, true);

        try
        {
            DeviceBattery[] raw = await Task.Run(() => Receiver.ReadAllAsync(readKeyboard, readMouse, readHeadset, scanAll));
            var next = new List<DisplayDevice>(3);
            if (!readKeyboard && keyboard.HasValue)
                next.Add(keyboard.Value);

            for (int i = 0; i < raw.Length; i++)
            {
                var dev = raw[i];
                if (dev.Percent.HasValue)
                {
                    var now = DateTime.Now;
                    BatteryHistory.Record(dev.Id, dev.Name, dev.Percent.Value, dev.Charging);
                    HistorySummary hist = BatteryHistory.BuildSummary(dev.Id, dev.Percent.Value, dev.Charging);
                    readingCache[dev.Id] = new CachedReading
                    {
                        Percent = dev.Percent.Value,
                        Charging = dev.Charging,
                        UpdatedAt = now
                    };
                    string sub = dev.Charging
                        ? "充电中 · " + now.ToString("HH:mm")
                        : (dev.Percent.Value <= 10 ? "电量极低 · " : dev.Percent.Value <= 20 ? "电量较低 · " : "无线连接 · ") + now.ToString("HH:mm");
                    next.Add(new DisplayDevice
                    {
                        Id = dev.Id,
                        Kind = dev.Kind,
                        Name = dev.Name,
                        Percent = dev.Percent.Value,
                        Charging = dev.Charging,
                        Asleep = false,
                        Subtitle = sub,
                        StatLine1 = hist.StatLine1,
                        StatLine2 = hist.StatLine2,
                        Sparkline = hist.Sparkline
                    });
                }
                else
                {
                    CachedReading cached;
                    if (readingCache.TryGetValue(dev.Id, out cached))
                    {
                        HistorySummary hist = BatteryHistory.BuildSummary(dev.Id, cached.Percent, false);
                        next.Add(new DisplayDevice
                        {
                            Id = dev.Id,
                            Kind = dev.Kind,
                            Name = dev.Name,
                            Percent = cached.Percent,
                            Charging = false,
                            Asleep = true,
                            Subtitle = "休眠中 · 上次 " + cached.UpdatedAt.ToString("HH:mm"),
                            StatLine1 = hist.StatLine1,
                            StatLine2 = hist.StatLine2,
                            Sparkline = hist.Sparkline
                        });
                    }
                    else
                    {
                        HistorySummary hist = BatteryHistory.BuildSummary(dev.Id, null, false);
                        next.Add(new DisplayDevice
                        {
                            Id = dev.Id,
                            Kind = dev.Kind,
                            Name = dev.Name,
                            Percent = null,
                            Charging = false,
                            Asleep = true,
                            Subtitle = "未响应 · 等待重试",
                            StatLine1 = hist.StatLine1,
                            StatLine2 = hist.StatLine2,
                            Sparkline = hist.Sparkline
                        });
                    }
                }
            }

            if (!readMouse && mouse.HasValue)
                next.Add(mouse.Value);
            if (!readHeadset && headset.HasValue)
                next.Add(headset.Value);
            next.Sort((a, b) => ((int)a.Kind).CompareTo((int)b.Kind));
            displayDevices = next.ToArray();
        }
        catch (Exception)
        {
            // Keep existing readings and let the next scheduled refresh retry.
        }
        finally
        {
            refreshing = false;
            if (!exiting)
            {
                if (displayDevices.Length > 0)
                {
                    int interval = displayDevices.Any(device => device.Charging) ? 30000 : 60000;
                    if (batteryTimer.Interval != interval)
                    {
                        batteryTimer.Interval = interval;
                        retrySleepingOnNextTick = false;
                    }
                    batteryTimer.Enabled = true;
                }
                else
                {
                    batteryTimer.Enabled = false;
                }
                UpdateDisplay();
                if (fullRefreshPending)
                {
                    fullRefreshPending = false;
                    RefreshBattery();
                }
            }
        }
    }

    private void UpdateDisplay()
    {
        if (exiting) return;
        bool darkTaskbar = ThemeState.DarkTaskbar;
        bool showStrip = !placeRightOfChevron && displayDevices.Length > 0;
        var snap = showStrip ? TaskbarLabel.InspectTaskbar() : new TaskbarSnapshot();
        label.WatchTaskbar(snap.BarHandle);
        bool showingLabel = false;
        if (showStrip && snap.Visible)
        {
            var bounds = TaskbarLabel.Locate(snap, displayDevices);
            showingLabel = label.Display(bounds, displayDevices, darkTaskbar, snap.Dpi);
        }
        if (!showingLabel)
            label.Hide();

        if (displayDevices.Length == 0)
        {
            keyboardTray.Hide();
            headsetTray.Hide();
            mouseTray.Render(DeviceKind.Mouse, null, false, false, darkTaskbar, "外设电量 · 未检测到可读取电量的设备，右键可刷新");
        }
        else if (placeRightOfChevron)
        {
            DisplayDevice? mouseDev = FindByKind(DeviceKind.Mouse);
            DisplayDevice? kbdDev = FindByKind(DeviceKind.Keyboard);
            DisplayDevice? hsDev = FindByKind(DeviceKind.Headset);

            if (mouseDev.HasValue)
                mouseTray.Render(DeviceKind.Mouse, mouseDev.Value.Percent, mouseDev.Value.Charging, mouseDev.Value.Asleep, darkTaskbar, FormatDeviceTip(mouseDev.Value));
            else
                mouseTray.Hide();

            if (kbdDev.HasValue)
                keyboardTray.Render(DeviceKind.Keyboard, kbdDev.Value.Percent, kbdDev.Value.Charging, kbdDev.Value.Asleep, darkTaskbar, FormatDeviceTip(kbdDev.Value));
            else
                keyboardTray.Hide();

            if (hsDev.HasValue)
                headsetTray.Render(DeviceKind.Headset, hsDev.Value.Percent, hsDev.Value.Charging, hsDev.Value.Asleep, darkTaskbar, FormatDeviceTip(hsDev.Value));
            else
                headsetTray.Hide();
        }
        else
        {
            // Left-of-chevron mode: hide tray icons unless taskbar strip cannot be placed (fallback).
            keyboardTray.Hide();
            headsetTray.Hide();
            if (!showingLabel && displayDevices.Length > 0)
            {
                DisplayDevice? trayDev = SelectTrayDevice();
                DeviceKind trayKind = trayDev.HasValue ? trayDev.Value.Kind : DeviceKind.Mouse;
                int? trayPercent = trayDev.HasValue ? trayDev.Value.Percent : null;
                bool trayCharging = trayDev.HasValue && trayDev.Value.Charging;
                bool trayAsleep = trayDev.HasValue && trayDev.Value.Asleep;
                mouseTray.Render(trayKind, trayPercent, trayCharging, trayAsleep, darkTaskbar, BuildSummaryTip());
            }
            else
            {
                mouseTray.Hide();
            }
        }

        menu.UpdateDevices(displayDevices, refreshing);
        if (historyWindow != null && !historyWindow.IsDisposed && historyWindow.Visible)
            historyWindow.UpdateData(BatteryHistory.GetAllSnapshots(displayDevices));
    }

    private DisplayDevice? FindByKind(DeviceKind kind)
    {
        for (int i = 0; i < displayDevices.Length; i++)
        {
            if (displayDevices[i].Kind == kind)
                return displayDevices[i];
        }
        return null;
    }

    private static string FormatDeviceTip(DisplayDevice d)
    {
        string state = d.Percent.HasValue
            ? d.Percent.Value + "%" + (d.Charging ? " · 充电中" : d.Asleep ? " · 休眠中" : "")
            : "已识别 · 暂无电量";
        return d.Name + " · " + state;
    }

    private string BuildSummaryTip()
    {
        if (displayDevices.Length == 0)
            return "外设电量 · 等待设备连接";
        var parts = new string[displayDevices.Length];
        for (int i = 0; i < displayDevices.Length; i++)
        {
            var d = displayDevices[i];
            string shortName = d.Kind == DeviceKind.Keyboard ? "键盘" : d.Kind == DeviceKind.Headset ? "耳机" : "鼠标";
            parts[i] = shortName + " " + (d.Percent.HasValue ? d.Percent.Value + "%" + (d.Charging ? " 充电中" : "") : "休眠中");
        }
        return String.Join("  |  ", parts);
    }

    private DisplayDevice? SelectTrayDevice()
    {
        DisplayDevice? chosen = null;
        for (int i = 0; i < displayDevices.Length; i++)
        {
            var d = displayDevices[i];
            if (!d.Percent.HasValue) continue;
            if (!chosen.HasValue || d.Percent.Value < chosen.Value.Percent.Value)
                chosen = d;
        }
        if (chosen.HasValue)
            return chosen;
        return displayDevices.Length > 0 ? (DisplayDevice?)displayDevices[displayDevices.Length - 1] : null;
    }

    private void EnrichDisplayHistory()
    {
        for (int i = 0; i < displayDevices.Length; i++)
        {
            DisplayDevice d = displayDevices[i];
            HistorySummary hist = BatteryHistory.BuildSummary(d.Id, d.Percent, d.Charging);
            d.StatLine1 = hist.StatLine1;
            d.StatLine2 = hist.StatLine2;
            d.Sparkline = hist.Sparkline;
            displayDevices[i] = d;
        }
    }

    private void ClearHistoryWithConfirm()
    {
        DialogResult dr = MessageBox.Show(
            "确定要清除所有设备的充放电历史与续航统计吗？\n\n历史文件位于：\n" + BatteryHistory.HistoryFile,
            "清除历史记录",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (dr != DialogResult.Yes) return;

        BatteryHistory.ClearHistory();
        for (int i = 0; i < displayDevices.Length; i++)
        {
            DisplayDevice d = displayDevices[i];
            if (d.Percent.HasValue && !d.Asleep)
                BatteryHistory.Record(d.Id, d.Name, d.Percent.Value, d.Charging);
        }
        EnrichDisplayHistory();
        menu.UpdateDevices(displayDevices, refreshing);
        if (historyWindow != null && !historyWindow.IsDisposed && historyWindow.Visible)
            historyWindow.UpdateData(BatteryHistory.GetAllSnapshots(displayDevices));
    }

    private void ShowHistoryWindow()
    {
        if (exiting) return;
        EnrichDisplayHistory();
        DeviceHistorySnapshot[] snapshots = BatteryHistory.GetAllSnapshots(displayDevices);
        if (historyWindow != null && !historyWindow.IsDisposed)
        {
            historyWindow.ApplyTheme();
            historyWindow.UpdateData(snapshots);
            if (historyWindow.WindowState == FormWindowState.Minimized)
                historyWindow.WindowState = FormWindowState.Normal;
            historyWindow.Activate();
            return;
        }

        historyWindow = new HistoryWindow();
        historyWindow.RefreshRequested += (s, e) => RefreshBattery();
        historyWindow.ClearHistoryRequested += (s, e) => ClearHistoryWithConfirm();
        historyWindow.FormClosed += (s, e) =>
        {
            var closed = historyWindow;
            historyWindow = null;
            if (closed != null && !closed.IsDisposed)
                closed.Dispose();
        };
        historyWindow.UpdateData(snapshots);
        historyWindow.Show();
        historyWindow.Activate();
    }

    private void ShowMenuAboveLabel(Rectangle anchor)
    {
        if (exiting) return;
        if (menu.Visible)
        {
            menu.Close();
            return;
        }
        EnrichDisplayHistory();
        menu.ApplyTheme();
        menu.SetStartupChecked(StartupEnabled());
        menu.SetMoveRightChecked(placeRightOfChevron);
        menu.UpdateDevices(displayDevices, refreshing);

        var work = Screen.FromPoint(new Point(anchor.Left + anchor.Width / 2, anchor.Top)).WorkingArea;
        int x = anchor.Right - menu.Width;
        if (x + menu.Width > work.Right - 6)
            x = work.Right - menu.Width - 6;
        if (x < work.Left + 6)
            x = work.Left + 6;
        int y = Math.Max(work.Top + 6, anchor.Top - menu.Height - 8);

        menu.CreateControl();
        SetForegroundWindow(menu.Handle);
        menu.Show(new Point(x, y));
        SetForegroundWindow(menu.Handle);
    }

    public static string Describe(DeviceBattery dev)
    {
        if (!dev.Percent.HasValue)
            return dev.Name + " · 已识别 · 暂无电量";
        return dev.Name + " · " + dev.Percent.Value + "%" + (dev.Charging ? " · 充电中" : "");
    }

    private static bool LoadPositionRight()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(PrefKey))
                return key != null && Object.Equals(key.GetValue(PrefPositionRight), 1);
        }
        catch { return false; }
    }

    private void TogglePositionRight()
    {
        placeRightOfChevron = !placeRightOfChevron;
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(PrefKey))
                key.SetValue(PrefPositionRight, placeRightOfChevron ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }

        menu.SetMoveRightChecked(placeRightOfChevron);
        UpdateDisplay();
    }

    private static string StartupCommand { get { return "\"" + Application.ExecutablePath + "\""; } }

    private static bool StartupEnabled()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && String.Equals(key.GetValue(RunValue) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
    }

    private void ToggleStartup()
    {
        try
        {
            bool enabled = StartupEnabled();
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled)
                    key.DeleteValue(RunValue, false);
                else
                    key.SetValue(RunValue, StartupCommand);
            }
            menu.SetStartupChecked(!enabled);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "无法更改启动设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void TrimMemory()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
            using (var proc = Process.GetCurrentProcess())
                SetProcessWorkingSetSize(proc.Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            exiting = true;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;

            batteryTimer.Dispose();
            deviceDebounceTimer.Dispose();
            trimTimer.Dispose();
            label.Dispose();
            mouseTray.Dispose();
            keyboardTray.Dispose();
            headsetTray.Dispose();
            if (historyWindow != null && !historyWindow.IsDisposed)
            {
                historyWindow.Close();
                historyWindow.Dispose();
                historyWindow = null;
            }
            menu.Dispose();
            uiContext.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minSize, IntPtr maxSize);
}


