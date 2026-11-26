using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Bonding: one link to the user's own bonding server through EACH internet connection. Every website
    /// connection is cut into pieces that travel over all links at once; the server puts them back in order and
    /// talks to the website from its single IP. Result: combined speed even for one download, and one IP.
    /// Wire format matches server/nsm-bond-server.py.
    /// </summary>
    internal class BondClient
    {
        const byte T_OPEN = 1, T_OPEN_OK = 2, T_OPEN_FAIL = 3, T_DATA = 4, T_FIN = 5, T_RST = 6, T_PING = 7;
        const int HDR = 13, CHUNK = 16384;
        const long HIGH_WATER = 512 * 1024;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("NSMB1");

        public class Sub
        {
            public string LinkId, Name;
            public IPAddress Local;
            public Socket Sock;
            public NetworkStream Net;
            public volatile bool Alive;
            public long Pending, BytesIn, BytesOut;
            public double BpsIn;
            long lastIn;
            public readonly ConcurrentQueue<byte[]> Queue = new ConcurrentQueue<byte[]>();
            public readonly SemaphoreSlim Signal = new SemaphoreSlim(0);
            public void Tick(double secs) { long b = Interlocked.Read(ref BytesIn); BpsIn = (b - lastIn) / Math.Max(0.2, secs); lastIn = b; }
        }

        public string Host { get; private set; }
        public int Port { get; private set; }
        readonly string password;
        readonly object sync = new object();
        readonly List<Sub> subs = new List<Sub>();
        readonly HashSet<string> connecting = new HashSet<string>();
        readonly ConcurrentDictionary<uint, BondStream> streams = new ConcurrentDictionary<uint, BondStream>();
        byte[] sessionId;
        int nextSid;
        DateTime lastTick = DateTime.Now, lastPing = DateTime.Now;
        public volatile string Status = "Not connected";
        public volatile string Error;
        bool stopped;

        public BondClient(string address, string password)
        {
            string a = (address ?? "").Trim();
            int port = 8443;
            int c = a.LastIndexOf(':');
            if (c > 0 && a.IndexOf(']') < c) { int.TryParse(a.Substring(c + 1), out port); a = a.Substring(0, c); }
            Host = a.Trim('[', ']');
            Port = port;
            this.password = password ?? "";
        }

        public List<Sub> Subs { get { lock (sync) return subs.ToList(); } }
        public bool Ready { get { lock (sync) return !stopped && subs.Any(s => s.Alive); } }
        public int AliveCount { get { lock (sync) return subs.Count(s => s.Alive); } }

        public void Stop()
        {
            stopped = true;
            List<Sub> all;
            lock (sync) { all = subs.ToList(); subs.Clear(); }
            foreach (var s in all) Kill(s);
            foreach (var st in streams.Values) st.Reset();
            streams.Clear();
            Status = "Off";
        }

        // ------------------------------------------------------------ links

        /// <summary>Called every second with the networks Combined internet can use.</summary>
        public void UpdateLinks(IEnumerable<CombinedProxy.Link> links)
        {
            if (stopped) return;
            double secs = (DateTime.Now - lastTick).TotalSeconds;
            lastTick = DateTime.Now;
            var usable = links.Where(l => l.Usable && l.Local != null).ToList();
            List<Sub> current;
            lock (sync) current = subs.ToList();
            foreach (var s in current)
            {
                s.Tick(secs);
                bool stillThere = usable.Any(l => l.Id == s.LinkId && l.Local.Equals(s.Local));
                if (!stillThere || !s.Alive) { Kill(s); lock (sync) subs.Remove(s); }
            }
            foreach (var l in usable)
            {
                bool have;
                lock (sync)
                {
                    have = subs.Any(s => s.LinkId == l.Id) || connecting.Contains(l.Id);
                    // The first link creates the session; the others join it once it exists.
                    if (!have && sessionId == null && connecting.Count > 0) have = true;
                }
                if (!have)
                {
                    lock (sync) connecting.Add(l.Id);
                    var link = l;
                    Task.Run(() => Connect(link));
                }
            }
            if ((DateTime.Now - lastPing).TotalSeconds > 15)
            {
                lastPing = DateTime.Now;
                lock (sync) current = subs.Where(s => s.Alive).ToList();
                foreach (var s in current) Enqueue(s, Frame(T_PING, 0, 0, null, 0, 0));
            }
            int n = AliveCount;
            if (Error == null) Status = n == 0 ? "Connecting to " + Host + "..." : "Connected over " + n + " network" + (n == 1 ? "" : "s");
        }

        void Connect(CombinedProxy.Link link)
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                sock.Bind(new IPEndPoint(link.Local, 0));
                sock.NoDelay = true;
                sock.SendBufferSize = 256 * 1024;
                sock.ReceiveBufferSize = 4 << 20;
                IPAddress[] addrs;
                IPAddress ip;
                addrs = IPAddress.TryParse(Host, out ip) ? new[] { ip } : Dns.GetHostAddresses(Host).Where(x => x.AddressFamily == AddressFamily.InterNetwork).ToArray();
                if (addrs.Length == 0) throw new Exception("Server address not found");
                var ar = sock.BeginConnect(new IPEndPoint(addrs[0], Port), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(8000)) throw new Exception("Server not reachable on port " + Port);
                sock.EndConnect(ar);
                sock.ReceiveTimeout = 15000;
                var net = new NetworkStream(sock, true);

                byte[] hello = ReadExactly(net, Magic.Length + 16);
                if (!hello.Take(Magic.Length).SequenceEqual(Magic)) throw new Exception("Not a NetSpeed bonding server");
                byte[] nonce = hello.Skip(Magic.Length).ToArray();
                byte[] sid;
                lock (sync) sid = sessionId;
                byte mode = (byte)(sid == null ? 1 : 2);
                var msg = new byte[17];
                msg[0] = mode;
                if (sid != null) Buffer.BlockCopy(sid, 0, msg, 1, 16);
                byte[] mac;
                using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(password))) mac = h.ComputeHash(nonce.Concat(msg).ToArray());
                net.Write(msg.Concat(mac).ToArray(), 0, 49);
                byte[] reply = ReadExactly(net, 17);
                if (reply[0] == 1) throw new Exception("Wrong password");
                if (reply[0] == 2)
                {
                    lock (sync) sessionId = null;   // server forgot the session: start a new one next time
                    throw new Exception("Session expired");
                }
                sock.ReceiveTimeout = 0;
                lock (sync)
                {
                    if (sessionId == null) sessionId = reply.Skip(1).Take(16).ToArray();
                    else if (!sessionId.SequenceEqual(reply.Skip(1).Take(16))) throw new Exception("Session mismatch");
                }
                var s = new Sub { LinkId = link.Id, Name = link.Name, Local = link.Local, Sock = sock, Net = net, Alive = true };
                lock (sync) { if (stopped) { sock.Close(); return; } subs.Add(s); }
                Error = null;
                Task.Run(() => WriterLoop(s));
                Task.Run(() => ReaderLoop(s));
            }
            catch (Exception ex)
            {
                try { sock.Close(); } catch { }
                Error = ex.Message;
                Status = "Not connected: " + ex.Message;
            }
            finally
            {
                lock (sync) connecting.Remove(link.Id);
            }
        }

        static byte[] ReadExactly(Stream s, int n)
        {
            var b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) throw new IOException("Connection closed by server");
                got += r;
            }
            return b;
        }

        void Kill(Sub s)
        {
            if (!s.Alive && s.Sock == null) return;
            bool wasAlive = s.Alive;
            s.Alive = false;
            try { s.Sock.Close(); } catch { }
            s.Signal.Release();
            if (wasAlive)
            {
                // Pieces in flight on this link are lost: reset open connections (browsers/apps retry them).
                foreach (var st in streams.Values) st.Reset();
                streams.Clear();
                lock (sync) if (!subs.Any(x => x.Alive && x != s)) sessionId = null;
            }
        }

        async Task WriterLoop(Sub s)
        {
            try
            {
                while (s.Alive)
                {
                    await s.Signal.WaitAsync();
                    byte[] f;
                    while (s.Alive && s.Queue.TryDequeue(out f))
                    {
                        await s.Net.WriteAsync(f, 0, f.Length);
                        Interlocked.Add(ref s.Pending, -f.Length);
                        Interlocked.Add(ref s.BytesOut, f.Length);
                    }
                }
            }
            catch { }
            Kill(s);
        }

        async Task ReaderLoop(Sub s)
        {
            var hdr = new byte[HDR];
            try
            {
                while (s.Alive)
                {
                    await ReadAsync(s.Net, hdr, HDR);
                    byte type = hdr[0];
                    uint sid = BE(hdr, 1), seq = BE(hdr, 5), len = BE(hdr, 9);
                    if (len > 1 << 20) throw new IOException("Bad frame");
                    byte[] payload = len == 0 ? new byte[0] : new byte[len];
                    if (len > 0) await ReadAsync(s.Net, payload, (int)len);
                    Interlocked.Add(ref s.BytesIn, HDR + len);
                    BondStream st;
                    if (!streams.TryGetValue(sid, out st)) continue;
                    switch (type)
                    {
                        case T_DATA: st.OnData(seq, payload); break;
                        case T_FIN: st.OnFin(seq); break;
                        case T_RST: st.Reset(); streams.TryRemove(sid, out st); break;
                        case T_OPEN_OK: st.Opened.TrySetResult(true); break;
                        case T_OPEN_FAIL: st.Opened.TrySetException(new IOException(Encoding.UTF8.GetString(payload))); break;
                    }
                }
            }
            catch { }
            Kill(s);
        }

        static async Task ReadAsync(Stream s, byte[] b, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = await s.ReadAsync(b, got, n - got);
                if (r <= 0) throw new IOException("closed");
                got += r;
            }
        }

        static uint BE(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }

        static byte[] Frame(byte type, uint sid, uint seq, byte[] data, int off, int len)
        {
            var f = new byte[HDR + len];
            f[0] = type;
            f[1] = (byte)(sid >> 24); f[2] = (byte)(sid >> 16); f[3] = (byte)(sid >> 8); f[4] = (byte)sid;
            f[5] = (byte)(seq >> 24); f[6] = (byte)(seq >> 16); f[7] = (byte)(seq >> 8); f[8] = (byte)seq;
            f[9] = (byte)(len >> 24); f[10] = (byte)(len >> 16); f[11] = (byte)(len >> 8); f[12] = (byte)len;
            if (len > 0) Buffer.BlockCopy(data, off, f, HDR, len);
            return f;
        }

        void Enqueue(Sub s, byte[] f)
        {
            Interlocked.Add(ref s.Pending, f.Length);
            s.Queue.Enqueue(f);
            s.Signal.Release();
        }

        /// <summary>Sends a piece over the link with the smallest backlog (faster links drain quicker, so get more).</summary>
        internal async Task Send(byte type, uint sid, uint seq, byte[] data, int off, int len)
        {
            var f = Frame(type, sid, seq, data, off, len);
            while (true)
            {
                Sub best = null;
                lock (sync)
                    foreach (var s in subs)
                        if (s.Alive && (best == null || Interlocked.Read(ref s.Pending) < Interlocked.Read(ref best.Pending))) best = s;
                if (best == null) throw new IOException("Bonding server not connected");
                if (Interlocked.Read(ref best.Pending) < HIGH_WATER) { Enqueue(best, f); return; }
                await Task.Delay(2);   // every link is busy: wait (back-pressure to the app sending)
            }
        }

        // ------------------------------------------------------------ streams

        /// <summary>Asks the server to connect to host:port; returns a stream once it has.</summary>
        public async Task<BondStream> Open(string host, int port)
        {
            uint sid = (uint)Interlocked.Increment(ref nextSid);
            var st = new BondStream(this, sid);
            streams[sid] = st;
            var target = Encoding.UTF8.GetBytes(host + ":" + port);
            await Send(T_OPEN, sid, 0, target, 0, target.Length);
            var done = await Task.WhenAny(st.Opened.Task, Task.Delay(20000));
            if (done != st.Opened.Task) { streams.TryRemove(sid, out st); throw new IOException("Bonding server did not answer"); }
            await st.Opened.Task;   // throws if the server could not reach the site
            return st;
        }

        internal void Forget(uint sid) { BondStream x; streams.TryRemove(sid, out x); }

        internal static byte TData { get { return T_DATA; } }
        internal static byte TFin { get { return T_FIN; } }
        internal static byte TRst { get { return T_RST; } }
        internal static int Chunk { get { return CHUNK; } }
    }

    /// <summary>One website connection carried over all bonding links, delivered back in order.</summary>
    internal class BondStream
    {
        readonly BondClient client;
        public readonly uint Sid;
        public readonly TaskCompletionSource<bool> Opened = new TaskCompletionSource<bool>();
        readonly object sync = new object();
        readonly Dictionary<uint, byte[]> pending = new Dictionary<uint, byte[]>();
        readonly ConcurrentQueue<byte[]> ready = new ConcurrentQueue<byte[]>();
        readonly SemaphoreSlim available = new SemaphoreSlim(0);
        uint nextIn, outSeq;
        long finAt = -1;
        bool ended, reset;

        public BondStream(BondClient c, uint sid) { client = c; Sid = sid; }

        internal void OnData(uint seq, byte[] payload)
        {
            lock (sync)
            {
                if (ended || seq < nextIn) return;
                pending[seq] = payload;
                byte[] p;
                while (pending.TryGetValue(nextIn, out p))
                {
                    pending.Remove(nextIn);
                    ready.Enqueue(p);
                    available.Release();
                    nextIn++;
                }
                CheckEnd();
            }
        }

        internal void OnFin(uint count) { lock (sync) { finAt = count; CheckEnd(); } }

        void CheckEnd()
        {
            if (!ended && finAt >= 0 && nextIn >= finAt)
            {
                ended = true;
                ready.Enqueue(null);   // end of data
                available.Release();
            }
        }

        internal void Reset()
        {
            lock (sync)
            {
                reset = true;
                if (!ended) { ended = true; ready.Enqueue(null); available.Release(); }
            }
            Opened.TrySetException(new IOException("Connection reset"));
        }

        /// <summary>Next piece from the website, in order; null when the website finished (or the link reset).</summary>
        public async Task<byte[]> ReadAsync()
        {
            await available.WaitAsync();
            byte[] p;
            ready.TryDequeue(out p);
            return p;
        }

        public bool WasReset { get { return reset; } }

        public async Task WriteAsync(byte[] buf, int off, int len)
        {
            int chunk = BondClient.Chunk;
            for (int i = 0; i < len; i += chunk)
            {
                int n = Math.Min(chunk, len - i);
                uint seq;
                lock (sync) seq = outSeq++;
                await client.Send(BondClient.TData, Sid, seq, buf, off + i, n);
            }
        }

        public async Task FinishAsync()
        {
            uint seq;
            lock (sync) seq = outSeq;
            try { await client.Send(BondClient.TFin, Sid, seq, null, 0, 0); } catch { }
        }

        public async Task AbortAsync()
        {
            try { await client.Send(BondClient.TRst, Sid, 0, null, 0, 0); } catch { }
            client.Forget(Sid);
        }

        public void Done() { client.Forget(Sid); }
    }
}
