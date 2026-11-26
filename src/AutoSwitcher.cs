using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Every 5 seconds checks which connections really reach the internet, and (when enabled)
    /// makes Windows route traffic through the highest-priority connection that works,
    /// by lowering its interface metric. Falls back automatically when it goes offline
    /// and returns when it comes back.
    /// </summary>
    internal class AutoSwitcher
    {
        readonly AppCore core;
        System.Threading.Timer timer;
        int busy;
        readonly object applyLock = new object();
        volatile string forcedId;
        string appliedKey;
        public volatile string CurrentTargetId;
        public volatile string Status = "";

        public event Action<string> Log;
        public event Action<string, string> Switched;

        static readonly string[] ProbeTargets = { "1.1.1.1", "8.8.8.8", "9.9.9.9" };

        public AutoSwitcher(AppCore core) { this.core = core; }

        public void Start() { timer = new System.Threading.Timer(Cycle, null, 500, 5000); }

        public void Kick()
        {
            var t = timer;
            if (t == null) return;
            try { t.Change(150, 5000); } catch (ObjectDisposedException) { }
        }

        public void Force(string id) { forcedId = id; Kick(); }

        public void Stop()
        {
            var t = timer;
            timer = null;
            if (t != null) t.Dispose();
            for (int i = 0; i < 100 && Thread.VolatileRead(ref busy) == 1; i++) Thread.Sleep(100);
        }

        void Cycle(object state)
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                CheckHealth();
                if (core.Settings.AutoSwitch) Decide();
                else Status = "Auto-switch is off - Windows decides which connection to use.";
            }
            catch (Exception ex) { Status = "Error: " + ex.Message; }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        void CheckHealth()
        {
            List<AdapterInfo> snap;
            lock (core.Monitor.Sync) snap = core.Monitor.All.Where(a => a.Listed).Select(a => a.Clone()).ToList();

            var jobs = new Dictionary<string, Task<int>>();
            foreach (var a in snap)
            {
                if (!a.IsUp || !a.HasGateway || a.IPv4 == null) continue;
                IPAddress ip = a.IPv4;
                jobs[a.Id] = Task.Run(() => Probe(ip));
            }
            try { Task.WaitAll(jobs.Values.Cast<Task>().ToArray(), 10000); } catch { }

            lock (core.Monitor.Sync)
            {
                foreach (var a in core.Monitor.All)
                {
                    Task<int> job;
                    if (!jobs.TryGetValue(a.Id, out job))
                    {
                        a.OkStreak = 0; a.FailStreak = 0; a.LatencyMs = -1; a.EverOk = false;
                        a.InternetOk = null;
                        continue;
                    }
                    int ms = job.Status == TaskStatus.RanToCompletion ? job.Result : -1;
                    if (ms >= 0)
                    {
                        a.OkStreak++; a.FailStreak = 0; a.LatencyMs = ms; a.EverOk = true; a.InternetOk = true;
                    }
                    else
                    {
                        a.FailStreak++; a.OkStreak = 0; a.LatencyMs = -1; a.InternetOk = false;
                    }
                }
            }
        }

        /// <summary>TCP connect to a public server using only the given local address (i.e. only that adapter).</summary>
        static int Probe(IPAddress local)
        {
            foreach (string t in ProbeTargets)
            {
                Socket s = null;
                try
                {
                    s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    s.Bind(new IPEndPoint(local, 0));
                    var sw = Stopwatch.StartNew();
                    IAsyncResult ar = s.BeginConnect(new IPEndPoint(IPAddress.Parse(t), 443), null, null);
                    if (ar.AsyncWaitHandle.WaitOne(2500))
                    {
                        s.EndConnect(ar);
                        if (s.Connected) return (int)sw.ElapsedMilliseconds;
                    }
                }
                catch { }
                finally
                {
                    if (s != null) try { s.Close(); } catch { }
                }
            }
            return -1;
        }

        void Decide()
        {
            List<AdapterInfo> up = core.OrderedAdapters().Where(a => a.IsUp && a.HasGateway && a.IfIndex > 0).ToList();
            if (up.Count == 0) { Status = "No connection available."; return; }

            AdapterInfo cur = up.FirstOrDefault(a => a.Id == CurrentTargetId);
            AdapterInfo target = null;
            string reason = null;

            string f = forcedId;
            if (f != null)
            {
                var fa = up.FirstOrDefault(a => a.Id == f);
                if (fa == null) forcedId = null;
                else if (fa.OkStreak >= 1) { target = fa; reason = "Selected by you"; forcedId = null; }
            }

            if (target == null)
            {
                if (cur != null && cur.EverOk && cur.FailStreak < 2)
                {
                    // Current one still fine: switch back only if a higher-priority one is stable again.
                    int ci = up.IndexOf(cur);
                    var better = up.Take(ci).FirstOrDefault(a => a.OkStreak >= 2);
                    if (better != null) { target = better; reason = better.Name + " is back online (higher priority)"; }
                    else target = cur;
                }
                else
                {
                    target = up.FirstOrDefault(a => a.OkStreak >= 1);
                    if (target == null)
                    {
                        Status = "No connection has internet right now.";
                        if (cur != null) return;   // keep what we have
                        target = up[0];
                    }
                    else if (cur != null && cur.Id != target.Id)
                    {
                        reason = cur.Name + " lost internet";
                    }
                }
            }
            Apply(target, up, reason);
        }

        void Apply(AdapterInfo target, List<AdapterInfo> up, string reason)
        {
            lock (applyLock)
            {
                if (!core.Settings.AutoSwitch) return;
                string key = target.Id + "#" + string.Join(",", up.Select(a => a.IfIndex.ToString()));
                if (key == appliedKey)
                {
                    Status = "Using " + target.Name + " (" + target.Kind + ")";
                    return;
                }
                if (!Util.IsAdmin)
                {
                    Status = "Preferred: " + target.Name + " - administrator rights are needed to switch.";
                    return;
                }

                var sb = new StringBuilder();
                var idx = new List<int>();
                int rank = 0;
                foreach (var a in up)
                {
                    int metric;
                    if (a.Id == target.Id) metric = 5;
                    else { metric = 100 + 10 * rank; rank++; }
                    sb.AppendFormat("Set-NetIPInterface -InterfaceIndex {0} -InterfaceMetric {1} -ErrorAction SilentlyContinue;\n", a.IfIndex, metric);
                    idx.Add(a.IfIndex);
                }
                core.Settings.AddManaged(idx);
                core.Settings.Save();

                if (!Util.RunPowerShell(sb.ToString()))
                {
                    Status = "Could not change the connection priority.";
                    Raise(Log, "Failed to switch to " + target.Name);
                    return;
                }
                appliedKey = key;
                string prev = CurrentTargetId;
                CurrentTargetId = target.Id;
                Status = "Using " + target.Name + " (" + target.Kind + ")";
                if (prev != target.Id)
                {
                    Raise(Log, "Now using " + target.Name + (reason != null ? " - " + reason : ""));
                    var h = Switched;
                    if (prev != null && reason != null && h != null) h(target.Name, reason);
                }
            }
        }

        /// <summary>Gives every interface we touched back to Windows' automatic metric.</summary>
        public void RestoreAll()
        {
            lock (applyLock)
            {
                appliedKey = null;
                CurrentTargetId = null;
                if (!Util.IsAdmin || !core.Settings.HasManaged) return;
                var idx = core.Settings.TakeManaged();
                RestoreIndexes(idx);
                core.Settings.Save();
                Raise(Log, "Restored automatic connection priority (Windows decides)");
            }
        }

        public static void RestoreIndexes(IEnumerable<int> idx)
        {
            var sb = new StringBuilder();
            foreach (int i in idx)
                sb.AppendFormat("Set-NetIPInterface -InterfaceIndex {0} -AutomaticMetric Enabled -ErrorAction SilentlyContinue;\n", i);
            if (sb.Length > 0) Util.RunPowerShell(sb.ToString());
        }

        static void Raise(Action<string> h, string msg) { if (h != null) h(msg); }
    }
}
