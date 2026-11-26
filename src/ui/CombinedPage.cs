using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NetSpeedMonitor
{
    internal class CombVM : Notifier
    {
        public string Id { get; set; }
        string icon, name, status, detail, speed;
        Brush pillBg, pillFg;
        GridLength shareCol = new GridLength(0, GridUnitType.Star), restCol = new GridLength(1, GridUnitType.Star);
        double iconOpacity = 1;
        public string Icon { get { return icon; } set { Set(ref icon, value); } }
        public string Name { get { return name; } set { Set(ref name, value); } }
        public string Status { get { return status; } set { Set(ref status, value); } }
        public string Detail { get { return detail; } set { Set(ref detail, value); } }
        public string Speed { get { return speed; } set { Set(ref speed, value); } }
        public Brush PillBg { get { return pillBg; } set { Set(ref pillBg, value); } }
        public Brush PillFg { get { return pillFg; } set { Set(ref pillFg, value); } }
        public GridLength ShareCol { get { return shareCol; } set { Set(ref shareCol, value); } }
        public GridLength RestCol { get { return restCol; } set { Set(ref restCol, value); } }
        public double IconOpacity { get { return iconOpacity; } set { Set(ref iconOpacity, value); } }
    }

    /// <summary>The "Combined internet" page.</summary>
    internal class CombinedPage
    {
        readonly AppCore core;
        readonly Window win;
        readonly ObservableCollection<CombVM> rows = new ObservableCollection<CombVM>();
        readonly ObservableCollection<string> bypass = new ObservableCollection<string>();
        readonly ObservableCollection<string> boost = new ObservableCollection<string>();
        string key = "";

        public CombinedPage(AppCore core, Window win)
        {
            this.core = core;
            this.win = win;
            F<ItemsControl>("CombList").ItemsSource = rows;
            F<ItemsControl>("CombBypassList").ItemsSource = bypass;
            LoadBypass();
            F<Button>("CombBypassAdd").Click += (s, e) => AddBypass();
            F<TextBox>("CombBypassInput").KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) AddBypass(); };
            F<ItemsControl>("CombBypassList").AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var b = e.OriginalSource as Button;
                string d = b == null ? null : b.Tag as string;
                if (d == null) return;
                SaveBypass(core.Combined.BypassList().Where(x => x != d));
            }));
            F<Button>("CombBypassReset").Click += (s, e) => SaveBypass(CombinedProxy.DefaultBypass);

            // ---- bonding server
            F<TextBox>("BondServer").Text = core.Settings.BondServer;
            F<PasswordBox>("BondPassword").Password = core.Settings.BondPassword;
            F<CheckBox>("BondToggle").Click += (s, e) =>
            {
                string err = core.SetBond(F<CheckBox>("BondToggle").IsChecked == true);
                if (err != null) { F<CheckBox>("BondToggle").IsChecked = false; BondMessage(err, true); }
                Refresh();
            };
            F<Button>("BondSave").Click += (s, e) =>
            {
                string server = F<TextBox>("BondServer").Text.Trim();
                string pw = F<PasswordBox>("BondPassword").Password;
                if (server.Length == 0) { BondMessage("Enter your server address, for example 140.238.10.20:8443", true); return; }
                if (pw.Length < 8) { BondMessage("The password must be at least 8 characters (the same one used on the server).", true); return; }
                if (!server.Contains(":")) server += ":8443";
                F<TextBox>("BondServer").Text = server;
                core.Settings.BondServer = server;
                core.Settings.BondPassword = pw;
                core.Settings.Save();
                if (!core.Settings.BondOn) { string err = core.SetBond(true); if (err != null) { BondMessage(err, true); return; } }
                else core.ApplyBond();
                BondMessage("Saved. Connecting over all your networks...", false);
                Refresh();
            };
            F<Button>("BondScript").Click += (s, e) => SaveScript();
            F<Button>("BondCopyCmd").Click += (s, e) =>
            {
                string pw = F<PasswordBox>("BondPassword").Password;
                if (pw.Length < 8) { BondMessage("First type the password you want to use (at least 8 characters).", true); return; }
                string port = "8443";
                string sv = F<TextBox>("BondServer").Text.Trim();
                int c = sv.LastIndexOf(':');
                if (c > 0) port = sv.Substring(c + 1);
                try
                {
                    Clipboard.SetText("sudo python3 nsm-bond-server.py --install --port " + port + " --password '" + pw.Replace("'", "") + "'");
                    BondMessage("Install command copied. Paste it into the server terminal (step 5 of the guide).", false);
                }
                catch { BondMessage("Could not copy to the clipboard.", true); }
            };
            F<Button>("BondGuideBtn").Click += (s, e) =>
            {
                var g = F<Border>("BondGuide");
                g.Visibility = g.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            };

            F<ItemsControl>("CombBoostList").ItemsSource = boost;
            LoadBoost();
            F<Button>("CombBoostAdd").Click += (s, e) => AddBoost();
            F<TextBox>("CombBoostInput").KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) AddBoost(); };
            F<ItemsControl>("CombBoostList").AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var b = e.OriginalSource as Button;
                string d = b == null ? null : b.Tag as string;
                if (d == null) return;
                core.Combined.SetBoost(core.Combined.BoostList().Where(x => x != d));
                LoadBoost();
            }));
            F<Button>("CombBoostReset").Click += (s, e) => { core.Combined.SetBoost(CombinedProxy.DefaultBoost); LoadBoost(); };
            F<CheckBox>("CombToggle").Click += (s, e) =>
            {
                string err = core.SetCombined(F<CheckBox>("CombToggle").IsChecked == true);
                if (err != null)
                {
                    F<CheckBox>("CombToggle").IsChecked = false;
                    MessageBox.Show(win, err, Program.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                Refresh();
            };
            F<CheckBox>("CombSticky").Click += (s, e) =>
            {
                core.Settings.CombinedSticky = F<CheckBox>("CombSticky").IsChecked == true;
                core.Settings.Save();
                core.Combined.Sticky = core.Settings.CombinedSticky;
            };
            F<Button>("CombDual").Click += (s, e) =>
            {
                if (!Util.IsAdmin)
                {
                    MessageBox.Show(win, "This needs administrator rights. Use \"Restart as administrator\" on the Connections page first.", Program.AppName);
                    return;
                }
                F<Button>("CombDual").IsEnabled = false;
                F<Button>("CombDual").Content = "Applying...";
                Task.Run(() =>
                {
                    try { DualConnection.Allow(); } catch { }
                    win.Dispatcher.BeginInvoke((Action)(() =>
                    {
                        core.AddLog("Wi-Fi and Ethernet can now be connected together");
                        Refresh();
                    }));
                });
            };
        }

        T F<T>(string n) where T : class { return win.FindName(n) as T; }

        void LoadBypass()
        {
            bypass.Clear();
            foreach (var d in core.Combined.BypassList()) bypass.Add(d);
        }

        void SaveBypass(System.Collections.Generic.IEnumerable<string> list)
        {
            core.Combined.SetBypass(list);
            core.RefreshCombinedRules();
            LoadBypass();
        }

        void BondMessage(string text, bool error)
        {
            var m = F<TextBlock>("BondMsg");
            m.Text = text;
            m.Foreground = error ? B("DangerBrush") : B("GoodBrush");
            m.Visibility = Visibility.Visible;
        }

        void SaveScript()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = "nsm-bond-server.py",
                Filter = "Python script (*.py)|*.py",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
            };
            if (dlg.ShowDialog(win) != true) return;
            try
            {
                using (var r = typeof(CombinedPage).Assembly.GetManifestResourceStream("nsm-bond-server.py"))
                using (var f = System.IO.File.Create(dlg.FileName))
                    r.CopyTo(f);
                BondMessage("Saved to " + dlg.FileName + ". Copy it to your server (step 4 of the guide).", false);
            }
            catch (Exception ex) { BondMessage("Could not save: " + ex.Message, true); }
        }

        void LoadBoost()
        {
            boost.Clear();
            foreach (var d in core.Combined.BoostList()) boost.Add(d);
        }

        void AddBoost()
        {
            var box = F<TextBox>("CombBoostInput");
            var msg = F<TextBlock>("CombBoostMsg");
            string d = AdBlocker.Normalize(box.Text);
            if (d == null)
            {
                msg.Text = "Enter a website, for example downloads.example.com";
                msg.Visibility = Visibility.Visible;
                return;
            }
            if (d.StartsWith("www.")) d = d.Substring(4);
            if (core.Combined.IsBypassed(d))
            {
                msg.Text = d + " is in 'Sites that never use combining'. Remove it there first.";
                msg.Visibility = Visibility.Visible;
                return;
            }
            msg.Visibility = Visibility.Collapsed;
            box.Text = "";
            core.Combined.SetBoost(core.Combined.BoostList().Concat(new[] { d }));
            LoadBoost();
            core.AddLog(d + " will use all networks at once");
        }

        void AddBypass()
        {
            var box = F<TextBox>("CombBypassInput");
            var msg = F<TextBlock>("CombBypassMsg");
            string d = AdBlocker.Normalize(box.Text);
            if (d == null)
            {
                msg.Text = "Enter a website, for example mybank.com";
                msg.Visibility = Visibility.Visible;
                return;
            }
            msg.Visibility = Visibility.Collapsed;
            if (d.StartsWith("www.")) d = d.Substring(4);
            box.Text = "";
            SaveBypass(core.Combined.BypassList().Concat(new[] { d }));
            core.AddLog(d + " will always use the normal connection");
        }
        Brush B(string k) { return (Brush)win.Resources[k]; }

        public void Refresh()
        {
            var st = core.Settings;
            var cp = core.Combined;
            bool on = st.CombinedOn && cp.Running;
            F<CheckBox>("CombToggle").IsChecked = st.CombinedOn;
            F<CheckBox>("CombSticky").IsChecked = st.CombinedSticky;

            var links = cp.Links;
            var adapters = core.OrderedAdapters();
            int usable = adapters.Count(a => a.IsUp && a.HasGateway && a.IPv4 != null && a.InternetOk == true);
            int conns = links.Sum(l => l.Active);
            double total = links.Sum(l => Math.Max(0, l.Bps));

            F<TextBlock>("CombStatus").Text = !st.CombinedOn ? "Off - each app uses a single network"
                : !cp.Running ? "Starting..."
                : usable >= 2 ? "On  ·  combining " + usable + " networks"
                : "On  ·  waiting for a second network";
            F<TextBlock>("CombStatus").Foreground = on && usable >= 2 ? B("GoodBrush") : B("MutedBrush");
            F<Border>("CombHint").Visibility = usable < 2 ? Visibility.Visible : Visibility.Collapsed;
            F<TextBlock>("CombSpeed").Text = on ? Util.FormatSpeed(total, st.UseBits) : "-";
            F<TextBlock>("CombNets").Text = usable.ToString();
            F<TextBlock>("CombNetsSub").Text = usable == 1 ? "network with working internet" : "networks with working internet";
            F<TextBlock>("CombConns").Text = on ? conns.ToString() : "-";

            // per-network rows
            string k = string.Join("|", adapters.Select(a => a.Id));
            if (k != key)
            {
                rows.Clear();
                foreach (var a in adapters) rows.Add(new CombVM { Id = a.Id });
                key = k;
            }
            long allBytes = Math.Max(1, links.Sum(l => l.Bytes));
            for (int i = 0; i < adapters.Count && i < rows.Count; i++)
            {
                var a = adapters[i];
                var vm = rows[i];
                var l = links.FirstOrDefault(x => x.Id == a.Id);
                bool ok = a.IsUp && a.HasGateway && a.IPv4 != null && a.InternetOk == true;
                vm.Icon = Glyphs.ForKind(a.Kind);
                vm.Name = a.Name;
                vm.IconOpacity = a.IsUp ? 1 : 0.45;
                if (!a.IsUp) { vm.Status = "Disconnected"; vm.PillBg = B("ControlBrush"); vm.PillFg = B("MutedBrush"); }
                else if (!ok) { vm.Status = a.InternetOk == null ? "Checking..." : "No internet"; vm.PillBg = B("WarnSoftBrush"); vm.PillFg = B("DangerBrush"); }
                else if (on) { vm.Status = "Combined"; vm.PillBg = B("GoodSoftBrush"); vm.PillFg = B("GoodBrush"); }
                else { vm.Status = "Ready"; vm.PillBg = B("AccentSoftBrush"); vm.PillFg = B("AccentBrush"); }
                double share = l == null || !on ? 0 : (double)l.Bytes / allBytes;
                vm.ShareCol = new GridLength(Math.Max(0.0001, share), GridUnitType.Star);
                vm.RestCol = new GridLength(Math.Max(0.0001, 1 - share), GridUnitType.Star);
                vm.Detail = l == null || !on
                    ? a.Kind + (a.IsUp && a.LatencyMs >= 0 ? "  ·  " + a.LatencyMs + " ms" : "")
                    : a.Kind + "  ·  " + (share * 100).ToString("0") + "% of traffic  ·  " + l.Active + " open  ·  " + Util.FormatBytes(l.Bytes);
                vm.Speed = l == null || !on ? "-" : Util.FormatSpeed(Math.Max(0, l.Bps), st.UseBits);
            }

            // ---- bonding status
            var bond = core.Bond;
            F<CheckBox>("BondToggle").IsChecked = st.BondOn;
            if (!st.BondOn) { F<TextBlock>("BondStatus").Text = "Off - Combined internet spreads connections over your networks"; F<TextBlock>("BondStatus").Foreground = B("MutedBrush"); }
            else if (bond == null) { F<TextBlock>("BondStatus").Text = "Waiting for Combined internet to start"; F<TextBlock>("BondStatus").Foreground = B("MutedBrush"); }
            else
            {
                var subs = bond.Subs.Where(x => x.Alive).ToList();
                bool okb = subs.Count > 0;
                string detail = okb ? string.Join("  \u00B7  ", subs.Select(x => x.Name + " " + Util.FormatSpeed(x.BpsIn, st.UseBits))) : "";
                F<TextBlock>("BondStatus").Text = okb
                    ? "On  \u00B7  one IP via " + bond.Host + "  \u00B7  " + detail
                    : bond.Status + "  (normal Combined internet is used meanwhile)";
                F<TextBlock>("BondStatus").Foreground = okb ? B("GoodBrush") : B("DangerBrush");
                if (okb)
                {
                    double bondTotal = subs.Sum(x => x.BpsIn);
                    F<TextBlock>("CombSpeed").Text = Util.FormatSpeed(total + bondTotal, st.UseBits);
                    F<TextBlock>("CombConns").Text = (conns + cp.BondedActive).ToString();
                }
            }

            bool dual = DualConnection.Allowed();
            F<Button>("CombDual").Content = dual ? "Allowed" : "Allow";
            F<Button>("CombDual").IsEnabled = !dual;
            F<TextBlock>("CombDualText").Text = dual
                ? "Allowed. Connect to your Wi-Fi while the cable is plugged in (a restart may be needed the first time)."
                : "Windows normally disconnects Wi-Fi when a cable is plugged in. Allow both so they can be combined.";
        }
    }
}
