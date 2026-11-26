using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Small HTTPS GET client that connects to ALL of a server's addresses at once and uses the
    /// first one that answers. Avoids the ~21 s stall Windows has when the first address of a
    /// CDN is unreachable from the user's network.
    /// </summary>
    internal static class FastHttp
    {
        public static byte[] Get(string url, int timeoutMs = 15000)
        {
            for (int hop = 0; hop < 5; hop++)
            {
                var u = new Uri(url);
                if (u.Scheme != "https") throw new NotSupportedException("Only https is supported");
                var raw = new MemoryStream();
                Socket s = ConnectFastest(u.Host, u.Port, 6000, null);
                s.ReceiveTimeout = timeoutMs;
                s.SendTimeout = timeoutMs;
                using (var ssl = new SslStream(new NetworkStream(s, true), false))
                {
                    ssl.AuthenticateAsClient(u.Host, null, SslProtocols.Tls12, false);
                    string req = "GET " + u.PathAndQuery + " HTTP/1.1\r\nHost: " + u.Host +
                                 "\r\nUser-Agent: NetSpeedMonitor/" + Program.Version +
                                 "\r\nAccept: */*\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n";
                    byte[] rb = Encoding.ASCII.GetBytes(req);
                    ssl.Write(rb, 0, rb.Length);
                    ssl.Flush();
                    var buf = new byte[32 * 1024];
                    int n;
                    while ((n = ssl.Read(buf, 0, buf.Length)) > 0)
                    {
                        raw.Write(buf, 0, n);
                        if (raw.Length > 20 * 1024 * 1024) throw new IOException("Response too large");
                    }
                }

                byte[] all = raw.ToArray();
                int sep = IndexOf(all, new byte[] { 13, 10, 13, 10 });
                if (sep < 0) throw new IOException("Bad HTTP response");
                string head = Encoding.ASCII.GetString(all, 0, sep);
                string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] status = lines[0].Split(' ');
                int code = status.Length > 1 ? int.Parse(status[1]) : 0;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var l in lines.Skip(1))
                {
                    int c = l.IndexOf(':');
                    if (c > 0) headers[l.Substring(0, c).Trim()] = l.Substring(c + 1).Trim();
                }
                string loc;
                if ((code == 301 || code == 302 || code == 303 || code == 307 || code == 308) && headers.TryGetValue("Location", out loc))
                {
                    url = new Uri(u, loc).ToString();
                    continue;
                }
                if (code != 200) throw new WebException("HTTP " + code);

                byte[] body = new byte[all.Length - sep - 4];
                Array.Copy(all, sep + 4, body, 0, body.Length);
                string te;
                if (headers.TryGetValue("Transfer-Encoding", out te) && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                    body = Dechunk(body);
                return body;
            }
            throw new WebException("Too many redirects");
        }

        /// <summary>Starts a TCP connection to every address of the host at once; returns the first that connects.</summary>
        public static Socket ConnectFastest(string host, int port, int timeoutMs, IPAddress local)
        {
            IPAddress[] addrs = Dns.GetHostAddresses(host)
                .Where(a => local == null ? (a.AddressFamily == AddressFamily.InterNetwork || a.AddressFamily == AddressFamily.InterNetworkV6)
                                          : a.AddressFamily == local.AddressFamily)
                .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .ToArray();
            if (addrs.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
            return ConnectFastest(addrs, port, timeoutMs, local);
        }

        public static Socket ConnectFastest(IPAddress[] addrs, int port, int timeoutMs, IPAddress local)
        {
            var socks = new List<Socket>();
            var ars = new List<IAsyncResult>();
            foreach (var a in addrs)
            {
                try
                {
                    var s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    if (local != null) s.Bind(new IPEndPoint(local, 0));
                    socks.Add(s);
                    ars.Add(s.BeginConnect(new IPEndPoint(a, port), null, null));
                }
                catch { }
            }
            Socket winner = null;
            var done = new bool[socks.Count];
            var sw = Stopwatch.StartNew();
            while (winner == null && sw.ElapsedMilliseconds < timeoutMs && done.Any(d => !d))
            {
                for (int i = 0; i < socks.Count && winner == null; i++)
                {
                    if (done[i] || !ars[i].IsCompleted) continue;
                    done[i] = true;
                    try { socks[i].EndConnect(ars[i]); winner = socks[i]; } catch { }
                }
                if (winner == null) Thread.Sleep(15);
            }
            foreach (var s in socks)
                if (s != winner) try { s.Close(); } catch { }
            if (winner == null) throw new SocketException((int)SocketError.TimedOut);
            return winner;
        }

        static int IndexOf(byte[] data, byte[] pat)
        {
            for (int i = 0; i <= data.Length - pat.Length; i++)
            {
                int j = 0;
                while (j < pat.Length && data[i + j] == pat[j]) j++;
                if (j == pat.Length) return i;
            }
            return -1;
        }

        static byte[] Dechunk(byte[] b)
        {
            var o = new MemoryStream();
            int p = 0;
            while (p < b.Length)
            {
                int e = IndexOf(b.Skip(p).Take(Math.Min(32, b.Length - p)).ToArray(), new byte[] { 13, 10 });
                if (e < 0) break;
                string hex = Encoding.ASCII.GetString(b, p, e).Split(';')[0].Trim();
                int len = Convert.ToInt32(hex, 16);
                p += e + 2;
                if (len == 0) break;
                o.Write(b, p, Math.Min(len, b.Length - p));
                p += len + 2;
            }
            return o.ToArray();
        }
    }
}
