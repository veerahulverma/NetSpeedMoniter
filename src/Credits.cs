using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Web.Script.Serialization;

namespace NetSpeedMonitor
{
    /// <summary>Developer credit, loaded live from the GitHub profile (cached for offline use).</summary>
    internal static class Credits
    {
        public const string GitHubUser = "veerahulverma";
        public const string ProfileUrl = "https://github.com/" + GitHubUser;
        public const string DefaultName = "Rahul Verma";
        public const string Location = "Khakhreru, Fatehpur, India";

        public class Profile
        {
            public string Name = DefaultName, Company = "", Blog = "", Bio = "", AvatarUrl = "";
        }

        static string ProfileFile { get { return Path.Combine(AppSettings.DataDir, "credit-profile.txt"); } }
        static string AvatarFile { get { return Path.Combine(AppSettings.DataDir, "credit-avatar.png"); } }

        public static Profile LoadCached()
        {
            var p = new Profile();
            try
            {
                if (File.Exists(ProfileFile))
                    foreach (var line in File.ReadAllLines(ProfileFile))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i), v = line.Substring(i + 1);
                        if (k == "name" && v.Length > 0) p.Name = v;
                        else if (k == "company") p.Company = v;
                        else if (k == "blog") p.Blog = v;
                        else if (k == "bio") p.Bio = v;
                        else if (k == "avatar") p.AvatarUrl = v;
                    }
            }
            catch { }
            return p;
        }

        public static byte[] LoadCachedAvatar()
        {
            try { return File.Exists(AvatarFile) ? File.ReadAllBytes(AvatarFile) : null; }
            catch { return null; }
        }

        /// <summary>Fast multi-address download, falling back to WebClient (which honours proxy settings).</summary>
        static byte[] Download(string url)
        {
            try { return FastHttp.Get(url); }
            catch
            {
                using (var wc = new WebClient())
                {
                    wc.Headers[HttpRequestHeader.UserAgent] = "NetSpeedMonitor/" + Program.Version;
                    return wc.DownloadData(url);
                }
            }
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v).Replace("\r", " ").Replace("\n", " ").Trim() : "";
        }

        /// <summary>Reads the live GitHub profile (name, company, website, photo URL).</summary>
        public static Profile Fetch()
        {
            string json = System.Text.Encoding.UTF8.GetString(Download("https://api.github.com/users/" + GitHubUser));
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            var p = new Profile
            {
                Name = Str(d, "name"),
                Company = Str(d, "company"),
                Blog = Str(d, "blog"),
                Bio = Str(d, "bio"),
                AvatarUrl = Str(d, "avatar_url")
            };
            if (p.Name.Length == 0) p.Name = DefaultName;
            try
            {
                File.WriteAllLines(ProfileFile, new[] {
                    "name=" + p.Name, "company=" + p.Company, "blog=" + p.Blog, "bio=" + p.Bio, "avatar=" + p.AvatarUrl });
            }
            catch { }
            return p;
        }

        /// <summary>Downloads the current GitHub profile photo (GitHub keeps the URL stable when the photo changes).</summary>
        public static byte[] FetchAvatar(string avatarUrl)
        {
            string url = string.IsNullOrEmpty(avatarUrl)
                ? ProfileUrl + ".png?size=256"
                : avatarUrl + (avatarUrl.Contains("?") ? "&" : "?") + "s=256";
            byte[] data = Download(url);
            try { File.WriteAllBytes(AvatarFile, data); } catch { }
            return data;
        }
    }
}
