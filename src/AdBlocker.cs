using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NetSpeedMonitor
{
    /// <summary>
    /// System-wide ad blocking through the Windows hosts file: blocked domains resolve to 0.0.0.0
    /// for every browser and app. Only our own marked section of the hosts file is ever changed.
    /// </summary>
    internal static class AdBlocker
    {
        public const string FullListUrl = "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts";
        const string Begin = "# >>> NetSpeed Monitor ad blocker - managed automatically, do not edit >>>";
        const string End = "# <<< NetSpeed Monitor ad blocker <<<";

        static readonly Regex DomainRx = new Regex(@"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$", RegexOptions.IgnoreCase);

        // Never blocked: Windows/Microsoft services (Defender flags hosts changes for these) and what this app needs.
        static readonly string[] Protected = {
            "microsoft.com", "windows.com", "windowsupdate.com", "msftncsi.com", "msftconnecttest.com", "live.com",
            "office.com", "office.net", "msn.com", "bing.com", "skype.com", "xbox.com", "azure.com", "azureedge.net",
            "cloudflare.com", "github.com", "githubusercontent.com", "localhost" };

        public static string HostsPath { get { return Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts"); } }
        static string Dir { get { return AppSettings.DataDir; } }
        static string FullListFile { get { return Path.Combine(Dir, "adblock-full.txt"); } }
        static string CustomFile { get { return Path.Combine(Dir, "adblock-custom.txt"); } }
        static string AllowFile { get { return Path.Combine(Dir, "adblock-allow.txt"); } }
        static string BackupFile { get { return Path.Combine(Dir, "hosts.backup"); } }

        /// <summary>Small built-in list (works offline). Hosts files match exact names, so common sub-domains are listed.</summary>
        public static readonly string[] BasicList = {
            "doubleclick.net", "ad.doubleclick.net", "static.doubleclick.net", "stats.g.doubleclick.net", "cm.g.doubleclick.net",
            "googleads.g.doubleclick.net", "pubads.g.doubleclick.net", "securepubads.g.doubleclick.net", "www.googleadservices.com",
            "googleadservices.com", "partner.googleadservices.com", "pagead2.googlesyndication.com", "tpc.googlesyndication.com",
            "googlesyndication.com", "adservice.google.com", "www.googletagservices.com", "googletagservices.com",
            "google-analytics.com", "www.google-analytics.com", "ssl.google-analytics.com", "region1.google-analytics.com",
            "adnxs.com", "ib.adnxs.com", "secure.adnxs.com", "acdn.adnxs.com", "criteo.com", "criteo.net", "static.criteo.net",
            "bidder.criteo.com", "dis.criteo.com", "taboola.com", "cdn.taboola.com", "trc.taboola.com", "nr.taboola.com",
            "outbrain.com", "widgets.outbrain.com", "log.outbrain.com", "amplify.outbrain.com", "scorecardresearch.com",
            "sb.scorecardresearch.com", "b.scorecardresearch.com", "quantserve.com", "pixel.quantserve.com", "secure.quantserve.com",
            "adsrvr.org", "match.adsrvr.org", "insight.adsrvr.org", "rubiconproject.com", "fastlane.rubiconproject.com",
            "pixel.rubiconproject.com", "pubmatic.com", "ads.pubmatic.com", "image6.pubmatic.com", "openx.net", "us-u.openx.net",
            "casalemedia.com", "as.casalemedia.com", "moatads.com", "z.moatads.com", "px.moatads.com", "amazon-adsystem.com",
            "aax.amazon-adsystem.com", "c.amazon-adsystem.com", "s.amazon-adsystem.com", "ads.yahoo.com", "analytics.yahoo.com",
            "advertising.com", "media.net", "contextual.media.net", "static.media.net", "adform.net", "track.adform.net",
            "smartadserver.com", "www.smartadserver.com", "teads.tv", "a.teads.tv", "t.teads.tv", "3lift.com", "eb2.3lift.com",
            "tlx.3lift.com", "sharethrough.com", "bidswitch.net", "x.bidswitch.net", "mathtag.com", "pixel.mathtag.com",
            "adroll.com", "d.adroll.com", "s.adroll.com", "hotjar.com", "static.hotjar.com", "script.hotjar.com", "vars.hotjar.com",
            "popads.net", "propellerads.com", "exoclick.com", "main.exoclick.com", "adcash.com", "revcontent.com", "mgid.com",
            "servicer.mgid.com", "jsc.mgid.com", "inmobi.com", "ads.inmobi.com", "applovin.com", "a.applovin.com", "d.applovin.com",
            "ads.mopub.com", "unityads.unity3d.com", "auction.unityads.unity3d.com", "pixel.facebook.com", "an.facebook.com",
            "ads.linkedin.com", "px.ads.linkedin.com", "analytics.twitter.com", "ads-api.twitter.com", "static.ads-twitter.com",
            "ads.pinterest.com", "ct.pinterest.com", "analytics.tiktok.com", "ads.tiktok.com", "business-api.tiktok.com",
            "adsafeprotected.com", "pixel.adsafeprotected.com", "static.adsafeprotected.com", "doubleverify.com", "cdn.doubleverify.com",
            "tps.doubleverify.com", "serving-sys.com", "bs.serving-sys.com", "zedo.com", "yieldmo.com", "ads.yieldmo.com",
            "adcolony.com", "ads30.adcolony.com", "chartboost.com", "live.chartboost.com", "vungle.com", "ads.vungle.com",
            "startappservice.com", "smaato.net", "rtb.smaato.net", "mixpanel.com", "api.mixpanel.com", "cdn.mxpnl.com",
            "adjust.com", "app.adjust.com", "appsflyer.com", "t.appsflyer.com",
            "clarity.ms", "c.clarity.ms", "an.yandex.ru", "mc.yandex.ru", "adfox.ru", "ads.adfox.ru"
        };

        public class Status
        {
            public bool Active;          // our section is in the hosts file
            public int Count;            // number of blocked domains in it
            public DateTime FullListDate = DateTime.MinValue;
            public int FullListCount;
        }

        // ------------------------------------------------------------ user lists

        public static List<string> Custom() { return ReadList(CustomFile); }
        public static List<string> Allowed() { return ReadList(AllowFile); }

        static List<string> ReadList(string f)
        {
            try { return File.Exists(f) ? File.ReadAllLines(f).Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0).Distinct().ToList() : new List<string>(); }
            catch { return new List<string>(); }
        }

        static void WriteList(string f, IEnumerable<string> items)
        {
            File.WriteAllLines(f, items.Distinct().OrderBy(x => x).ToArray());
        }

        /// <summary>Accepts "example.com", "https://www.example.com/page" etc. Returns the bare host or null.</summary>
        public static string Normalize(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            string s = input.Trim().ToLowerInvariant();
            int p = s.IndexOf("://");
            if (p >= 0) s = s.Substring(p + 3);
            int slash = s.IndexOfAny(new[] { '/', '?', '#', ':' });
            if (slash >= 0) s = s.Substring(0, slash);
            s = s.Trim('.');
            return DomainRx.IsMatch(s) ? s : null;
        }

        static bool IsProtected(string d)
        {
            foreach (var p in Protected)
                if (d == p || d.EndsWith("." + p)) return true;
            return false;
        }

        /// <summary>Adds a domain (and its www. variant) to My blocked domains.</summary>
        public static void AddCustom(string domain)
        {
            var l = Custom();
            l.Add(domain);
            if (!domain.StartsWith("www.")) l.Add("www." + domain);
            WriteList(CustomFile, l);
        }

        public static void RemoveCustom(string domain)
        {
            WriteList(CustomFile, Custom().Where(d => d != domain && d != "www." + domain));
        }

        public static void AddAllowed(string domain)
        {
            var l = Allowed();
            l.Add(domain);
            if (!domain.StartsWith("www.")) l.Add("www." + domain);
            WriteList(AllowFile, l);
        }

        public static void RemoveAllowed(string domain)
        {
            WriteList(AllowFile, Allowed().Where(d => d != domain && d != "www." + domain));
        }

        // ------------------------------------------------------------ full list

        /// <summary>Downloads the StevenBlack unified hosts list (ads + malware). Returns the number of domains.</summary>
        public static int DownloadFullList()
        {
            byte[] data = FastHttp.Get(FullListUrl, 60000);
            var domains = new List<string>();
            using (var r = new StringReader(Encoding.UTF8.GetString(data)))
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (!line.StartsWith("0.0.0.0 ")) continue;
                    string d = line.Substring(8).Split(new[] { ' ', '\t', '#' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (d == null || d == "0.0.0.0") continue;
                    d = d.ToLowerInvariant();
                    if (DomainRx.IsMatch(d)) domains.Add(d);
                }
            }
            if (domains.Count < 1000) throw new Exception("The downloaded list looks incomplete");
            File.WriteAllLines(FullListFile, domains.Distinct().ToArray());
            return domains.Count;
        }

        public static Status GetStatus()
        {
            var st = new Status();
            try
            {
                if (File.Exists(FullListFile))
                {
                    st.FullListDate = File.GetLastWriteTime(FullListFile);
                    st.FullListCount = File.ReadLines(FullListFile).Count();
                }
                bool inside = false;
                foreach (var line in File.ReadLines(HostsPath))
                {
                    if (line == Begin) { inside = true; st.Active = true; continue; }
                    if (line == End) { inside = false; continue; }
                    if (inside && line.StartsWith("0.0.0.0 ")) st.Count++;
                }
            }
            catch { }
            return st;
        }

        // ------------------------------------------------------------ hosts file

        /// <summary>Writes (or removes when enabled = false) our section of the hosts file. Needs administrator rights.</summary>
        public static int Apply(bool enabled, bool fullList)
        {
            var domains = new HashSet<string>();
            if (enabled)
            {
                IEnumerable<string> list = BasicList;
                if (fullList && File.Exists(FullListFile)) list = list.Concat(File.ReadLines(FullListFile));
                foreach (var d in list.Concat(Custom())) domains.Add(d.ToLowerInvariant());
                foreach (var a in Allowed()) domains.Remove(a);
                domains.RemoveWhere(d => IsProtected(d) || !DomainRx.IsMatch(d));
            }

            string path = HostsPath;
            string[] existing = File.Exists(path) ? File.ReadAllLines(path) : new string[0];
            if (!File.Exists(BackupFile)) { try { File.WriteAllLines(BackupFile, existing); } catch { } }

            // Keep everything that is not ours.
            var kept = new List<string>();
            bool inside = false;
            foreach (var line in existing)
            {
                if (line == Begin) { inside = true; continue; }
                if (line == End) { inside = false; continue; }
                if (!inside) kept.Add(line);
            }
            while (kept.Count > 0 && kept[kept.Count - 1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);

            var sb = new StringBuilder();
            foreach (var l in kept) sb.Append(l).Append("\r\n");
            if (domains.Count > 0)
            {
                sb.Append("\r\n").Append(Begin).Append("\r\n");
                foreach (var d in domains.OrderBy(x => x)) sb.Append("0.0.0.0 ").Append(d).Append("\r\n");
                sb.Append(End).Append("\r\n");
            }

            // Write via a temp file so the hosts file is never left half-written.
            string tmp = path + ".nsm-tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Util.RunHidden(Util.SystemTool("ipconfig.exe"), "/flushdns", 10000);
            return domains.Count;
        }

        /// <summary>Used by the uninstaller.</summary>
        public static void RemoveAll()
        {
            try { if (GetStatus().Active) Apply(false, false); } catch { }
        }
    }
}
