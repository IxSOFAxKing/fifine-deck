// HAGauge.cs - "HA Gauge" keys that draw a live value (print progress, nozzle / bed temperature, any sensor)
// right on the key in the same glowing two-corner style as the custom icons, plus the
// "hold to confirm" animation used by HA Entity buttons (e.g. a printer emergency stop).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;

static partial class HALightPlugin
{
    const string GaugeAction = "com.adam.halight.gauge";

    static readonly Dictionary<string, Dictionary<string, object>> gaugeButtons = new Dictionary<string, Dictionary<string, object>>();
    static readonly Dictionary<string, string> lastGaugeImage = new Dictionary<string, string>();

    // ---------------- events ----------------

    static void HandleGaugeEvent(string ev, string context, Dictionary<string, object> settings)
    {
        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                gaugeButtons[context] = settings;
                lastGaugeImage.Remove(context);
                RefreshGauge(context);
                break;
            case "willDisappear":
                gaugeButtons.Remove(context);
                lastGaugeImage.Remove(context);
                break;
            case "keyDown":
                // pressing a gauge re-reads it from Home Assistant
                gaugeButtons[context] = settings;
                string ent = (S(settings, "entity") ?? "").Trim();
                if (ent.Length > 0) states.Remove(ent);
                RefreshGauge(context);
                break;
        }
    }

    static void RefreshGauge(string context)
    {
        Dictionary<string, object> settings;
        if (!gaugeButtons.TryGetValue(context, out settings)) return;
        string entity = (S(settings, "entity") ?? "").Trim();
        if (entity.Length == 0 || haUrl.Length == 0 || haToken.Length == 0) { DrawGauge(context, settings, null); return; }
        Dictionary<string, object> st;
        if (states.TryGetValue(entity, out st)) { DrawGauge(context, settings, st); return; }
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Dictionary<string, object> fetched = Json.DeserializeObject(Http("GET", "/api/states/" + entity, null)) as Dictionary<string, object>;
                ui.BeginInvoke((MethodInvoker)delegate { OnState(entity, fetched); });
            }
            catch { ui.BeginInvoke((MethodInvoker)delegate { DrawGauge(context, settings, null); }); }
        });
    }

    // Called from OnState whenever an entity changes
    static void UpdateGaugesFor(string entity, Dictionary<string, object> st)
    {
        foreach (KeyValuePair<string, Dictionary<string, object>> kv in new List<KeyValuePair<string, Dictionary<string, object>>>(gaugeButtons))
            if (string.Equals((S(kv.Value, "entity") ?? "").Trim(), entity, StringComparison.OrdinalIgnoreCase))
                DrawGauge(kv.Key, kv.Value, st);
    }

    static void DrawGauge(string context, Dictionary<string, object> settings, Dictionary<string, object> st)
    {
        string label = S(settings, "label");
        Dictionary<string, object> attrs = st != null ? Get(st, "attributes") as Dictionary<string, object> : null;
        if (string.IsNullOrEmpty(label)) label = S(attrs, "friendly_name") ?? "";
        string attribute = (S(settings, "attribute") ?? "").Trim();
        string raw = st == null ? null : (attribute.Length > 0 ? S(attrs, attribute) : S(st, "state"));
        string unit = S(settings, "unit");
        if (string.IsNullOrEmpty(unit) && attribute.Length == 0) unit = S(attrs, "unit_of_measurement") ?? "";

        double min = D(settings, "min", 0), max = D(settings, "max", 100);
        int decimals = (int)D(settings, "decimals", 0);
        double val = 0;
        bool numeric = raw != null && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val);
        if (!numeric) val = 0;

        string big = raw == null ? "--" : numeric ? Math.Round(val, decimals).ToString("F" + Math.Max(0, decimals)) : Pretty(raw);
        double pct = numeric && max > min ? Math.Max(0, Math.Min(1, (val - min) / (max - min))) : -1;

        string img = KeyArt.Gauge(S(settings, "color") ?? "cyan", label, big, numeric ? unit : "", pct);
        string old;
        if (lastGaugeImage.TryGetValue(context, out old) && old == img) return;
        lastGaugeImage[context] = img;
        SetImage(context, img);
    }

    static string Pretty(string s)
    {
        s = s.Replace('_', ' ');
        return s.Length == 0 ? s : char.ToUpper(s[0]) + s.Substring(1);
    }

    static double D(Dictionary<string, object> d, string k, double def)
    {
        double r;
        string v = S(d, k);
        return v != null && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out r) ? r : def;
    }

    static void SetImage(string context, string dataUrl)
    {
        Send(new Dictionary<string, object> { { "event", "setImage" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "image", dataUrl ?? "" }, { "target", 0 } } } });
    }

    // ---------------- key drawing ----------------

    public static class KeyArt
    {
        const int N = 144;

        // name -> (bright end, dark end) of the corner gradient
        static readonly Dictionary<string, Color[]> Palette = new Dictionary<string, Color[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "rainbow", new[] { Color.FromArgb(40, 90, 255), Color.FromArgb(255, 200, 0) } },
            { "red",     new[] { Color.FromArgb(255, 40, 70), Color.FromArgb(255, 120, 60) } },
            { "orange",  new[] { Color.FromArgb(255, 150, 40), Color.FromArgb(255, 214, 120) } },
            { "yellow",  new[] { Color.FromArgb(255, 215, 0), Color.FromArgb(255, 250, 150) } },
            { "green",   new[] { Color.FromArgb(40, 225, 110), Color.FromArgb(180, 255, 80) } },
            { "teal",    new[] { Color.FromArgb(0, 210, 180), Color.FromArgb(120, 255, 220) } },
            { "cyan",    new[] { Color.FromArgb(0, 190, 255), Color.FromArgb(0, 240, 220) } },
            { "blue",    new[] { Color.FromArgb(40, 90, 255), Color.FromArgb(90, 160, 255) } },
            { "purple",  new[] { Color.FromArgb(110, 100, 255), Color.FromArgb(190, 90, 255) } },
            { "pink",    new[] { Color.FromArgb(255, 60, 170), Color.FromArgb(255, 150, 220) } },
            { "ice",     new[] { Color.FromArgb(170, 220, 255), Color.FromArgb(255, 255, 255) } },
            { "gold",    new[] { Color.FromArgb(230, 180, 60), Color.FromArgb(255, 240, 180) } },
        };

        static Color[] Col(string name)
        {
            Color[] c;
            return Palette.TryGetValue(name ?? "", out c) ? c : Palette["cyan"];
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            float d = rad * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Dark key with the glowing top-left / bottom-right corner border
        static Bitmap Base(Color[] c, out Graphics g)
        {
            Bitmap bmp = new Bitmap(N, N, PixelFormat.Format32bppArgb);
            g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.FromArgb(8, 8, 10));
            Border(g, c);
            return bmp;
        }

        static void Border(Graphics g, Color[] c)
        {
            using (GraphicsPath p = Round(new RectangleF(7.5f, 7.5f, N - 15, N - 15), 22))
            {
                foreach (int[] layer in new[] { new[] { 14, 18 }, new[] { 9, 45 }, new[] { 4, 255 } })   // glow, then crisp line
                {
                    using (LinearGradientBrush br = new LinearGradientBrush(new PointF(0, 0), new PointF(N, N), Color.Black, Color.Black))
                    {
                        ColorBlend cb = new ColorBlend();
                        cb.Colors = new[] {
                            Color.FromArgb(layer[1], c[0]), Color.FromArgb(layer[1] / 3, c[0]), Color.FromArgb(0, c[0]),
                            Color.FromArgb(0, c[1]), Color.FromArgb(layer[1] / 3, c[1]), Color.FromArgb(layer[1], c[1]) };
                        cb.Positions = new[] { 0f, 0.2f, 0.34f, 0.66f, 0.8f, 1f };
                        br.InterpolationColors = cb;
                        using (Pen pen = new Pen(br, layer[0])) g.DrawPath(pen, p);
                    }
                }
            }
        }

        // ---- simple media symbols, drawn as shapes so they never depend on a font ----
        static void MediaGlyph(Graphics g, string kind, RectangleF r, Color col)
        {
            float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, s = Math.Min(r.Width, r.Height) / 2;
            using (SolidBrush b = new SolidBrush(col))
            using (Pen p = new Pen(col, s * 0.22f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                switch (kind)
                {
                    case "play":
                        g.FillPolygon(b, new[] { new PointF(cx - s * 0.55f, cy - s * 0.75f), new PointF(cx - s * 0.55f, cy + s * 0.75f), new PointF(cx + s * 0.8f, cy) });
                        break;
                    case "pause":
                        g.FillRectangle(b, cx - s * 0.6f, cy - s * 0.7f, s * 0.42f, s * 1.4f);
                        g.FillRectangle(b, cx + s * 0.18f, cy - s * 0.7f, s * 0.42f, s * 1.4f);
                        break;
                    case "next":
                    case "previous":
                    {
                        float d = kind == "next" ? 1 : -1;
                        g.FillPolygon(b, new[] { new PointF(cx - d * s * 0.75f, cy - s * 0.65f), new PointF(cx - d * s * 0.75f, cy + s * 0.65f), new PointF(cx + d * s * 0.4f, cy) });
                        g.FillRectangle(b, d > 0 ? cx + s * 0.42f : cx - s * 0.66f, cy - s * 0.65f, s * 0.24f, s * 1.3f);
                        break;
                    }
                    case "volume_up":
                    case "volume_down":
                    case "mute":
                    {
                        g.FillRectangle(b, cx - s * 0.85f, cy - s * 0.28f, s * 0.32f, s * 0.56f);
                        g.FillPolygon(b, new[] { new PointF(cx - s * 0.55f, cy - s * 0.28f), new PointF(cx - s * 0.1f, cy - s * 0.72f), new PointF(cx - s * 0.1f, cy + s * 0.72f), new PointF(cx - s * 0.55f, cy + s * 0.28f) });
                        if (kind == "mute")
                        {
                            g.DrawLine(p, cx + s * 0.2f, cy - s * 0.35f, cx + s * 0.85f, cy + s * 0.35f);
                            g.DrawLine(p, cx + s * 0.2f, cy + s * 0.35f, cx + s * 0.85f, cy - s * 0.35f);
                        }
                        else
                        {
                            g.DrawLine(p, cx + s * 0.25f, cy, cx + s * 0.85f, cy);
                            if (kind == "volume_up") g.DrawLine(p, cx + s * 0.55f, cy - s * 0.3f, cx + s * 0.55f, cy + s * 0.3f);
                        }
                        break;
                    }
                    case "power":
                        g.DrawArc(p, cx - s * 0.65f, cy - s * 0.55f, s * 1.3f, s * 1.3f, -60, 300);
                        g.DrawLine(p, cx, cy - s * 0.8f, cx, cy - s * 0.05f);
                        break;
                }
            }
        }

        // Media key: artwork filling the key with the title over a dark fade, or a big symbol when there's no artwork
        public static string Media(string color, Image art, string title, string sub, string state, string tap, bool artwork)
        {
            Color[] c = Col(color);
            bool playing = state == "playing";
            string glyph = tap == "play_pause" ? (playing ? "pause" : "play") : tap;
            Graphics g;
            using (Bitmap bmp = Base(c, out g))
            {
                using (g)
                {
                    if (art != null)
                    {
                        // cover-crop the artwork into the rounded key
                        float scale = Math.Max((float)N / art.Width, (float)N / art.Height);
                        float w = art.Width * scale, h = art.Height * scale;
                        using (GraphicsPath clip = Round(new RectangleF(2, 2, N - 4, N - 4), 26))
                        {
                            g.SetClip(clip);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(art, (N - w) / 2, (N - h) / 2, w, h);
                            using (LinearGradientBrush fade = new LinearGradientBrush(new RectangleF(0, 60, N, N - 60),
                                Color.FromArgb(0, 0, 0, 0), Color.FromArgb(215, 0, 0, 0), LinearGradientMode.Vertical))
                                g.FillRectangle(fade, 0, 60, N, N - 60);
                            g.ResetClip();
                        }
                        Border(g, c);
                        // small play / pause badge, top right
                        using (SolidBrush bb = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.FillEllipse(bb, N - 46, 14, 32, 32);
                        MediaGlyph(g, glyph, new RectangleF(N - 40, 20, 20, 20), Color.White);
                        Text(g, title, 14, FontStyle.Bold, Color.White, new RectangleF(12, N - 52, N - 24, 20));
                        if (!string.IsNullOrEmpty(sub)) Text(g, sub, 12, FontStyle.Regular, Color.FromArgb(215, 255, 255, 255), new RectangleF(12, N - 34, N - 24, 18));
                    }
                    else
                    {
                        Color gc = state == "off" || state == "unavailable" ? Color.FromArgb(120, 120, 130) : Color.White;
                        // soft colored glow behind the symbol
                        using (GraphicsPath halo = new GraphicsPath())
                        {
                            halo.AddEllipse(N / 2 - 34, 30, 68, 68);
                            using (PathGradientBrush pg = new PathGradientBrush(halo) { CenterColor = Color.FromArgb(state == "off" ? 0 : 90, c[0]), SurroundColors = new[] { Color.FromArgb(0, c[0]) } })
                                g.FillPath(pg, halo);
                        }
                        MediaGlyph(g, glyph, new RectangleF(N / 2 - 24, 40, 48, 48), gc);
                        Text(g, title, 13, FontStyle.Bold, Color.White, new RectangleF(12, N - 52, N - 24, 20));
                        if (!string.IsNullOrEmpty(sub)) Text(g, sub, 11, FontStyle.Regular, Color.FromArgb(200, 255, 255, 255), new RectangleF(12, N - 34, N - 24, 18));
                    }
                }
                return ToDataUrl(bmp);
            }
        }

        static string ToDataUrl(Bitmap bmp)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
            }
        }

        static void Text(Graphics g, string s, float size, FontStyle style, Color col, RectangleF r)
        {
            using (Font f = new Font("Segoe UI", size, style, GraphicsUnit.Pixel))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (SolidBrush b = new SolidBrush(col))
                g.DrawString(s, f, b, r, sf);
        }

        static void GlowBar(Graphics g, Color c, RectangleF track, double pct)
        {
            using (GraphicsPath t = Round(track, track.Height / 2))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(55, 255, 255, 255)))
                g.FillPath(b, t);
            if (pct <= 0) return;
            RectangleF fill = new RectangleF(track.X, track.Y, Math.Max(track.Height, (float)(track.Width * pct)), track.Height);
            for (int i = 3; i >= 1; i--)
            {
                RectangleF gl = RectangleF.Inflate(fill, i * 1.6f, i * 1.6f);
                using (GraphicsPath gp = Round(gl, gl.Height / 2))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(28, c)))
                    g.FillPath(b, gp);
            }
            using (GraphicsPath f = Round(fill, fill.Height / 2))
            using (SolidBrush b = new SolidBrush(c))
                g.FillPath(b, f);
        }

        // Label on top, big value in the middle, a glowing bar at the bottom (pct < 0 = no bar)
        public static string Gauge(string color, string label, string value, string unit, double pct)
        {
            Color[] c = Col(color);
            Graphics g;
            using (Bitmap bmp = Base(c, out g))
            {
                using (g)
                {
                    Text(g, label, 15, FontStyle.Regular, Color.FromArgb(200, 255, 255, 255), new RectangleF(14, 18, N - 28, 22));
                    float vs = value.Length <= 4 ? 40 : value.Length <= 6 ? 30 : 20;
                    Text(g, value, vs, FontStyle.Bold, Color.White, new RectangleF(10, 40, N - 20, 50));
                    if (!string.IsNullOrEmpty(unit))
                        Text(g, unit, 14, FontStyle.Regular, Color.FromArgb(190, 255, 255, 255), new RectangleF(14, 86, N - 28, 18));
                    if (pct >= 0) GlowBar(g, c[0], new RectangleF(26, 110, N - 52, 9), pct);
                }
                return ToDataUrl(bmp);
            }
        }

        // Heat color for "auto": green when low, gold in the middle, red when high
        public static string HeatColor(double pct)
        {
            return pct < 0.6 ? "green" : pct < 0.85 ? "gold" : "red";
        }

        // Like Gauge, but with a softly filled history graph behind the value (history values 0-1, oldest first)
        public static string Graph(string color, string label, string value, string unit, double pct, IList<double> history)
        {
            Color[] c = Col(color);
            Graphics g;
            using (Bitmap bmp = Base(c, out g))
            {
                using (g)
                {
                    if (history != null && history.Count > 1)
                    {
                        RectangleF area = new RectangleF(16, 62, N - 32, 58);
                        PointF[] pts = new PointF[history.Count];
                        for (int i = 0; i < history.Count; i++)
                        {
                            double v = Math.Max(0, Math.Min(1, history[i]));
                            pts[i] = new PointF(area.Left + area.Width * i / (history.Count - 1), (float)(area.Bottom - area.Height * v));
                        }
                        using (GraphicsPath fill = new GraphicsPath())
                        {
                            fill.AddLine(area.Left, area.Bottom, pts[0].X, pts[0].Y);
                            fill.AddLines(pts);
                            fill.AddLine(pts[pts.Length - 1].X, pts[pts.Length - 1].Y, area.Right, area.Bottom);
                            fill.CloseFigure();
                            using (LinearGradientBrush br = new LinearGradientBrush(area, Color.FromArgb(110, c[0]), Color.FromArgb(0, c[0]), LinearGradientMode.Vertical))
                                g.FillPath(br, fill);
                        }
                        using (Pen glow = new Pen(Color.FromArgb(70, c[0]), 6) { LineJoin = LineJoin.Round })
                            g.DrawLines(glow, pts);
                        using (Pen line = new Pen(c[0], 2.5f) { LineJoin = LineJoin.Round })
                            g.DrawLines(line, pts);
                    }
                    Text(g, label, 15, FontStyle.Regular, Color.FromArgb(200, 255, 255, 255), new RectangleF(14, 16, N - 28, 22));
                    string shown = string.IsNullOrEmpty(unit) ? value : value + unit;
                    float vs = shown.Length <= 4 ? 38 : shown.Length <= 6 ? 30 : 22;
                    using (GraphicsPath shadowText = new GraphicsPath())
                    {
                        // dark outline so the number stays readable over the graph
                        using (FontFamily ff = new FontFamily("Segoe UI"))
                        using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                            shadowText.AddString(shown, ff, (int)FontStyle.Bold, vs, new RectangleF(8, 40, N - 16, 50), sf);
                        using (Pen outline = new Pen(Color.FromArgb(170, 8, 8, 10), 5) { LineJoin = LineJoin.Round }) g.DrawPath(outline, shadowText);
                        using (SolidBrush b = new SolidBrush(Color.White)) g.FillPath(b, shadowText);
                    }
                }
                return ToDataUrl(bmp);
            }
        }

        // "Hold to confirm": a ring that fills clockwise around the key as you hold it
        public static string HoldProgress(string color, string label, double pct, bool done)
        {
            Color[] c = Col(done ? "green" : (color ?? "red"));
            Graphics g;
            using (Bitmap bmp = Base(c, out g))
            {
                using (g)
                {
                    RectangleF r = new RectangleF(34, 24, N - 68, N - 68);
                    using (Pen track = new Pen(Color.FromArgb(50, 255, 255, 255), 8)) g.DrawEllipse(track, r);
                    float sweep = (float)(360 * Math.Max(0, Math.Min(1, pct)));
                    if (sweep > 0)
                    {
                        using (Pen glow = new Pen(Color.FromArgb(60, c[0]), 16) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(glow, r, -90, sweep);
                        using (Pen arc = new Pen(c[0], 8) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(arc, r, -90, sweep);
                    }
                    Text(g, done ? "✓" : Math.Ceiling(pct * 100) + "%", done ? 34 : 20, FontStyle.Bold, Color.White, r);
                    Text(g, done ? "Done" : (string.IsNullOrEmpty(label) ? "Hold..." : label), 13, FontStyle.Regular,
                         Color.FromArgb(210, 255, 255, 255), new RectangleF(10, N - 38, N - 20, 20));
                }
                return ToDataUrl(bmp);
            }
        }
    }
}
