using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace NetSpeedMonitor
{
    internal class AdapterInfo
    {
        public string Id, Name = "", Description = "", Kind = "";
        public int IfIndex = -1;
        public bool Present, IsUp, HasGateway, Virtual, Listed;
        public IPAddress IPv4;
        public long LinkSpeed;
        public double DownBps, UpBps;
        public long PrevRx, PrevTx;
        public bool HasPrev;
        // Internet health (written by AutoSwitcher)
        public int OkStreak, FailStreak, LatencyMs = -1;
        public bool EverOk;
        public bool? InternetOk;

        public AdapterInfo Clone() { return (AdapterInfo)MemberwiseClone(); }
    }

    /// <summary>Samples per-adapter byte counters once per second.</summary>
    internal class NetMonitor
    {
        public readonly object Sync = new object();
        readonly Dictionary<string, AdapterInfo> map = new Dictionary<string, AdapterInfo>();
        readonly Stopwatch sw = new Stopwatch();
        public const int HistoryLength = 60;
        public readonly float[] HistoryDown = new float[HistoryLength];
        public readonly float[] HistoryUp = new float[HistoryLength];
        public double TotalDown, TotalUp;
        public long SessionRx, SessionTx;
        public int ActiveIfIndex = -1;

        static readonly Regex VirtualRx = new Regex(
            @"Hyper-V|VirtualBox|VMware|Virtual|vEthernet|WAN Miniport|Loopback|Teredo|isatap|Pseudo|TAP-|Wintun|WireGuard|Npcap|Kernel Debug|ZeroTier|Tailscale|OpenVPN|Fortinet|AnyConnect|Radmin|Hamachi|Docker|WSL|Filter",
            RegexOptions.IgnoreCase);

        public List<AdapterInfo> All { get { return map.Values.ToList(); } }

        public void Sample()
        {
            double secs = sw.IsRunning ? sw.Elapsed.TotalSeconds : 1;
            sw.Restart();
            if (secs < 0.05) secs = 0.05;

            NetworkInterface[] nics;
            try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
            catch { return; }

            double down = 0, up = 0;
            lock (Sync)
            {
                foreach (var a in map.Values) a.Present = false;
                foreach (var n in nics)
                {
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    AdapterInfo a;
                    if (!map.TryGetValue(n.Id, out a))
                    {
                        a = new AdapterInfo { Id = n.Id };
                        map[n.Id] = a;
                    }
                    a.Present = true;
                    a.Name = n.Name;
                    a.Description = n.Description;
                    a.IsUp = n.OperationalStatus == OperationalStatus.Up;
                    a.Virtual = IsVirtual(n);
                    a.Kind = KindOf(n);
                    a.Listed = !a.Virtual;
                    try { a.LinkSpeed = n.Speed; } catch { a.LinkSpeed = 0; }

                    a.IfIndex = -1; a.IPv4 = null; a.HasGateway = false;
                    IPInterfaceProperties p = null;
                    try { p = n.GetIPProperties(); } catch { }
                    if (p != null)
                    {
                        try { var v4 = p.GetIPv4Properties(); if (v4 != null) a.IfIndex = v4.Index; } catch { }
                        if (a.IfIndex < 0)
                            try { var v6 = p.GetIPv6Properties(); if (v6 != null) a.IfIndex = v6.Index; } catch { }
                        try
                        {
                            foreach (var u in p.UnicastAddresses)
                            {
                                if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                                if (u.Address.ToString().StartsWith("169.254.")) continue;
                                a.IPv4 = u.Address;
                                break;
                            }
                            foreach (var gw in p.GatewayAddresses)
                            {
                                if (gw.Address == null) continue;
                                if (gw.Address.Equals(IPAddress.Any) || gw.Address.Equals(IPAddress.IPv6Any)) continue;
                                a.HasGateway = true;
                                break;
                            }
                        }
                        catch { }
                    }

                    long rx = 0, tx = 0;
                    try
                    {
                        var st = n.GetIPv4Statistics();
                        rx = st.BytesReceived;
                        tx = st.BytesSent;
                    }
                    catch { }

                    if (a.HasPrev && a.IsUp)
                    {
                        long dr = Delta(rx, a.PrevRx), dt = Delta(tx, a.PrevTx);
                        a.DownBps = dr / secs;
                        a.UpBps = dt / secs;
                        if (!a.Virtual)
                        {
                            SessionRx += dr;
                            SessionTx += dt;
                        }
                    }
                    else
                    {
                        a.DownBps = a.UpBps = 0;
                    }
                    a.PrevRx = rx; a.PrevTx = tx; a.HasPrev = true;

                    if (a.IsUp && !a.Virtual)
                    {
                        down += a.DownBps;
                        up += a.UpBps;
                    }
                }
                foreach (var a in map.Values)
                    if (!a.Present) { a.IsUp = false; a.DownBps = a.UpBps = 0; a.HasPrev = false; a.Listed = false; }

                TotalDown = down;
                TotalUp = up;
                Push(HistoryDown, (float)down);
                Push(HistoryUp, (float)up);

                uint idx;
                ActiveIfIndex = Native.GetBestInterface(BitConverter.ToUInt32(new byte[] { 8, 8, 8, 8 }, 0), out idx) == 0 ? (int)idx : -1;
            }
        }

        static void Push(float[] h, float v)
        {
            Array.Copy(h, 1, h, 0, h.Length - 1);
            h[h.Length - 1] = v;
        }

        static long Delta(long cur, long prev)
        {
            long d = cur - prev;
            if (d < 0) d = prev <= uint.MaxValue ? d + 4294967296L : 0;   // 32-bit counter wrap
            if (d < 0 || d > 20L * 1024 * 1024 * 1024) d = 0;
            return d;
        }

        static bool IsVirtual(NetworkInterface n)
        {
            switch (n.NetworkInterfaceType)
            {
                case NetworkInterfaceType.Ethernet:
                case NetworkInterfaceType.Wireless80211:
                case NetworkInterfaceType.GigabitEthernet:
                case NetworkInterfaceType.FastEthernetT:
                case NetworkInterfaceType.FastEthernetFx:
                case NetworkInterfaceType.Ppp:
                case NetworkInterfaceType.Wwanpp:
                case NetworkInterfaceType.Wwanpp2:
                    break;
                default:
                    return true;
            }
            return VirtualRx.IsMatch(n.Description + " " + n.Name);
        }

        static string KindOf(NetworkInterface n)
        {
            string d = n.Description ?? "";
            switch (n.NetworkInterfaceType)
            {
                case NetworkInterfaceType.Wireless80211: return "Wi-Fi";
                case NetworkInterfaceType.Ppp:
                case NetworkInterfaceType.Wwanpp:
                case NetworkInterfaceType.Wwanpp2: return "Mobile broadband";
            }
            if (Regex.IsMatch(d, "Bluetooth", RegexOptions.IgnoreCase)) return "Bluetooth";
            if (Regex.IsMatch(d, @"Remote NDIS|RNDIS|Apple Mobile Device|Tether|Internet Sharing", RegexOptions.IgnoreCase)) return "USB tethering";
            return "Ethernet";
        }

        public static int KindRank(string k)
        {
            switch (k)
            {
                case "Ethernet": return 0;
                case "USB tethering": return 1;
                case "Wi-Fi": return 2;
                case "Mobile broadband": return 3;
                case "Bluetooth": return 4;
            }
            return 5;
        }
    }
}
