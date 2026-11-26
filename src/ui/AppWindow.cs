using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace NetSpeedMonitor
{
    /// <summary>Light / dark theme. Setting 0 = follow Windows (default), 1 = light, 2 = dark.</summary>
    internal static class ThemeInfo
    {
        public static bool IsDark(int setting)
        {
            if (setting == 1) return false;
            if (setting == 2) return true;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        public static readonly Dictionary<string, string> DarkColors = new Dictionary<string, string>
        {
            { "BgBrush", "#202020" }, { "CardBrush", "#2B2B2B" }, { "CardBorderBrush", "#1C1C1C" },
            { "TextBrush", "#FFFFFF" }, { "MutedBrush", "#ABABAB" },
            { "AccentBrush", "#60CDFF" }, { "AccentTextBrush", "#000000" }, { "AccentSoftBrush", "#2260CDFF" },
            { "HoverBrush", "#0FFFFFFF" }, { "SelectedBrush", "#14FFFFFF" },
            { "ControlBrush", "#2F2F2F" }, { "ControlBorderBrush", "#3D3D3D" }, { "DividerBrush", "#1F1F1F" },
            { "DownBrush", "#6CCB5F" }, { "DownSoftBrush", "#226CCB5F" }, { "UpBrush", "#FFB454" }, { "UpSoftBrush", "#22FFB454" },
            { "GoodBrush", "#6CCB5F" }, { "GoodSoftBrush", "#226CCB5F" }, { "DangerBrush", "#FF99A4" },
            { "WarnSoftBrush", "#2EFCE100" }, { "WarnBrush", "#FCE100" }, { "ScrollBrush", "#55FFFFFF" }
        };

        public static readonly Dictionary<string, string> LightColors = new Dictionary<string, string>
        {
            { "BgBrush", "#F3F3F3" }, { "CardBrush", "#FFFFFF" }, { "CardBorderBrush", "#E5E5E5" },
            { "TextBrush", "#1A1A1A" }, { "MutedBrush", "#5F5F5F" },
            { "AccentBrush", "#005FB8" }, { "AccentTextBrush", "#FFFFFF" }, { "AccentSoftBrush", "#14005FB8" },
            { "HoverBrush", "#0A000000" }, { "SelectedBrush", "#0F000000" },
            { "ControlBrush", "#FBFBFB" }, { "ControlBorderBrush", "#D9D9D9" }, { "DividerBrush", "#EDEDED" },
            { "DownBrush", "#0F7B0F" }, { "DownSoftBrush", "#180F7B0F" }, { "UpBrush", "#C25400" }, { "UpSoftBrush", "#18C25400" },
            { "GoodBrush", "#0F7B0F" }, { "GoodSoftBrush", "#1A0F7B0F" }, { "DangerBrush", "#C42B1C" },
            { "WarnSoftBrush", "#FFF4CE" }, { "WarnBrush", "#9D5D00" }, { "ScrollBrush", "#55000000" }
        };

        /// <summary>Puts the light or dark brushes into a window's resources (all DynamicResource users update).</summary>
        public static void ApplyBrushes(ResourceDictionary rd, bool dark)
        {
            foreach (var kv in dark ? DarkColors : LightColors)
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(kv.Value));
                b.Freeze();
                rd[kv.Key] = b;
            }
        }

        public static void StyleGauge(SpeedGauge g, ResourceDictionary rd, bool dark)
        {
            g.TrackBrush = new SolidColorBrush(dark ? Color.FromRgb(0x3A, 0x3A, 0x3A) : Color.FromRgb(0xE6, 0xE6, 0xE6));
            g.TextBrush = (Brush)rd["TextBrush"]; g.MutedBrush = (Brush)rd["MutedBrush"];
            g.AccentBrush = (Brush)rd["AccentBrush"]; g.DownBrush = (Brush)rd["DownBrush"]; g.UpBrush = (Brush)rd["UpBrush"];
            g.InvalidateVisual();
        }

        /// <summary>Dark title bar / caption colours (Windows 10 20H1+ / Windows 11) and optional rounded corners.</summary>
        public static void StyleFrame(Window w, bool dark, bool rounded)
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            if (h == IntPtr.Zero) return;
            int on = dark ? 1 : 0;
            if (Native.DwmSetWindowAttribute(h, 20, ref on, 4) != 0) Native.DwmSetWindowAttribute(h, 19, ref on, 4);
            var bg = ((SolidColorBrush)w.Resources["BgBrush"]).Color;
            var fg = ((SolidColorBrush)w.Resources["TextBrush"]).Color;
            int cap = bg.R | (bg.G << 8) | (bg.B << 16);
            int txt = fg.R | (fg.G << 8) | (fg.B << 16);
            Native.DwmSetWindowAttribute(h, 35, ref cap, 4);
            Native.DwmSetWindowAttribute(h, 36, ref txt, 4);
            if (rounded) { int round = 2; Native.DwmSetWindowAttribute(h, 33, ref round, 4); }
        }
    }

    /// <summary>The app window (WPF): sidebar menu with Dashboard, Speed test, Connections, Settings and About.</summary>
    internal class AppWindow
    {
        readonly AppCore core;
        public readonly Window Win;
        bool allowClose, dark;
        string page = "dashboard";
        int logVersion = -1;
        string connKey = "";
        readonly ObservableCollection<ConnVM> conns = new ObservableCollection<ConnVM>();
        readonly ObservableCollection<SpeedVM> speedRows = new ObservableCollection<SpeedVM>();
        readonly ObservableCollection<string> dashLog = new ObservableCollection<string>();
        readonly ObservableCollection<HistoryEntry> history = new ObservableCollection<HistoryEntry>();
        readonly LiveGraph graph = new LiveGraph();
        readonly SpeedGauge gauge = new SpeedGauge();
        readonly Dictionary<string, RadioButton> nav = new Dictionary<string, RadioButton>();
        readonly Dictionary<RadioButton, string> navLabels = new Dictionary<RadioButton, string>();
        SpeedPresenter speed;
        PrivacyPages privacy;
        CombinedPage combined;
        Credits.Profile profile;

        public AppWindow(AppCore core)
        {
            this.core = core;
            Win = Xaml.LoadWindow("MainWindow.xaml");

            Win.Icon = ToImage(IconArt.Render(256));
            F<Image>("AppLogo").Source = ToImage(IconArt.Render(64));
            F<Image>("AboutLogo").Source = ToImage(IconArt.Render(128));
            F<TextBlock>("NavFooter").Text = "Version " + Program.Version;
            F<TextBlock>("AboutVersion").Text = "Version " + Program.Version + "  ·  Free and open source (MIT License)";
            F<Border>("GraphHost").Child = graph;
            F<Border>("GaugeHost").Child = gauge;
            F<ItemsControl>("ConnList").ItemsSource = conns;
            F<ItemsControl>("SpeedResults").ItemsSource = speedRows;
            F<ItemsControl>("DashLog").ItemsSource = dashLog;
            F<ItemsControl>("HistList").ItemsSource = history;
            SpeedHistory.Changed += () => Ui(LoadHistory);

            // menu
            foreach (var kv in new[] { "dashboard:NavDashboard", "speed:NavSpeed", "connections:NavConnections", "combined:NavCombined", "adblock:NavAdBlock", "dns:NavDns", "settings:NavSettings", "about:NavAbout" })
            {
                string key = kv.Split(':')[0];
                var rb = F<RadioButton>(kv.Split(':')[1]);
                nav[key] = rb;
                navLabels[rb] = (string)rb.Content;
                rb.Checked += (s, e) => ShowPage(key);
            }

            WireEvents();
            Win.Closing += (s, e) => { if (!allowClose) { e.Cancel = true; Win.Hide(); } };
            Win.SizeChanged += (s, e) => Responsive();
            Win.SourceInitialized += (s, e) => ApplyTitleBar();
            Win.IsVisibleChanged += (s, e) => { if (Win.IsVisible) Refresh(); };

            privacy = new PrivacyPages(core, Win);
            combined = new CombinedPage(core, Win);
            speed = new SpeedPresenter(core.Speed, gauge, speedRows, F<TextBlock>("SpeedStartText"), F<TextBlock>("SpeedStartIcon"), Win.Resources);
            ApplyTheme();
            SyncSettings();
            LoadHistory();
            LoadCredits();
            nav["dashboard"].IsChecked = true;
        }

        T F<T>(string name) where T : class { return Win.FindName(name) as T; }

        Brush B(string key) { return (Brush)Win.Resources[key]; }

        static BitmapSource ToImage(System.Drawing.Bitmap bmp)
        {
            using (bmp)
            {
                var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                return FromBytes(ms.ToArray());
            }
        }

        static BitmapImage FromBytes(byte[] data)
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(data);
            img.EndInit();
            img.Freeze();
            return img;
        }

        // ------------------------------------------------------------------ show / navigation

        public bool IsVisible { get { return Win.IsVisible; } }

        public void Show(string toPage)
        {
            if (toPage != null && nav.ContainsKey(toPage)) nav[toPage].IsChecked = true;
            if (!Win.IsVisible) Win.Show();
            if (Win.WindowState == WindowState.Minimized) Win.WindowState = WindowState.Normal;
            Win.Topmost = true;
            Win.Topmost = false;
            Win.Activate();
            Refresh();
        }

        public void CloseForReal()
        {
            allowClose = true;
            Win.Close();
        }

        void ShowPage(string key)
        {
            page = key;
            F<FrameworkElement>("PageDashboard").Visibility = key == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageSpeed").Visibility = key == "speed" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageConnections").Visibility = key == "connections" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageCombined").Visibility = key == "combined" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageAdBlock").Visibility = key == "adblock" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageDns").Visibility = key == "dns" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageSettings").Visibility = key == "settings" ? Visibility.Visible : Visibility.Collapsed;
            F<FrameworkElement>("PageAbout").Visibility = key == "about" ? Visibility.Visible : Visibility.Collapsed;
            F<ScrollViewer>("Scroller").ScrollToTop();
            if (key == "settings") SyncSettings();
            if (privacy != null) privacy.OnShow(key);
            Refresh();
        }

        /// <summary>Adapts the layout to the window width.</summary>
        void Responsive()
        {
            double w = Win.ActualWidth;
            bool compact = w < 900;
            F<ColumnDefinition>("NavCol").Width = new GridLength(compact ? 72 : 248);
            F<TextBlock>("AppTitle").Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            F<TextBlock>("NavFooter").Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            foreach (var kv in navLabels)
            {
                kv.Key.Content = compact ? null : kv.Value;
                kv.Key.ToolTip = compact ? kv.Value : null;
            }
            double content = w - (compact ? 72 : 248) - 60;
            F<UniformGrid>("StatGrid").Columns = content < 600 ? 1 : 3;
            F<UniformGrid>("DashBottom").Columns = content < 740 ? 1 : 2;
            F<UniformGrid>("CombStats").Columns = content < 600 ? 1 : 3;
            bool wide = content >= 700;
            Win.Resources["WideOnly"] = wide ? Visibility.Visible : Visibility.Collapsed;
            Win.Resources["MetricsCol"] = wide ? 2 : 1;
            Win.Resources["MetricsRow"] = wide ? 0 : 1;
            Win.Resources["MetricsColSpan"] = wide ? 1 : 2;
            Win.Resources["MetricsMargin"] = wide ? new Thickness(16, 0, 0, 0) : new Thickness(14, 12, 0, 0);
        }

        // ------------------------------------------------------------------ theme

        public void ApplyTheme()
        {
            dark = ThemeInfo.IsDark(core.Settings.AppTheme);
            ThemeInfo.ApplyBrushes(Win.Resources, dark);
            graph.DownBrush = B("DownBrush"); graph.UpBrush = B("UpBrush"); graph.GridBrush = B("ControlBorderBrush"); graph.TextBrush = B("MutedBrush");
            ThemeInfo.StyleGauge(gauge, Win.Resources, dark);
            graph.InvalidateVisual();
            ApplyTitleBar();
            connKey = "";
            if (speed != null) speed.Sync();
            if (privacy != null) privacy.ThemeChanged();
            Refresh();
        }

        /// <summary>Dark title bar and a caption colour that blends into the window (Windows 11).</summary>
        void ApplyTitleBar() { ThemeInfo.StyleFrame(Win, dark, false); }

        // ------------------------------------------------------------------ events

        void Open(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        void WireEvents()
        {
            var st = core.Settings;
            F<Button>("DashSpeedBtn").Click += (s, e) => { Show("speed"); core.Speed.Start(); };
            F<Button>("DashConnBtn").Click += (s, e) => nav["connections"].IsChecked = true;
            F<Button>("SpeedStart").Click += (s, e) => { if (core.Speed.Testing) core.Speed.Stop(); else core.Speed.Start(); };
            F<Button>("HistOpen").Click += (s, e) =>
            {
                if (File.Exists(SpeedHistory.FilePath)) Open(SpeedHistory.FilePath);
                else MessageBox.Show(Win, "No speed tests have been saved yet.", Program.AppName);
            };
            F<Button>("HistClear").Click += (s, e) =>
            {
                if (MessageBox.Show(Win, "Delete all saved speed test results?", Program.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    SpeedHistory.Clear();
            };
            F<Button>("AdminBtn").Click += (s, e) => core.RestartElevated();
            F<CheckBox>("AutoSwitchToggle").Click += (s, e) => core.SetAutoSwitch(F<CheckBox>("AutoSwitchToggle").IsChecked == true);

            F<ItemsControl>("ConnList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var b = e.OriginalSource as Button;
                if (b == null) return;
                string id = b.Tag as string;
                if (id == null) return;
                if (b.Uid == "up") core.MovePriority(id, -1);
                else if (b.Uid == "down") core.MovePriority(id, 1);
                else if (b.Uid == "use") core.UseNow(id);
                connKey = "";
                Refresh();
            }));

            // taskbar settings
            F<CheckBox>("SetShow").Click += (s, e) => { st.ShowWidget = F<CheckBox>("SetShow").IsChecked == true; core.ApplyDisplaySettings(); };
            F<CheckBox>("SetLock").Click += (s, e) => { st.LockPosition = F<CheckBox>("SetLock").IsChecked == true; st.Save(); };
            F<RadioButton>("SetPosLeft").Click += (s, e) => core.SetSide(true);
            F<RadioButton>("SetPosRight").Click += (s, e) => core.SetSide(false);
            F<RadioButton>("SetUnitsBytes").Click += (s, e) => { st.UseBits = false; core.ApplyDisplaySettings(); Refresh(); };
            F<RadioButton>("SetUnitsBits").Click += (s, e) => { st.UseBits = true; core.ApplyDisplaySettings(); Refresh(); };
            F<RadioButton>("SetColorAuto").Click += (s, e) => { st.TextColor = 0; core.ApplyDisplaySettings(); };
            F<RadioButton>("SetColorWhite").Click += (s, e) => { st.TextColor = 1; core.ApplyDisplaySettings(); };
            F<RadioButton>("SetColorBlack").Click += (s, e) => { st.TextColor = 2; core.ApplyDisplaySettings(); };
            F<RadioButton>("SetSizeSmall").Click += (s, e) => { st.FontScale = 0.9f; core.ApplyDisplaySettings(); };
            F<RadioButton>("SetSizeClock").Click += (s, e) => { st.FontScale = 1f; core.ApplyDisplaySettings(); };
            F<RadioButton>("SetSizeLarge").Click += (s, e) => { st.FontScale = 1.15f; core.ApplyDisplaySettings(); };
            F<CheckBox>("SetArrows").Click += (s, e) => { st.ColoredArrows = F<CheckBox>("SetArrows").IsChecked == true; core.ApplyDisplaySettings(); };

            // app settings
            F<RadioButton>("SetThemeSystem").Click += (s, e) => core.SetAppTheme(0);
            F<RadioButton>("SetThemeLight").Click += (s, e) => core.SetAppTheme(1);
            F<RadioButton>("SetThemeDark").Click += (s, e) => core.SetAppTheme(2);
            F<CheckBox>("SetStartup").Click += (s, e) =>
            {
                if (!core.SetAutoStart(F<CheckBox>("SetStartup").IsChecked == true)) SyncSettings();
            };
            F<CheckBox>("SetNotify").Click += (s, e) => { st.Notify = F<CheckBox>("SetNotify").IsChecked == true; st.Save(); };

            // about
            F<Button>("CreditGitHub").Click += (s, e) => Open(Credits.ProfileUrl);
        }

        /// <summary>Puts every setting control in the state of the current settings.</summary>
        public void SyncSettings()
        {
            var s = core.Settings;
            F<CheckBox>("SetShow").IsChecked = s.ShowWidget;
            F<CheckBox>("SetLock").IsChecked = s.LockPosition;
            F<RadioButton>("SetPosLeft").IsChecked = s.PositionLeft;
            F<RadioButton>("SetPosRight").IsChecked = !s.PositionLeft;
            F<RadioButton>("SetUnitsBytes").IsChecked = !s.UseBits;
            F<RadioButton>("SetUnitsBits").IsChecked = s.UseBits;
            F<RadioButton>("SetColorAuto").IsChecked = s.TextColor == 0;
            F<RadioButton>("SetColorWhite").IsChecked = s.TextColor == 1;
            F<RadioButton>("SetColorBlack").IsChecked = s.TextColor == 2;
            F<RadioButton>("SetSizeSmall").IsChecked = s.FontScale < 0.97f;
            F<RadioButton>("SetSizeClock").IsChecked = s.FontScale >= 0.97f && s.FontScale <= 1.03f;
            F<RadioButton>("SetSizeLarge").IsChecked = s.FontScale > 1.03f;
            F<CheckBox>("SetArrows").IsChecked = s.ColoredArrows;
            F<RadioButton>("SetThemeSystem").IsChecked = s.AppTheme == 0;
            F<RadioButton>("SetThemeLight").IsChecked = s.AppTheme == 1;
            F<RadioButton>("SetThemeDark").IsChecked = s.AppTheme == 2;
            F<CheckBox>("SetStartup").IsChecked = s.AutoStart && Installer.TaskExistsCached();
            F<CheckBox>("SetNotify").IsChecked = s.Notify;
            F<CheckBox>("AutoSwitchToggle").IsChecked = s.AutoSwitch;
            F<Border>("AdminBar").Visibility = Util.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        }

        // ------------------------------------------------------------------ live data

        public void Refresh()
        {
            if (!Win.IsVisible) return;
            bool bits = core.Settings.UseBits;
            var m = core.Monitor;
            var act = core.ActiveAdapter();

            if (page == "dashboard")
            {
                float[] hd, hu;
                lock (m.Sync) { hd = (float[])m.HistoryDown.Clone(); hu = (float[])m.HistoryUp.Clone(); }
                F<TextBlock>("DashDown").Text = Util.FormatSpeed(m.TotalDown, bits);
                F<TextBlock>("DashUp").Text = Util.FormatSpeed(m.TotalUp, bits);
                F<TextBlock>("DashDownPeak").Text = "Peak " + Util.FormatSpeed(hd.Max(), bits) + "  ·  last minute";
                F<TextBlock>("DashUpPeak").Text = "Peak " + Util.FormatSpeed(hu.Max(), bits) + "  ·  last minute";
                graph.SetData(hd, hu, bits);
                F<TextBlock>("DashSessDown").Text = Util.FormatBytes(m.SessionRx);
                F<TextBlock>("DashSessUp").Text = Util.FormatBytes(m.SessionTx);

                AdapterInfo health = act == null ? null : core.OrderedAdapters().FirstOrDefault(a => a.Id == act.Id);
                F<TextBlock>("DashSub").Text = act == null ? "No internet connection right now"
                    : "Connected to the internet via " + act.Name + "  ·  " + act.Kind;
                F<TextBlock>("DashPing").Text = health != null && health.LatencyMs >= 0 ? health.LatencyMs + " ms" : "-";
                F<TextBlock>("DashConn").Text = act == null ? "Not connected" : act.Name + "  ·  " + act.Kind;
                F<TextBlock>("DashConnIcon").Text = Glyphs.ForKind(act == null ? "" : act.Kind);

                if (logVersion != core.LogVersion)
                {
                    logVersion = core.LogVersion;
                    dashLog.Clear();
                    foreach (var l in core.Logs.Take(6)) dashLog.Add(l);
                }
            }
            else if (page == "connections")
            {
                RefreshConnections(act, bits);
            }
            else if (page == "combined" && combined != null)
            {
                combined.Refresh();
            }
        }

        void RefreshConnections(AdapterInfo active, bool bits)
        {
            var list = core.OrderedAdapters();
            string key = string.Join("|", list.Select(a => a.Id));
            if (key != connKey)
            {
                conns.Clear();
                foreach (var a in list) conns.Add(new ConnVM { Id = a.Id });
                connKey = key;
            }
            for (int i = 0; i < list.Count && i < conns.Count; i++)
            {
                var a = list[i];
                var vm = conns[i];
                bool inUse = active != null && active.Id == a.Id;
                vm.Rank = (i + 1).ToString();
                vm.Icon = Glyphs.ForKind(a.Kind);
                vm.Name = a.Name;
                vm.IsUp = a.IsUp;
                vm.CanUp = i > 0;
                vm.CanDown = i < list.Count - 1;
                vm.IconOpacity = a.IsUp ? 1 : 0.45;
                if (!a.IsUp) { vm.Status = "Disconnected"; vm.PillBg = B("ControlBrush"); vm.PillFg = B("MutedBrush"); }
                else if (a.InternetOk == false) { vm.Status = "No internet"; vm.PillBg = B("WarnSoftBrush"); vm.PillFg = B("DangerBrush"); }
                else if (inUse) { vm.Status = "In use"; vm.PillBg = B("AccentSoftBrush"); vm.PillFg = B("AccentBrush"); }
                else { vm.Status = "Connected"; vm.PillBg = B("GoodSoftBrush"); vm.PillFg = B("GoodBrush"); }
                vm.Detail = a.Kind + (a.IsUp && a.LatencyMs >= 0 ? "  ·  " + a.LatencyMs + " ms" : "");
                vm.Down = a.IsUp ? Util.FormatSpeed(a.DownBps, bits) : "-";
                vm.Up = a.IsUp ? Util.FormatSpeed(a.UpBps, bits) : "-";
            }
            F<TextBlock>("SwitchStatus").Text = core.Settings.AutoSwitch
                ? core.Switcher.Status
                : "Off - Windows decides which connection to use.";
            F<CheckBox>("AutoSwitchToggle").IsChecked = core.Settings.AutoSwitch;
        }

        // ------------------------------------------------------------------ speed history

        void LoadHistory()
        {
            history.Clear();
            foreach (var h in SpeedHistory.Load(100)) history.Add(h);
            F<TextBlock>("HistEmpty").Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void Ui(Action a)
        {
            try { Win.Dispatcher.BeginInvoke(a); } catch { }
        }

        // ------------------------------------------------------------------ credits

        void LoadCredits()
        {
            var cached = Credits.LoadCached();
            ShowProfile(cached);
            var bytes = Credits.LoadCachedAvatar();
            if (bytes != null) try { SetAvatar(FromBytes(bytes)); } catch { }
            Task.Run(() => { try { var p = Credits.Fetch(); Ui(() => ShowProfile(p)); } catch { } });
            Task.Run(() =>
            {
                try { var img = FromBytes(Credits.FetchAvatar(cached.AvatarUrl)); Ui(() => SetAvatar(img)); } catch { }
            });
        }

        void SetAvatar(ImageSource img)
        {
            F<Ellipse>("AvatarEllipse").Fill = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            F<TextBlock>("AvatarInitials").Visibility = Visibility.Collapsed;
        }

        void ShowProfile(Credits.Profile p)
        {
            profile = p;
            F<TextBlock>("CreditName").Text = p.Name;
            F<TextBlock>("CreditLocation").Text = Credits.Location;
            F<TextBlock>("CreditCompany").Text = p.Company;
            F<FrameworkElement>("CreditCompanyRow").Visibility = p.Company.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            F<Button>("CreditGitHub").Content = "github.com/" + Credits.GitHubUser;
            var parts = p.Name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            F<TextBlock>("AvatarInitials").Text = string.Concat(parts.Take(2).Select(x => char.ToUpperInvariant(x[0])));
        }
    }
}
