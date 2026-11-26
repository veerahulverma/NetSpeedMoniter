using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace NetSpeedMonitor
{
    internal class DnsProvider
    {
        public string Id, Name, Desc;
        public string[] V4 = new string[0], V6 = new string[0];
        public string Addresses { get { return V4.Length == 0 ? "From your router / internet provider" : string.Join("  ·  ", V4); } }
    }

    /// <summary>Changes the DNS servers of every connected network and measures DNS response times.</summary>
    internal static class DnsManager
    {
        public static readonly DnsProvider[] Providers =
        {
            new DnsProvider { Id = "auto", Name = "Automatic", Desc = "Use the DNS servers from your router or internet provider (Windows default)." },
            new DnsProvider { Id = "cloudflare", Name = "Cloudflare", Desc = "Fast and privacy-focused.",
                V4 = new[] { "1.1.1.1", "1.0.0.1" }, V6 = new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" } },
            new DnsProvider { Id = "google", Name = "Google Public DNS", Desc = "Reliable and fast worldwide.",
                V4 = new[] { "8.8.8.8", "8.8.4.4" }, V6 = new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" } },
            new DnsProvider { Id = "adguard", Name = "AdGuard DNS", Desc = "Blocks ads and trackers for every app, no list needed.",
                V4 = new[] { "94.140.14.14", "94.140.15.15" }, V6 = new[] { "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff" } },
            new DnsProvider { Id = "quad9", Name = "Quad9", Desc = "Blocks known malware and phishing sites.",
                V4 = new[] { "9.9.9.9", "149.112.112.112" }, V6 = new[] { "2620:fe::fe", "2620:fe::9" } },
            new DnsProvider { Id = "cffamily", Name = "Cloudflare for Families", Desc = "Blocks malware and adult content.",
                V4 = new[] { "1.1.1.3", "1.0.0.3" }, V6 = new[] { "2606:4700:4700::1113", "2606:4700:4700::1003" } },
            new DnsProvider { Id = "opendns", Name = "OpenDNS", Desc = "Cisco's public DNS service.",
                V4 = new[] { "208.67.222.222", "208.67.220.220" }, V6 = new[] { "2620:119:35::35", "2620:119:53::53" } },
            new DnsProvider { Id = "custom", Name = "Custom", Desc = "Your own DNS servers." },
        };

        public static DnsProvider Find(string id) { return Providers.FirstOrDefault(p => p.Id == id) ?? Providers[0]; }

        public static bool IsValidIp(string s)
        {
            IPAddress a;
            return !string.IsNullOrWhiteSpace(s) && IPAddress.TryParse(s.Trim(), out a);
        }

        /// <summary>Applies a DNS choice to the given interface indexes. Needs administrator rights.</summary>
        public static bool Apply(string id, string custom1, string custom2, IEnumerable<int> ifIndexes)
        {
            var p = Find(id);
            string[] v4 = p.V4, v6 = p.V6;
            if (p.Id == "custom")
            {
                var all = new[] { custom1, custom2 }.Where(IsValidIp).Select(x => x.Trim()).ToArray();
                v4 = all.Where(x => IPAddress.Parse(x).AddressFamily == AddressFamily.InterNetwork).ToArray();
                v6 = all.Where(x => IPAddress.Parse(x).AddressFamily == AddressFamily.InterNetworkV6).ToArray();
                if (v4.Length + v6.Length == 0) return false;
            }
            var sb = new StringBuilder();
            foreach (int i in ifIndexes.Distinct())
            {
                if (p.Id == "auto")
                {
                    sb.AppendFormat("Set-DnsClientServerAddress -InterfaceIndex {0} -ResetServerAddresses -ErrorAction SilentlyContinue;\n", i);
                    continue;
                }
                if (v4.Length > 0)
                    sb.AppendFormat("Set-DnsClientServerAddress -InterfaceIndex {0} -ServerAddresses {1} -ErrorAction SilentlyContinue;\n", i, Quote(v4));
                // IPv6 separately: some adapters have IPv6 turned off, which must not stop the IPv4 change.
                if (v6.Length > 0)
                    sb.AppendFormat("Set-DnsClientServerAddress -InterfaceIndex {0} -ServerAddresses {1} -ErrorAction SilentlyContinue;\n", i, Quote(v4.Concat(v6).ToArray()));
            }
            sb.Append("Clear-DnsClientCache -ErrorAction SilentlyContinue;\n");
            return Util.RunPowerShell(sb.ToString());
        }

        static string Quote(string[] a) { return "@(" + string.Join(",", a.Select(x => "'" + x + "'")) + ")"; }

        /// <summary>DNS servers currently used by a network adapter (IPv4 first).</summary>
        public static List<string> Current(string adapterId)
        {
            try
            {
                var n = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.Id == adapterId);
                if (n == null) return new List<string>();
                return n.GetIPProperties().DnsAddresses
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .Select(a => a.ToString()).Where(s => !s.StartsWith("fec0:")).ToList();
            }
            catch { return new List<string>(); }
        }

        /// <summary>Which provider a list of DNS servers belongs to ("auto" if unknown / router).</summary>
        public static string Identify(List<string> servers)
        {
            foreach (var p in Providers)
                if (p.V4.Length > 0 && servers.Any(s => p.V4.Contains(s))) return p.Id;
            return "auto";
        }

        /// <summary>Time for a DNS server to answer a query, in ms (best of 3), or -1 if it does not answer.</summary>
        public static int Measure(string server)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(server, out ip)) return -1;
            int best = -1;
            var rnd = new Random();
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    using (var u = new UdpClient(ip.AddressFamily))
                    {
                        u.Client.ReceiveTimeout = 1500;
                        byte[] q = Query("example.com", (ushort)rnd.Next(1, 65535));
                        var sw = Stopwatch.StartNew();
                        u.Send(q, q.Length, new IPEndPoint(ip, 53));
                        var from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] r = u.Receive(ref from);
                        int ms = (int)Math.Max(1, sw.Elapsed.TotalMilliseconds);
                        if (r.Length >= 12 && r[0] == q[0] && r[1] == q[1] && (best < 0 || ms < best)) best = ms;
                    }
                }
                catch { }
            }
            return best;
        }

        static byte[] Query(string name, ushort id)
        {
            var b = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (var label in name.Split('.'))
            {
                b.Add((byte)label.Length);
                b.AddRange(Encoding.ASCII.GetBytes(label));
            }
            b.AddRange(new byte[] { 0, 0, 1, 0, 1 });
            return b.ToArray();
        }
    }
}
