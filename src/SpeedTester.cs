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
    internal class SpeedTestResult
    {
        public string Id, Name, Kind;
        public IPAddress Local;                 // null = let Windows choose
        public IPAddress[] Locals;              // Combined: test over all of these networks at once
        public double PingMs = -1, JitterMs = -1, DownMbps = -1, UpMbps = -1;
        public string Status = "Waiting";
        public bool Running, Done, Failed;
    }

    internal enum TestPhase { Ping, Download, Upload }

    /// <summary>
    /// Internet speed test against Cloudflare's speed test service (speed.cloudflare.com).
    /// Every socket is bound to the adapter's own IP address, so each connection is measured
    /// separately even when several are connected at once.
    /// </summary>
    internal static class SpeedTester
    {
        public const string Host = "speed.cloudflare.com";
        const int DownStreams = 4, UpStreams = 3;
        const double DownSeconds = 10, UpSeconds = 9, Warmup = 1.5;
        static readonly byte[] UploadChunk = MakeChunk();

        static byte[] MakeChunk()
        {
            var b = new byte[64 * 1024];
            new Random().NextBytes(b);
            return b;
        }

        public delegate void Report(TestPhase phase, double value, double fraction);

        public static void Run(SpeedTestResult r, CancellationToken ct, Report report)
        {
            // Use whichever server address answers fastest through this connection
            // (some CDN addresses can be unreachable from a given network).
            IPAddress[] all = Dns.GetHostAddresses(Host).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
            if (all.Length == 0) throw new Exception("Could not find the test server");
            IPAddress server;
            try
            {
                using (var s = FastHttp.ConnectFastest(all, 443, 4000, r.Local))
                    server = ((IPEndPoint)s.RemoteEndPoint).Address;
            }
            catch { throw new Exception("No internet on this connection"); }

            // ---- ping (TCP handshake time, 8 samples)
            var samples = new List<double>();
            for (int i = 0; i < 8; i++)
            {
                ct.ThrowIfCancellationRequested();
                double ms = TcpPing(r.Local, server);
                if (ms >= 0)
                {
                    samples.Add(ms);
                    r.PingMs = samples.OrderBy(x => x).ElementAt(samples.Count / 2);
                }
                report(TestPhase.Ping, ms < 0 ? 0 : ms, (i + 1) / 8.0);
                Thread.Sleep(80);
            }
            if (samples.Count == 0) throw new Exception("No internet on this connection");
            double jit = 0;
            for (int i = 1; i < samples.Count; i++) jit += Math.Abs(samples[i] - samples[i - 1]);
            r.JitterMs = samples.Count > 1 ? jit / (samples.Count - 1) : 0;

            // ---- download / upload
            r.DownMbps = 0;
            var locals = r.Locals != null && r.Locals.Length > 0 ? r.Locals : new[] { r.Local };
            r.DownMbps = Transfer(locals, server, true, ct, (v, f) => { r.DownMbps = v; report(TestPhase.Download, v, f); });
            ct.ThrowIfCancellationRequested();
            r.UpMbps = 0;
            r.UpMbps = Transfer(locals, server, false, ct, (v, f) => { r.UpMbps = v; report(TestPhase.Upload, v, f); });
        }

        static double TcpPing(IPAddress local, IPAddress server)
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                try
                {
                    if (local != null) s.Bind(new IPEndPoint(local, 0));
                    var sw = Stopwatch.StartNew();
                    var ar = s.BeginConnect(new IPEndPoint(server, 443), null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(3000)) return -1;
                    s.EndConnect(ar);
                    return sw.Elapsed.TotalMilliseconds;
                }
                catch { return -1; }
            }
        }

        class Counter { public long Bytes; }

        /// <summary>Per-network request size: halved for that network only when its IP gets rate-limited.</summary>
        class LinkState { public long Chunk = 25000000; }

        class RefusedException : IOException { public RefusedException(string m) : base(m) { } }

        class Conn : IDisposable
        {
            public Socket Sock;
            public SslStream Ssl;
            public Reader In;
            public void Dispose()
            {
                try { if (Ssl != null) Ssl.Dispose(); } catch { }
                try { if (Sock != null) Sock.Close(); } catch { }
            }
        }

        /// <summary>Buffered reader for HTTP responses on a kept-alive connection.</summary>
        class Reader
        {
            readonly Stream s;
            readonly byte[] buf = new byte[64 * 1024];
            int pos, len;
            public Reader(Stream s) { this.s = s; }

            bool Fill()
            {
                pos = 0;
                len = s.Read(buf, 0, buf.Length);
                return len > 0;
            }

            public string Line()
            {
                var sb = new StringBuilder();
                while (true)
                {
                    if (pos >= len && !Fill()) throw new IOException("Connection closed");
                    char ch = (char)buf[pos++];
                    if (ch == '\n') return sb.ToString().TrimEnd('\r');
                    if (sb.Length > 8192) throw new IOException("Bad response");
                    sb.Append(ch);
                }
            }

            /// <summary>Reads and discards n body bytes, reporting each block.</summary>
            public bool Skip(long n, Counter counter, Func<bool> stopping)
            {
                while (n > 0)
                {
                    if (pos >= len)
                    {
                        if (stopping()) return false;
                        if (!Fill()) throw new IOException("Connection closed");
                    }
                    int take = (int)Math.Min(n, len - pos);
                    pos += take;
                    n -= take;
                    if (counter != null) Interlocked.Add(ref counter.Bytes, take);
                }
                return true;
            }
        }

        class Head { public int Status; public long Length = -1; public bool Chunked, Close; }

        static Head ReadHead(Reader r)
        {
            var h = new Head();
            string status = r.Line();
            var parts = status.Split(' ');
            if (parts.Length < 2 || !int.TryParse(parts[1], out h.Status)) throw new IOException("Bad response");
            string line;
            while ((line = r.Line()).Length > 0)
            {
                int c = line.IndexOf(':');
                if (c <= 0) continue;
                string k = line.Substring(0, c).Trim().ToLowerInvariant(), v = line.Substring(c + 1).Trim().ToLowerInvariant();
                if (k == "content-length") long.TryParse(v, out h.Length);
                else if (k == "transfer-encoding" && v.Contains("chunked")) h.Chunked = true;
                else if (k == "connection" && v.Contains("close")) h.Close = true;
            }
            return h;
        }

        /// <summary>Reads a response body (fixed length or chunked).</summary>
        static bool ReadBody(Reader r, Head h, Counter counter, Func<bool> stopping)
        {
            if (h.Chunked)
            {
                while (true)
                {
                    long size = Convert.ToInt64(r.Line().Split(';')[0].Trim(), 16);
                    if (size == 0) { while (r.Line().Length > 0) { } return true; }
                    if (!r.Skip(size, counter, stopping)) return false;
                    r.Line();
                }
            }
            if (h.Length >= 0) return r.Skip(h.Length, counter, stopping);
            h.Close = true;   // body runs until the server closes the connection
            try { while (r.Skip(1 << 20, counter, stopping)) { } } catch (IOException) { }
            return false;
        }

        static Conn Open(IPAddress local, IPAddress server, bool forUpload)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (local != null) s.Bind(new IPEndPoint(local, 0));
                s.NoDelay = true;
                s.ReceiveBufferSize = 4 << 20;
                s.SendBufferSize = forUpload ? 256 * 1024 : 64 * 1024;
                var ar = s.BeginConnect(new IPEndPoint(server, 443), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(5000)) throw new TimeoutException("Connection timed out");
                s.EndConnect(ar);
                s.ReceiveTimeout = 10000;
                s.SendTimeout = 10000;
                var ssl = new SslStream(new NetworkStream(s, true), false);
                ssl.AuthenticateAsClient(Host, null, SslProtocols.Tls12, false);
                return new Conn { Sock = s, Ssl = ssl, In = new Reader(ssl) };
            }
            catch
            {
                s.Close();
                throw;
            }
        }

        static double Transfer(IPAddress[] locals, IPAddress server, bool download, CancellationToken ct, Action<double, double> report)
        {
            double seconds = download ? DownSeconds : UpSeconds;
            var counter = new Counter();
            var states = locals.Select(l => new LinkState()).ToArray();
            var conns = new List<Conn>();
            bool stop = false;
            int errors = 0;
            Func<bool> stopping = () => stop || ct.IsCancellationRequested;

            var threads = new List<Thread>();
            int streams = (download ? DownStreams : UpStreams) * locals.Length;
            for (int i = 0; i < streams; i++)
            {
                IPAddress local = locals[i % locals.Length];       // spread streams over every network
                LinkState state = states[i % locals.Length];
                var t = new Thread(() =>
                {
                    while (!stopping())
                    {
                        Conn c = null;
                        try
                        {
                            c = Open(local, server, !download);
                            lock (conns) { if (stopping()) break; conns.Add(c); }
                            // Many requests on one connection: no new handshake / slow start for each one.
                            if (download) DownloadLoop(c, counter, state, stopping);
                            else UploadLoop(c, counter, state, stopping);
                        }
                        catch (RefusedException)
                        {
                            if (Interlocked.Increment(ref errors) > 60) break;
                            Thread.Sleep(100);
                        }
                        catch
                        {
                            if (Interlocked.Increment(ref errors) > 60) break;
                            Thread.Sleep(150);
                        }
                        finally
                        {
                            if (c != null) { lock (conns) conns.Remove(c); c.Dispose(); }
                        }
                    }
                }) { IsBackground = true };
                t.Start();
                threads.Add(t);
            }

            var sw = Stopwatch.StartNew();
            var times = new List<double>();
            var bytes = new List<long>();
            double warmT = -1;
            long warmB = 0;
            try
            {
                while (sw.Elapsed.TotalSeconds < seconds && !ct.IsCancellationRequested)
                {
                    Thread.Sleep(150);
                    double t = sw.Elapsed.TotalSeconds;
                    long b = Interlocked.Read(ref counter.Bytes);
                    times.Add(t);
                    bytes.Add(b);
                    if (warmT < 0 && t >= Warmup) { warmT = t; warmB = b; }

                    // live value: last ~1 second
                    int j = times.Count - 1;
                    while (j > 0 && t - times[j - 1] < 1.0) j--;
                    double live = j < times.Count - 1 && t > times[j] ? (b - bytes[j]) * 8 / 1e6 / (t - times[j]) : 0;
                    report(live, t / seconds);

                    if (t > 6 && b == 0) throw new Exception(download ? "Download failed" : "Upload failed");
                }
            }
            finally
            {
                stop = true;
                lock (conns) foreach (var c in conns) c.Dispose();
                foreach (var th in threads) th.Join(1500);
            }
            ct.ThrowIfCancellationRequested();
            double tEnd = sw.Elapsed.TotalSeconds;
            long bEnd = Interlocked.Read(ref counter.Bytes);
            if (warmT < 0 || tEnd - warmT < 0.5) return bEnd * 8 / 1e6 / Math.Max(0.1, tEnd);
            return (bEnd - warmB) * 8 / 1e6 / (tEnd - warmT);
        }

        /// <summary>Server is rate-limiting this network: use smaller requests on it (others are not affected).</summary>
        static void Shrink(LinkState s)
        {
            long cur = Interlocked.Read(ref s.Chunk);
            if (cur > 1000000) Interlocked.CompareExchange(ref s.Chunk, Math.Max(1000000, cur / 2), cur);
        }

        static void DownloadLoop(Conn c, Counter counter, LinkState state, Func<bool> stopping)
        {
            int refused = 0;
            while (!stopping())
            {
                string req = "GET /__down?bytes=" + Interlocked.Read(ref state.Chunk) + " HTTP/1.1\r\nHost: " + Host +
                             "\r\nUser-Agent: NetSpeedMonitor/" + Program.Version + "\r\nAccept: */*\r\nConnection: keep-alive\r\n\r\n";
                byte[] rb = Encoding.ASCII.GetBytes(req);
                c.Ssl.Write(rb, 0, rb.Length);
                c.Ssl.Flush();
                var h = ReadHead(c.In);
                bool ok = h.Status == 200;
                if (!ok)
                {
                    Shrink(state);
                    if (++refused > 8) throw new RefusedException("Server refused: " + h.Status);
                }
                else refused = 0;
                if (!ReadBody(c.In, h, ok ? counter : null, stopping) || h.Close) return;
            }
        }

        static void UploadLoop(Conn c, Counter counter, LinkState state, Func<bool> stopping)
        {
            int refused = 0;
            while (!stopping())
            {
                long len = Interlocked.Read(ref state.Chunk);
                string head = "POST /__up HTTP/1.1\r\nHost: " + Host + "\r\nUser-Agent: NetSpeedMonitor/" + Program.Version +
                              "\r\nContent-Type: application/octet-stream\r\nContent-Length: " + len + "\r\nConnection: keep-alive\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(head);
                long sent = 0;
                try
                {
                    c.Ssl.Write(hb, 0, hb.Length);
                    while (sent < len && !stopping())
                    {
                        int n = (int)Math.Min(UploadChunk.Length, len - sent);
                        c.Ssl.Write(UploadChunk, 0, n);
                        sent += n;
                        Interlocked.Add(ref counter.Bytes, n);
                    }
                }
                catch (IOException ex)
                {
                    // The server cut the upload short (usually a rate limit): use smaller uploads on this network.
                    if (stopping()) return;
                    Shrink(state);
                    throw new RefusedException(ex.Message);
                }
                if (sent < len) return;   // stopping
                var h = ReadHead(c.In);
                if (h.Status != 200)
                {
                    Shrink(state);
                    if (++refused > 8) throw new RefusedException("Server refused: " + h.Status);
                }
                else refused = 0;
                if (!ReadBody(c.In, h, null, stopping) || h.Close) return;
            }
        }
    }
}
