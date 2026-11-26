using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace NetSpeedMonitor
{
    internal class DnsVM : Notifier
    {
        public DnsProvider P;
        bool selected;
        string latency = "", badge = "";
        Brush latencyBrush, badgeBg, badgeFg;
        Visibility badgeVis = Visibility.Collapsed;
        public Action<DnsVM> OnSelected;
        public string Name { get { return P.Name; } }
        public string Desc { get { return P.Desc; } }
        public string Addresses { get { return P.Id == "custom" ? "Enter your own servers below" : P.Addresses; } }
        public bool Selected
        {
            get { return selected; }
            set { Set(ref selected, value); if (value && OnSelected != null) OnSelected(this); }
        }
        public string Latency { get { return latency; } set { Set(ref latency, value); } }
        public Brush LatencyBrush { get { return latencyBrush; } set { Set(ref latencyBrush, value); } }
        public string Badge { get { return badge; } set { Set(ref badge, value); } }
        public Brush BadgeBg { get { return badgeBg; } set { Set(ref badgeBg, value); } }
        public Brush BadgeFg { get { return badgeFg; } set { Set(ref badgeFg, value); } }
        public Visibility BadgeVis { get { return badgeVis; } set { Set(ref badgeVis, value); } }
    }

    /// <summary>The "Ad blocker" and "DNS" pages of the app window.</summary>
    internal class PrivacyPages
    {
        readonly AppCore core;
        readonly Window win;
        readonly ObservableCollection<string> blocked = new ObservableCollection<string>();
        readonly ObservableCollection<string> allowed = new ObservableCollection<string>();
        readonly ObservableCollection<DnsVM> dns = new ObservableCollection<DnsVM>();
        readonly Dictionary<string, int> latencies = new Dictionary<string, int>();
        bool busy, testing;

        public PrivacyPages(AppCore core, Window win)
        {
            this.core = core;
            this.win = win;
            F<ItemsControl>("AdBlockList").ItemsSource = blocked;
            F<ItemsControl>("AdAllowList").ItemsSource = allowed;
            F<ItemsControl>("DnsList").ItemsSource = dns;
            foreach (var p in DnsManager.Providers)
                dns.Add(new DnsVM { P = p, OnSelected = vm => F<Border>("DnsCustomPanel").Visibility = vm.P.Id == "custom" ? Visibility.Visible : Visibility.Collapsed });
            Wire();
        }

        T F<T>(string n) where T : class { return win.FindName(n) as T; }
        Brush B(string k) { return (Brush)win.Resources[k]; }
        void Ui(Action a) { try { win.Dispatcher.BeginInvoke(a); } catch { } }

        public void OnShow(string page)
        {
            if (page == "adblock") RefreshAd();
            if (page == "dns") RefreshDns(true);
        }

        public void ThemeChanged() { ShowLatencies(); }

        void Wire()
        {
            var st = core.Settings;
            F<Button>("AdAdminBtn").Click += (s, e) => core.RestartElevated();
            F<Button>("DnsAdminBtn").Click += (s, e) => core.RestartElevated();

            F<CheckBox>("AdToggle").Click += (s, e) =>
            {
                st.AdBlock = F<CheckBox>("AdToggle").IsChecked == true;
                st.Save();
                ApplyAd(st.AdBlock && st.AdFullList && AdBlocker.GetStatus().FullListCount == 0);
            };
            F<RadioButton>("AdFull").Click += (s, e) => { st.AdFullList = true; st.Save(); if (st.AdBlock) ApplyAd(AdBlocker.GetStatus().FullListCount == 0); };
            F<RadioButton>("AdBasic").Click += (s, e) => { st.AdFullList = false; st.Save(); if (st.AdBlock) ApplyAd(false); };
            F<Button>("AdUpdate").Click += (s, e) => ApplyAd(true);

            F<Button>("AdBlockAdd").Click += (s, e) => AddDomain(true);
            F<Button>("AdAllowAdd").Click += (s, e) => AddDomain(false);
            F<TextBox>("AdBlockInput").KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) AddDomain(true); };
            F<TextBox>("AdAllowInput").KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) AddDomain(false); };
            F<ItemsControl>("AdBlockList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) => RemoveDomain(e, true)));
            F<ItemsControl>("AdAllowList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) => RemoveDomain(e, false)));

            F<Button>("DnsTest").Click += (s, e) => TestDns();
            F<Button>("DnsApply").Click += (s, e) => ApplyDns();
        }

        // ------------------------------------------------------------------ ad blocker

        void RefreshAd()
        {
            var st = core.Settings;
            var status = AdBlocker.GetStatus();
            F<Border>("AdAdminBar").Visibility = Util.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            F<CheckBox>("AdToggle").IsChecked = st.AdBlock;
            F<RadioButton>("AdFull").IsChecked = st.AdFullList;
            F<RadioButton>("AdBasic").IsChecked = !st.AdFullList;
            if (!busy)
            {
                F<TextBlock>("AdStatus").Text = status.Active
                    ? "On  ·  " + status.Count.ToString("N0") + " domains blocked"
                    : st.AdBlock ? "Not active yet - " + (Util.IsAdmin ? "turn it off and on again to apply." : "needs administrator rights.")
                    : "Off";
                F<TextBlock>("AdStatus").Foreground = status.Active ? B("GoodBrush") : B("MutedBrush");
            }
            F<TextBlock>("AdListInfo").Text = status.FullListCount > 0
                ? status.FullListCount.ToString("N0") + " domains  ·  updated " + status.FullListDate.ToString("dd MMM yyyy, hh:mm tt")
                : "Not downloaded yet. It is downloaded automatically when you turn on Full protection.";
            blocked.Clear();
            foreach (var d in AdBlocker.Custom().Where(d => !d.StartsWith("www."))) blocked.Add(d);
            allowed.Clear();
            foreach (var d in AdBlocker.Allowed().Where(d => !d.StartsWith("www."))) allowed.Add(d);
        }

        void SetBusy(bool b, string text)
        {
            busy = b;
            foreach (var n in new[] { "AdToggle", "AdFull", "AdBasic", "AdUpdate", "AdBlockAdd", "AdAllowAdd" })
                ((UIElement)win.FindName(n)).IsEnabled = !b;
            if (text != null)
            {
                F<TextBlock>("AdStatus").Text = text;
                F<TextBlock>("AdStatus").Foreground = B("AccentBrush");
            }
        }

        /// <summary>Downloads the full list if asked, then rewrites the hosts file section.</summary>
        void ApplyAd(bool download)
        {
            var st = core.Settings;
            if (!Util.IsAdmin && !download) { RefreshAd(); return; }
            SetBusy(true, download ? "Downloading the blocklist..." : "Applying...");
            Task.Run(() =>
            {
                string error = null;
                int count = 0;
                try
                {
                    if (download) AdBlocker.DownloadFullList();
                    if (Util.IsAdmin) count = AdBlocker.Apply(st.AdBlock, st.AdFullList);
                }
                catch (Exception ex) { error = ex.Message; }
                Ui(() =>
                {
                    SetBusy(false, null);
                    RefreshAd();
                    if (error != null)
                    {
                        F<TextBlock>("AdStatus").Text = "Could not update: " + error;
                        F<TextBlock>("AdStatus").Foreground = B("DangerBrush");
                    }
                    else if (Util.IsAdmin)
                        core.AddLog(st.AdBlock ? "Ad blocker on (" + count.ToString("N0") + " domains)" : "Ad blocker off");
                });
            });
        }

        void AddDomain(bool block)
        {
            var box = F<TextBox>(block ? "AdBlockInput" : "AdAllowInput");
            var msg = F<TextBlock>(block ? "AdBlockMsg" : "AdAllowMsg");
            string d = AdBlocker.Normalize(box.Text);
            if (d == null)
            {
                msg.Text = "Enter a valid domain, for example ads.example.com";
                msg.Visibility = Visibility.Visible;
                return;
            }
            msg.Visibility = Visibility.Collapsed;
            if (block) AdBlocker.AddCustom(d); else AdBlocker.AddAllowed(d);
            box.Text = "";
            RefreshAd();
            if (core.Settings.AdBlock) ApplyAd(false);
            else if (block && Util.IsAdmin)
            {
                // Blocking a domain is a clear request: turn the blocker on.
                core.Settings.AdBlock = true;
                core.Settings.Save();
                ApplyAd(core.Settings.AdFullList && AdBlocker.GetStatus().FullListCount == 0);
            }
        }

        void RemoveDomain(RoutedEventArgs e, bool block)
        {
            var b = e.OriginalSource as Button;
            string d = b == null ? null : b.Tag as string;
            if (d == null) return;
            if (block) AdBlocker.RemoveCustom(d); else AdBlocker.RemoveAllowed(d);
            RefreshAd();
            if (core.Settings.AdBlock) ApplyAd(false);
        }

        // ------------------------------------------------------------------ DNS

        List<AdapterInfo> Connected()
        {
            return core.OrderedAdapters().Where(a => a.IsUp && a.IfIndex > 0 && a.HasGateway).ToList();
        }

        void RefreshDns(bool selectFromSettings)
        {
            var st = core.Settings;
            F<Border>("DnsAdminBar").Visibility = Util.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            var lines = new List<string>();
            string inUse = null;
            foreach (var a in Connected())
            {
                var servers = DnsManager.Current(a.Id);
                string id = DnsManager.Identify(servers);
                if (inUse == null) inUse = id;
                string who = id == "auto" ? "router / provider" : DnsManager.Find(id).Name;
                lines.Add(a.Name + ":  " + (servers.Count == 0 ? "-" : string.Join(", ", servers.Take(2))) + "  (" + who + ")");
            }
            F<TextBlock>("DnsCurrent").Text = lines.Count == 0 ? "No connected network" : string.Join("\n", lines);
            if (selectFromSettings)
            {
                string sel = !string.IsNullOrEmpty(st.DnsChoice) ? st.DnsChoice : (inUse ?? "auto");
                foreach (var vm in dns) vm.Selected = vm.P.Id == sel;
                F<TextBox>("DnsCustom1").Text = st.DnsCustom1;
                F<TextBox>("DnsCustom2").Text = st.DnsCustom2;
            }
            foreach (var vm in dns)
            {
                bool current = vm.P.Id == (inUse ?? "auto") && vm.P.Id != "custom";
                if (vm.Badge != "FASTEST")
                {
                    vm.Badge = current ? "IN USE" : "";
                    vm.BadgeVis = current ? Visibility.Visible : Visibility.Collapsed;
                    vm.BadgeBg = B("AccentSoftBrush");
                    vm.BadgeFg = B("AccentBrush");
                }
            }
        }

        void TestDns()
        {
            if (testing) return;
            testing = true;
            F<TextBlock>("DnsTestText").Text = "Testing...";
            var targets = new Dictionary<string, string>();
            foreach (var p in DnsManager.Providers.Where(p => p.V4.Length > 0)) targets[p.Id] = p.V4[0];
            var router = Connected().Select(a => DnsManager.Current(a.Id).FirstOrDefault(s => s.Contains("."))).FirstOrDefault(s => s != null);
            if (router != null && DnsManager.Identify(new List<string> { router }) == "auto") targets["auto"] = router;
            string c1 = F<TextBox>("DnsCustom1").Text.Trim();
            if (DnsManager.IsValidIp(c1)) targets["custom"] = c1;
            foreach (var vm in dns) vm.Latency = targets.ContainsKey(vm.P.Id) ? "..." : "";

            Task.Run(() =>
            {
                var results = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
                Parallel.ForEach(targets, kv => results[kv.Key] = DnsManager.Measure(kv.Value));
                Ui(() =>
                {
                    latencies.Clear();
                    foreach (var kv in results) latencies[kv.Key] = kv.Value;
                    testing = false;
                    F<TextBlock>("DnsTestText").Text = "Test again";
                    ShowLatencies();
                });
            });
        }

        void ShowLatencies()
        {
            if (latencies.Count == 0) return;
            var ok = latencies.Where(kv => kv.Value >= 0).ToList();
            string fastest = ok.Count > 0 ? ok.OrderBy(kv => kv.Value).First().Key : null;
            foreach (var vm in dns)
            {
                int ms;
                if (!latencies.TryGetValue(vm.P.Id, out ms)) { vm.Latency = ""; continue; }
                vm.Latency = ms < 0 ? "No reply" : ms + " ms";
                vm.LatencyBrush = ms < 0 ? B("DangerBrush") : ms < 30 ? B("GoodBrush") : ms < 80 ? B("TextBrush") : B("UpBrush");
                if (vm.P.Id == fastest)
                {
                    vm.Badge = "FASTEST";
                    vm.BadgeBg = B("GoodSoftBrush");
                    vm.BadgeFg = B("GoodBrush");
                    vm.BadgeVis = Visibility.Visible;
                }
                else if (vm.Badge == "FASTEST") { vm.Badge = ""; vm.BadgeVis = Visibility.Collapsed; }
            }
            RefreshDns(false);
        }

        void ApplyDns()
        {
            var st = core.Settings;
            var msg = F<TextBlock>("DnsMsg");
            var sel = dns.FirstOrDefault(v => v.Selected);
            if (sel == null) return;
            string c1 = F<TextBox>("DnsCustom1").Text.Trim(), c2 = F<TextBox>("DnsCustom2").Text.Trim();
            if (sel.P.Id == "custom" && !DnsManager.IsValidIp(c1))
            {
                msg.Text = "Enter a valid IP address for the preferred DNS server.";
                msg.Foreground = B("DangerBrush");
                return;
            }
            if (sel.P.Id == "custom" && c2.Length > 0 && !DnsManager.IsValidIp(c2))
            {
                msg.Text = "The alternate DNS server is not a valid IP address.";
                msg.Foreground = B("DangerBrush");
                return;
            }
            if (!Util.IsAdmin)
            {
                msg.Text = "Restart as administrator first.";
                msg.Foreground = B("DangerBrush");
                return;
            }
            var nets = Connected();
            if (nets.Count == 0) { msg.Text = "No connected network."; msg.Foreground = B("DangerBrush"); return; }
            msg.Text = "Applying...";
            msg.Foreground = B("MutedBrush");
            F<Button>("DnsApply").IsEnabled = false;
            string id = sel.P.Id;
            var idx = nets.Select(a => a.IfIndex).ToList();
            string names = string.Join(", ", nets.Select(a => a.Name));
            Task.Run(() =>
            {
                bool ok = DnsManager.Apply(id, c1, c2, idx);
                Ui(() =>
                {
                    F<Button>("DnsApply").IsEnabled = true;
                    if (ok)
                    {
                        st.DnsChoice = id; st.DnsCustom1 = c1; st.DnsCustom2 = c2; st.Save();
                        msg.Text = "✓ " + sel.P.Name + " applied to " + names;
                        msg.Foreground = B("GoodBrush");
                        core.AddLog("DNS set to " + sel.P.Name + " on " + names);
                    }
                    else
                    {
                        msg.Text = "Could not change the DNS servers.";
                        msg.Foreground = B("DangerBrush");
                    }
                    RefreshDns(false);
                });
            });
        }
    }
}
