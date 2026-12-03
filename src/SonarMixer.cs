// SonarMixer.cs - system tray icon + a Windows 11 style flyout (like Twinkle Tray's) with a volume
// slider and mute button for every Sonar channel: Game, Chat, Media, Aux, and the Sonar microphone.
//
//   Left-click the tray icon   = open / close the flyout
//   Right-click the tray icon  = menu (open the mixer, open SteelSeries GG)
//   In the flyout: drag a slider or scroll over a row to change it, click the icon to mute,
//                  click anywhere else on screen (or press Esc) to close.
//   The gear opens the flyout's settings: which channels to show, the tray icon, and SteelSeries GG.
//
// The background uses the same setting as the volume popup (%APPDATA%\SonarOSD\backdrop.txt).
// Settings are kept in %APPDATA%\SonarOSD\mixer.txt.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class SonarMixer
{
    static NotifyIcon tray;
    static MixerFlyout flyout;
    static DateTime closedAt = DateTime.MinValue;

    // Tray icon choices (Segoe Fluent Icons). "" + a file path = your own picture.
    public static readonly string[] Glyphs = { "", "", "", "", "", "", "", "" };

    // ---------- settings: %APPDATA%\SonarOSD\mixer.txt ----------
    public static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public static string IconChoice = "";   // a glyph, or a path to a .png / .ico

    static string SettingsFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonarOSD", "mixer.txt"); } }

    static void LoadSettings()
    {
        Hidden.Clear();
        try
        {
            if (!File.Exists(SettingsFile)) return;
            foreach (string line in File.ReadAllLines(SettingsFile))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                if (k == "hide" && v.Length > 0) Hidden.Add(v);
                else if (k == "icon" && v.Length > 0)
                {
                    int code;
                    if (v.Length <= 5 && int.TryParse(v, System.Globalization.NumberStyles.HexNumber, null, out code)) IconChoice = ((char)code).ToString();
                    else IconChoice = v;
                }
            }
        }
        catch { }
    }

    public static void SaveSettings()
    {
        try
        {
            List<string> lines = new List<string>();
            lines.Add("icon=" + (IconChoice.Length == 1 ? ((int)IconChoice[0]).ToString("X4") : IconChoice));
            foreach (string h in Hidden) lines.Add("hide=" + h);
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
            File.WriteAllLines(SettingsFile, lines.ToArray());
        }
        catch { }
    }

    public static void Init()
    {
        try
        {
            LoadSettings();
            tray = new NotifyIcon();
            tray.Text = "Sonar volume";
            tray.Icon = TrayIcon();
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Sonar mixer", null, delegate { Toggle(); });
            menu.Items.Add("Open SteelSeries GG", null, delegate { OpenGG(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate (object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Toggle(); };
            tray.Visible = true;
            Application.ApplicationExit += delegate { tray.Visible = false; tray.Dispose(); };
            // Windows switched light/dark: redraw the tray icon to match the taskbar
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += delegate { RefreshIcon(); };
        }
        catch (Exception ex) { Log("tray icon failed: " + ex.Message); }
    }

    public static void RefreshIcon()
    {
        try { if (tray != null) { Icon old = tray.Icon; tray.Icon = TrayIcon(); if (old != null) old.Dispose(); } } catch { }
    }

    public static void Toggle()
    {
        if (flyout != null && !flyout.IsDisposed) { flyout.Close(); return; }
        // the click that opened the tray already closed it a moment ago (it lost focus): don't reopen
        if ((DateTime.UtcNow - closedAt).TotalMilliseconds < 300) return;
        flyout = new MixerFlyout();
        flyout.FormClosed += delegate { closedAt = DateTime.UtcNow; flyout = null; };
        flyout.ShowFlyout();
    }

    // ---------- SteelSeries GG ----------

    // Its window is SteelSeriesGGClient.exe; SteelSeriesGG.exe is the background engine, which does
    // nothing visible when it's already running - that's why the old gear seemed dead.
    public static void OpenGG()
    {
        List<string> folders = new List<string>();
        try
        {
            foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcesses())
            {
                if (!p.ProcessName.StartsWith("SteelSeriesGG", StringComparison.OrdinalIgnoreCase)) continue;
                try { folders.Add(Path.GetDirectoryName(p.MainModule.FileName)); } catch { }
            }
        }
        catch { }
        foreach (string root in new string[] {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetEnvironmentVariable("ProgramW6432") ?? "",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (root.Length > 0) folders.Add(Path.Combine(root, @"SteelSeries\GG"));
        foreach (string hive in new string[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SteelSeries GG",
                                               @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\SteelSeries GG" })
            try { string loc = Microsoft.Win32.Registry.GetValue(hive, "InstallLocation", null) as string; if (!string.IsNullOrEmpty(loc)) folders.Add(loc); } catch { }

        foreach (string exe in new string[] { "SteelSeriesGGClient.exe", "SteelSeriesGG.exe" })
            foreach (string f in folders)
            {
                string path = Path.Combine(f, exe);
                if (!File.Exists(path)) continue;
                try
                {
                    System.Diagnostics.ProcessStartInfo si = new System.Diagnostics.ProcessStartInfo(path);
                    si.WorkingDirectory = f;
                    System.Diagnostics.Process.Start(si);
                    Log("opened " + path);
                    return;
                }
                catch (Exception ex) { Log("couldn't open " + path + ": " + ex.Message); }
            }
        Log("SteelSeries GG not found. Looked in: " + string.Join("; ", folders.ToArray()));
        MessageBox.Show("Couldn't find SteelSeries GG.", "Sonar mixer", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "AdamDeckMixer.log"), DateTime.Now.ToString("s") + "  " + s + Environment.NewLine); } catch { }
    }

    // ---------- tray icon ----------

    static bool LightTaskbar()
    {
        object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
        return v is int && (int)v == 1;
    }

    // Draw one choice at a given size (also used for the tiles in the settings page)
    public static Bitmap Picture(string choice, int px, Color color)
    {
        Bitmap b = new Bitmap(px, px, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(b))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if (choice != null && choice.Length > 1 && File.Exists(choice))
            {
                try
                {
                    using (Image img = choice.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
                        ? (Image)new Icon(choice, px, px).ToBitmap() : Image.FromFile(choice))
                    {
                        float k = Math.Min(px / (float)img.Width, px / (float)img.Height);
                        float w = img.Width * k, h = img.Height * k;
                        g.DrawImage(img, (px - w) / 2, (px - h) / 2, w, h);
                    }
                    return b;
                }
                catch { }
            }
            string glyph = choice != null && choice.Length == 1 ? choice : Glyphs[0];
            using (Font f = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, px * 0.9f))
            using (SolidBrush br = new SolidBrush(color))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(glyph, f, br, new RectangleF(0, 0, px, px), sf);
            }
        }
        return b;
    }

    static Icon TrayIcon()
    {
        int px = Math.Max(16, (int)Math.Round(16 * Native.ScaleFor(Screen.PrimaryScreen.Bounds)));
        using (Bitmap b = Picture(IconChoice, px, LightTaskbar() ? Color.Black : Color.White))
        {
            IntPtr h = b.GetHicon();
            Icon ic = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            return ic;
        }
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
}

class MixerFlyout : Form
{
    class Row
    {
        public string Device, Label, Glyph, MutedGlyph;
        public int Flow, Order;
        public IAudioEndpointVolume Ev;
        public int Vol;
        public bool Muted;
        public RectangleF Area, IconBox, Track;
    }

    // something clickable on the settings page
    class Hit { public RectangleF R; public string Key; public MethodInvoker Act; }

    readonly List<Row> all = new List<Row>();    // every Sonar device
    readonly List<Row> rows = new List<Row>();   // the ones shown in the mixer
    readonly List<Hit> hits = new List<Hit>();
    bool settings;                               // showing the settings page
    bool dialogOpen;                             // a file picker is up: don't close when we lose focus
    float s;
    readonly bool dark;
    readonly Color fg, dim, track, accent, thumbOuter, tint, hover;
    Font titleFont, textFont, smallFont, iconFont, smallIconFont;
    IntPtr hBmp = IntPtr.Zero, bits = IntPtr.Zero;
    Bitmap surface, behind;
    readonly Timer poll = new Timer();
    Row dragging, hot;
    bool hotIcon;
    string hotKey;
    RectangleF gearBox;
    string error;
    Rectangle anchorArea, anchorFull;

    public MixerFlyout()
    {
        dark = Theme.IsDark();
        Color[] pal = Theme.AccentPalette();
        accent     = dark ? pal[1] : pal[4];
        fg         = dark ? Color.White : Color.Black;
        dim        = dark ? Color.FromArgb(190, 255, 255, 255) : Color.FromArgb(190, 0, 0, 0);
        track      = dark ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(120, 0, 0, 0);
        thumbOuter = dark ? Color.FromArgb(69, 69, 69) : Color.White;
        hover      = dark ? Color.FromArgb(22, 255, 255, 255) : Color.FromArgb(14, 0, 0, 0);
        tint       = dark ? Color.FromArgb(0x55, 32, 32, 32) : Color.FromArgb(0x60, 243, 243, 243);

        Text = "Sonar mixer";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        BackColor = Color.Black;

        LoadRows();
        poll.Interval = 500;   // follow changes made from the deck (or anywhere else) while it's open
        poll.Tick += delegate { if (!settings && dragging == null && Refresh_()) Redraw(); };
    }

    // ---------------- devices ----------------

    void LoadRows()
    {
        all.Clear();
        error = null;
        try
        {
            foreach (KeyValuePair<string, int> d in Audio.SonarDevices())
            {
                string n = d.Key, l = n.ToLowerInvariant();
                Row r = new Row { Device = n, Flow = d.Value, Glyph = "", MutedGlyph = "", Order = 50 };
                int dash = n.LastIndexOf("Sonar - ", StringComparison.OrdinalIgnoreCase);
                r.Label = dash >= 0 ? n.Substring(dash + 8).Trim() : n;
                if (d.Value == 1) { r.Label = "Mic"; r.Glyph = ""; r.MutedGlyph = ""; r.Order = 90; }
                else if (l.Contains("gaming")) { r.Label = "Game"; r.Glyph = ""; r.Order = 10; }
                else if (l.Contains("chat")) { r.Label = "Chat"; r.Glyph = ""; r.Order = 20; }
                else if (l.Contains("media")) { r.Label = "Media"; r.Glyph = ""; r.Order = 30; }
                else if (l.Contains("aux")) { r.Label = "Aux"; r.Glyph = ""; r.Order = 40; }
                try { r.Ev = Audio.Endpoint(n, d.Value); } catch { continue; }
                all.Add(r);
            }
            all.Sort(delegate (Row a, Row b) { int c = a.Order.CompareTo(b.Order); return c != 0 ? c : string.Compare(a.Label, b.Label); });
            if (all.Count == 0) error = "No Sonar devices found. Is SteelSeries GG running?";
        }
        catch (Exception ex) { error = "Couldn't read the Sonar devices: " + ex.Message; }
        Visible_();
        Refresh_();
    }

    void Visible_()
    {
        rows.Clear();
        foreach (Row r in all) if (!SonarMixer.Hidden.Contains(r.Device)) rows.Add(r);
    }

    bool Refresh_()
    {
        bool changed = false;
        foreach (Row r in all)
        {
            try
            {
                float lv; bool m;
                r.Ev.GetMasterVolumeLevelScalar(out lv);
                r.Ev.GetMute(out m);
                int v = (int)Math.Round(lv * 100f);
                if (v != r.Vol || m != r.Muted) { r.Vol = v; r.Muted = m; changed = true; }
            }
            catch { }
        }
        return changed;
    }

    void SetVolume(Row r, int v)
    {
        v = Math.Max(0, Math.Min(100, v));
        try
        {
            Guid ctx = Guid.Empty;
            r.Ev.SetMasterVolumeLevelScalar(v / 100f, ref ctx);
            if (r.Muted && v != r.Vol) { r.Ev.SetMute(false, ref ctx); r.Muted = false; }   // like the keys: changing a muted channel unmutes it
            r.Vol = v;
        }
        catch { }
        Redraw();
    }

    void ToggleMute(Row r)
    {
        try { Guid ctx = Guid.Empty; r.Ev.SetMute(!r.Muted, ref ctx); r.Muted = !r.Muted; } catch { }
        Redraw();
    }

    // ---------------- layout ----------------

    float RowH { get { return 52 * s; } }
    float HeadH { get { return 46 * s; } }
    float Pad { get { return 12 * s; } }
    float SetRowH { get { return 40 * s; } }
    float Tile { get { return 40 * s; } }

    int TilesPerLine { get { return Math.Max(1, (int)((Width - Pad * 2 + 6 * s) / (Tile + 6 * s))); } }

    int WantedHeight()
    {
        if (!settings) return (int)(HeadH + Math.Max(1, rows.Count) * RowH + Pad);
        int tiles = SonarMixer.Glyphs.Length + 1;
        int lines = (tiles + TilesPerLine - 1) / TilesPerLine;
        return (int)(HeadH + 26 * s + Math.Max(1, all.Count) * SetRowH + 34 * s + lines * (Tile + 6 * s) + 10 * s + SetRowH + Pad);
    }

    public void ShowFlyout()
    {
        Screen scr = Screen.FromPoint(Cursor.Position);
        anchorArea = scr.WorkingArea; anchorFull = scr.Bounds;
        s = Native.ScaleFor(anchorFull);
        titleFont = Theme.PickFont(new string[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold" }, 14f * s);
        textFont = Theme.PickFont(new string[] { "Segoe UI Variable Text", "Segoe UI" }, 14f * s);
        smallFont = Theme.PickFont(new string[] { "Segoe UI Variable Text", "Segoe UI" }, 12f * s);
        iconFont = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 16f * s);
        smallIconFont = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 14f * s);
        Place();
        Show();
        Activate();
        SetForegroundWindow(Handle);
        poll.Start();
    }

    // size for the current page and sit next to the taskbar (usually bottom right, like the Windows flyouts)
    void Place()
    {
        int w = (int)(360 * s);
        Width = w;
        int h = WantedHeight();
        int gap = (int)(12 * s);
        int x = anchorArea.Right - w - gap, y = anchorArea.Bottom - h - gap;
        if (anchorArea.Top > anchorFull.Top) y = anchorArea.Top + gap;
        if (anchorArea.Left > anchorFull.Left) x = anchorArea.Left + gap;
        Bounds = new Rectangle(x, y, w, h);
        if (IsHandleCreated)
        {
            int round = 2;
            if (Native.DwmSetWindowAttribute(Handle, 33, ref round, 4) != 0)
                using (GraphicsPath p = Osd.RoundRect(new RectangleF(0, 0, Width, Height), 8 * s)) Region = new Region(p);
        }
        Layout_();
        if (surface != null) { surface.Dispose(); surface = null; }
        if (hBmp != IntPtr.Zero) { Native.DeleteObject(hBmp); hBmp = IntPtr.Zero; }
        CreateSurface(w, h);
        if (Osd.BackdropMode() == "blur") CaptureBehind();
        Render();
        Invalidate();
    }

    void Layout_()
    {
        gearBox = new RectangleF(Width - Pad - 32 * s, (HeadH - 32 * s) / 2 + 2 * s, 32 * s, 32 * s);
        float y = HeadH;
        foreach (Row r in rows)
        {
            r.Area = new RectangleF(Pad / 2, y, Width - Pad, RowH);
            r.IconBox = new RectangleF(Pad, y + (RowH - 36 * s) / 2, 36 * s, 36 * s);
            float left = Pad + 36 * s + 60 * s, right = Width - Pad - 44 * s;
            r.Track = new RectangleF(left, y + RowH / 2 - 10 * s, right - left, 20 * s);
            y += RowH;
        }
    }

    void CreateSurface(int w, int h)
    {
        Native.BITMAPINFOHEADER bi = new Native.BITMAPINFOHEADER();
        bi.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
        bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
        hBmp = Native.CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
        surface = new Bitmap(w, h, w * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
    }

    void CaptureBehind()
    {
        try
        {
            using (Bitmap shot = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(Location, Point.Empty, Size);
                if (behind != null) behind.Dispose();
                behind = Osd.BlurImage(shot, Osd.BlurAmount(), s);
            }
        }
        catch { behind = null; }
    }

    // ---------------- drawing ----------------

    void Redraw() { if (surface != null) { Render(); Invalidate(); } }

    void Render()
    {
        using (Graphics g = Graphics.FromImage(surface))
        {
            g.Clear(Color.Transparent);
            string mode = Osd.BackdropMode();
            if (mode == "clear" || mode == "blur")
            {
                int a = (int)Math.Round(Osd.Darkness(mode == "blur" ? 30 : 45) * 2.55);
                using (GraphicsPath p = Osd.RoundRect(new RectangleF(0, 0, surface.Width, surface.Height), 8 * s))
                {
                    if (mode == "blur" && behind != null) { g.SetClip(p); g.DrawImage(behind, 0, 0, surface.Width, surface.Height); g.ResetClip(); }
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(a, tint.R, tint.G, tint.B))) g.FillPath(b, p);
                }
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            if (settings) RenderSettings(g); else RenderMixer(g);
        }
    }

    static StringFormat Center() { return new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }; }
    static StringFormat Left() { return new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }; }

    void RenderMixer(Graphics g)
    {
        StringFormat c = Center(), l = Left();
        using (SolidBrush fgB = new SolidBrush(fg))
        using (SolidBrush dimB = new SolidBrush(dim))
        using (SolidBrush hoverB = new SolidBrush(hover))
        {
            g.DrawString("Sonar", titleFont, fgB, new RectangleF(Pad + 4 * s, 2 * s, 200 * s, HeadH), l);
            if (hotKey == "gear") FillRound(g, hoverB, gearBox, 4 * s);
            g.DrawString("", smallIconFont, dimB, gearBox, c);   // Settings

            if (error != null || rows.Count == 0)
            {
                string msg = error ?? "Every channel is hidden. Use the gear to pick some.";
                g.DrawString(msg, smallFont, dimB, new RectangleF(Pad, HeadH, Width - Pad * 2, RowH), l);
                return;
            }

            foreach (Row r in rows)
            {
                if (r == hot || r == dragging) FillRound(g, hoverB, r.Area, 6 * s);
                if (r == hot && hotIcon) FillRound(g, hoverB, r.IconBox, 4 * s);
                g.DrawString(r.Muted ? r.MutedGlyph : r.Glyph, iconFont, r.Muted ? dimB : fgB, r.IconBox, c);
                g.DrawString(r.Label, textFont, r.Muted ? dimB : fgB, new RectangleF(r.IconBox.Right + 8 * s, r.Area.Top, 56 * s, RowH), l);
                g.DrawString(r.Vol.ToString(), textFont, r.Muted ? dimB : fgB,
                    new RectangleF(r.Track.Right + 6 * s, r.Area.Top, Width - Pad - r.Track.Right - 6 * s, RowH), c);

                // Windows 11 slider: thin track, accent fill, round thumb with an accent dot
                float cy = r.Track.Top + r.Track.Height / 2, x0 = r.Track.Left + 10 * s, x1 = r.Track.Right - 10 * s;
                float tx = x0 + (x1 - x0) * r.Vol / 100f;
                Color fill = r.Muted ? track : accent;
                using (Pen p = new Pen(track, 4 * s)) { p.StartCap = p.EndCap = LineCap.Round; g.DrawLine(p, x0, cy, x1, cy); }
                if (tx > x0) using (Pen p = new Pen(fill, 4 * s)) { p.StartCap = p.EndCap = LineCap.Round; g.DrawLine(p, x0, cy, tx, cy); }
                float ro = 10 * s, ri = (r == dragging ? 5 : r == hot && !hotIcon ? 7 : 6) * s;
                using (SolidBrush b = new SolidBrush(thumbOuter)) g.FillEllipse(b, tx - ro, cy - ro, ro * 2, ro * 2);
                using (Pen p = new Pen(Color.FromArgb(dark ? 40 : 30, dark ? 255 : 0, dark ? 255 : 0, dark ? 255 : 0), 1 * s)) g.DrawEllipse(p, tx - ro, cy - ro, ro * 2, ro * 2);
                using (SolidBrush b = new SolidBrush(fill)) g.FillEllipse(b, tx - ri, cy - ri, ri * 2, ri * 2);
            }
        }
    }

    void RenderSettings(Graphics g)
    {
        hits.Clear();
        StringFormat c = Center(), l = Left();
        using (SolidBrush fgB = new SolidBrush(fg))
        using (SolidBrush dimB = new SolidBrush(dim))
        using (SolidBrush hoverB = new SolidBrush(hover))
        using (SolidBrush accentB = new SolidBrush(accent))
        {
            // header: back + title
            RectangleF back = new RectangleF(Pad - 4 * s, (HeadH - 32 * s) / 2 + 2 * s, 32 * s, 32 * s);
            hits.Add(new Hit { R = back, Key = "back", Act = delegate { ShowSettings(false); } });
            if (hotKey == "back") FillRound(g, hoverB, back, 4 * s);
            g.DrawString("", smallIconFont, fgB, back, c);
            g.DrawString("Mixer settings", titleFont, fgB, new RectangleF(back.Right + 6 * s, 2 * s, 220 * s, HeadH), l);

            float y = HeadH;
            g.DrawString("Show in the mixer", smallFont, dimB, new RectangleF(Pad + 4 * s, y, Width, 26 * s), l);
            y += 26 * s;
            if (all.Count == 0) { g.DrawString(error ?? "No Sonar devices found.", smallFont, dimB, new RectangleF(Pad + 4 * s, y, Width - Pad * 2, SetRowH), l); y += SetRowH; }
            foreach (Row r in all)
            {
                Row rr = r;
                RectangleF area = new RectangleF(Pad / 2, y, Width - Pad, SetRowH);
                string key = "show:" + r.Device;
                hits.Add(new Hit { R = area, Key = key, Act = delegate
                {
                    if (SonarMixer.Hidden.Contains(rr.Device)) SonarMixer.Hidden.Remove(rr.Device); else SonarMixer.Hidden.Add(rr.Device);
                    SonarMixer.SaveSettings(); Visible_(); Redraw();
                } });
                if (hotKey == key) FillRound(g, hoverB, area, 6 * s);
                bool on = !SonarMixer.Hidden.Contains(r.Device);
                g.DrawString(r.Glyph, smallIconFont, fgB, new RectangleF(Pad, y, 32 * s, SetRowH), c);
                g.DrawString(r.Label, textFont, fgB, new RectangleF(Pad + 38 * s, y, 70 * s, SetRowH), l);
                g.DrawString(r.Device, smallFont, dimB, new RectangleF(Pad + 104 * s, y, Width - Pad * 2 - 104 * s - 56 * s, SetRowH), l);
                Toggle(g, new RectangleF(Width - Pad - 44 * s, y + (SetRowH - 20 * s) / 2, 40 * s, 20 * s), on);
                y += SetRowH;
            }

            y += 8 * s;
            g.DrawString("Tray icon", smallFont, dimB, new RectangleF(Pad + 4 * s, y, Width, 26 * s), l);
            y += 26 * s;
            int per = TilesPerLine, i = 0;
            List<string> choices = new List<string>(SonarMixer.Glyphs);
            bool custom = SonarMixer.IconChoice.Length > 1;
            choices.Add(custom ? SonarMixer.IconChoice : "");   // last tile: your own picture
            foreach (string ch in choices)
            {
                string choice = ch;
                float tx = Pad + (i % per) * (Tile + 6 * s), ty = y + (i / per) * (Tile + 6 * s);
                RectangleF tile = new RectangleF(tx, ty, Tile, Tile);
                bool isCustomTile = i == choices.Count - 1;
                bool selected = isCustomTile ? custom : SonarMixer.IconChoice == choice;
                string key = "icon:" + i;
                hits.Add(new Hit { R = tile, Key = key, Act = delegate { if (isCustomTile) PickPicture(); else SetIcon(choice); } });
                if (hotKey == key || selected) FillRound(g, hoverB, tile, 6 * s);
                if (selected) using (Pen p = new Pen(accent, 2 * s)) using (GraphicsPath gp = Osd.RoundRect(RectangleF.Inflate(tile, -1 * s, -1 * s), 6 * s)) g.DrawPath(p, gp);
                if (isCustomTile && !custom) g.DrawString("", smallIconFont, dimB, tile, c);   // Picture: "use my own"
                else
                    using (Bitmap pic = SonarMixer.Picture(choice, (int)(20 * s), fg))
                        g.DrawImage(pic, tile.Left + (Tile - pic.Width) / 2, tile.Top + (Tile - pic.Height) / 2);
                i++;
            }
            int lines = (choices.Count + per - 1) / per;
            y += lines * (Tile + 6 * s) + 10 * s;

            RectangleF gg = new RectangleF(Pad / 2, y, Width - Pad, SetRowH);
            hits.Add(new Hit { R = gg, Key = "gg", Act = delegate { Close(); SonarMixer.OpenGG(); } });
            if (hotKey == "gg") FillRound(g, hoverB, gg, 6 * s);
            g.DrawString("", smallIconFont, fgB, new RectangleF(Pad, y, 32 * s, SetRowH), c);   // open in new window
            g.DrawString("Open SteelSeries GG", textFont, fgB, new RectangleF(Pad + 38 * s, y, Width - Pad * 2, SetRowH), l);
        }
    }

    // Windows 11 toggle switch
    void Toggle(Graphics g, RectangleF r, bool on)
    {
        using (GraphicsPath p = Osd.RoundRect(r, r.Height / 2))
        {
            if (on) using (SolidBrush b = new SolidBrush(accent)) g.FillPath(b, p);
            else using (Pen pen = new Pen(dim, 1.2f * s)) g.DrawPath(pen, p);
        }
        float d = (on ? 12 : 10) * s, cy = r.Top + r.Height / 2;
        float cx = on ? r.Right - r.Height / 2 : r.Left + r.Height / 2;
        using (SolidBrush b = new SolidBrush(on ? (dark ? Color.Black : Color.White) : dim))
            g.FillEllipse(b, cx - d / 2, cy - d / 2, d, d);
    }

    void FillRound(Graphics g, Brush b, RectangleF r, float rad)
    {
        using (GraphicsPath p = Osd.RoundRect(r, rad)) g.FillPath(b, p);
    }

    // ---------------- settings actions ----------------

    void ShowSettings(bool on)
    {
        settings = on;
        hot = null; hotKey = null; hotIcon = false;
        if (!on) Refresh_();
        Place();
    }

    void SetIcon(string choice)
    {
        SonarMixer.IconChoice = choice;
        SonarMixer.SaveSettings();
        SonarMixer.RefreshIcon();
        Redraw();
    }

    void PickPicture()
    {
        dialogOpen = true;
        try
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Pick a tray icon";
                d.Filter = "Pictures (*.png;*.ico)|*.png;*.ico|All files (*.*)|*.*";
                if (SonarMixer.IconChoice.Length > 1) try { d.InitialDirectory = Path.GetDirectoryName(SonarMixer.IconChoice); } catch { }
                if (d.ShowDialog(this) == DialogResult.OK) SetIcon(d.FileName);
            }
        }
        finally { dialogOpen = false; }
        Activate();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (surface == null) return;
        IntPtr hdc = e.Graphics.GetHdc();
        try
        {
            IntPtr mem = Native.CreateCompatibleDC(hdc);
            IntPtr old = Native.SelectObject(mem, hBmp);
            Native.BitBlt(hdc, 0, 0, surface.Width, surface.Height, mem, 0, 0, 0x00CC0020);
            Native.SelectObject(mem, old);
            Native.DeleteDC(mem);
        }
        finally { e.Graphics.ReleaseHdc(hdc); }
    }

    // ---------------- window ----------------

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00000080 | 0x00000008;   // TOOLWINDOW | TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int darkFlag = dark ? 1 : 0;
        Native.DwmSetWindowAttribute(Handle, 20, ref darkFlag, 4);
        int round = 2;
        if (Native.DwmSetWindowAttribute(Handle, 33, ref round, 4) != 0)
            using (GraphicsPath p = Osd.RoundRect(new RectangleF(0, 0, Width, Height), 8 * s)) Region = new Region(p);
        Osd.ApplyBackdropTo(Handle, dark, tint);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!dialogOpen) Close();   // clicked somewhere else
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) { if (settings) ShowSettings(false); else Close(); }
        base.OnKeyDown(e);
    }

    // ---------------- mouse ----------------

    Row RowAt(Point p)
    {
        foreach (Row r in rows) if (r.Area.Contains(p)) return r;
        return null;
    }

    Hit HitAt(Point p)
    {
        foreach (Hit h in hits) if (h.R.Contains(p)) return h;
        return null;
    }

    int ValueAt(Row r, int x)
    {
        float x0 = r.Track.Left + 10 * s, x1 = r.Track.Right - 10 * s;
        return (int)Math.Round(Math.Max(0, Math.Min(1, (x - x0) / (x1 - x0))) * 100);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (settings)
        {
            Hit h = HitAt(e.Location);
            if (h != null && h.Act != null) h.Act();
            return;
        }
        if (gearBox.Contains(e.Location)) { ShowSettings(true); return; }
        Row r = RowAt(e.Location);
        if (r == null) return;
        if (r.IconBox.Contains(e.Location)) { ToggleMute(r); return; }
        RectangleF grab = RectangleF.Inflate(r.Track, 6 * s, 10 * s);
        if (grab.Contains(e.Location)) { dragging = r; Capture = true; SetVolume(r, ValueAt(r, e.X)); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging != null) { int v = ValueAt(dragging, e.X); if (v != dragging.Vol) SetVolume(dragging, v); return; }
        if (settings)
        {
            Hit h = HitAt(e.Location);
            string k = h == null ? null : h.Key;
            if (k != hotKey) { hotKey = k; Redraw(); }
            return;
        }
        Row r = RowAt(e.Location);
        bool onIcon = r != null && r.IconBox.Contains(e.Location);
        string key = gearBox.Contains(e.Location) ? "gear" : null;
        if (r != hot || onIcon != hotIcon || key != hotKey) { hot = r; hotIcon = onIcon; hotKey = key; Redraw(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (dragging != null) { dragging = null; Capture = false; Redraw(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (dragging == null && (hot != null || hotKey != null)) { hot = null; hotKey = null; Redraw(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (settings) return;
        Row r = RowAt(e.Location);
        if (r != null) SetVolume(r, r.Vol + (e.Delta > 0 ? 2 : -2));   // 2 per notch, like Windows
    }

    protected override void Dispose(bool disposing)
    {
        poll.Stop(); poll.Dispose();
        if (surface != null) { surface.Dispose(); surface = null; }
        if (behind != null) { behind.Dispose(); behind = null; }
        if (hBmp != IntPtr.Zero) { Native.DeleteObject(hBmp); hBmp = IntPtr.Zero; }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
}
