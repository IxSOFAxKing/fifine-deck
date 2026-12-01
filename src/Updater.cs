// Updater.cs - keeps the plugin up to date from GitHub releases.
//
//   - Checks the repository's latest release shortly after starting, then every 6 hours.
//   - If there's a newer version it shows a popup, and the optional "Deck Update" key lights up.
//   - Holding the "Deck Update" key (or turning on auto-install in its settings) installs it:
//     downloads the release zip and runs update.ps1, which closes the Fifine software,
//     replaces the plugin files and opens the Fifine software again. Your buttons are untouched.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static class Updater
{
    // Set by the release build from the repository it's built in (see .github/workflows/release.yml)
    public const string Repo = "__REPO__";
    const string AssetName = "AdamDeck.zip";
    const string UpdateAction = "com.adam.deck.update";

    static string latestTag, latestUrl;
    static bool notified, installing;
    static readonly Dictionary<string, Dictionary<string, object>> keys = new Dictionary<string, Dictionary<string, object>>();
    static readonly Dictionary<string, DateTime> pressed = new Dictionary<string, DateTime>();

    public static string CurrentVersion
    {
        get
        {
            try
            {
                Dictionary<string, object> m = new JavaScriptSerializer().DeserializeObject(
                    File.ReadAllText(Path.Combine(DeckHost.PluginDir, "manifest.json"))) as Dictionary<string, object>;
                object v;
                return m != null && m.TryGetValue("Version", out v) ? v.ToString() : "0.0.0";
            }
            catch { return "0.0.0"; }
        }
    }

    public static void Init()
    {
        System.Windows.Forms.Timer first = new System.Windows.Forms.Timer();
        first.Interval = 20000;   // give the deck time to settle after starting
        first.Tick += delegate { first.Stop(); first.Dispose(); CheckSoon(); };
        first.Start();

        System.Windows.Forms.Timer every = new System.Windows.Forms.Timer();
        every.Interval = 6 * 60 * 60 * 1000;
        every.Tick += delegate { CheckSoon(); };
        every.Start();
    }

    // ---------------- the "Deck Update" key ----------------

    public static void Handle(string msg)
    {
        Dictionary<string, object> m = new JavaScriptSerializer().DeserializeObject(msg) as Dictionary<string, object>;
        if (m == null) return;
        string ev = Str(m, "event"), context = Str(m, "context");
        Dictionary<string, object> payload = Get(m, "payload") as Dictionary<string, object>;
        Dictionary<string, object> settings = (payload != null ? Get(payload, "settings") : null) as Dictionary<string, object> ?? new Dictionary<string, object>();
        if (context == null) return;

        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                keys[context] = settings;
                ShowKey(context);
                break;
            case "willDisappear":
                keys.Remove(context);
                break;
            case "keyDown":
                keys[context] = settings;
                pressed[context] = DateTime.UtcNow;
                break;
            case "keyUp":
                DateTime t;
                if (!pressed.TryGetValue(context, out t)) return;
                pressed.Remove(context);
                if ((DateTime.UtcNow - t).TotalMilliseconds >= 800 && IsNewer(latestTag))
                    Install();                                   // held: install now
                else
                {
                    DeckHost.ShowOsd("T|E895|Checking for deck updates...");
                    CheckSoon(true);                             // tapped: check now
                }
                break;
        }
    }

    static void ShowKey(string context)
    {
        bool avail = IsNewer(latestTag);
        string title = avail ? "Update\n" + latestTag + "\nhold" : "v" + CurrentVersion;
        DeckHost.Send(new Dictionary<string, object> { { "event", "setState" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "state", avail ? 1 : 0 } } } });
        DeckHost.Send(new Dictionary<string, object> { { "event", "setTitle" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "title", title }, { "target", 0 } } } });
    }

    static bool AutoInstall()
    {
        foreach (Dictionary<string, object> s in keys.Values) if (Str(s, "auto") == "true") return true;
        return false;
    }

    // ---------------- checking ----------------

    static int checking;

    static void CheckSoon(bool manual = false)
    {
        if (Repo.Contains("__")) return;   // not a release build
        if (Interlocked.Exchange(ref checking, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            string tag = null, url = null;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
                req.UserAgent = "AdamDeck-updater";
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader r = new StreamReader(resp.GetResponseStream()))
                {
                    Dictionary<string, object> rel = new JavaScriptSerializer().DeserializeObject(r.ReadToEnd()) as Dictionary<string, object>;
                    tag = Str(rel, "tag_name");
                    object[] assets = Get(rel, "assets") as object[];
                    if (assets != null)
                        foreach (object a in assets)
                            if (Str(a as Dictionary<string, object>, "name") == AssetName)
                                url = Str(a as Dictionary<string, object>, "browser_download_url");
                }
            }
            catch { }
            DeckHost.Ui.BeginInvoke((MethodInvoker)delegate
            {
                Interlocked.Exchange(ref checking, 0);
                if (tag != null && url != null) { latestTag = tag; latestUrl = url; }
                foreach (string k in new List<string>(keys.Keys)) ShowKey(k);
                if (IsNewer(latestTag))
                {
                    if (AutoInstall()) { Install(); return; }
                    if (!notified || manual)
                    {
                        notified = true;
                        DeckHost.ShowOsd("T|E895|Deck update " + latestTag + " available");
                    }
                }
                else if (manual)
                    DeckHost.ShowOsd(tag == null ? "T|E7BA|Couldn't reach GitHub" : "T|E73E|Deck is up to date (v" + CurrentVersion + ")");
            });
        });
    }

    static bool IsNewer(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return false;
        return Compare(tag.TrimStart('v', 'V'), CurrentVersion) > 0;
    }

    static int Compare(string a, string b)
    {
        int[] x = Parts(a), y = Parts(b);
        for (int i = 0; i < 3; i++) if (x[i] != y[i]) return x[i].CompareTo(y[i]);
        return 0;
    }

    static int[] Parts(string v)
    {
        int[] r = new int[3];
        string[] p = Regex.Replace(v ?? "", "[^0-9.]", "").Split('.');
        for (int i = 0; i < 3 && i < p.Length; i++) int.TryParse(p[i], out r[i]);
        return r;
    }

    // ---------------- installing ----------------

    static void Install()
    {
        if (installing || latestUrl == null) return;
        installing = true;
        DeckHost.ShowOsd("T|E896|Downloading deck update " + latestTag + "...");
        string url = latestUrl;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "AdamDeckUpdate");
                Directory.CreateDirectory(dir);
                string zip = Path.Combine(dir, AssetName);
                using (WebClient wc = new WebClient())
                {
                    wc.Headers[HttpRequestHeader.UserAgent] = "AdamDeck-updater";
                    wc.DownloadFile(url, zip);
                }
                string script = Path.Combine(DeckHost.PluginDir, "update.ps1");
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" -Zip \"" + zip +
                    "\" -PluginDir \"" + DeckHost.PluginDir.TrimEnd('\\') + "\" -PluginPid " + Process.GetCurrentProcess().Id);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
                DeckHost.Ui.BeginInvoke((MethodInvoker)delegate { DeckHost.ShowOsd("T|E896|Installing update, the deck will restart..."); });
            }
            catch
            {
                DeckHost.Ui.BeginInvoke((MethodInvoker)delegate
                {
                    installing = false;
                    DeckHost.ShowOsd("T|E7BA|Deck update failed to download");
                });
            }
        });
    }

    // ---------------- helpers ----------------

    static object Get(Dictionary<string, object> d, string k)
    {
        object v;
        return d != null && d.TryGetValue(k, out v) ? v : null;
    }

    static string Str(Dictionary<string, object> d, string k)
    {
        object v = Get(d, k);
        return v == null ? null : v.ToString();
    }
}
