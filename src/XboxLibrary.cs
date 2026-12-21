// XboxLibrary.cs - finds games installed through the Xbox app / Microsoft Store (including PC Game Pass)
// so they show up in the game overlay next to Steam games.
//
// How: Windows keeps a list of every installed app package in the registry. A package is a game if its
// folder has a MicrosoftGame.config file (every Xbox PC game has one). That file gives the name and the
// ID used to launch it. Cover art ("poster") comes from the Microsoft Store catalog and is saved in
// %APPDATA%\SonarOSD\xbox-art.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml;
using Microsoft.Win32;

static class XboxLibrary
{
    const string PackagesKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    public static List<Game> Load()
    {
        List<Game> games = new List<Game>();
        HashSet<string> seen = new HashSet<string>();
        using (RegistryKey root = Registry.CurrentUser.OpenSubKey(PackagesKey))
        {
            if (root == null) return games;
            foreach (string fullName in root.GetSubKeyNames())
            {
                try
                {
                    using (RegistryKey k = root.OpenSubKey(fullName))
                    {
                        string folder = k == null ? null : k.GetValue("PackageRootFolder") as string;
                        if (string.IsNullOrEmpty(folder)) continue;
                        string config = Path.Combine(folder, "MicrosoftGame.config");
                        if (!File.Exists(config)) continue;

                        // PackageFullName = Name_Version_Arch_Resource_PublisherId  ->  family name = Name_PublisherId
                        string[] parts = fullName.Split('_');
                        if (parts.Length < 2) continue;
                        string family = parts[0] + "_" + parts[parts.Length - 1];
                        if (!seen.Add(family)) continue;   // several versions of the same game

                        XmlDocument x = new XmlDocument();
                        x.Load(config);
                        string appId = Attr(x, "//*[local-name()='Executable']", "Id") ?? "Game";
                        string name = Attr(x, "//*[local-name()='ShellVisuals']", "DefaultDisplayName");
                        if (name == null || name.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase))
                        {
                            string dn = k.GetValue("DisplayName") as string;
                            name = dn != null && !dn.StartsWith("@") && !dn.StartsWith("ms-resource") ? dn : Pretty(parts[0]);
                        }
                        string logo = Attr(x, "//*[local-name()='ShellVisuals']", "Square480x480Logo")
                                   ?? Attr(x, "//*[local-name()='ShellVisuals']", "Square150x150Logo")
                                   ?? Attr(x, "//*[local-name()='ShellVisuals']", "StoreLogo");

                        List<string> programs = new List<string>();
                        foreach (XmlNode e in x.SelectNodes("//*[local-name()='Executable']"))
                        {
                            XmlAttribute a = e.Attributes == null ? null : e.Attributes["Name"];
                            string p = a == null ? "" : Path.GetFileNameWithoutExtension(a.Value);
                            if (p.Length > 0 && !p.Equals("gamelaunchhelper", StringComparison.OrdinalIgnoreCase)) programs.Add(p);
                        }

                        games.Add(new Game
                        {
                            Source = "xbox",
                            AppId = family + "!" + appId,       // what Windows uses to start it
                            Family = family,
                            Programs = programs,
                            Name = name,
                            LocalLogo = logo == null ? null : Path.Combine(folder, logo),
                            LastPlayed = 0   // Windows doesn't record when Xbox games were last played

                        });
                    }
                }
                catch { }
            }
        }
        return games;
    }

    static string Attr(XmlDocument x, string xpath, string attr)
    {
        XmlNode n = x.SelectSingleNode(xpath);
        if (n == null || n.Attributes == null || n.Attributes[attr] == null) return null;
        string v = n.Attributes[attr].Value;
        return string.IsNullOrEmpty(v) ? null : v;
    }

    // "Microsoft.254428597CFE2" -> not pretty, but better than nothing: drop the publisher prefix and split words
    static string Pretty(string id)
    {
        string n = id.Contains(".") ? id.Substring(id.LastIndexOf('.') + 1) : id;
        return Regex.Replace(n, "(?<=[a-z])(?=[A-Z])", " ");
    }

    // Rough "recently played": newest file write in the game's save/config area isn't reachable, so use the
    // package folder's last access time (Windows updates it when the game runs on most setups)
    static long LastUsed(string folder)
    {
        try { return (long)(Directory.GetLastAccessTimeUtc(folder) - new DateTime(1970, 1, 1)).TotalSeconds; }
        catch { return 0; }
    }

    // ---------------- artwork ----------------

    // Address of a wide picture for the Home Assistant dashboard ("" if the Store has none). Also fills in the Store's title.
    public static string WideArtUrl(Game g)
    {
        try
        {
            string url = "https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&value=" +
                         Uri.EscapeDataString(g.Family) + "&market=US&languages=en-us&fieldsTemplate=details";
            string json;
            using (WebClient wc = new WebClient()) { wc.Encoding = System.Text.Encoding.UTF8; wc.Headers[HttpRequestHeader.UserAgent] = "AdamDeck"; json = wc.DownloadString(url); }
            object[] products = Get(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json) as Dictionary<string, object>, "Products") as object[];
            object[] lps = products == null || products.Length == 0 ? null : Get(products[0] as Dictionary<string, object>, "LocalizedProperties") as object[];
            Dictionary<string, object> lp = lps == null || lps.Length == 0 ? null : lps[0] as Dictionary<string, object>;
            string title = Get(lp, "ProductTitle") as string;
            if (!string.IsNullOrEmpty(title)) g.Name = title;
            object[] images = Get(lp, "Images") as object[];
            if (images != null)
                foreach (string want in new[] { "SuperHeroArt", "TitledHeroArt", "Poster", "BoxArt" })
                    foreach (object o in images)
                    {
                        Dictionary<string, object> im = o as Dictionary<string, object>;
                        string uri = Get(im, "Uri") as string;
                        if (string.IsNullOrEmpty(uri) || !string.Equals(Get(im, "ImagePurpose") as string, want, StringComparison.OrdinalIgnoreCase)) continue;
                        if (uri.StartsWith("//")) uri = "https:" + uri;
                        if (uri.StartsWith("http://")) uri = "https://" + uri.Substring(7);
                        return uri;
                    }
        }
        catch { }
        return "";
    }

    public static Image LoadArt(Game g, List<string> tried)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"SonarOSD\xbox-art");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, Regex.Replace(g.Family, @"[^\w.-]", "_") + ".jpg");
        if (File.Exists(file)) { try { return Read(file); } catch { } }

        // Microsoft Store catalog: look the game up by its package family name and take the poster (2:3) image
        try
        {
            string url = "https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&value=" +
                         Uri.EscapeDataString(g.Family) + "&market=US&languages=en-us&fieldsTemplate=details";
            tried.Add(url);
            string json;
            using (WebClient wc = new WebClient()) { wc.Headers[HttpRequestHeader.UserAgent] = "AdamDeck"; json = wc.DownloadString(url); }
            Dictionary<string, object> root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json) as Dictionary<string, object>;
            object[] products = Get(root, "Products") as object[];
            if (products != null && products.Length > 0)
            {
                object[] lps = Get(products[0] as Dictionary<string, object>, "LocalizedProperties") as object[];
                Dictionary<string, object> lp = lps != null && lps.Length > 0 ? lps[0] as Dictionary<string, object> : null;
                string title = Get(lp, "ProductTitle") as string;
                if (!string.IsNullOrEmpty(title) && (g.Name == null || g.Name.Length == 0 || !g.Name.Contains(" "))) g.Name = title;
                object[] images = Get(lp, "Images") as object[];
                if (images != null)
                    foreach (string want in new[] { "Poster", "BoxArt", "SuperHeroArt", "Logo" })
                        foreach (object o in images)
                        {
                            Dictionary<string, object> im = o as Dictionary<string, object>;
                            if (!string.Equals(Get(im, "ImagePurpose") as string, want, StringComparison.OrdinalIgnoreCase)) continue;
                            string uri = Get(im, "Uri") as string;
                            if (string.IsNullOrEmpty(uri)) continue;
                            if (uri.StartsWith("//")) uri = "https:" + uri;
                            tried.Add(uri);
                            try
                            {
                                using (WebClient wc = new WebClient()) wc.DownloadFile(uri, file);
                                return Read(file);
                            }
                            catch { try { File.Delete(file); } catch { } }
                        }
            }
        }
        catch (Exception ex) { tried.Add("store catalog failed: " + ex.Message); }

        // fall back to the game's own square logo
        if (g.LocalLogo != null)
        {
            string baseName = Path.GetFileNameWithoutExtension(g.LocalLogo), d = Path.GetDirectoryName(g.LocalLogo);
            try
            {
                tried.Add(g.LocalLogo);
                if (File.Exists(g.LocalLogo)) return Read(g.LocalLogo);
                // logos usually exist as "Name.scale-200.png" etc.; take the biggest
                string best = null; long size = 0;
                if (Directory.Exists(d))
                    foreach (string f in Directory.GetFiles(d, baseName + "*" + Path.GetExtension(g.LocalLogo)))
                    { long l = new FileInfo(f).Length; if (l > size) { size = l; best = f; } }
                if (best != null) return Read(best);
            }
            catch { }
        }
        return null;
    }

    static Image Read(string f)
    {
        using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (Image raw = Image.FromStream(fs)) return new Bitmap(raw);
    }

    static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
}
