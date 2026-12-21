// SteamLauncher.cs - "Steam Library" key: opens a full-screen, frosted see-through overlay with every
// installed Steam game as a tile. Pick one with the mouse, keyboard or an Xbox controller to launch it.
//
//   Mouse      : click a game to play, wheel to scroll, click empty space to close
//   Keyboard   : arrows to move, Enter to play, Esc to close, type to search, Backspace to edit the search
//   Controller : d-pad / left stick to move, A to play, B to close, LB / RB to jump a page
//
// Games come from Steam's own files (no login needed); artwork comes from Steam's local cache,
// or is downloaded once from Steam's image server and kept in %APPDATA%\SonarOSD\steam-art.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static class SteamLauncher
{
    const string LauncherAction = "com.adam.pc.steam";

    public static void Handle(string msg)
    {
        Dictionary<string, object> m = new JavaScriptSerializer().DeserializeObject(msg) as Dictionary<string, object>;
        if (m == null) return;
        object ev; m.TryGetValue("event", out ev);
        Dictionary<string, object> payload = null, settings = null;
        object p;
        if (m.TryGetValue("payload", out p)) payload = p as Dictionary<string, object>;

        if ((ev as string) == "sendToPlugin")
        {
            // "Open the overlay now" button in the key's settings (sends its current settings along)
            object cmd = null;
            if (payload != null) payload.TryGetValue("cmd", out cmd);
            if ((cmd as string) != "open") return;
            object s2 = null; payload.TryGetValue("settings", out s2);
            Open(s2 as Dictionary<string, object> ?? new Dictionary<string, object>());
            return;
        }
        if ((ev as string) != "keyDown") return;
        if (payload != null)
        {
            object s; payload.TryGetValue("settings", out s);
            settings = s as Dictionary<string, object>;
        }
        Open(settings ?? new Dictionary<string, object>());
    }

    static LibraryOverlay open;
    public static Form Current { get { return open != null && !open.IsDisposed ? open : null; } }

    public static void Open(Dictionary<string, object> settings)
    {
        if (open != null && !open.IsDisposed) { open.Close(); return; }   // pressing the key again closes it
        List<Game> games = new List<Game>();
        string problem = null;
        bool wantSteam = Str(settings, "steam") != "false", wantXbox = Str(settings, "xbox") != "false";
        if (wantSteam)
        {
            try { games.AddRange(SteamLibrary.Load()); }
            catch (Exception ex) { problem = "Steam: " + ex.Message; }
        }
        if (wantXbox)
        {
            try { games.AddRange(XboxLibrary.Load()); }
            catch (Exception ex) { problem = (problem == null ? "" : problem + ", ") + "Xbox: " + ex.Message; }
        }
        if (games.Count == 0)
        {
            DeckHost.ShowOsd("T|E7BA|" + (problem ?? "No installed games found").Replace("|", "/"));
            return;
        }

        string sort = Str(settings, "sort") ?? "recent";
        if (sort == "name") games.Sort(delegate (Game a, Game b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
        else games.Sort(delegate (Game a, Game b) { int c = b.LastPlayed.CompareTo(a.LastPlayed); return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });

        int darkness = 55;
        int.TryParse(Str(settings, "darkness"), out darkness);
        if (darkness <= 0 || darkness > 100) darkness = 55;
        open = new LibraryOverlay(games, darkness, Str(settings, "title") ?? (wantSteam && wantXbox ? "Game Library" : wantXbox ? "Xbox Games" : "Steam Library"));
        open.Show();
        open.Activate();
    }

    static string Str(Dictionary<string, object> d, string k)
    {
        object v; return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : null;
    }
}

class Game
{
    public string Source = "steam";   // "steam" or "xbox"
    public string AppId, Name;        // Steam app id, or for Xbox the Windows app id (Family!App)
    public string Family, LocalLogo;  // Xbox only
    public List<string> Programs = new List<string>();   // Xbox only: program names, without ".exe"
    public long LastPlayed;
    public Image Art;      // portrait 600x900 art when available
    public bool Loading;
}

// ---------------- reading the Steam library from disk ----------------

static class SteamLibrary
{
    static readonly HashSet<string> skipIds = new HashSet<string> { "228980", "1070560", "1391110", "1628350", "1493710", "2180100" };   // redistributables / runtimes

    public static string SteamPath()
    {
        object p = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null)
                ?? Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null);
        if (p == null) throw new Exception("Steam isn't installed");
        return p.ToString().Replace('/', '\\');
    }

    public static List<Game> Load()
    {
        string steam = SteamPath();
        List<string> libs = new List<string> { steam };
        string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
        if (File.Exists(vdf))
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
            {
                string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                if (!libs.Exists(delegate (string x) { return string.Equals(x.TrimEnd('\\'), lib.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); })) libs.Add(lib);
            }

        Dictionary<string, Game> games = new Dictionary<string, Game>();
        foreach (string lib in libs)
        {
            string apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (string acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    string t = File.ReadAllText(acf);
                    string id = Val(t, "appid"), name = Val(t, "name");
                    if (id == null || name == null || skipIds.Contains(id) || games.ContainsKey(id)) continue;
                    if (Regex.IsMatch(name, "Redistributable|Steam Linux Runtime|Proton |Steamworks", RegexOptions.IgnoreCase)) continue;
                    long flags; long.TryParse(Val(t, "StateFlags"), out flags);
                    if ((flags & 4) == 0) continue;   // not fully installed
                    long last; long.TryParse(Val(t, "LastPlayed"), out last);
                    games[id] = new Game { AppId = id, Name = name, LastPlayed = last };
                }
                catch { }
            }
        }
        return new List<Game>(games.Values);
    }

    static string Val(string text, string key)
    {
        Match m = Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    // Artwork, best first:
    //   1. portrait cover from Steam's own cache (old and new folder layouts)
    //   2. our saved copy of a cover downloaded earlier
    //   3. the cover's real address from Steam's store service (newer games keep art in hashed folders)
    //   4. the classic cover addresses
    //   5. the wide "header" picture (local, then online), shown letterboxed
    // Anything that still has no art gets written to %TEMP%\AdamDeckSteamArt.log for troubleshooting.
    public static Image LoadArt(string appId, string name)
    {
        List<string> tried = new List<string>();
        string cacheDir = null;
        try { cacheDir = Path.Combine(SteamPath(), @"appcache\librarycache"); } catch { }

        Image img = LocalArt(cacheDir, appId, new[] { "library_600x900_2x*.jpg", "library_600x900*.jpg", "library_capsule_2x*.jpg", "library_capsule*.jpg" }, true, tried);
        if (img != null) return img;

        string mine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"SonarOSD\steam-art");
        Directory.CreateDirectory(mine);
        string portraitFile = Path.Combine(mine, appId + "_p.jpg");
        string headerFile = Path.Combine(mine, appId + "_h.jpg");
        if (File.Exists(portraitFile)) { try { return Read(portraitFile); } catch { } }

        List<string> urls = new List<string>();
        string header = null;
        StoreAssetUrls(appId, urls, ref header, tried);
        urls.Add("https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/" + appId + "/library_600x900_2x.jpg");
        urls.Add("https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/" + appId + "/library_600x900.jpg");
        urls.Add("https://cdn.cloudflare.steamstatic.com/steam/apps/" + appId + "/library_600x900.jpg");
        foreach (string u in urls) { img = Download(u, portraitFile, tried); if (img != null) return img; }

        img = LocalArt(cacheDir, appId, new[] { "header*.jpg", "library_hero*.jpg" }, true, tried);
        if (img != null) return img;
        if (File.Exists(headerFile)) { try { return Read(headerFile); } catch { } }
        List<string> hurls = new List<string>();
        if (header != null) hurls.Add(header);
        hurls.Add("https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/" + appId + "/header.jpg");
        hurls.Add("https://cdn.cloudflare.steamstatic.com/steam/apps/" + appId + "/header.jpg");
        foreach (string u in hurls) { img = Download(u, headerFile, tried); if (img != null) return img; }

        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "AdamDeckSteamArt.log"),
                DateTime.Now.ToString("HH:mm:ss") + "  no art for " + appId + " (" + name + ")\r\n    tried: " + string.Join("\r\n           ", tried.ToArray()) + "\r\n");
        }
        catch { }
        return null;
    }

    static Image LocalArt(string cacheDir, string appId, string[] patterns, bool flatToo, List<string> tried)
    {
        if (cacheDir == null || !Directory.Exists(cacheDir)) { tried.Add("(no Steam librarycache folder)"); return null; }
        try
        {
            string sub = Path.Combine(cacheDir, appId);
            foreach (string pat in patterns)
            {
                if (flatToo)
                {
                    // old layout: librarycache\<appid>_library_600x900.jpg
                    foreach (string f in Directory.GetFiles(cacheDir, appId + "_" + pat)) { tried.Add(f); try { return Read(f); } catch { } }
                }
                // new layout: librarycache\<appid>\...\library_600x900.jpg (sometimes inside a hashed folder)
                if (Directory.Exists(sub))
                    foreach (string f in Directory.GetFiles(sub, pat, SearchOption.AllDirectories)) { tried.Add(f); try { return Read(f); } catch { } }
            }
            tried.Add(sub + (Directory.Exists(sub) ? " (no matching pictures)" : " (folder missing)"));
        }
        catch (Exception ex) { tried.Add("local cache error: " + ex.Message); }
        return null;
    }

    // Ask Steam's store service where this game's cover and header live (no login needed)
    static void StoreAssetUrls(string appId, List<string> urls, ref string header, List<string> tried)
    {
        try
        {
            string q = "{\"ids\":[{\"appid\":" + appId + "}],\"context\":{\"language\":\"english\",\"country_code\":\"US\"},\"data_request\":{\"include_assets\":true}}";
            string url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(q);
            tried.Add(url);
            string json;
            using (WebClient wc = new WebClient()) { wc.Headers[HttpRequestHeader.UserAgent] = "AdamDeck"; json = wc.DownloadString(url); }
            Dictionary<string, object> root = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            Dictionary<string, object> resp = Get(root, "response") as Dictionary<string, object>;
            object[] items = Get(resp, "store_items") as object[];
            if (items == null || items.Length == 0) return;
            Dictionary<string, object> assets = Get(items[0] as Dictionary<string, object>, "assets") as Dictionary<string, object>;
            if (assets == null) return;
            string fmt = Get(assets, "asset_url_format") as string;
            if (fmt == null) return;
            foreach (string key in new[] { "library_capsule_2x", "library_capsule" })
            {
                string fn = Get(assets, key) as string;
                if (!string.IsNullOrEmpty(fn)) urls.Add("https://shared.cloudflare.steamstatic.com/store_item_assets/" + fmt.Replace("${FILENAME}", fn));
            }
            string h = Get(assets, "header") as string;
            if (!string.IsNullOrEmpty(h)) header = "https://shared.cloudflare.steamstatic.com/store_item_assets/" + fmt.Replace("${FILENAME}", h);
        }
        catch (Exception ex) { tried.Add("store service failed: " + ex.Message); }
    }

    // Address of a wide picture for the Home Assistant dashboard: the big library banner, or the store header
    public static string WideArtUrl(string appId)
    {
        try
        {
            string q = "{\"ids\":[{\"appid\":" + appId + "}],\"context\":{\"language\":\"english\",\"country_code\":\"US\"},\"data_request\":{\"include_assets\":true}}";
            string json;
            using (WebClient wc = new WebClient()) { wc.Headers[HttpRequestHeader.UserAgent] = "AdamDeck"; json = wc.DownloadString("https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(q)); }
            object[] items = Get(Get(new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>, "response") as Dictionary<string, object>, "store_items") as object[];
            Dictionary<string, object> assets = items == null || items.Length == 0 ? null : Get(items[0] as Dictionary<string, object>, "assets") as Dictionary<string, object>;
            string fmt = Get(assets, "asset_url_format") as string;
            if (fmt != null)
                foreach (string key in new[] { "library_hero", "header" })
                {
                    string fn = Get(assets, key) as string;
                    if (!string.IsNullOrEmpty(fn)) return "https://shared.cloudflare.steamstatic.com/store_item_assets/" + fmt.Replace("${FILENAME}", fn);
                }
        }
        catch { }
        return "https://cdn.cloudflare.steamstatic.com/steam/apps/" + appId + "/header.jpg";
    }

    static Image Download(string url, string file, List<string> tried)
    {
        tried.Add(url);
        try
        {
            using (WebClient wc = new WebClient()) { wc.Headers[HttpRequestHeader.UserAgent] = "AdamDeck"; wc.DownloadFile(url, file); }
            return Read(file);
        }
        catch { try { File.Delete(file); } catch { } return null; }
    }

    static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }

    static Image Read(string f)
    {
        using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (Image raw = Image.FromStream(fs)) return new Bitmap(raw);
    }
}

// ---------------- the overlay window ----------------

class LibraryOverlay : Form
{
    readonly List<Game> all;
    List<Game> shown;
    readonly string heading;
    readonly bool showSource;
    Bitmap backdrop;
    string search = "";
    int selected, scrollRow;
    int hover = -1;
    float s;   // DPI scale
    readonly System.Windows.Forms.Timer pad = new System.Windows.Forms.Timer();
    ushort lastButtons; int stickCooldown;

    // layout
    int cols, rowsVisible, tileW, tileH, gap, left, top;

    public LibraryOverlay(List<Game> games, int darkness, string heading)
    {
        all = games; shown = new List<Game>(games); this.heading = heading;
        showSource = games.Exists(delegate (Game x) { return x.Source == "xbox"; }) && games.Exists(delegate (Game x) { return x.Source == "steam"; });
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Screen scr = Screen.FromPoint(Cursor.Position);
        Bounds = scr.Bounds;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        DoubleBuffered = true;
        s = Native.ScaleFor(scr.Bounds);   // that screen's own Windows scaling

        // frosted background: blurred, darkened snapshot of the screen behind
        try
        {
            using (Bitmap shot = new Bitmap(Bounds.Width, Bounds.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(Bounds.Location, Point.Empty, Bounds.Size);
                backdrop = Frost(shot, darkness);
            }
        }
        catch { backdrop = null; }
        BackColor = Color.FromArgb(12, 12, 16);

        Layout_();
        LoadArtInBackground();

        pad.Interval = 50;
        pad.Tick += delegate { PollController(); };
        pad.Start();
        Deactivate += delegate { Close(); };   // switching away closes it
        Shown += delegate { ForceForeground(); };
    }

    static Bitmap Frost(Bitmap src, int darkness)
    {
        int w = Math.Max(1, src.Width / 24), h = Math.Max(1, src.Height / 24);
        Bitmap result = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using (Bitmap small = new Bitmap(w, h))
        {
            using (Graphics g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(src, 0, 0, w, h); }
            using (Graphics g = Graphics.FromImage(result))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                using (ImageAttributes ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(small, new Rectangle(0, 0, src.Width, src.Height), 0, 0, w, h, GraphicsUnit.Pixel, ia);
                }
                using (SolidBrush b = new SolidBrush(Color.FromArgb((int)(darkness * 2.55), 8, 8, 12))) g.FillRectangle(b, 0, 0, src.Width, src.Height);
            }
        }
        return result;
    }

    void Layout_()
    {
        gap = (int)(22 * s);
        tileW = (int)(Math.Min(200 * s, (Width - 160 * s) / 6));
        tileH = tileW * 3 / 2;
        cols = Math.Max(1, (int)((Width - 160 * s + gap) / (tileW + gap)));
        left = (Width - (cols * tileW + (cols - 1) * gap)) / 2;
        top = (int)(130 * s);
        rowsVisible = Math.Max(1, (int)((Height - top - 80 * s + gap) / (tileH + 36 * s + gap)));
    }

    void LoadArtInBackground()
    {
        List<Game> order = new List<Game>(all);
        ThreadPool.QueueUserWorkItem(delegate
        {
            foreach (Game g in order)
            {
                if (IsDisposed) return;
                if (g.Art != null) continue;
                Image img;
                if (g.Source == "xbox")
                {
                    List<string> tried = new List<string>();
                    img = XboxLibrary.LoadArt(g, tried);
                    if (img == null)
                        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "AdamDeckSteamArt.log"), DateTime.Now.ToString("HH:mm:ss") + "  no art for Xbox game " + g.Family + " (" + g.Name + ")\r\n    tried: " + string.Join("\r\n           ", tried.ToArray()) + "\r\n"); } catch { }
                }
                else img = SteamLibrary.LoadArt(g.AppId, g.Name);
                if (img == null) continue;
                try { BeginInvoke((MethodInvoker)delegate { g.Art = img; Invalidate(); }); } catch { return; }
            }
        });
    }

    // Windows only lets the program you're using take focus; the deck plugin runs in the background,
    // so tap Alt (the standard workaround) to be allowed to bring the overlay to the front for the keyboard.
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    void ForceForeground()
    {
        if (SetForegroundWindow(Handle) && Form.ActiveForm == this) return;
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(Handle);
        Activate();
    }

    // ---------------- drawing ----------------

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (backdrop != null) e.Graphics.DrawImageUnscaled(backdrop, 0, 0);
        else base.OnPaintBackground(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        using (Font h1 = new Font("Segoe UI Semibold", 26 * s, GraphicsUnit.Pixel))
        using (Font h2 = new Font("Segoe UI", 15 * s, GraphicsUnit.Pixel))
        using (SolidBrush white = new SolidBrush(Color.White))
        using (SolidBrush dim = new SolidBrush(Color.FromArgb(170, 255, 255, 255)))
        {
            g.DrawString(heading, h1, white, left, 48 * s);
            string info = search.Length > 0 ? "Search: " + search + "   (" + shown.Count + ")" : shown.Count + " games";
            SizeF sz = g.MeasureString(info, h2);
            g.DrawString(info, h2, dim, Width - left - sz.Width, 60 * s);
            string hint = "Enter / A  Play      Esc / B  Close      Type to search      Arrows / D-pad  Move";
            SizeF hz = g.MeasureString(hint, h2);
            g.DrawString(hint, h2, dim, (Width - hz.Width) / 2, Height - 50 * s);
        }

        if (shown.Count == 0) return;
        int first = scrollRow * cols;
        int last = Math.Min(shown.Count, first + rowsVisible * cols);
        using (Font name = new Font("Segoe UI", 14 * s, GraphicsUnit.Pixel))
            for (int i = first; i < last; i++)
            {
                Rectangle r = TileRect(i);
                DrawTile(g, shown[i], r, i == selected, i == hover, name);
            }

        // scroll indicator
        int totalRows = (shown.Count + cols - 1) / cols;
        if (totalRows > rowsVisible)
        {
            float trackH = rowsVisible * (tileH + 36 * s + gap) - gap;
            float barH = Math.Max(30 * s, trackH * rowsVisible / totalRows);
            float y = top + (trackH - barH) * scrollRow / Math.Max(1, totalRows - rowsVisible);
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillRectangle(tb, Width - left / 2f, top, 4 * s, trackH);
            using (SolidBrush bb = new SolidBrush(Color.FromArgb(180, 255, 255, 255))) g.FillRectangle(bb, Width - left / 2f, y, 4 * s, barH);
        }
    }

    Rectangle TileRect(int i)
    {
        int row = i / cols - scrollRow, col = i % cols;
        return new Rectangle(left + col * (tileW + gap), top + (int)(row * (tileH + 36 * s + gap)), tileW, tileH);
    }

    static GraphicsPath Round(RectangleF r, float rad)
    {
        float d = rad * 2; GraphicsPath p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    void DrawTile(Graphics g, Game game, Rectangle r, bool sel, bool hov, Font nameFont)
    {
        RectangleF rf = r;
        if (sel) rf.Inflate(6 * s, 6 * s);
        else if (hov) rf.Inflate(3 * s, 3 * s);
        float rad = 12 * s;

        // drop shadow
        using (GraphicsPath sh = Round(new RectangleF(rf.X + 4 * s, rf.Y + 8 * s, rf.Width, rf.Height), rad))
        using (SolidBrush b = new SolidBrush(Color.FromArgb(90, 0, 0, 0))) g.FillPath(b, sh);

        using (GraphicsPath p = Round(rf, rad))
        {
            g.SetClip(p);
            if (game.Art != null && game.Art.Width > game.Art.Height)
            {
                // wide header art: blurred, dimmed fill behind, the full picture centered
                float sc = Math.Max(rf.Width / game.Art.Width, rf.Height / game.Art.Height);
                float w = game.Art.Width * sc, h = game.Art.Height * sc;
                using (Bitmap tiny = new Bitmap(game.Art, Math.Max(1, game.Art.Width / 24), Math.Max(1, game.Art.Height / 24)))
                    g.DrawImage(tiny, rf.X + (rf.Width - w) / 2, rf.Y + (rf.Height - h) / 2, w, h);
                using (SolidBrush dimmer = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillPath(dimmer, p);
                float fw = rf.Width, fh = fw * game.Art.Height / game.Art.Width;
                g.DrawImage(game.Art, rf.X, rf.Y + (rf.Height - fh) / 2, fw, fh);
            }
            else if (game.Art != null)
            {
                float sc = Math.Max(rf.Width / game.Art.Width, rf.Height / game.Art.Height);
                float w = game.Art.Width * sc, h = game.Art.Height * sc;
                g.DrawImage(game.Art, rf.X + (rf.Width - w) / 2, rf.Y + (rf.Height - h) / 2, w, h);
            }
            else
            {
                using (LinearGradientBrush lb = new LinearGradientBrush(rf, Color.FromArgb(60, 64, 80), Color.FromArgb(24, 26, 34), LinearGradientMode.Vertical)) g.FillPath(lb, p);
                using (Font f = new Font("Segoe UI Semibold", 17 * s, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(game.Name, f, Brushes.White, RectangleF.Inflate(rf, -10 * s, -10 * s), sf);
            }
            if (!sel) using (SolidBrush veil = new SolidBrush(Color.FromArgb(hov ? 20 : 55, 0, 0, 0))) g.FillPath(veil, p);
            g.ResetClip();

            if (sel)
            {
                // glowing gradient outline, like the deck icons
                using (LinearGradientBrush lb = new LinearGradientBrush(rf, Color.FromArgb(0, 200, 255), Color.FromArgb(190, 90, 255), LinearGradientMode.ForwardDiagonal))
                {
                    for (int k = 3; k >= 1; k--)
                        using (Pen glow = new Pen(Color.FromArgb(40, 120, 160, 255), (4 + k * 5) * s)) g.DrawPath(glow, p);
                    using (Pen edge = new Pen(lb, 4 * s)) g.DrawPath(edge, p);
                }
            }
        }

        // small source label in the corner so Steam and Xbox copies are easy to tell apart
        if (showSource)
        {
            string tag = game.Source == "xbox" ? "XBOX" : "STEAM";
            using (Font f = new Font("Segoe UI Semibold", 10 * s, GraphicsUnit.Pixel))
            {
                SizeF ts = g.MeasureString(tag, f);
                RectangleF pill = new RectangleF(rf.Right - ts.Width - 16 * s, rf.Y + 8 * s, ts.Width + 8 * s, ts.Height + 2 * s);
                using (GraphicsPath pp = Round(pill, pill.Height / 2))
                using (SolidBrush pb = new SolidBrush(game.Source == "xbox" ? Color.FromArgb(210, 16, 124, 16) : Color.FromArgb(210, 23, 26, 33)))
                    g.FillPath(pb, pp);
                g.DrawString(tag, f, Brushes.White, pill.X + 4 * s, pill.Y + 1 * s);
            }
        }

        // name under the tile
        using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        using (SolidBrush b = new SolidBrush(Color.FromArgb(sel ? 255 : 200, 255, 255, 255)))
            g.DrawString(game.Name, nameFont, b, new RectangleF(r.X - 6 * s, r.Bottom + 10 * s, r.Width + 12 * s, 24 * s), sf);
    }

    // ---------------- input ----------------

    void Move(int dx, int dy)
    {
        if (shown.Count == 0) return;
        int n = selected + dx + dy * cols;
        if (dx != 0 && (selected % cols + dx < 0 || selected % cols + dx >= cols)) return;   // don't wrap rows sideways
        selected = Math.Max(0, Math.Min(shown.Count - 1, n));
        EnsureVisible();
        Invalidate();
    }

    void EnsureVisible()
    {
        int row = selected / cols;
        if (row < scrollRow) scrollRow = row;
        if (row >= scrollRow + rowsVisible) scrollRow = row - rowsVisible + 1;
    }

    void Launch(Game game)
    {
        try
        {
            if (game.Source == "xbox") Process.Start("explorer.exe", "shell:AppsFolder\\" + game.AppId);
            else Process.Start(new ProcessStartInfo("steam://rungameid/" + game.AppId) { UseShellExecute = true });
        }
        catch { }
        DeckHost.ShowOsd("T|E7FC|Launching " + game.Name.Replace("|", "/"));
        Close();
    }

    void Filter()
    {
        shown = search.Length == 0 ? new List<Game>(all)
            : all.FindAll(delegate (Game g) { return g.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0; });
        selected = 0; scrollRow = 0;
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Escape: if (search.Length > 0) { search = ""; Filter(); } else Close(); break;
            case Keys.Left: Move(-1, 0); break;
            case Keys.Right: Move(1, 0); break;
            case Keys.Up: Move(0, -1); break;
            case Keys.Down: Move(0, 1); break;
            case Keys.PageDown: Move(0, rowsVisible); break;
            case Keys.PageUp: Move(0, -rowsVisible); break;
            case Keys.Enter: if (selected < shown.Count) Launch(shown[selected]); break;
            case Keys.Back: if (search.Length > 0) { search = search.Substring(0, search.Length - 1); Filter(); } break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        if (char.IsLetterOrDigit(e.KeyChar) || e.KeyChar == ' ' || char.IsPunctuation(e.KeyChar))
        {
            search += e.KeyChar;
            Filter();
            e.Handled = true;
        }
    }

    int HitTest(Point pt)
    {
        int first = scrollRow * cols, last = Math.Min(shown.Count, first + rowsVisible * cols);
        for (int i = first; i < last; i++) if (TileRect(i).Contains(pt)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = HitTest(e.Location);
        if (h != hover) { hover = h; if (h >= 0) selected = h; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        int h = HitTest(e.Location);
        if (h >= 0) Launch(shown[h]);
        else Close();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int totalRows = (shown.Count + cols - 1) / cols;
        scrollRow = Math.Max(0, Math.Min(Math.Max(0, totalRows - rowsVisible), scrollRow - Math.Sign(e.Delta)));
        Invalidate();
    }

    // ---- Xbox / XInput controller ----
    [StructLayout(LayoutKind.Sequential)]
    struct XINPUT_STATE { public uint dwPacketNumber; public ushort wButtons; public byte bLeftTrigger, bRightTrigger; public short sThumbLX, sThumbLY, sThumbRX, sThumbRY; }
    [DllImport("xinput1_4.dll")] static extern int XInputGetState(int user, out XINPUT_STATE state);

    void PollController()
    {
        XINPUT_STATE st;
        bool any = false;
        for (int i = 0; i < 4 && !any; i++)
        {
            try { if (XInputGetState(i, out st) != 0) continue; } catch { pad.Stop(); return; }
            any = true;
            ushort b = st.wButtons, pressed = (ushort)(b & ~lastButtons);
            lastButtons = b;
            if ((pressed & 0x0001) != 0) Move(0, -1);
            if ((pressed & 0x0002) != 0) Move(0, 1);
            if ((pressed & 0x0004) != 0) Move(-1, 0);
            if ((pressed & 0x0008) != 0) Move(1, 0);
            if ((pressed & 0x0100) != 0) Move(0, -rowsVisible);   // LB
            if ((pressed & 0x0200) != 0) Move(0, rowsVisible);    // RB
            if ((pressed & 0x1000) != 0 && selected < shown.Count) { Launch(shown[selected]); return; }   // A
            if ((pressed & 0x2000) != 0) { Close(); return; }     // B

            // left stick, with a short repeat delay
            if (stickCooldown > 0) { stickCooldown--; continue; }
            const short dead = 16000;
            if (st.sThumbLX < -dead) { Move(-1, 0); stickCooldown = 4; }
            else if (st.sThumbLX > dead) { Move(1, 0); stickCooldown = 4; }
            else if (st.sThumbLY > dead) { Move(0, -1); stickCooldown = 4; }
            else if (st.sThumbLY < -dead) { Move(0, 1); stickCooldown = 4; }
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        pad.Stop();
        if (backdrop != null) backdrop.Dispose();
        base.OnFormClosed(e);
    }

    // Lets a test render the overlay into a picture
    public void RenderTo(Graphics g)
    {
        PaintEventArgs pe = new PaintEventArgs(g, new Rectangle(0, 0, Width, Height));
        OnPaintBackground(pe);
        OnPaint(pe);
    }
}
