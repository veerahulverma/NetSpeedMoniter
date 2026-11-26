using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetSpeedMonitor
{
    /// <summary>
    /// "Combined internet": a local load-balancing proxy. Every new connection a browser or app opens is
    /// sent over the least busy network that has working internet, so web pages and multi-connection
    /// downloads use all connections at the same time. If a network fails, new connections use another.
    /// Windows is pointed at it with a PAC file that falls back to DIRECT, so if the app is not running
    /// the internet keeps working normally.
    /// </summary>
    internal class CombinedProxy
    {
        public class Link
        {
            public string Id, Name, Kind;
            public IPAddress Local;
            public double Weight = 1;
            public bool Usable;
            public int Active;           // open connections right now
            public long Bytes;           // total bytes through this link
            public long Total;           // total connections handled
            public long LastOkTicks;     // last time a connection on this network worked (connect or data)
            public double Bps;           // bytes/s (updated every second)
            long lastBytes;
            public void Tick(double secs)
            {
                long b = Interlocked.Read(ref Bytes);
                Bps = (b - lastBytes) / Math.Max(0.2, secs);
                lastBytes = b;
            }
        }

        TcpListener listener;
        CancellationTokenSource cts;
        public int Port { get; private set; }
        public bool Running { get; private set; }
        public bool Sticky = true;            // keep each website on one connection
        /// <summary>When set and connected: connections go through the user's bonding server (one IP, all networks).</summary>
        public volatile BondClient Bond;
        public int BondedActive;
        public long BondedBytes;
        readonly object sync = new object();
        Dictionary<string, Link> links = new Dictionary<string, Link>();
        readonly ConcurrentDictionary<string, KeyValuePair<string, DateTime>> stickyMap = new ConcurrentDictionary<string, KeyValuePair<string, DateTime>>();
        readonly ConcurrentDictionary<string, KeyValuePair<IPAddress[], DateTime>> dnsCache = new ConcurrentDictionary<string, KeyValuePair<IPAddress[], DateTime>>();
        readonly ConcurrentDictionary<Socket, bool> open = new ConcurrentDictionary<Socket, bool>();
        DateTime lastTick = DateTime.Now;
        int rr;

        public List<Link> Links { get { lock (sync) return links.Values.ToList(); } }
        public int UsableCount { get { lock (sync) return links.Values.Count(l => l.Usable); } }

        // ------------------------------------------------------------ start / stop

        public void Start()
        {
            if (Running) return;
            for (int p = 47120; p < 47160; p++)
            {
                try
                {
                    listener = new TcpListener(IPAddress.Loopback, p);
                    listener.Start(512);
                    Port = p;
                    break;
                }
                catch { listener = null; }
            }
            if (listener == null) throw new Exception("No free local port for Combined internet");
            cts = new CancellationTokenSource();
            Running = true;
            Task.Run(() => AcceptLoop(cts.Token));
        }

        public void Stop()
        {
            if (!Running) return;
            Running = false;
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            foreach (var s in open.Keys) { try { s.Close(); } catch { } }
            open.Clear();
        }

        async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient c = null;
                try { c = await listener.AcceptTcpClientAsync(); }
                catch { if (ct.IsCancellationRequested) return; }
                if (c == null) { await Task.Delay(50); continue; }
                var t = Handle(c);   // fire and forget
            }
        }

        /// <summary>Called every second with the current adapters (health comes from the auto-switch checker).</summary>
        public void UpdateLinks(IEnumerable<AdapterInfo> adapters, Func<string, double> weightFor)
        {
            double secs = (DateTime.Now - lastTick).TotalSeconds;
            lastTick = DateTime.Now;
            lock (sync)
            {
                var next = new Dictionary<string, Link>();
                foreach (var a in adapters)
                {
                    Link l;
                    if (!links.TryGetValue(a.Id, out l)) l = new Link { Id = a.Id };
                    l.Name = a.Name;
                    l.Kind = a.Kind;
                    l.Local = a.IPv4;
                    // Tolerant health: one slow check must not drop a network. It is only left out after
                    // 3 failed checks in a row, and never while connections through it are working.
                    bool recentlyWorking = (DateTime.Now.Ticks - Interlocked.Read(ref l.LastOkTicks)) < TimeSpan.FromSeconds(20).Ticks;
                    bool healthy = a.InternetOk == true || (a.EverOk && a.FailStreak < 3) || recentlyWorking;
                    l.Usable = a.IsUp && a.HasGateway && a.IPv4 != null && healthy;
                    l.Weight = Math.Max(0.1, weightFor(a.Id));
                    l.Tick(secs);
                    next[a.Id] = l;
                }
                links = next;
            }
        }

        // ------------------------------------------------------------ choosing a network

        /// <summary>Networks to try for a destination, best first.</summary>
        List<Link> Candidates(string host)
        {
            List<Link> usable;
            lock (sync) usable = links.Values.Where(l => l.Usable).ToList();
            if (usable.Count == 0) return usable;
            // least busy relative to its speed; round-robin breaks ties
            int start = Interlocked.Increment(ref rr);
            var ordered = usable.Select((l, i) => new { l, i })
                .OrderBy(x => (x.l.Active + 1) / x.l.Weight)
                .ThenBy(x => (x.i + start) % usable.Count)
                .Select(x => x.l).ToList();
            if (Sticky && host != null && !IsBoosted(host))
            {
                // Pin the whole website (www.bank.com, login.bank.com, api.bank.com -> bank.com) to one network.
                // AddOrUpdate makes the choice atomic, so connections opened at the same instant agree.
                string site = SiteKey(host);
                var usableIds = new HashSet<string>(usable.Select(l => l.Id));
                string best = ordered[0].Id;
                var pin = stickyMap.AddOrUpdate(site,
                    k => new KeyValuePair<string, DateTime>(best, DateTime.Now),
                    (k, old) => usableIds.Contains(old.Key) && (DateTime.Now - old.Value).TotalHours < PinHours
                        ? new KeyValuePair<string, DateTime>(old.Key, DateTime.Now)     // keep it (and refresh)
                        : new KeyValuePair<string, DateTime>(best, DateTime.Now));     // pinned network went away
                var keep = ordered.FirstOrDefault(l => l.Id == pin.Key);
                if (keep != null) { ordered.Remove(keep); ordered.Insert(0, keep); }
            }
            return ordered;
        }

        /// <summary>A website stays on its network for this long after it was last used.</summary>
        const double PinHours = 12;

        // Domain endings with two parts, so "netbanking.hdfcbank.co.in" -> "hdfcbank.co.in", not "co.in".
        static readonly HashSet<string> TwoPartSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "co.in", "net.in", "org.in", "gov.in", "ac.in", "edu.in", "res.in", "firm.in", "gen.in", "ind.in", "nic.in",
            "co.uk", "org.uk", "ac.uk", "gov.uk", "me.uk", "com.au", "net.au", "org.au", "edu.au", "gov.au",
            "co.jp", "ne.jp", "or.jp", "com.br", "com.cn", "com.sg", "com.my", "co.nz", "co.za", "com.mx", "com.tr",
            "com.sa", "com.pk", "com.bd", "com.np", "co.id", "com.hk", "com.tw", "co.kr", "com.ar", "com.eg", "com.ng",
            "github.io", "blogspot.com", "herokuapp.com", "vercel.app", "netlify.app", "pages.dev", "web.app",
            "firebaseapp.com", "cloudfront.net", "azurewebsites.net", "appspot.com"
        };

        /// <summary>The website a host name belongs to (its registrable domain), e.g. login.bank.co.in -> bank.co.in.</summary>
        public static string SiteKey(string host)
        {
            host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return host;
            var parts = host.Split('.');
            if (parts.Length <= 2) return host;
            string last2 = parts[parts.Length - 2] + "." + parts[parts.Length - 1];
            return TwoPartSuffixes.Contains(last2) ? parts[parts.Length - 3] + "." + last2 : last2;
        }

        // ------------------------------------------------------------ sites that never use combining

        static string BypassFile { get { return Path.Combine(AppSettings.DataDir, "combined-bypass.txt"); } }

        /// <summary>Banks, payments and trading sites that commonly sign you out when your IP address changes.</summary>
        public static readonly string[] DefaultBypass =
        {
            "onlinesbi.sbi", "sbi.co.in", "sbi", "hdfcbank.com", "icicibank.com", "axisbank.com", "kotak.com",
            "pnbindia.in", "bankofbaroda.in", "canarabank.com", "unionbankofindia.co.in", "yesbank.in",
            "idfcfirstbank.com", "indusind.com", "aubank.in", "paytm.com", "phonepe.com", "npci.org.in",
            "razorpay.com", "billdesk.com", "payu.in", "ccavenue.com", "paypal.com", "stripe.com",
            "zerodha.com", "groww.in", "upstox.com", "angelone.in", "incometax.gov.in", "uidai.gov.in"
        };

        HashSet<string> bypass;

        public List<string> BypassList()
        {
            if (bypass == null) LoadBypass();
            lock (sync) return bypass.OrderBy(x => x).ToList();
        }

        void LoadBypass()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(BypassFile))
                    foreach (var l in File.ReadAllLines(BypassFile)) { var d = l.Trim().ToLowerInvariant(); if (d.Length > 0) set.Add(d); }
                else foreach (var d in DefaultBypass) set.Add(d);
            }
            catch { foreach (var d in DefaultBypass) set.Add(d); }
            lock (sync) bypass = set;
        }

        public void SetBypass(IEnumerable<string> domains)
        {
            var set = new HashSet<string>(domains.Select(d => d.Trim().ToLowerInvariant()).Where(d => d.Length > 0), StringComparer.OrdinalIgnoreCase);
            try { File.WriteAllLines(BypassFile, set.OrderBy(x => x).ToArray()); } catch { }
            lock (sync) bypass = set;
        }

        // ------------------------------------------------------------ speed boost sites

        static string BoostFile { get { return Path.Combine(AppSettings.DataDir, "combined-boost.txt"); } }

        /// <summary>Speed-test services: every connection is spread over all networks even when websites are pinned.</summary>
        public static readonly string[] DefaultBoost = { "speedtest.net", "ooklaserver.net", "speed.cloudflare.com" };

        HashSet<string> boost;

        public List<string> BoostList()
        {
            if (boost == null) LoadBoost();
            lock (sync) return boost.OrderBy(x => x).ToList();
        }

        void LoadBoost()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(BoostFile))
                    foreach (var l in File.ReadAllLines(BoostFile)) { var d = l.Trim().ToLowerInvariant(); if (d.Length > 0) set.Add(d); }
                else foreach (var d in DefaultBoost) set.Add(d);
            }
            catch { foreach (var d in DefaultBoost) set.Add(d); }
            lock (sync) boost = set;
        }

        public void SetBoost(IEnumerable<string> domains)
        {
            var set = new HashSet<string>(domains.Select(d => d.Trim().ToLowerInvariant()).Where(d => d.Length > 0), StringComparer.OrdinalIgnoreCase);
            try { File.WriteAllLines(BoostFile, set.OrderBy(x => x).ToArray()); } catch { }
            lock (sync) boost = set;
        }

        /// <summary>True if every connection to this host should be spread over all networks.</summary>
        public bool IsBoosted(string host)
        {
            if (boost == null) LoadBoost();
            host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
            lock (sync)
                foreach (var d in boost)
                    if (host == d || host.EndsWith("." + d)) return true;
            return false;
        }

        /// <summary>True if the host is (a sub-domain of) a site in the never-combine list.</summary>
        public bool IsBypassed(string host)
        {
            if (bypass == null) LoadBypass();
            host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
            lock (sync)
                foreach (var d in bypass)
                    if (host == d || host.EndsWith("." + d)) return true;
            return false;
        }

        async Task<IPAddress[]> Resolve(string host)
        {
            IPAddress ip;
            if (IPAddress.TryParse(host.Trim('[', ']'), out ip)) return new[] { ip };
            KeyValuePair<IPAddress[], DateTime> c;
            if (dnsCache.TryGetValue(host, out c) && (DateTime.Now - c.Value).TotalSeconds < 120) return c.Key;
            var a = await Dns.GetHostAddressesAsync(host);
            dnsCache[host] = new KeyValuePair<IPAddress[], DateTime>(a, DateTime.Now);
            return a;
        }

        /// <summary>Connects to host:port over the best network (falls over to the next one on failure).</summary>
        async Task<Tuple<Socket, Link>> Dial(string host, int port)
        {
            var addrs = await Resolve(host);
            var v4 = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
            // Never-combine sites always use Windows' normal connection, so their IP never changes.
            var candidates = IsBypassed(host) ? new List<Link>() : Candidates(host);
            foreach (var link in candidates)
            {
                if (v4.Length == 0) break;
                // Reserve the link right away so connections arriving at the same moment spread out evenly.
                Interlocked.Increment(ref link.Active);
                try
                {
                    var s = await Task.Run(() => FastHttp.ConnectFastest(v4, port, 6000, link.Local));
                    // If the pinned network failed and another one was used, the site is now pinned there.
                    if (Sticky && !IsBoosted(host)) stickyMap[SiteKey(host)] = new KeyValuePair<string, DateTime>(link.Id, DateTime.Now);
                    Interlocked.Increment(ref link.Total);
                    Interlocked.Exchange(ref link.LastOkTicks, DateTime.Now.Ticks);
                    return Tuple.Create(s, link);
                }
                catch { Interlocked.Decrement(ref link.Active); }
            }
            // No usable network (or IPv6-only site): let Windows choose.
            var d = await Task.Run(() => FastHttp.ConnectFastest(addrs, port, 8000, null));
            return Tuple.Create(d, (Link)null);
        }

        // ------------------------------------------------------------ proxy protocol

        async Task Handle(TcpClient client)
        {
            Socket up = null;
            Link link = null;
            bool started = false;
            var cs = client.Client;
            open[cs] = true;
            try
            {
                client.NoDelay = true;
                var cstream = client.GetStream();
                // read the request head
                var head = new MemoryStream();
                var buf = new byte[16384];
                int end = -1;
                while (end < 0)
                {
                    int n = await cstream.ReadAsync(buf, 0, buf.Length);
                    if (n <= 0) return;
                    head.Write(buf, 0, n);
                    end = IndexOfHeaderEnd(head.GetBuffer(), (int)head.Length);
                    if (head.Length > 65536) return;
                }
                byte[] all = head.ToArray();
                string text = Encoding.ASCII.GetString(all, 0, end);
                string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] first = lines[0].Split(' ');
                if (first.Length < 3) return;
                string method = first[0], target = first[1];

                if (method == "GET" && target.StartsWith("/") && target.StartsWith("/nsm.pac"))
                {
                    await Write(cstream, PacResponse());
                    return;
                }

                string host;
                int port;
                byte[] forward;
                bool isConnect = method == "CONNECT";
                if (isConnect)
                {
                    SplitHostPort(target, 443, out host, out port);
                    forward = Sub(all, end + 4);   // anything the client already sent after the head
                }
                else
                {
                    Uri u;
                    if (!Uri.TryCreate(target, UriKind.Absolute, out u) || u.Scheme != "http")
                    {
                        await Write(cstream, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                        return;
                    }
                    host = u.Host; port = u.Port;
                    // origin-form request; one request per connection keeps routing simple and correct
                    var sb = new StringBuilder();
                    sb.Append(method).Append(' ').Append(u.PathAndQuery).Append(' ').Append(first[2]).Append("\r\n");
                    foreach (var l in lines.Skip(1))
                    {
                        if (l.Length == 0) continue;
                        string k = l.Split(':')[0].Trim().ToLowerInvariant();
                        if (k == "proxy-connection" || k == "connection" || k == "keep-alive" || k == "proxy-authorization") continue;
                        sb.Append(l).Append("\r\n");
                    }
                    sb.Append("Connection: close\r\n\r\n");
                    forward = Encoding.ASCII.GetBytes(sb.ToString()).Concat(Sub(all, end + 4)).ToArray();
                }

                // Bonding: one IP and the combined speed even for this single connection.
                var bond = Bond;
                if (bond != null && bond.Ready && !IsBypassed(host))
                {
                    BondStream bs = null;
                    try { bs = await bond.Open(host, port); } catch { bs = null; }   // server unreachable: normal Combined below
                    if (bs != null)
                    {
                        if (isConnect) await Write(cstream, "HTTP/1.1 200 Connection Established\r\n\r\n");
                        started = true;
                        await RelayBonded(cstream, cs, bs, forward);
                        return;
                    }
                }

                var r = await Dial(host, port);
                up = r.Item1; link = r.Item2;
                if (isConnect) await Write(cstream, "HTTP/1.1 200 Connection Established\r\n\r\n");
                started = true;

                open[up] = true;
                var ustream = new NetworkStream(up, true);
                if (forward.Length > 0) await ustream.WriteAsync(forward, 0, forward.Length);
                var t1 = Pump(cstream, ustream, link);
                var t2 = Pump(ustream, cstream, link);
                await Task.WhenAny(t1, t2);
                try { up.Shutdown(SocketShutdown.Send); } catch { }
                await Task.WhenAny(Task.WhenAll(t1, t2), Task.Delay(30000));
            }
            catch
            {
                // Could not reach the site over any network: tell the browser (synchronously; no await in catch in C# 5).
                if (!started)
                    try
                    {
                        var b = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                        client.GetStream().Write(b, 0, b.Length);
                    }
                    catch { }
            }
            finally
            {
                if (link != null && up != null) Interlocked.Decrement(ref link.Active);
                bool x;
                if (up != null) { open.TryRemove(up, out x); try { up.Close(); } catch { } }
                open.TryRemove(cs, out x);
                try { client.Close(); } catch { }
            }
        }

        /// <summary>Relays one app connection through the bonding server (pieces over all networks).</summary>
        async Task RelayBonded(NetworkStream c, Socket cs, BondStream bs, byte[] forward)
        {
            Interlocked.Increment(ref BondedActive);
            try
            {
                if (forward.Length > 0) await bs.WriteAsync(forward, 0, forward.Length);
                Task upTask = Task.Run(async () =>
                {
                    var buf = new byte[16384];
                    bool failed = false;
                    try
                    {
                        int n;
                        while ((n = await c.ReadAsync(buf, 0, buf.Length)) > 0) await bs.WriteAsync(buf, 0, n);
                    }
                    catch { failed = true; }
                    if (failed) await bs.AbortAsync(); else await bs.FinishAsync();
                });
                Task downTask = Task.Run(async () =>
                {
                    try
                    {
                        byte[] p;
                        while ((p = await bs.ReadAsync()) != null)
                        {
                            await c.WriteAsync(p, 0, p.Length);
                            Interlocked.Add(ref BondedBytes, p.Length);
                        }
                    }
                    catch { }
                    try { if (bs.WasReset) cs.Close(); else cs.Shutdown(SocketShutdown.Send); } catch { }
                });
                await Task.WhenAny(upTask, downTask);
                await Task.WhenAny(Task.WhenAll(upTask, downTask), Task.Delay(30000));
            }
            finally
            {
                bs.Done();
                Interlocked.Decrement(ref BondedActive);
            }
        }

        static async Task Pump(Stream from, Stream to, Link link)
        {
            var buf = new byte[65536];
            try
            {
                int n;
                while ((n = await from.ReadAsync(buf, 0, buf.Length)) > 0)
                {
                    await to.WriteAsync(buf, 0, n);
                    if (link != null)
                    {
                        Interlocked.Add(ref link.Bytes, n);
                        link.LastOkTicks = DateTime.Now.Ticks;
                    }
                }
            }
            catch { }
        }

        static Task Write(Stream s, string text)
        {
            var b = Encoding.ASCII.GetBytes(text);
            return s.WriteAsync(b, 0, b.Length);
        }

        static byte[] Sub(byte[] a, int from)
        {
            if (from >= a.Length) return new byte[0];
            var r = new byte[a.Length - from];
            Array.Copy(a, from, r, 0, r.Length);
            return r;
        }

        static int IndexOfHeaderEnd(byte[] b, int len)
        {
            for (int i = 3; i < len; i++)
                if (b[i] == 10 && b[i - 1] == 13 && b[i - 2] == 10 && b[i - 3] == 13) return i - 3;
            return -1;
        }

        static void SplitHostPort(string s, int def, out string host, out int port)
        {
            port = def;
            host = s;
            int c = s.LastIndexOf(':');
            if (c > 0 && s.IndexOf(']') < c)
            {
                host = s.Substring(0, c);
                int.TryParse(s.Substring(c + 1), out port);
            }
            host = host.Trim('[', ']');
        }

        string PacResponse()
        {
            // Never-combine sites (banks, payments...) go DIRECT: Windows' normal connection, stable IP.
            string list = string.Join(",", BypassList().Select(d => "\"" + d.Replace("\"", "") + "\""));
            string pac =
                "var direct = [" + list + "];\n" +
                "function FindProxyForURL(url, host) {\n" +
                "  host = host.toLowerCase();\n" +
                "  for (var i = 0; i < direct.length; i++)\n" +
                "    if (host == direct[i] || dnsDomainIs(host, \".\" + direct[i])) return \"DIRECT\";\n" +
                "  if (isPlainHostName(host) || host == \"localhost\" || shExpMatch(host, \"*.local\") ||\n" +
                "      shExpMatch(host, \"127.*\") || shExpMatch(host, \"10.*\") || shExpMatch(host, \"192.168.*\") ||\n" +
                // IPv6 literals contain ':' (Chrome turns a "[*" pattern into an invalid regex, so never use one)
                "      shExpMatch(host, \"172.16.*\") || shExpMatch(host, \"169.254.*\") || host.indexOf(\":\") >= 0)\n" +
                "    return \"DIRECT\";\n" +
                "  return \"PROXY 127.0.0.1:" + Port + "; DIRECT\";\n" +
                "}\n";
            return "HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nCache-Control: no-cache\r\n" +
                   "Content-Length: " + Encoding.ASCII.GetByteCount(pac) + "\r\nConnection: close\r\n\r\n" + pac;
        }
    }

    /// <summary>
    /// Points Windows' standard proxy setting (Settings > Network > Proxy) at the built-in balancer, for apps
    /// (WinINet) and for Windows services such as Windows Update (WinHTTP), and restores the previous settings.
    /// Never-combine sites go into Windows' own exception list so they always use the normal connection.
    /// </summary>
    internal static class SystemProxy
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        const string OldPacMarker = "/nsm.pac";
        const string Ours = "127.0.0.1:471";          // our ports are 47120-47159
        const int PROXY_TYPE_DIRECT = 1, PROXY_TYPE_PROXY = 2, PROXY_TYPE_AUTO_PROXY_URL = 4, PROXY_TYPE_AUTO_DETECT = 8;

        [StructLayout(LayoutKind.Sequential)]
        struct PerConnList { public int dwSize; public IntPtr pszConnection; public int dwOptionCount; public int dwOptionError; public IntPtr pOptions; }

        [StructLayout(LayoutKind.Explicit)]
        struct OptVal { [FieldOffset(0)] public int dw; [FieldOffset(0)] public IntPtr psz; [FieldOffset(0)] public long ft; }

        [StructLayout(LayoutKind.Sequential)]
        struct PerConnOption { public int dwOption; public OptVal Value; }

        // Unicode versions: the option list carries UTF-16 strings.
        [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "InternetSetOptionW")]
        static extern bool InternetSetOption(IntPtr h, int option, IntPtr buffer, int len);

        [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "InternetQueryOptionW")]
        static extern bool InternetQueryOption(IntPtr h, int option, IntPtr buffer, ref int len);

        [DllImport("kernel32.dll")]
        static extern IntPtr GlobalFree(IntPtr h);

        static string BackupFile { get { return Path.Combine(AppSettings.DataDir, "proxy-backup.txt"); } }

        public class Config { public int Flags = PROXY_TYPE_DIRECT | PROXY_TYPE_AUTO_DETECT; public string Server = "", Bypass = "", Pac = ""; }

        // ------------------------------------------------------------ WinINet per-connection options (option 75)

        public static Config Query()
        {
            var c = new Config();
            int n = 4, optSize = Marshal.SizeOf(typeof(PerConnOption));
            IntPtr opts = Marshal.AllocCoTaskMem(optSize * n);
            var list = new PerConnList { dwSize = Marshal.SizeOf(typeof(PerConnList)), dwOptionCount = n, pOptions = opts };
            IntPtr lp = Marshal.AllocCoTaskMem(list.dwSize);
            try
            {
                for (int i = 0; i < n; i++)
                    Marshal.StructureToPtr(new PerConnOption { dwOption = i + 1 }, IntPtr.Add(opts, i * optSize), false);
                Marshal.StructureToPtr(list, lp, false);
                int size = list.dwSize;
                if (!InternetQueryOption(IntPtr.Zero, 75, lp, ref size)) return c;
                for (int i = 0; i < n; i++)
                {
                    var o = (PerConnOption)Marshal.PtrToStructure(IntPtr.Add(opts, i * optSize), typeof(PerConnOption));
                    if (o.dwOption == 1) { c.Flags = o.Value.dw; continue; }
                    string s = o.Value.psz == IntPtr.Zero ? "" : Marshal.PtrToStringUni(o.Value.psz);
                    if (o.Value.psz != IntPtr.Zero) GlobalFree(o.Value.psz);
                    if (o.dwOption == 2) c.Server = s; else if (o.dwOption == 3) c.Bypass = s; else c.Pac = s;
                }
            }
            finally { Marshal.FreeCoTaskMem(lp); Marshal.FreeCoTaskMem(opts); }
            return c;
        }

        static bool Set(Config c)
        {
            var strings = new List<IntPtr>();
            Func<string, IntPtr> S = s => { var p = Marshal.StringToHGlobalUni(s ?? ""); strings.Add(p); return p; };
            var options = new[]
            {
                new PerConnOption { dwOption = 1, Value = new OptVal { dw = c.Flags } },
                new PerConnOption { dwOption = 2, Value = new OptVal { psz = S(c.Server) } },
                new PerConnOption { dwOption = 3, Value = new OptVal { psz = S(c.Bypass) } },
                new PerConnOption { dwOption = 4, Value = new OptVal { psz = S(c.Pac) } },
            };
            int optSize = Marshal.SizeOf(typeof(PerConnOption));
            IntPtr opts = Marshal.AllocCoTaskMem(optSize * options.Length);
            var list = new PerConnList { dwSize = Marshal.SizeOf(typeof(PerConnList)), dwOptionCount = options.Length, pOptions = opts };
            IntPtr lp = Marshal.AllocCoTaskMem(list.dwSize);
            try
            {
                for (int i = 0; i < options.Length; i++) Marshal.StructureToPtr(options[i], IntPtr.Add(opts, i * optSize), false);
                Marshal.StructureToPtr(list, lp, false);
                bool ok = InternetSetOption(IntPtr.Zero, 75, lp, list.dwSize);
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);   // INTERNET_OPTION_SETTINGS_CHANGED
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);   // INTERNET_OPTION_REFRESH
                return ok;
            }
            finally
            {
                Marshal.FreeCoTaskMem(lp);
                Marshal.FreeCoTaskMem(opts);
                foreach (var p in strings) Marshal.FreeHGlobal(p);
            }
        }

        static bool IsOurConfig(Config c)
        {
            return ((c.Flags & PROXY_TYPE_PROXY) != 0 && c.Server.StartsWith(Ours))
                || (!string.IsNullOrEmpty(c.Pac) && c.Pac.Contains(OldPacMarker));
        }

        // ------------------------------------------------------------ public API

        /// <summary>True when the user already uses another proxy (company, VPN...): we must not replace it.</summary>
        public static bool OtherProxyInUse()
        {
            var c = Query();
            if (IsOurConfig(c)) return false;
            return ((c.Flags & PROXY_TYPE_PROXY) != 0 && c.Server.Length > 0) || ((c.Flags & PROXY_TYPE_AUTO_PROXY_URL) != 0 && c.Pac.Length > 0);
        }

        public static bool IsOurs() { return IsOurConfig(Query()) || WinHttpIsOurs(); }

        /// <summary>Windows' exception list: local addresses plus every never-combine site and its sub-domains.</summary>
        static string BypassList(IEnumerable<string> never)
        {
            var parts = new List<string> { "<local>", "localhost", "127.*", "10.*", "192.168.*", "172.16.*", "172.17.*", "172.18.*",
                "172.19.*", "172.2*", "172.30.*", "172.31.*", "169.254.*", "[::1]" };
            foreach (var d in never) { parts.Add(d); parts.Add("*." + d); }
            return string.Join(";", parts);
        }

        public static void Enable(int port, IEnumerable<string> never)
        {
            var current = Query();
            if (!IsOurConfig(current))
            {
                // Keep exactly what the user had, so it can be put back.
                try { File.WriteAllLines(BackupFile, new[] { current.Flags.ToString(), current.Server, current.Bypass, current.Pac }); } catch { }
            }
            string bypass = BypassList(never);
            // Proxy only (auto-detect off while combining, otherwise browsers first wait for a WPAD search).
            Set(new Config { Flags = PROXY_TYPE_DIRECT | PROXY_TYPE_PROXY, Server = "127.0.0.1:" + port, Bypass = bypass, Pac = "" });
            if (Util.IsAdmin && (WinHttpIsDirect() || WinHttpIsOurs()))
                Util.RunHidden(Util.SystemTool("netsh.exe"),
                    "winhttp set proxy proxy-server=\"127.0.0.1:" + port + "\" bypass-list=\"" + bypass.Replace("[::1]", "") + "\"", 15000);
        }

        /// <summary>Puts the user's previous settings back (only if ours are active).</summary>
        public static void Disable()
        {
            var current = Query();
            if (IsOurConfig(current))
            {
                var c = new Config();
                try
                {
                    if (File.Exists(BackupFile))
                    {
                        var l = File.ReadAllLines(BackupFile);
                        int f;
                        if (l.Length >= 4 && int.TryParse(l[0], out f)) c = new Config { Flags = f, Server = l[1], Bypass = l[2], Pac = l[3] };
                    }
                }
                catch { }
                if (IsOurConfig(c)) c = new Config();                // never restore our own settings
                Set(c);
            }
            if (WinHttpIsOurs()) Util.RunHidden(Util.SystemTool("netsh.exe"), "winhttp reset proxy", 15000);
        }

        static string WinHttpShow()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Util.SystemTool("netsh.exe"), "winhttp show proxy")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(10000);
                    return o;
                }
            }
            catch { return ""; }
        }

        static bool WinHttpIsOurs() { return WinHttpShow().Contains(Ours); }
        static bool WinHttpIsDirect() { return WinHttpShow().IndexOf("Direct access", StringComparison.OrdinalIgnoreCase) >= 0; }

        /// <summary>
        /// Safety net, run by the watchdog: if Windows still points at the balancer but nothing is listening
        /// (the app stopped or crashed), put the normal settings back so the internet keeps working.
        /// </summary>
        public static void RestoreIfDead()
        {
            var c = Query();
            string server = IsOurConfig(c) && c.Server.StartsWith(Ours) ? c.Server : null;
            if (server == null && !WinHttpIsOurs() && !IsOurConfig(c)) return;
            if (server != null && Listening(server)) return;   // a running instance is serving it
            Disable();
        }

        static bool Listening(string hostPort)
        {
            try
            {
                int port = int.Parse(hostPort.Split(':')[1].Split(';')[0]);
                using (var t = new TcpClient())
                {
                    var ar = t.BeginConnect(IPAddress.Loopback, port, null, null);
                    return ar.AsyncWaitHandle.WaitOne(1500) && t.Connected;
                }
            }
            catch { return false; }
        }
    }

    /// <summary>Windows normally disconnects Wi-Fi when Ethernet is plugged in. This policy lets both stay connected.</summary>
    internal static class DualConnection
    {
        const string Key = @"SOFTWARE\Policies\Microsoft\Windows\WcmSvc\GroupPolicy";

        public static bool Allowed()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(Key))
                {
                    object v = k == null ? null : k.GetValue("fMinimizeConnections");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        /// <summary>Needs administrator rights.</summary>
        public static void Allow()
        {
            using (var k = Registry.LocalMachine.CreateSubKey(Key))
                k.SetValue("fMinimizeConnections", 0, RegistryValueKind.DWord);
            Util.RunHidden(Util.SystemTool("gpupdate.exe"), "/target:computer /force", 60000);
        }
    }
}
