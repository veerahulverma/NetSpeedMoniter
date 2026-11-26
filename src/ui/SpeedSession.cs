using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace NetSpeedMonitor
{
    /// <summary>Loads a window from embedded XAML, inserting the shared styles (Styles.xaml).</summary>
    internal static class Xaml
    {
        static string Text(string name)
        {
            using (var s = typeof(Xaml).Assembly.GetManifestResourceStream(name))
            using (var r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd();
        }

        public static Window LoadWindow(string name)
        {
            string xaml = Text(name).Replace("<!--SHARED-->", Text("Styles.xaml"));
            var w = (Window)XamlReader.Parse(xaml);
            System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(w);
            return w;
        }
    }

    // ======================================================================= one test, shown in several views

    /// <summary>
    /// The current speed test. The full app's Speed test page and the compact taskbar flyout both
    /// display this same session, so a running test continues when you switch between them.
    /// </summary>
    internal class SpeedSession
    {
        readonly AppCore core;
        readonly Dispatcher disp;
        CancellationTokenSource cts;

        public List<SpeedTestResult> Results = new List<SpeedTestResult>();
        public bool Testing, Stopping;
        public string BestId;
        public DateTime LastFinished = DateTime.MinValue;
        // gauge state
        public TestPhase Phase;
        public double Value, Fraction;
        public bool Active, Final;
        public string Message, Caption = "";

        public event Action Updated;

        public SpeedSession(AppCore core)
        {
            this.core = core;
            disp = Dispatcher.CurrentDispatcher;
            Prepare();
        }

        void Raise() { var h = Updated; if (h != null) h(); }
        void Ui(Action a) { try { disp.BeginInvoke(a); } catch { } }

        /// <summary>Builds an empty result row for every connected network.</summary>
        public void Prepare()
        {
            if (Testing) return;
            var ad = core.OrderedAdapters().Where(a => a.IsUp && a.HasGateway && a.IPv4 != null).ToList();
            Results = ad.Select(a => new SpeedTestResult { Id = a.Id, Name = a.Name, Kind = a.Kind, Local = a.IPv4 }).ToList();
            if (Results.Count == 0)
                Results.Add(new SpeedTestResult { Id = "", Name = "Default connection", Kind = "Windows chooses", Local = null });
            // Combined internet: one more test that uses every connection at the same time.
            if (core.Settings.CombinedOn && ad.Count > 1)
                Results.Add(new SpeedTestResult { Id = "combined", Name = "Combined (all connections)", Kind = "Combined", Locals = ad.Select(a => a.IPv4).ToArray() });
            BestId = null;
            Active = false; Final = false; Message = null; Value = 0; Fraction = 0;
            Caption = Results.Count > 1 ? Results.Count + " connections will be tested" : Results[0].Name;
            Raise();
        }

        public void Start()
        {
            if (Testing) return;
            Prepare();
            Testing = true;
            Stopping = false;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            var items = Results;
            core.AddLog("Speed test started (" + items.Count + " connection" + (items.Count == 1 ? "" : "s") + ")");
            Raise();

            Task.Run(() =>
            {
                foreach (var r in items)
                {
                    if (token.IsCancellationRequested) break;
                    r.Running = true;
                    r.Status = "Testing...";
                    Ui(() => { Active = false; Value = 0; Caption = r.Name; Raise(); });
                    try
                    {
                        SpeedTester.Run(r, token, (ph, v, f) => Ui(() =>
                        {
                            Phase = ph; Value = v; Fraction = f; Active = true; Final = false; Message = null;
                            Raise();
                        }));
                        r.Status = "Done";
                        r.Done = true;
                    }
                    catch (OperationCanceledException) { r.Status = "Stopped"; }
                    catch (Exception ex)
                    {
                        r.Failed = true;
                        r.Status = ex.Message;
                        if (r.DownMbps == 0) r.DownMbps = -1;
                        if (r.UpMbps == 0) r.UpMbps = -1;
                    }
                    r.Running = false;
                    Ui(Raise);
                }
                Ui(Finish);
            });
        }

        public void Stop()
        {
            if (!Testing || cts == null) return;
            cts.Cancel();
            Stopping = true;
            Raise();
        }

        void Finish()
        {
            Testing = false;
            Stopping = false;
            LastFinished = DateTime.Now;
            var done = Results.Where(r => r.Done).ToList();
            var best = done.OrderByDescending(r => r.DownMbps).FirstOrDefault();
            BestId = done.Count > 1 && best != null ? best.Id : null;
            if (best != null)
            {
                Phase = TestPhase.Download; Value = best.DownMbps; Active = true; Final = true; Fraction = 1; Message = null;
                Caption = done.Count > 1 ? "Fastest: " + best.Name : best.Name;
                SpeedHistory.Add(done);
                foreach (var r in done)
                    core.AddLog(string.Format("Speed test {0}: ↓ {1:0.0} Mbps  ↑ {2:0.0} Mbps  ping {3:0} ms", r.Name, r.DownMbps, r.UpMbps, r.PingMs));
            }
            else
            {
                Message = Results.Any(r => r.Failed) ? "Test failed" : "Stopped";
                Active = false;
            }
            Raise();
        }
    }

    /// <summary>Shows a SpeedSession in one view (gauge, result rows, start button).</summary>
    internal class SpeedPresenter
    {
        readonly SpeedSession s;
        readonly SpeedGauge gauge;
        readonly ObservableCollection<SpeedVM> rows;
        readonly TextBlock startText, startIcon;
        readonly ResourceDictionary res;
        string rowKey = "";

        public SpeedPresenter(SpeedSession s, SpeedGauge gauge, ObservableCollection<SpeedVM> rows, TextBlock startText, TextBlock startIcon, ResourceDictionary res)
        {
            this.s = s; this.gauge = gauge; this.rows = rows; this.startText = startText; this.startIcon = startIcon; this.res = res;
            s.Updated += Sync;
            Sync();
        }

        Brush B(string k) { return (Brush)res[k]; }

        public void Sync()
        {
            string key = string.Join("|", s.Results.Select(r => r.Id));
            if (key != rowKey)
            {
                rows.Clear();
                foreach (var r in s.Results) rows.Add(new SpeedVM { Id = r.Id });
                rowKey = key;
            }
            for (int i = 0; i < rows.Count && i < s.Results.Count; i++)
            {
                var r = s.Results[i];
                var vm = rows[i];
                vm.Icon = Glyphs.ForKind(r.Kind);
                vm.Name = r.Name;
                vm.Status = r.Kind + "  ·  " + r.Status;
                vm.StatusBrush = r.Failed ? B("DangerBrush") : r.Running ? B("AccentBrush") : B("MutedBrush");
                vm.Border = r.Running ? B("AccentBrush") : B("CardBorderBrush");
                vm.Ping = r.PingMs < 0 ? "-" : r.PingMs.ToString("0") + " ms";
                vm.Down = r.DownMbps < 0 ? "-" : Mbps(r.DownMbps);
                vm.Up = r.UpMbps < 0 ? "-" : Mbps(r.UpMbps);
                vm.BestVis = s.BestId != null && s.BestId == r.Id ? Visibility.Visible : Visibility.Collapsed;
            }
            gauge.Sync(s);
            bool any = s.Results.Any(r => r.Done || r.Failed);
            startText.Text = s.Testing ? (s.Stopping ? "Stopping..." : "Stop") : any ? "Test again" : "Start test";
            startIcon.Text = s.Testing ? "" : any ? "" : "";
        }

        public static string Mbps(double v) { return (v >= 100 ? v.ToString("0") : v.ToString("0.0")) + " Mbps"; }
    }

    // ======================================================================= saved history

    internal class HistoryEntry
    {
        public DateTime Time;
        public string Kind;
        public double Ping, Jitter, Down, Up;
        public string Name { get; set; }   // property so the list can show it
        public string When { get { return Time.ToString("dd MMM yyyy, hh:mm tt"); } }
        public string PingText { get { return Ping < 0 ? "-" : Ping.ToString("0") + " ms"; } }
        public string DownText { get { return Down < 0 ? "-" : SpeedPresenter.Mbps(Down); } }
        public string UpText { get { return Up < 0 ? "-" : SpeedPresenter.Mbps(Up); } }
    }

    /// <summary>Every finished speed test, saved with date and time to speed-history.csv (opens in Excel).</summary>
    internal static class SpeedHistory
    {
        const string Header = "Date,Time,Connection,Type,Ping (ms),Jitter (ms),Download (Mbps),Upload (Mbps)";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public static event Action Changed;

        public static string FilePath { get { return Path.Combine(AppSettings.DataDir, "speed-history.csv"); } }

        static string Q(string s) { return "\"" + (s ?? "").Replace("\"", "\"\"") + "\""; }
        static string N(double v) { return v < 0 ? "" : v.ToString("0.0", Inv); }

        public static void Add(IEnumerable<SpeedTestResult> done)
        {
            try
            {
                var now = DateTime.Now;
                var lines = new List<string>();
                if (File.Exists(FilePath)) lines.AddRange(File.ReadAllLines(FilePath).Skip(1));
                foreach (var r in done)
                    lines.Add(string.Join(",", now.ToString("yyyy-MM-dd", Inv), now.ToString("HH:mm:ss", Inv), Q(r.Name), Q(r.Kind),
                        N(r.PingMs), N(r.JitterMs), N(r.DownMbps), N(r.UpMbps)));
                if (lines.Count > 2000) lines = lines.Skip(lines.Count - 2000).ToList();
                File.WriteAllLines(FilePath, new[] { Header }.Concat(lines), Encoding.UTF8);
            }
            catch { }
            var h = Changed;
            if (h != null) h();
        }

        public static void Clear()
        {
            try { File.Delete(FilePath); } catch { }
            var h = Changed;
            if (h != null) h();
        }

        /// <summary>Newest first.</summary>
        public static List<HistoryEntry> Load(int max)
        {
            var list = new List<HistoryEntry>();
            try
            {
                if (!File.Exists(FilePath)) return list;
                foreach (var line in File.ReadAllLines(FilePath).Skip(1).Reverse().Take(max))
                {
                    var f = SplitCsv(line);
                    if (f.Count < 8) continue;
                    DateTime t;
                    if (!DateTime.TryParseExact(f[0] + " " + f[1], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out t)) continue;
                    list.Add(new HistoryEntry { Time = t, Name = f[2], Kind = f[3], Ping = D(f[4]), Jitter = D(f[5]), Down = D(f[6]), Up = D(f[7]) });
                }
            }
            catch { }
            return list;
        }

        static double D(string s) { double v; return double.TryParse(s, NumberStyles.Float, Inv, out v) ? v : -1; }

        static List<string> SplitCsv(string line)
        {
            var r = new List<string>();
            var sb = new StringBuilder();
            bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (q)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else if (c == '"') q = false;
                    else sb.Append(c);
                }
                else if (c == '"') q = true;
                else if (c == ',') { r.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            r.Add(sb.ToString());
            return r;
        }
    }
}
