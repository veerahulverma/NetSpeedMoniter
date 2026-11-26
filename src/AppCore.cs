using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NetSpeedMonitor
{
    /// <summary>Owns the tray icon, taskbar widget, main window, monitor and switcher.</summary>
    internal class AppCore : ApplicationContext
    {
        public readonly AppSettings Settings;
        public readonly NetMonitor Monitor;
        public readonly AutoSwitcher Switcher;
        public readonly List<string> Logs = new List<string>();
        public int LogVersion;

        readonly TaskbarWidget widget;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly MessageWindow msgWin;
        readonly Timer timer;
        readonly Icon trayIcon;
        public readonly CombinedProxy Combined = new CombinedProxy();
        public BondClient Bond { get; private set; }
        AppWindow ui;
        SpeedFlyout flyout;
        SpeedSession speed;
        int ticks;
        bool exiting, lastDark;

        public AppCore(bool showMain, string openOnStart)
        {
            Settings = AppSettings.Load();
            lastDark = ThemeInfo.IsDark(Settings.AppTheme);
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (s, e) => Post(RefreshTheme);
            // Shutdown / sign-out: give Windows its normal internet settings back (re-applied at next start).
            Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => { try { SystemProxy.Disable(); } catch { } };
            Monitor = new NetMonitor();
            Monitor.Sample();

            widget = new TaskbarWidget(this);
            IntPtr force = widget.Handle;   // create handle so we can BeginInvoke from worker threads

            Switcher = new AutoSwitcher(this);
            Switcher.Log += msg => Post(() => AddLog(msg));
            Switcher.Switched += (name, reason) => Post(() =>
            {
                if (Settings.Notify && !exiting)
                    tray.ShowBalloonTip(4000, "Switched to " + name, reason, ToolTipIcon.Info);
            });

            menu = BuildMenu();
            using (var bmp = IconArt.Render(SystemInformation.SmallIconSize.Width))
                trayIcon = Icon.FromHandle(bmp.GetHicon());
            tray = new NotifyIcon { Icon = trayIcon, Text = Program.AppName, ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };

            msgWin = new MessageWindow(ShowMain);

            // Combined internet: resume it, or clean up a PAC setting left behind by an unexpected exit.
            if (Settings.CombinedOn) { if (StartCombined() != null) { Settings.CombinedOn = false; Settings.Save(); } else ApplyBond(); }
            else SystemProxy.Disable();

            NormalizePriority();
            AddLog("Started" + (Util.IsAdmin ? " (administrator)" : " (standard user - switching disabled)"));
            if (!Settings.AutoSwitch && Settings.HasManaged && Util.IsAdmin)
                Task.Run(() => Switcher.RestoreAll());
            Switcher.Start();

            timer = new Timer { Interval = 1000 };
            timer.Tick += OnTick;
            timer.Start();
            widget.Render();

            if (showMain) ShowMain();
            if (openOnStart == "speedtest") ShowSpeedTest(true);
            else if (openOnStart == "about") ShowAbout();
            else if (openOnStart != null && openOnStart.StartsWith("page:")) Ui().Show(openOnStart.Substring(5));
            else if (openOnStart == "flyout") widget.BeginInvoke((Action)(() => widget.ClickForTest()));
        }

        /// <summary>Re-reads the theme (setting or Windows light/dark) and repaints every open window.</summary>
        public void RefreshTheme()
        {
            bool dark = ThemeInfo.IsDark(Settings.AppTheme);
            if (dark == lastDark) return;
            lastDark = dark;
            if (ui != null) ui.ApplyTheme();
            if (flyout != null) flyout.ApplyTheme();
        }

        public void SetAppTheme(int t)
        {
            Settings.AppTheme = t;
            Settings.Save();
            lastDark = ThemeInfo.IsDark(t);
            if (ui != null) { ui.ApplyTheme(); ui.SyncSettings(); }
            if (flyout != null) flyout.ApplyTheme();
        }

        AppWindow Ui()
        {
            if (ui == null) ui = new AppWindow(this);
            return ui;
        }

        void SyncUi() { if (ui != null) ui.SyncSettings(); }

        /// <summary>The speed test shared by the full app and the taskbar flyout.</summary>
        public SpeedSession Speed
        {
            get
            {
                if (speed == null) speed = new SpeedSession(this);
                return speed;
            }
        }

        /// <summary>Opens the speed test page; autoStart runs a test unless one is already running.</summary>
        public void ShowSpeedTest(bool autoStart)
        {
            if (exiting) return;
            Ui().Show("speed");
            if (autoStart) Speed.Start();
        }

        /// <summary>Expand button in the flyout: the same test in the full app.</summary>
        public void ShowFullSpeedTest()
        {
            if (exiting) return;
            Ui().Show("speed");
        }

        /// <summary>Taskbar speed clicked: compact phone-style speed test above it.</summary>
        public void ShowSpeedFlyout(Rectangle widgetBounds)
        {
            if (exiting) return;
            if (flyout == null) flyout = new SpeedFlyout(this);
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) flyout.Toggle(widgetBounds, g.DpiX);
        }

        public void ShowAbout()
        {
            if (exiting) return;
            Ui().Show("about");
        }

        void Post(Action a)
        {
            if (widget.IsDisposed || !widget.IsHandleCreated) return;
            try { widget.BeginInvoke(a); } catch { }
        }

        void OnTick(object sender, EventArgs e)
        {
            Monitor.Sample();
            ticks++;
            if (ticks % 5 == 0) NormalizePriority();
            widget.SetSpeeds(Monitor.TotalDown, Monitor.TotalUp);
            LearnCapacity();
            if (Combined.Running) Combined.UpdateLinks(OrderedAdapters(), LinkWeight);
            if (Bond != null) Bond.UpdateLinks(Combined.Links);

            string tip = "↓ " + Util.FormatSpeed(Monitor.TotalDown, Settings.UseBits) +
                         "   ↑ " + Util.FormatSpeed(Monitor.TotalUp, Settings.UseBits);
            var act = ActiveAdapter();
            if (act != null) tip += "\nvia " + act.Name;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;

            if (ui != null && ui.IsVisible) ui.Refresh();
        }

        /// <summary>Relative speed of a network for load balancing: its last speed test result, else equal.</summary>
        // Each network's speed, learned from real traffic (peak download, slowly forgotten) and speed tests.
        readonly Dictionary<string, double> capacityMbps = new Dictionary<string, double>();

        void LearnCapacity()
        {
            List<AdapterInfo> all;
            lock (Monitor.Sync) all = Monitor.All.Where(a => a.Listed).Select(a => a.Clone()).ToList();
            foreach (var a in all)
            {
                double now = a.DownBps * 8 / 1e6;
                double c;
                capacityMbps.TryGetValue(a.Id, out c);
                c = Math.Max(c * 0.998, now);                  // decays ~11%/minute, so it follows real changes
                if (speed != null)
                {
                    var r = speed.Results.FirstOrDefault(x => x.Id == a.Id && x.Done && x.DownMbps > 0);
                    if (r != null) c = Math.Max(c, r.DownMbps * 0.9);
                }
                capacityMbps[a.Id] = c;
            }
        }

        /// <summary>
        /// Share of new connections for a network, by its learned speed. Every network gets at least a quarter
        /// of the fastest one's share, so none can be starved (for example after a failed test).
        /// </summary>
        double LinkWeight(string adapterId)
        {
            double max = capacityMbps.Values.DefaultIfEmpty(0).Max();
            double c;
            capacityMbps.TryGetValue(adapterId, out c);
            if (max < 5) return 1;                            // nothing learned yet: share equally
            return Math.Max(c, max / 4);
        }

        Process watchdog;

        /// <summary>Tiny helper process (this same exe): restores normal settings instantly if this app stops or crashes.</summary>
        void StartWatchdog()
        {
            try
            {
                if (watchdog != null && !watchdog.HasExited) return;
                watchdog = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "/watchdog " + Process.GetCurrentProcess().Id)
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            }
            catch { }
        }

        string StartCombined()
        {
            if (SystemProxy.OtherProxyInUse())
                return "A proxy is already set up in Windows settings (for example by your company or a VPN), so Combined internet can't be used.";
            try
            {
                Combined.Sticky = Settings.CombinedSticky;
                Combined.Start();
                Combined.UpdateLinks(OrderedAdapters(), LinkWeight);
                SystemProxy.Enable(Combined.Port, Combined.BypassList());
                StartWatchdog();
                if (Util.IsAdmin) Installer.RegisterRestoreTask(Application.ExecutablePath);
                return null;
            }
            catch (Exception ex)
            {
                Combined.Stop();
                return "Combined internet could not start: " + ex.Message;
            }
        }

        /// <summary>The never-combine list changed: make browsers reload the PAC file.</summary>
        public void RefreshCombinedRules()
        {
            if (Combined.Running && SystemProxy.IsOurs()) SystemProxy.Enable(Combined.Port, Combined.BypassList());
        }

        /// <summary>Starts or stops the bonding client to match the settings.</summary>
        public void ApplyBond()
        {
            bool want = Settings.BondOn && Settings.CombinedOn && Combined.Running &&
                        Settings.BondServer.Trim().Length > 0 && Settings.BondPassword.Length > 0;
            string key = Settings.BondServer.Trim() + "|" + Settings.BondPassword;
            if (Bond != null && (!want || bondKey != key))
            {
                Combined.Bond = null;
                Bond.Stop();
                Bond = null;
            }
            if (want && Bond == null)
            {
                Bond = new BondClient(Settings.BondServer.Trim(), Settings.BondPassword);
                bondKey = key;
                Bond.UpdateLinks(Combined.Links);
                Combined.Bond = Bond;
            }
        }
        string bondKey;

        /// <summary>Bonding on/off switch. Turning it on also turns on Combined internet if needed.</summary>
        public string SetBond(bool on)
        {
            if (on && (Settings.BondServer.Trim().Length == 0 || Settings.BondPassword.Length == 0))
                return "Enter your server address and password first, then click 'Save & connect'.";
            if (on && !Settings.CombinedOn)
            {
                string err = SetCombined(true);
                if (err != null) return err;
            }
            Settings.BondOn = on;
            Settings.Save();
            ApplyBond();
            AddLog(on ? "Bonding server on (" + Settings.BondServer + ")" : "Bonding server off");
            return null;
        }

        /// <summary>Turns Combined internet on or off. Returns an error message, or null.</summary>
        public string SetCombined(bool on)
        {
            if (on)
            {
                string err = StartCombined();
                if (err != null) return err;
                AddLog("Combined internet on");
                Settings.CombinedOn = true;
                ApplyBond();
            }
            else
            {
                SystemProxy.Disable();
                Settings.CombinedOn = false;
                ApplyBond();
                Combined.Stop();
                if (Util.IsAdmin) Installer.DeleteRestoreTask();
                AddLog("Combined internet off");
            }
            Settings.CombinedOn = on;
            Settings.Save();
            return null;
        }

        public void AddLog(string msg)
        {
            Logs.Insert(0, DateTime.Now.ToString("HH:mm:ss") + "   " + msg);
            if (Logs.Count > 200) Logs.RemoveAt(Logs.Count - 1);
            LogVersion++;
        }

        // ------------------------------------------------------------ adapters / priority

        public List<AdapterInfo> OrderedAdapters()
        {
            List<AdapterInfo> listed;
            lock (Monitor.Sync) listed = Monitor.All.Where(a => a.Listed).Select(a => a.Clone()).ToList();
            var pr = Settings.Priority;
            return listed
                .OrderBy(a => { int i = pr.IndexOf(a.Id); return i < 0 ? 1000 + NetMonitor.KindRank(a.Kind) : i; })
                .ThenBy(a => a.Name)
                .ToList();
        }

        public AdapterInfo ActiveAdapter()
        {
            lock (Monitor.Sync)
            {
                var a = Monitor.All.FirstOrDefault(x => x.Present && x.IfIndex == Monitor.ActiveIfIndex);
                return a == null ? null : a.Clone();
            }
        }

        void NormalizePriority()
        {
            var pr = new List<string>(Settings.Priority);
            bool changed = false;
            foreach (var a in OrderedAdapters())
                if (!pr.Contains(a.Id)) { pr.Add(a.Id); changed = true; }
            if (changed) { Settings.Priority = pr; Settings.Save(); }
        }

        public void MovePriority(string id, int dir)
        {
            NormalizePriority();
            var ordered = OrderedAdapters();
            int i = ordered.FindIndex(a => a.Id == id);
            int j = i + dir;
            if (i < 0 || j < 0 || j >= ordered.Count) return;
            var pr = new List<string>(Settings.Priority);
            int pi = pr.IndexOf(id), pj = pr.IndexOf(ordered[j].Id);
            if (pi < 0 || pj < 0) return;
            pr[pi] = ordered[j].Id;
            pr[pj] = id;
            Settings.Priority = pr;
            Settings.Save();
            Switcher.Kick();
        }

        public void UseNow(string id)
        {
            var a = OrderedAdapters().FirstOrDefault(x => x.Id == id);
            if (a == null) return;
            var pr = new List<string>(Settings.Priority);
            pr.Remove(id);
            pr.Insert(0, id);
            Settings.Priority = pr;
            Settings.Save();
            AddLog("Preferred connection set to " + a.Name);
            if (!Settings.AutoSwitch) SetAutoSwitch(true);
            Switcher.Force(id);
        }

        public void SetAutoSwitch(bool on)
        {
            if (Settings.AutoSwitch == on) return;
            Settings.AutoSwitch = on;
            Settings.Save();
            AddLog(on ? "Auto-switch enabled" : "Auto-switch disabled");
            if (on) Switcher.Kick();
            else Task.Run(() => Switcher.RestoreAll());
            SyncUi();
        }

        public bool SetAutoStart(bool on)
        {
            if (!Util.IsAdmin)
            {
                MessageBox.Show("Changing the startup option needs administrator rights.\n\nClick \"Restart as administrator\" first.",
                    Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            if (!Installer.RegisterTask(on, Application.ExecutablePath))
            {
                MessageBox.Show("Could not update the Windows startup task.", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            Settings.AutoStart = on;
            Settings.Save();
            AddLog(on ? "Will start with Windows" : "Will not start with Windows");
            return true;
        }

        public void ApplyDisplaySettings()
        {
            Settings.Save();
            widget.Render();
        }

        public void OnWidgetMoved()
        {
            Settings.Save();
            SyncUi();
        }

        // ------------------------------------------------------------ windows / menu

        public void ShowMain()
        {
            if (exiting) return;
            Ui().Show(null);
        }

        public void ShowMenuAt(Point p, Control owner)
        {
            Native.SetForegroundWindow(owner.Handle);
            menu.Show(p);
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Open " + Program.AppName, null, (s, e) => ShowMain());
            open.Font = new Font(open.Font, FontStyle.Bold);
            var show = new ToolStripMenuItem("Show speed on taskbar", null, (s, e) =>
            {
                Settings.ShowWidget = !Settings.ShowWidget;
                ApplyDisplaySettings();
                SyncUi();
            });
            var lockItem = new ToolStripMenuItem("Lock position", null, (s, e) =>
            {
                Settings.LockPosition = !Settings.LockPosition;
                Settings.Save();
                SyncUi();
            });
            var pos = new ToolStripMenuItem("Taskbar position");
            var left = new ToolStripMenuItem("Left side", null, (s, e) => SetSide(true));
            var right = new ToolStripMenuItem("Right side (next to clock)", null, (s, e) => SetSide(false));
            pos.DropDownItems.Add(left);
            pos.DropDownItems.Add(right);
            var auto = new ToolStripMenuItem("Auto-switch connection", null, (s, e) => SetAutoSwitch(!Settings.AutoSwitch));
            var use = new ToolStripMenuItem("Use connection");
            var speed = new ToolStripMenuItem("Run speed test", null, (s, e) => ShowSpeedTest(true));
            var aboutItem = new ToolStripMenuItem("About", null, (s, e) => ShowAbout());
            var exit = new ToolStripMenuItem("Exit", null, (s, e) => ExitApp());

            m.Items.AddRange(new ToolStripItem[] { open, speed, new ToolStripSeparator(), show, lockItem, pos, new ToolStripSeparator(), auto, use, new ToolStripSeparator(), aboutItem, exit });
            m.Opening += (s, e) =>
            {
                show.Checked = Settings.ShowWidget;
                lockItem.Checked = Settings.LockPosition;
                left.Checked = Settings.PositionLeft;
                right.Checked = !Settings.PositionLeft;
                auto.Checked = Settings.AutoSwitch;
                use.DropDownItems.Clear();
                var list = OrderedAdapters();
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    string id = a.Id;
                    var it = new ToolStripMenuItem(a.Name + "  (" + a.Kind + (a.IsUp ? "" : ", disconnected") + ")", null, (s2, e2) => UseNow(id));
                    it.Checked = Settings.AutoSwitch && i == 0;
                    it.Enabled = a.IsUp;
                    use.DropDownItems.Add(it);
                }
                if (list.Count == 0) use.DropDownItems.Add(new ToolStripMenuItem("(no connections)") { Enabled = false });
            };
            return m;
        }

        public void SetSide(bool left)
        {
            Settings.PositionLeft = left;
            ApplyDisplaySettings();
            SyncUi();
        }

        public void RestartElevated()
        {
            if (Installer.TaskExists())
            {
                Program.RunTaskAfterExit = true;
                ExitApp();
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "/relaunch") { Verb = "runas", UseShellExecute = true });
                ExitApp();
            }
            catch (System.ComponentModel.Win32Exception) { /* user cancelled UAC */ }
        }

        public void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            timer.Stop();
            Switcher.Stop();
            if (Util.IsAdmin && Settings.HasManaged) Switcher.RestoreAll();
            Settings.Save();
            tray.Visible = false;
            tray.Dispose();
            if (speed != null) speed.Stop();
            if (Bond != null) Bond.Stop();
            SystemProxy.Disable();
            Combined.Stop();
            if (flyout != null) flyout.CloseForReal();
            if (ui != null) ui.CloseForReal();
            widget.Close();
            msgWin.DestroyHandle();
            Native.DestroyIcon(trayIcon.Handle);
            ExitThread();
        }
    }

    /// <summary>Hidden top-level window that receives the "show yourself" broadcast from a second launch.</summary>
    internal class MessageWindow : NativeWindow
    {
        readonly Action onShow;

        public MessageWindow(Action onShow)
        {
            this.onShow = onShow;
            CreateHandle(new CreateParams { Caption = "NetSpeedMonitor_Msg" });
            Native.ChangeWindowMessageFilterEx(Handle, Util.WM_SHOWME, 1, IntPtr.Zero);   // allow from non-elevated launches
        }

        protected override void WndProc(ref Message m)
        {
            if ((uint)m.Msg == Util.WM_SHOWME) onShow();
            base.WndProc(ref m);
        }
    }
}
