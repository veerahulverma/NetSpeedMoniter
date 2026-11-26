using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Install / uninstall helpers. Setup.exe copies the program and calls "NetSpeedMonitor.exe /install".
    /// A scheduled task (run with highest privileges at logon) lets the app switch connections
    /// without a UAC prompt every time.
    /// </summary>
    internal static class Installer
    {
        public const string TaskName = "NetSpeed Monitor";
        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NetSpeedMonitor";

        static string Schtasks { get { return Util.SystemTool("schtasks.exe"); } }

        static bool? taskCache;
        public static bool TaskExistsCached()
        {
            if (!taskCache.HasValue) taskCache = TaskExists();
            return taskCache.Value;
        }

        public static bool TaskExists()
        {
            return Util.RunHidden(Schtasks, "/query /tn \"" + TaskName + "\"", 8000) == 0;
        }

        public static bool RunTask()
        {
            return Util.RunHidden(Schtasks, "/run /tn \"" + TaskName + "\"", 8000) == 0;
        }

        static string X(string s) { return SecurityElement.Escape(s); }

        public static bool RegisterTask(bool autostart, string exe)
        {
            bool ok = RegisterTaskXml(TaskName, exe, "/tray", autostart, "PT3S",
                "Starts NetSpeed Monitor (taskbar network speed and automatic connection switching).");
            if (ok) taskCache = true;
            return ok;
        }

        public const string RestoreTaskName = "NetSpeed Monitor Restore";

        /// <summary>
        /// Safety task while Combined internet is on: at sign-in it puts Windows' normal proxy settings back
        /// if NetSpeed Monitor is not running, so the internet can never stay pointed at a stopped balancer.
        /// </summary>
        public static void RegisterRestoreTask(string exe)
        {
            RegisterTaskXml(RestoreTaskName, exe, "/restoreproxy", true, "PT0S",
                "Restores normal internet settings at sign-in if NetSpeed Monitor's Combined internet is not running.");
        }

        public static void DeleteRestoreTask()
        {
            Util.RunHidden(Schtasks, "/delete /tn \"" + RestoreTaskName + "\" /f", 10000);
        }

        static bool RegisterTaskXml(string name, string exe, string args, bool triggerEnabled, string delay, string description)
        {
            string user;
            using (var id = WindowsIdentity.GetCurrent()) user = id.Name;
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>" + X(description) + "</Description></RegistrationInfo>" +
                "<Triggers><LogonTrigger><Enabled>" + (triggerEnabled ? "true" : "false") + "</Enabled><UserId>" + X(user) + "</UserId><Delay>" + delay + "</Delay></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"Author\"><UserId>" + X(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings>" +
                "<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<AllowHardTerminate>true</AllowHardTerminate>" +
                "<StartWhenAvailable>false</StartWhenAvailable>" +
                "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>" +
                "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
                "<AllowStartOnDemand>true</AllowStartOnDemand>" +
                "<Enabled>true</Enabled>" +
                "<Hidden>false</Hidden>" +
                "<RunOnlyIfIdle>false</RunOnlyIfIdle>" +
                "<WakeToRun>false</WakeToRun>" +
                "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>" +
                "<Priority>5</Priority>" +
                "</Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + X(exe) + "</Command><Arguments>" + X(args) + "</Arguments>" +
                "<WorkingDirectory>" + X(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>" +
                "</Task>";
            string tmp = Path.Combine(Path.GetTempPath(), "nsm_task_" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                return Util.RunHidden(Schtasks, "/create /tn \"" + name + "\" /xml \"" + tmp + "\" /f", 20000) == 0;
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }

        static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Program.AppName + ".lnk"); } }
        static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), Program.AppName + ".lnk"); } }

        static void CreateShortcut(string lnk, string target)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            Type st = sc.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
            st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "Live network speed on the taskbar and automatic internet switching" });
            st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }

        public static int Install(bool autostart, bool desktop)
        {
            if (!Util.IsAdmin)
            {
                MessageBox.Show("Please run the installer as administrator.", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 2;
            }
            string exe = Application.ExecutablePath;
            string dir = Path.GetDirectoryName(exe);

            if (!RegisterTask(autostart, exe)) return 3;

            try { CreateShortcut(StartMenuLink, exe); } catch { }
            if (desktop) { try { CreateShortcut(DesktopLink, exe); } catch { } }
            else { try { File.Delete(DesktopLink); } catch { } }

            using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", Program.AppName);
                k.SetValue("DisplayVersion", Program.Version);
                k.SetValue("Publisher", Program.AppName);
                k.SetValue("DisplayIcon", exe + ",0");
                k.SetValue("InstallLocation", dir);
                k.SetValue("UninstallString", "\"" + exe + "\" /uninstall");
                k.SetValue("QuietUninstallString", "\"" + exe + "\" /uninstall /quiet");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
            }

            var s = AppSettings.Load();
            s.AutoStart = autostart;
            s.Save();
            return 0;
        }

        public static int Uninstall(bool quiet)
        {
            string exe = Application.ExecutablePath;
            if (!Util.IsAdmin)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe, "/uninstall" + (quiet ? " /quiet" : "")) { Verb = "runas", UseShellExecute = true });
                }
                catch { }
                return 0;
            }
            if (!quiet && MessageBox.Show("Remove " + Program.AppName + " from this PC?", Program.AppName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return 1;

            // Stop running copies
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id) continue;
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }

            // Give connection priority back to Windows
            var s = AppSettings.Load();
            AutoSwitcher.RestoreIndexes(s.TakeManaged());
            s.Save();

            try { SystemProxy.Disable(); } catch { }
            DeleteRestoreTask();

            // Remove our ad-blocker entries from the hosts file and give DNS back to the router / provider.
            AdBlocker.RemoveAll();
            if (!string.IsNullOrEmpty(s.DnsChoice) && s.DnsChoice != "auto")
            {
                try
                {
                    var idx = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                        .Select(n => { try { return n.GetIPProperties().GetIPv4Properties().Index; } catch { return -1; } })
                        .Where(i => i > 0);
                    DnsManager.Apply("auto", "", "", idx);
                }
                catch { }
            }

            Util.RunHidden(Schtasks, "/delete /tn \"" + TaskName + "\" /f", 10000);
            try { File.Delete(StartMenuLink); } catch { }
            try { File.Delete(DesktopLink); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false); } catch { }

            // Delete the exe (and its folder if empty) once this process has exited.
            string dir = Path.GetDirectoryName(exe);
            try
            {
                var psi = new ProcessStartInfo("cmd.exe",
                    "/c ping 127.0.0.1 -n 3 >nul & del /f /q \"" + exe + "\" & rmdir \"" + dir + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetTempPath()
                };
                Process.Start(psi);
            }
            catch { }

            if (!quiet)
                MessageBox.Show(Program.AppName + " has been removed.", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
    }
}
