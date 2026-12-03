// SonarMixer.cs - system tray icon + a Windows 11 style flyout (like Twinkle Tray's) with a volume
// slider and mute button for every Sonar channel: Game, Chat, Media, Aux, and the Sonar microphone.
//
//   Left-click the tray icon   = open / close the flyout
//   Right-click the tray icon  = menu (open the mixer, open SteelSeries GG)
//   In the flyout: drag a slider or scroll over a row to change it, click the icon to mute,
//                  click anywhere else on screen (or press Esc) to close.
//
// The background uses the same setting as the volume popup (%APPDATA%\SonarOSD\backdrop.txt).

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

    public static void Init()
    {
        try
        {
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
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += delegate { try { tray.Icon = TrayIcon(); } catch { } };
        }
        catch { }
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

    static void OpenGG()
    {
        string[] tries = {
            @"C:\Program Files\SteelSeries\GG\SteelSeriesGG.exe",
            @"C:\Program Files (x86)\SteelSeries\GG\SteelSeriesGG.exe" };
        foreach (string t in tries)
            if (File.Exists(t)) { try { Process.Start(t); } catch { } return; }
    }

    // Speaker glyph in the taskbar's text color
    static Icon TrayIcon()
    {
        object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
        bool lightTaskbar = v is int && (int)v == 1;
        int px = Math.Max(16, (int)Math.Round(16 * Native.ScaleFor(Screen.PrimaryScreen.Bounds)));
        using (Bitmap b = new Bitmap(px, px, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(b))
            using (Font f = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, px * 0.9f))
            using (SolidBrush br = new SolidBrush(lightTaskbar ? Color.Black : Color.White))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("\uE995", f, br, new RectangleF(0, 0, px, px), sf);   // Volume (speaker with waves)
            }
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

    readonly List<Row> rows = new List<Row>();
    float s;
    readonly bool dark;
    readonly Color fg, dim, track, accent, thumbOuter, tint, hover;
    Font titleFont, textFont, iconFont, smallIconFont;
    IntPtr hBmp = IntPtr.Zero, bits = IntPtr.Zero;
    Bitmap surface, behind;
    readonly Timer poll = new Timer();
    Row dragging, hot;
    bool hotIcon, hotGear;
    RectangleF gearBox;
    string error;

    public MixerFlyout()
    {
        dark = Theme.IsDark();
        Color[] pal = Theme.AccentPalette();
        accent     = dark ? pal[1] : pal[4];
        fg         = dark ? Color.White : Color.Black;
        dim        = dark ? Color.FromArgb(200, 255, 255, 255) : Color.FromArgb(200, 0, 0, 0);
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
        poll.Tick += delegate { if (dragging == null && Refresh_()) Redraw(); };
    }

    // ---------------- devices ----------------

    void LoadRows()
    {
        rows.Clear();
        error = null;
        try
        {
            foreach (KeyValuePair<string, int> d in Audio.SonarDevices())
            {
                string n = d.Key, l = n.ToLowerInvariant();
                Row r = new Row { Device = n, Flow = d.Value, Glyph = "\uE767", MutedGlyph = "\uE74F", Order = 50 };
                int dash = n.LastIndexOf("Sonar - ", StringComparison.OrdinalIgnoreCase);
                r.Label = dash >= 0 ? n.Substring(dash + 8).Trim() : n;
                if (d.Value == 1) { r.Label = "Mic"; r.Glyph = "\uE720"; r.MutedGlyph = "\uEC54"; r.Order = 90; }
                else if (l.Contains("gaming")) { r.Label = "Game"; r.Glyph = "\uE7FC"; r.Order = 10; }
                else if (l.Contains("chat")) { r.Label = "Chat"; r.Glyph = "\uE8BD"; r.Order = 20; }
                else if (l.Contains("media")) { r.Label = "Media"; r.Glyph = "\uE8D6"; r.Order = 30; }
                else if (l.Contains("aux")) { r.Label = "Aux"; r.Glyph = "\uE7F5"; r.Order = 40; }
                try { r.Ev = Audio.Endpoint(n, d.Value); } catch { continue; }
                rows.Add(r);
            }
            rows.Sort(delegate (Row a, Row b) { int c = a.Order.CompareTo(b.Order); return c != 0 ? c : string.Compare(a.Label, b.Label); });
            if (rows.Count == 0) error = "No Sonar devices found. Is SteelSeries GG running?";
        }
        catch (Exception ex) { error = "Couldn't read the Sonar devices: " + ex.Message; }
        Refresh_();
    }

    // Read every row again; true if anything changed
    bool Refresh_()
    {
        bool changed = false;
        foreach (Row r in rows)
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

    public void ShowFlyout()
    {
        Screen scr = Screen.FromPoint(Cursor.Position);
        Rectangle wa = scr.WorkingArea, full = scr.Bounds;
        s = Native.ScaleFor(full);
        titleFont = Theme.PickFont(new string[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold" }, 14f * s);
        textFont = Theme.PickFont(new string[] { "Segoe UI Variable Text", "Segoe UI" }, 14f * s);
        iconFont = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 16f * s);
        smallIconFont = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 14f * s);

        int w = (int)(360 * s);
        int h = (int)(HeadH + Math.Max(1, rows.Count) * RowH + Pad);
        int gap = (int)(12 * s);
        // next to the taskbar, wherever it is (usually bottom right, like the Windows flyouts)
        int x = wa.Right - w - gap, y = wa.Bottom - h - gap;
        if (wa.Top > full.Top) y = wa.Top + gap;
        if (wa.Left > full.Left) x = wa.Left + gap;
        Bounds = new Rectangle(x, y, w, h);
        Layout_();
        CreateSurface(w, h);
        if (Osd.BackdropMode() == "blur") CaptureBehind();
        Render();
        Show();
        Activate();
        SetForegroundWindow(Handle);
        poll.Start();
    }

    void Layout_()
    {
        float y = HeadH;
        gearBox = new RectangleF(Width - Pad - 32 * s, (HeadH - 32 * s) / 2 + 2 * s, 32 * s, 32 * s);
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
            StringFormat c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            StringFormat l = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

            using (SolidBrush fgB = new SolidBrush(fg))
            using (SolidBrush dimB = new SolidBrush(dim))
            using (SolidBrush hoverB = new SolidBrush(hover))
            {
                // header: title + GG button
                g.DrawString("Sonar", titleFont, fgB, new RectangleF(Pad + 4 * s, 2 * s, 200 * s, HeadH), l);
                if (hotGear) FillRound(g, hoverB, gearBox, 4 * s);
                g.DrawString("\uE713", smallIconFont, dimB, gearBox, c);   // Settings: opens SteelSeries GG

                if (error != null)
                {
                    g.DrawString(error, textFont, dimB, new RectangleF(Pad, HeadH, Width - Pad * 2, RowH), l);
                    return;
                }

                foreach (Row r in rows)
                {
                    if (r == hot || r == dragging) FillRound(g, hoverB, r.Area, 6 * s);
                    if (r == hot && hotIcon) FillRound(g, hoverB, r.IconBox, 4 * s);
                    g.DrawString(r.Muted ? r.MutedGlyph : r.Glyph, iconFont, r.Muted ? dimB : fgB, r.IconBox, c);
                    g.DrawString(r.Label, textFont, r.Muted ? dimB : fgB,
                        new RectangleF(r.IconBox.Right + 8 * s, r.Area.Top, 56 * s, RowH), l);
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
    }

    void FillRound(Graphics g, Brush b, RectangleF r, float rad)
    {
        using (GraphicsPath p = Osd.RoundRect(r, rad)) g.FillPath(b, p);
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

    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Close(); }   // clicked somewhere else

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        base.OnKeyDown(e);
    }

    // ---------------- mouse ----------------

    Row RowAt(Point p)
    {
        foreach (Row r in rows) if (r.Area.Contains(p)) return r;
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
        if (gearBox.Contains(e.Location)) { Close(); OpenGG(); return; }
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
        Row r = RowAt(e.Location);
        bool onIcon = r != null && r.IconBox.Contains(e.Location), onGear = gearBox.Contains(e.Location);
        if (r != hot || onIcon != hotIcon || onGear != hotGear) { hot = r; hotIcon = onIcon; hotGear = onGear; Redraw(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (dragging != null) { dragging = null; Capture = false; Redraw(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (dragging == null && (hot != null || hotGear)) { hot = null; hotGear = false; Redraw(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Row r = RowAt(e.Location);
        if (r != null) SetVolume(r, r.Vol + (e.Delta > 0 ? 2 : -2));   // 2 per notch, like Windows
    }

    static void OpenGG()
    {
        string[] tries = {
            @"C:\Program Files\SteelSeries\GG\SteelSeriesGG.exe",
            @"C:\Program Files (x86)\SteelSeries\GG\SteelSeriesGG.exe" };
        foreach (string t in tries)
            if (File.Exists(t)) { try { Process.Start(t); } catch { } return; }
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
