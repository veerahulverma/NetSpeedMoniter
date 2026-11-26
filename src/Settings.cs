using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace NetSpeedMonitor
{
    /// <summary>User preferences, stored in %APPDATA%\NetSpeedMonitor\settings.ini</summary>
    internal class AppSettings
    {
        public bool ShowWidget = true;
        public bool PositionLeft = false;
        public int OffsetLeft = 8;
        public int OffsetRight = 8;
        public bool UseBits = false;
        public int TextColor = 0;          // 0 = auto (follow taskbar theme), 1 = white, 2 = black
        public float FontSize = 9f;
        public bool AutoSwitch = false;
        public bool AutoStart = true;
        public bool Notify = true;
        public bool ColoredArrows = false;   // false = arrows in the same colour as the clock text
        public bool BondOn = false;
        public string BondServer = "";
        public string BondPassword = "";       // kept encrypted on disk (Windows DPAPI, this user only)
        public bool CombinedOn = false;
        public bool CombinedSticky = true;
        public bool AdBlock = false;
        public bool AdFullList = true;
        public string DnsChoice = "";          // "" = never changed by the app
        public string DnsCustom1 = "", DnsCustom2 = "";
        public bool LockPosition = true;     // taskbar speed cannot be dragged
        public int AppTheme = 0;             // 0 = follow Windows, 1 = light, 2 = dark
        public float FontScale = 1f;         // 1 = exactly the taskbar clock size
        public List<string> Priority = new List<string>();   // adapter IDs, highest priority first

        // Interface indexes whose metric we changed, so they can be restored later.
        List<int> managed = new List<int>();
        static readonly object FileLock = new object();

        public static string DataDir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetSpeedMonitor");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        static string FilePath { get { return Path.Combine(DataDir, "settings.ini"); } }

        public bool HasManaged { get { lock (FileLock) return managed.Count > 0; } }

        public void AddManaged(IEnumerable<int> idx)
        {
            lock (FileLock)
                foreach (int i in idx)
                    if (!managed.Contains(i)) managed.Add(i);
        }

        public List<int> TakeManaged()
        {
            lock (FileLock)
            {
                var r = new List<int>(managed);
                managed.Clear();
                return r;
            }
        }

        public static AppSettings Load()
        {
            var s = new AppSettings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();
                    int n; float f;
                    switch (k)
                    {
                        case "ShowWidget": s.ShowWidget = v == "1"; break;
                        case "PositionLeft": s.PositionLeft = v == "1"; break;
                        case "OffsetLeft": if (int.TryParse(v, out n)) s.OffsetLeft = n; break;
                        case "OffsetRight": if (int.TryParse(v, out n)) s.OffsetRight = n; break;
                        case "UseBits": s.UseBits = v == "1"; break;
                        case "TextColor": if (int.TryParse(v, out n)) s.TextColor = n; break;
                        case "FontSize":
                            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f) && f >= 6 && f <= 20) s.FontSize = f;
                            break;
                        case "AutoSwitch": s.AutoSwitch = v == "1"; break;
                        case "AutoStart": s.AutoStart = v == "1"; break;
                        case "Notify": s.Notify = v == "1"; break;
                        case "ColoredArrows": s.ColoredArrows = v == "1"; break;
                        case "BondOn": s.BondOn = v == "1"; break;
                        case "BondServer": s.BondServer = v; break;
                        case "BondPassword": s.BondPassword = Unprotect(v); break;
                        case "CombinedOn": s.CombinedOn = v == "1"; break;
                        case "CombinedSticky": s.CombinedSticky = v == "1"; break;
                        case "AdBlock": s.AdBlock = v == "1"; break;
                        case "AdFullList": s.AdFullList = v == "1"; break;
                        case "DnsChoice": s.DnsChoice = v; break;
                        case "DnsCustom1": s.DnsCustom1 = v; break;
                        case "DnsCustom2": s.DnsCustom2 = v; break;
                        case "LockPosition": s.LockPosition = v == "1"; break;
                        case "AppTheme": if (int.TryParse(v, out n) && n >= 0 && n <= 2) s.AppTheme = n; break;
                        case "FontScale":
                            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f) && f >= 0.7f && f <= 1.5f) s.FontScale = f;
                            break;
                        case "Priority":
                            s.Priority = v.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                            break;
                        case "Managed":
                            foreach (string x in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                                if (int.TryParse(x, out n) && n > 0) s.managed.Add(n);
                            break;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            lock (FileLock)
            {
                try
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("ShowWidget=" + B(ShowWidget));
                    sb.AppendLine("PositionLeft=" + B(PositionLeft));
                    sb.AppendLine("OffsetLeft=" + OffsetLeft);
                    sb.AppendLine("OffsetRight=" + OffsetRight);
                    sb.AppendLine("UseBits=" + B(UseBits));
                    sb.AppendLine("TextColor=" + TextColor);
                    sb.AppendLine("FontSize=" + FontSize.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("AutoSwitch=" + B(AutoSwitch));
                    sb.AppendLine("AutoStart=" + B(AutoStart));
                    sb.AppendLine("Notify=" + B(Notify));
                    sb.AppendLine("ColoredArrows=" + B(ColoredArrows));
                    sb.AppendLine("BondOn=" + B(BondOn));
                    sb.AppendLine("BondServer=" + BondServer);
                    sb.AppendLine("BondPassword=" + Protect(BondPassword));
                    sb.AppendLine("CombinedOn=" + B(CombinedOn));
                    sb.AppendLine("CombinedSticky=" + B(CombinedSticky));
                    sb.AppendLine("AdBlock=" + B(AdBlock));
                    sb.AppendLine("AdFullList=" + B(AdFullList));
                    sb.AppendLine("DnsChoice=" + DnsChoice);
                    sb.AppendLine("DnsCustom1=" + DnsCustom1);
                    sb.AppendLine("DnsCustom2=" + DnsCustom2);
                    sb.AppendLine("LockPosition=" + B(LockPosition));
                    sb.AppendLine("AppTheme=" + AppTheme);
                    sb.AppendLine("FontScale=" + FontScale.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("Priority=" + string.Join("|", Priority));
                    sb.AppendLine("Managed=" + string.Join(",", managed));
                    string tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, sb.ToString());
                    File.Copy(tmp, FilePath, true);
                    File.Delete(tmp);
                }
                catch { }
            }
        }

        static string B(bool b) { return b ? "1" : "0"; }

        static string Protect(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try
            {
                return Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            }
            catch { return ""; }
        }

        static string Unprotect(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try
            {
                return Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                    Convert.FromBase64String(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            }
            catch { return ""; }
        }
    }
}
