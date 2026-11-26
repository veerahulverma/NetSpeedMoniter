using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace NetSpeedMonitor
{
    internal static class Util
    {
        public static readonly uint WM_SHOWME = Native.RegisterWindowMessage("NetSpeedMonitor_ShowMe_7F3A");

        static bool? isAdmin;
        public static bool IsAdmin
        {
            get
            {
                if (!isAdmin.HasValue)
                {
                    using (var id = WindowsIdentity.GetCurrent())
                        isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
                return isAdmin.Value;
            }
        }

        public static void SignalShow()
        {
            Native.PostMessage(Native.HWND_BROADCAST, WM_SHOWME, IntPtr.Zero, IntPtr.Zero);
        }

        // "Show the main window" flag used when a normal launch hands over to the elevated scheduled task.
        static string FlagPath { get { return Path.Combine(AppSettings.DataDir, "show.flag"); } }

        public static void WriteShowFlag()
        {
            try { File.WriteAllText(FlagPath, DateTime.UtcNow.Ticks.ToString()); } catch { }
        }

        public static bool ConsumeShowFlag()
        {
            try
            {
                if (!File.Exists(FlagPath)) return false;
                bool fresh = (DateTime.UtcNow - File.GetLastWriteTimeUtc(FlagPath)).TotalSeconds < 60;
                File.Delete(FlagPath);
                return fresh;
            }
            catch { return false; }
        }

        public static string SystemTool(string name)
        {
            return Path.Combine(Environment.SystemDirectory, name);
        }

        /// <summary>Runs a process with no window, returns the exit code or -1.</summary>
        public static int RunHidden(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    p.OutputDataReceived += delegate { };
                    p.ErrorDataReceived += delegate { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return -1;
                    }
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }

        public static bool RunPowerShell(string script)
        {
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string ps = SystemTool(@"WindowsPowerShell\v1.0\powershell.exe");
            return RunHidden(ps, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + enc, 30000) == 0;
        }

        public static string FormatSpeed(double bytesPerSec, bool bits)
        {
            if (bytesPerSec < 0) bytesPerSec = 0;
            string[] u;
            double v;
            int i = 0;
            if (bits)
            {
                u = new[] { "bps", "Kbps", "Mbps", "Gbps" };
                v = bytesPerSec * 8;
                while (v >= 1000 && i < 3) { v /= 1000; i++; }
            }
            else
            {
                u = new[] { "B/s", "KB/s", "MB/s", "GB/s" };
                v = bytesPerSec;
                while (v >= 1000 && i < 3) { v /= 1024; i++; }
            }
            string num = i == 0 ? Math.Round(v).ToString("0") : (v < 100 ? v.ToString("0.0") : v.ToString("0"));
            return num + " " + u[i];
        }

        public static string FormatBytes(long bytes)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            string num = i == 0 ? v.ToString("0") : (v < 10 ? v.ToString("0.00") : v < 100 ? v.ToString("0.0") : v.ToString("0"));
            return num + " " + u[i];
        }
    }
}
