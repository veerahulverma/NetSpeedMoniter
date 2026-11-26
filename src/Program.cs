using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("NetSpeed Monitor")]
[assembly: AssemblyDescription("Live upload/download speed on the taskbar with automatic internet connection switching")]
[assembly: AssemblyProduct("NetSpeed Monitor")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Rahul Verma - MIT License")]
[assembly: AssemblyVersion("1.5.0.0")]
[assembly: AssemblyFileVersion("1.5.0.0")]

namespace NetSpeedMonitor
{
    internal static class Program
    {
        public const string AppName = "NetSpeed Monitor";
        public const string Version = "1.5.0";
        /// <summary>Where the source code lives. Change this to the repository URL once it is published.</summary>
        public const string SourceUrl = "https://github.com/veerahulverma";
        const string MutexName = "Local\\NetSpeedMonitor_SingleInstance_7F3A";
        static Mutex mutex;
        public static bool RunTaskAfterExit;

        [STAThread]
        static int Main(string[] args)
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string a = " " + string.Join(" ", args).ToLowerInvariant() + " ";

            // Safety net for Combined internet (no window, no single-instance check).
            if (a.Contains(" /restoreproxy "))
            {
                try { SystemProxy.RestoreIfDead(); } catch { }
                return 0;
            }
            if (a.Contains(" /watchdog "))
            {
                int pid;
                var parts = a.Trim().Split(' ');
                if (int.TryParse(parts[parts.Length - 1], out pid))
                {
                    try { Process.GetProcessById(pid).WaitForExit(); } catch { }
                    Thread.Sleep(1500);   // a restarted instance may take over the balancer
                    try { SystemProxy.RestoreIfDead(); } catch { }
                }
                return 0;
            }

            try
            {
                if (a.Contains(" /install ")) return Installer.Install(a.Contains(" autostart "), a.Contains(" desktop "));
                if (a.Contains(" /uninstall ")) return Installer.Uninstall(a.Contains(" /quiet "));
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            bool relaunch = a.Contains(" /relaunch ");
            if (!TryAcquire(relaunch ? 10000 : 0))
            {
                Util.SignalShow();   // already running: bring its window up
                return 0;
            }

            // Installed copy + normal launch: hand over to the elevated scheduled task (no UAC prompt).
            if (!Util.IsAdmin && !relaunch && !a.Contains(" /noelevate ") && Installer.TaskExists())
            {
                ReleaseMutex();
                Util.WriteShowFlag();
                if (Installer.RunTask() && WaitForInstance(8000)) return 0;
                Util.ConsumeShowFlag();
                if (!TryAcquire(3000)) { Util.SignalShow(); return 0; }
            }

            bool flag = Util.ConsumeShowFlag();
            bool show = !a.Contains(" /tray ") || flag;

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Debug.WriteLine(e.Exception);
            try
            {
                string open = a.Contains(" /speedtest ") ? "speedtest" : a.Contains(" /about ") ? "about" : a.Contains(" /flyout ") ? "flyout" : null;
                int pi = a.IndexOf(" /page:");
                if (pi >= 0) open = "page:" + a.Substring(pi + 7).Trim().Split(' ')[0];
                Application.Run(new AppCore(show && open == null, open));
            }
            catch (Exception ex)
            {
                MessageBox.Show(AppName + " stopped because of an error:\n\n" + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            ReleaseMutex();

            if (RunTaskAfterExit)
            {
                Util.WriteShowFlag();
                Installer.RunTask();
            }
            return 0;
        }

        static bool TryAcquire(int waitMs)
        {
            try
            {
                bool created;
                mutex = new Mutex(false, MutexName, out created);
                try
                {
                    if (mutex.WaitOne(waitMs)) return true;
                }
                catch (AbandonedMutexException) { return true; }
                mutex.Close();
                mutex = null;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // Held by an elevated instance.
                mutex = null;
                return false;
            }
        }

        static void ReleaseMutex()
        {
            if (mutex == null) return;
            try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Close(); } catch { }
            mutex = null;
        }

        static bool WaitForInstance(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                try { using (Mutex.OpenExisting(MutexName)) return true; }
                catch (UnauthorizedAccessException) { return true; }
                catch (WaitHandleCannotBeOpenedException) { }
                Thread.Sleep(150);
            }
            return false;
        }
    }
}
