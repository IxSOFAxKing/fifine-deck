// DisplayBrightness.cs - "Display Brightness" keys: brighten / dim one display, a group, or all of them.
//
// How each display is controlled (picked automatically, per display):
//   Hardware - DDC/CI, the monitor's own brightness setting over the video cable (what Twinkle Tray uses).
//              While Twinkle Tray is running, every read and change goes THROUGH Twinkle Tray (its local pipe),
//              so only one program ever talks to a monitor: no tug-of-war, no confused monitors, sliders always match.
//   Software - for displays that don't answer DDC/CI (TVs, some docks/adapters, DDC/CI turned off in the
//              monitor's menu): a see-through black layer over that screen. It isn't seen by screenshots,
//              Parsec or OBS, and it's remembered when the plugin restarts.
//
// Key modes:  Brighter / Dimmer : tap = one step, hold = keeps going until you let go
//             Set level         : tap = jump to a level, hold = optional second level
//             Cycle levels      : tap = next level in your list, hold = previous one

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static class DisplayBrightness
{
    const string Action = "com.adam.pc.brightness";
    const int RepeatDelayMs = 400, RepeatEveryMs = 100, MaxRepeatSeconds = 6;
    const double DarkestSoftware = 0.85;   // software dimming at 0% still lets a little through, so you can find the key

    // ---------------- displays ----------------

    class Display
    {
        public string Id, Name, Gdi;
        public Rectangle Bounds;
        public bool Primary, Hardware;
        public int Number;
        public IntPtr Phys;
        public uint Max = 100;
        public int Level = 100;                 // last level known to be on the display, 0-100
        public int PendingDelta, PendingSet = -1;
        public bool NeedRead, Gone;
        public DateTime ReadAt;
        public readonly object Io = new object();
        public AutoResetEvent Wake;
        public DimWindow Dim;
        public int Failures;
        public bool UseTwinkle = true;         // go through Twinkle Tray when it's running (the key's setting)
        public string TwinkleKey;              // how Twinkle Tray names this monitor ("5&2a1b3c&0&UID4352")
        public bool ViaTwinkle;                // the last change went through Twinkle Tray
        public bool DdcReady;                  // we've talked to it over DDC/CI ourselves (Max is known)

        // where this display is heading once queued changes are written
        public int Predicted
        {
            get { lock (this) return Clamp(PendingSet >= 0 ? PendingSet + PendingDelta : Level + PendingDelta); }
        }
    }

    static readonly object gate = new object();
    static List<Display> displays = new List<Display>();
    static bool ready, scanning;
    static readonly List<MethodInvoker> afterScan = new List<MethodInvoker>();

    static Control Ui { get { return DeckHost.Ui; } }
    static int Clamp(int v) { return v < 0 ? 0 : v > 100 ? 100 : v; }

    public static void Init()
    {
        try
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate
            {
                // monitors plugged in / unplugged / rearranged: look again once things settle
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 2500 };
                t.Tick += delegate { t.Stop(); t.Dispose(); Scan(null); };
                t.Start();
            };
        }
        catch { }
        Scan(null);   // also puts any software dimming back the way it was
    }

    // Find the displays and test which ones answer DDC/CI. Runs in the background; 'then' runs on the UI thread after.
    static void Scan(MethodInvoker then)
    {
        lock (gate)
        {
            if (then != null) afterScan.Add(then);
            if (scanning) return;
            scanning = true;
        }
        Screen[] screens = Screen.AllScreens;
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<Display> found = new List<Display>();
            try { found = Probe(screens); } catch (Exception ex) { Log("scan failed: " + ex.Message); }
            Ui.BeginInvoke((MethodInvoker)delegate
            {
                Adopt(found);
                List<MethodInvoker> todo;
                lock (gate) { scanning = false; ready = true; todo = new List<MethodInvoker>(afterScan); afterScan.Clear(); }
                foreach (MethodInvoker m in todo) try { m(); } catch { }
                RedrawAll();
            });
        });
    }

    static List<Display> Probe(Screen[] screens)
    {
        Dictionary<string, string[]> names = TargetNames();   // \\.\DISPLAY1 -> friendly name, device path
        Dictionary<string, int> saved = LoadSoftwareLevels();
        Dictionary<string, Twinkle.Mon> tt = Twinkle.List(true);   // null = Twinkle Tray isn't running
        List<Display> list = new List<Display>();
        foreach (Screen sc in screens)
        {
            Display d = new Display { Gdi = sc.DeviceName, Bounds = sc.Bounds, Primary = sc.Primary };
            string[] n;
            if (names.TryGetValue(sc.DeviceName.ToUpperInvariant(), out n))
            {
                d.Name = n[0]; d.Id = n[1];
            }
            if (string.IsNullOrEmpty(d.Id)) d.Id = sc.DeviceName;
            if (string.IsNullOrEmpty(d.Name)) d.Name = sc.Primary ? "Main display" : "Display";
            d.TwinkleKey = Twinkle.KeyFor(d.Id);
            Twinkle.Mon tm = Twinkle.Find(tt, d.TwinkleKey);

            IntPtr hmon = N.MonitorFromPoint(new N.POINT { x = sc.Bounds.Left + sc.Bounds.Width / 2, y = sc.Bounds.Top + sc.Bounds.Height / 2 }, 2);
            uint count;
            if (hmon != IntPtr.Zero && N.GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out count) && count > 0)
            {
                N.PHYSICAL_MONITOR[] pm = new N.PHYSICAL_MONITOR[count];
                if (N.GetPhysicalMonitorsFromHMONITOR(hmon, count, pm))
                {
                    d.Phys = pm[0].h;
                    for (int i = 1; i < pm.Length; i++) N.DestroyPhysicalMonitor(pm[i].h);
                    if (tm != null)
                    {
                        // Twinkle Tray already controls this one: don't send it anything ourselves
                        d.Hardware = true; d.ViaTwinkle = true; d.Level = tm.Brightness; d.ReadAt = DateTime.UtcNow;
                    }
                    int cur; uint max;
                    for (int attempt = 0; attempt < 3 && !d.Hardware; attempt++)
                    {
                        if (ReadDdc(d.Phys, out cur, out max)) { d.Hardware = true; d.DdcReady = true; d.Max = max; d.Level = cur; d.ReadAt = DateTime.UtcNow; }
                        else Thread.Sleep(60);
                    }
                }
            }
            if (!d.Hardware && tm != null) { d.Hardware = true; d.ViaTwinkle = true; d.Level = tm.Brightness; d.ReadAt = DateTime.UtcNow; }
            if (!d.Hardware)
            {
                if (d.Phys != IntPtr.Zero) { N.DestroyPhysicalMonitor(d.Phys); d.Phys = IntPtr.Zero; }
                int lv;
                d.Level = saved.TryGetValue(d.Id, out lv) ? Clamp(lv) : 100;
            }
            list.Add(d);
        }
        // number them left to right (then top to bottom), the way they sit on the desk
        list.Sort(delegate (Display a, Display b)
        {
            int c = a.Bounds.Left.CompareTo(b.Bounds.Left);
            return c != 0 ? c : a.Bounds.Top.CompareTo(b.Bounds.Top);
        });
        for (int i = 0; i < list.Count; i++) list[i].Number = i + 1;
        Log("found " + list.Count + " display(s): " + string.Join(", ", list.ConvertAll(x => x.Number + "=" + x.Name + (x.Hardware ? (x.ViaTwinkle ? " [via Twinkle Tray " + x.TwinkleKey + "]" : " [DDC/CI]") : " [software]")).ToArray()));
        return list;
    }

    // UI thread: swap the new list in, start writers for hardware displays, show/hide dimming layers
    static void Adopt(List<Display> found)
    {
        List<Display> old = displays;
        displays = found;
        foreach (Display o in old)
        {
            o.Gone = true;
            if (o.Wake != null) o.Wake.Set();
            if (o.Dim != null) { o.Dim.Close(); o.Dim = null; }
            if (o.Phys != IntPtr.Zero)
            {
                Display dead = o;
                ThreadPool.QueueUserWorkItem(delegate { lock (dead.Io) { N.DestroyPhysicalMonitor(dead.Phys); dead.Phys = IntPtr.Zero; } });
            }
        }
        foreach (Display d in found)
        {
            if (d.Hardware) StartWriter(d);
            else ApplySoftware(d);
        }
    }

    // ---------------- hardware (DDC/CI) ----------------

    static bool ReadDdc(IntPtr phys, out int pct, out uint max)
    {
        uint type, cur;
        pct = 0; max = 100;
        if (!N.GetVCPFeatureAndVCPFeatureReply(phys, 0x10, out type, out cur, out max) || max == 0) return false;
        pct = Clamp((int)Math.Round(cur * 100.0 / max));
        return true;
    }

    // One writer thread per hardware display. Monitors are slow to answer, so only the newest level is
    // ever sent: holding a key never builds up a queue that keeps going after you let go.
    static void StartWriter(Display d)
    {
        d.Wake = new AutoResetEvent(false);
        Thread t = new Thread(delegate ()
        {
            while (!d.Gone)
            {
                d.Wake.WaitOne(5000);
                while (!d.Gone)
                {
                    int delta, set; bool read, useTt;
                    lock (d) { delta = d.PendingDelta; set = d.PendingSet; read = d.NeedRead; useTt = d.UseTwinkle; d.PendingDelta = 0; d.PendingSet = -1; d.NeedRead = false; }
                    if (!read && delta == 0 && set < 0) break;
                    bool ok = true;

                    // Twinkle Tray running and controls this monitor? Then it does the talking.
                    Twinkle.Mon tm = useTt ? Twinkle.Find(Twinkle.List(read), d.TwinkleKey) : null;
                    if (tm != null)
                    {
                        d.ViaTwinkle = true;
                        if (read) { d.Level = tm.Brightness; d.ReadAt = DateTime.UtcNow; }
                        int next = Clamp(set >= 0 ? set + delta : d.Level + delta);
                        if (next != d.Level || set >= 0)
                        {
                            ok = Twinkle.Set(d.TwinkleKey, next);
                            if (ok) { d.Level = next; d.ReadAt = DateTime.UtcNow; d.Failures = 0; }
                            else d.Failures++;
                        }
                    }
                    else
                    {
                        d.ViaTwinkle = false;
                        lock (d.Io)
                        {
                            if (d.Phys == IntPtr.Zero) break;
                            if (read || !d.DdcReady)
                            {
                                int cur; uint max;
                                if (ReadDdc(d.Phys, out cur, out max)) { d.Level = cur; d.Max = max; d.DdcReady = true; }
                                d.ReadAt = DateTime.UtcNow;
                                Thread.Sleep(50);
                            }
                            int next = Clamp(set >= 0 ? set + delta : d.Level + delta);
                            if (d.DdcReady && (next != d.Level || set >= 0))
                            {
                                uint raw = (uint)Math.Round(next * d.Max / 100.0);
                                ok = N.SetVCPFeature(d.Phys, 0x10, raw);
                                if (!ok) { Thread.Sleep(80); ok = N.SetVCPFeature(d.Phys, 0x10, raw); }
                                if (ok) { d.Level = next; d.ReadAt = DateTime.UtcNow; d.Failures = 0; }
                                else d.Failures++;
                            }
                            else if (!d.DdcReady) { ok = false; d.Failures++; }
                        }
                    }
                    Display shown = d;
                    Ui.BeginInvoke((MethodInvoker)delegate { Changed(shown); });
                    if (!ok && d.Failures >= 3) { d.Failures = 0; Ui.BeginInvoke((MethodInvoker)delegate { Scan(null); }); break; }
                    Thread.Sleep(60);   // give the monitor (or Twinkle Tray) a short rest between commands
                }
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    // ---------------- software dimming ----------------

    class DimWindow : Form
    {
        public DimWindow(Rectangle b)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            Bounds = b;
            TopMost = true;
            Text = "AdamDeck dimming";
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x20 | 0x8000000 | 0x80 | 0x8;   // layered, click-through, no-activate, tool window, topmost
                return cp;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { N.SetWindowDisplayAffinity(Handle, 0x11); } catch { }   // keep it out of screenshots / Parsec / OBS
        }
        public void KeepOnTop()
        {
            N.SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // topmost, no move/size/activate
        }
    }

    static System.Windows.Forms.Timer topTimer;

    static void ApplySoftware(Display d)
    {
        double op = (100 - d.Level) / 100.0 * DarkestSoftware;
        if (op <= 0.001)
        {
            if (d.Dim != null) { d.Dim.Close(); d.Dim = null; }
        }
        else
        {
            if (d.Dim == null || d.Dim.IsDisposed)
            {
                d.Dim = new DimWindow(d.Bounds);
                d.Dim.Opacity = op;
                d.Dim.Show();
            }
            else d.Dim.Opacity = op;
            DeckHost.RaiseOsd();   // the brightness popup stays above the dimming
        }
        // other "always on top" windows (the taskbar...) can push the layer under them: put it back now and then
        if (topTimer == null)
        {
            topTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            topTimer.Tick += delegate
            {
                bool any = false;
                foreach (Display x in displays) if (x.Dim != null && !x.Dim.IsDisposed) { x.Dim.KeepOnTop(); any = true; }
                if (any) DeckHost.RaiseOsd();
            };
            topTimer.Start();
        }
    }

    static string SavedFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonarOSD", "brightness.txt"); } }

    static Dictionary<string, int> LoadSoftwareLevels()
    {
        Dictionary<string, int> r = new Dictionary<string, int>();
        try
        {
            if (File.Exists(SavedFile))
                foreach (string line in File.ReadAllLines(SavedFile))
                {
                    int tab = line.LastIndexOf('\t'), v;
                    if (tab > 0 && int.TryParse(line.Substring(tab + 1), out v)) r[line.Substring(0, tab)] = v;
                }
        }
        catch { }
        return r;
    }

    static void SaveSoftwareLevels()
    {
        try
        {
            Dictionary<string, int> all = LoadSoftwareLevels();   // keep displays that are unplugged right now
            foreach (Display d in displays) if (!d.Hardware) all[d.Id] = d.Level;
            List<string> lines = new List<string>();
            foreach (KeyValuePair<string, int> kv in all) lines.Add(kv.Key + "\t" + kv.Value);
            Directory.CreateDirectory(Path.GetDirectoryName(SavedFile));
            File.WriteAllLines(SavedFile, lines.ToArray());
        }
        catch { }
    }

    // ---------------- changing levels ----------------

    // set >= 0: go to that level; otherwise move by delta. match: the whole group ends up on the same level.
    static void Change(List<Display> targets, int delta, int set, bool match, bool sync)
    {
        if (targets.Count == 0) return;
        if (match && set < 0 && targets.Count > 1) { set = Clamp(targets[0].Predicted + delta); delta = 0; }
        bool savedSoft = false;
        foreach (Display d in targets)
        {
            if (d.Hardware)
            {
                lock (d)
                {
                    d.UseTwinkle = sync;
                    if (set >= 0) { d.PendingSet = Clamp(set); d.PendingDelta = 0; }
                    else d.PendingDelta = Clamp(d.Predicted + delta) - (d.PendingSet >= 0 ? d.PendingSet : d.Level);
                    // first press after a pause: read the monitor again, in case Twinkle Tray or the monitor's own menu changed it
                    if ((DateTime.UtcNow - d.ReadAt).TotalSeconds > 3) d.NeedRead = true;
                }
                d.Wake.Set();
            }
            else
            {
                d.Level = Clamp(set >= 0 ? set : d.Level + delta);
                ApplySoftware(d);
                savedSoft = true;
                Changed(d);
            }
        }
        if (savedSoft) SaveSoftwareLevels();
    }

    // ---------------- keys ----------------

    class Key { public Dictionary<string, object> Settings; public string LastImage; public System.Windows.Forms.Timer Timer; public bool HoldFired; }
    static readonly Dictionary<string, Key> keys = new Dictionary<string, Key>();

    static List<Display> lastTargets;   // what the last key press changed: the popup follows these
    static DateTime lastPressAt;

    public static void Handle(string msg)
    {
        Dictionary<string, object> m = new JavaScriptSerializer().DeserializeObject(msg) as Dictionary<string, object>;
        if (m == null) return;
        string ev = Str(m, "event"), context = Str(m, "context");
        Dictionary<string, object> payload = Get(m, "payload") as Dictionary<string, object>;
        Dictionary<string, object> settings = (payload != null ? Get(payload, "settings") : null) as Dictionary<string, object> ?? new Dictionary<string, object>();
        if (context == null) return;

        if (ev == "sendToPlugin") { FromSettingsPanel(context, payload); return; }

        Key k;
        keys.TryGetValue(context, out k);
        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                if (k == null) keys[context] = k = new Key();
                k.Settings = settings;
                if (ev == "willAppear") k.LastImage = null;
                EnsurePoll();
                if (!ready) Scan(null);
                else
                {
                    foreach (Display d in Targets(settings)) if (d.Hardware) { lock (d) d.NeedRead = true; d.Wake.Set(); }
                    Draw(context);
                }
                break;
            case "willDisappear":
                if (k != null && k.Timer != null) { k.Timer.Stop(); k.Timer.Dispose(); }
                keys.Remove(context);
                break;
            case "keyDown":
                if (k == null) keys[context] = k = new Key();
                k.Settings = settings;
                if (k.Timer != null) { k.Timer.Stop(); k.Timer.Dispose(); k.Timer = null; }   // release never arrived: stop the old one
                if (!ready) { Scan(delegate { Press(context, settings, false); }); return; }
                KeyDown(context, k);
                break;
            case "keyUp":
                if (k == null || k.Timer == null) return;
                k.Timer.Stop(); k.Timer.Dispose(); k.Timer = null;
                string mode = Mode(k.Settings);
                if ((mode == "set" || mode == "cycle") && !k.HoldFired) Press(context, k.Settings, false);
                break;
        }
    }

    static string Mode(Dictionary<string, object> s) { return Str(s, "mode") ?? "up"; }

    static void KeyDown(string context, Key k)
    {
        Dictionary<string, object> s = k.Settings;
        string mode = Mode(s);
        k.HoldFired = false;
        DateTime started = DateTime.UtcNow;
        k.Timer = new System.Windows.Forms.Timer();

        if (mode == "set" || mode == "cycle")
        {
            // wait to see if it's a tap or a hold
            k.Timer.Interval = 450;
            k.Timer.Tick += delegate
            {
                k.Timer.Stop();
                k.HoldFired = true;
                Press(context, s, true);
            };
            k.Timer.Start();
            return;
        }

        // brighter / dimmer: one step now, then keep going while held
        if (!Press(context, s, false)) { k.Timer.Dispose(); k.Timer = null; return; }
        k.Timer.Interval = RepeatDelayMs;
        k.Timer.Tick += delegate
        {
            k.Timer.Interval = RepeatEveryMs;
            bool tooLong = (DateTime.UtcNow - started).TotalSeconds > MaxRepeatSeconds;
            if (tooLong || !keys.ContainsKey(context) || !Press(context, s, false)) k.Timer.Stop();
        };
        k.Timer.Start();
    }

    // Do one press. Returns false when there's nothing left to do (already at the end, or no display found).
    static bool Press(string context, Dictionary<string, object> s, bool hold)
    {
        List<Display> targets = Targets(s);
        if (targets.Count == 0) { Alert(context); return false; }
        string mode = Mode(s);
        bool match = Str(s, "group") == "match";
        bool sync = Str(s, "twinkle") != "false";
        int step = Math.Max(1, Int(s, "step", 10));
        lastTargets = targets; lastPressAt = DateTime.UtcNow;

        if (mode == "up" || mode == "down")
        {
            int dir = mode == "down" ? -1 : 1;
            bool room = false;
            foreach (Display d in targets) if (dir > 0 ? d.Predicted < 100 : d.Predicted > 0) room = true;
            if (match && targets.Count > 1) { int f = targets[0].Predicted; room = dir > 0 ? f < 100 : f > 0; foreach (Display d in targets) if (d.Predicted != f) room = true; }
            if (!room) { Popup(); return false; }
            Change(targets, dir * step, -1, match, sync);
            return true;
        }
        if (mode == "set")
        {
            int level = hold ? Int(s, "holdLevel", -1) : Int(s, "level", 100);
            if (level < 0) return false;
            Change(targets, 0, Clamp(level), true, sync);
            return true;
        }
        // cycle
        List<int> levels = Levels(Str(s, "levels"));
        int cur = targets[0].Predicted, near = 0;
        for (int i = 1; i < levels.Count; i++) if (Math.Abs(levels[i] - cur) < Math.Abs(levels[near] - cur)) near = i;
        int next;
        if (levels[near] != cur) next = levels[near];   // not on one of the levels yet: go to the closest first
        else next = levels[((hold ? near - 1 : near + 1) % levels.Count + levels.Count) % levels.Count];
        Change(targets, 0, next, true, sync);
        return true;
    }

    static List<int> Levels(string s)
    {
        List<int> r = new List<int>();
        foreach (string p in (s ?? "").Split(new char[] { ',', ' ', ';', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int v;
            if (int.TryParse(p.Trim().TrimEnd('%'), out v)) r.Add(Clamp(v));
        }
        if (r.Count == 0) r.AddRange(new int[] { 100, 70, 40, 10 });
        return r;
    }

    // Which displays a key controls: "all", or the ones ticked in its settings (matched by device, then by name)
    static List<Display> Targets(Dictionary<string, object> s)
    {
        List<Display> r = new List<Display>();
        string ids = Str(s, "displays");
        if (string.IsNullOrEmpty(ids) || ids == "all") { r.AddRange(displays); return r; }
        string[] want = ids.Split('|');
        string[] wantNames = (Str(s, "displayNames") ?? "").Split('|');
        for (int i = 0; i < want.Length; i++)
        {
            Display hit = displays.Find(d => string.Equals(d.Id, want[i], StringComparison.OrdinalIgnoreCase));
            if (hit == null && i < wantNames.Length && wantNames[i].Length > 0)
            {
                // moved to another port: find it by name, if there's only one with that name
                List<Display> same = displays.FindAll(d => d.Name == wantNames[i]);
                if (same.Count == 1) hit = same[0];
            }
            if (hit != null && !r.Contains(hit)) r.Add(hit);
        }
        return r;
    }

    // Keys that show the level: re-read their monitors every few seconds, so changes made in Twinkle Tray
    // (or its time-of-day / idle dimming) show up on the deck too
    static System.Windows.Forms.Timer pollTimer;
    static void EnsurePoll()
    {
        if (pollTimer != null) return;
        pollTimer = new System.Windows.Forms.Timer { Interval = 4000 };
        pollTimer.Tick += delegate
        {
            if (!ready) return;
            HashSet<Display> want = new HashSet<Display>();
            foreach (Key k in keys.Values) if (ShowsLevel(k.Settings)) foreach (Display d in Targets(k.Settings)) if (d.Hardware) want.Add(d);
            foreach (Display d in want)
            {
                lock (d) { if (d.PendingDelta != 0 || d.PendingSet >= 0 || (DateTime.UtcNow - d.ReadAt).TotalSeconds < 3) continue; d.NeedRead = true; }
                d.Wake.Set();
            }
        };
        pollTimer.Start();
    }

    // ---------------- Twinkle Tray ----------------

    // Twinkle Tray listens on a local pipe (\\.\pipe\twinkle-tray\cmds) - the same one its own --List uses.
    //   {"type":"list"}                                                     -> every monitor with its current level
    //   {"type":"set","monitor":"<key>","vcp":"brightness","value":N,"mode":"set"} -> change it through Twinkle Tray's own queue
    // Nothing is launched and nothing is sent over DDC/CI by us for monitors it controls.
    public static class Twinkle
    {
        public class Mon { public string Key, Type, Name; public int Brightness; }

        static readonly object gate = new object();
        static Dictionary<string, Mon> cache;
        static DateTime cacheAt = DateTime.MinValue;

        // "\\?\DISPLAY#DEL41B1#5&2a1b3c&0&UID4352#{e6f07b5f-...}" -> "5&2a1b3c&0&UID4352" (Twinkle Tray's name for it)
        public static string KeyFor(string devicePath)
        {
            if (string.IsNullOrEmpty(devicePath)) return null;
            string[] bits = devicePath.Split('#');
            return bits.Length >= 3 ? bits[2].Split('_')[0] : null;
        }

        public static Mon Find(Dictionary<string, Mon> list, string key)
        {
            if (list == null || string.IsNullOrEmpty(key)) return null;
            foreach (Mon m in list.Values)
                if (string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase) && m.Type != "none") return m;
            return null;
        }

        // fresh = ask now; otherwise an answer from the last 2 seconds is fine. Returns null when Twinkle Tray isn't running.
        public static Dictionary<string, Mon> List(bool fresh)
        {
            lock (gate)
            {
                double age = (DateTime.UtcNow - cacheAt).TotalMilliseconds;
                if (age < (fresh ? 400 : 2000)) return cache;
                cacheAt = DateTime.UtcNow;
                string json = Call("{\"type\":\"list\"}", true);
                cache = json == null ? null : Parse(json);
                return cache;
            }
        }

        static Dictionary<string, Mon> Parse(string json)
        {
            Dictionary<string, Mon> r = new Dictionary<string, Mon>();
            try
            {
                Dictionary<string, object> all = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json) as Dictionary<string, object>;
                if (all == null) return null;
                foreach (KeyValuePair<string, object> kv in all)
                {
                    Dictionary<string, object> m = kv.Value as Dictionary<string, object>;
                    if (m == null) continue;
                    double b;
                    Mon mon = new Mon { Key = Str(m, "key") ?? kv.Key, Type = Str(m, "type") ?? "", Name = Str(m, "name") };
                    if (double.TryParse(Str(m, "brightness"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out b))
                        mon.Brightness = Clamp((int)Math.Round(b));
                    r[kv.Key] = mon;
                }
            }
            catch { return null; }
            return r;
        }

        public static bool Set(string key, int level)
        {
            string json = "{\"type\":\"set\",\"monitor\":" + new JavaScriptSerializer().Serialize(key) +
                          ",\"vcp\":\"brightness\",\"value\":" + level + ",\"mode\":\"set\"}";
            bool ok = Call(json, false) != null;
            if (!ok) Log("Twinkle Tray didn't answer a change for " + key);
            lock (gate) cacheAt = DateTime.MinValue;   // next look asks again
            return ok;
        }

        // One request, one answer. We always wait for the answer before hanging up, so Twinkle Tray
        // never tries to reply to a closed pipe.
        static string Call(string request, bool wantJson)
        {
            try
            {
                using (System.IO.Pipes.NamedPipeClientStream p = new System.IO.Pipes.NamedPipeClientStream(".", @"twinkle-tray\cmds",
                    System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
                {
                    p.Connect(300);
                    byte[] data = System.Text.Encoding.UTF8.GetBytes(request);
                    p.Write(data, 0, data.Length);
                    p.Flush();
                    MemoryStream got = new MemoryStream();
                    byte[] buf = new byte[65536];
                    DateTime until = DateTime.UtcNow.AddMilliseconds(2000);
                    while (true)
                    {
                        int left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
                        if (left <= 0) break;
                        IAsyncResult ar = p.BeginRead(buf, 0, buf.Length, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(left)) break;
                        int n = p.EndRead(ar);
                        if (n <= 0) break;
                        got.Write(buf, 0, n);
                        if (!wantJson) return "ok";
                        string text = System.Text.Encoding.UTF8.GetString(got.ToArray());
                        try { new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text); return text; }
                        catch { }   // big answers arrive in pieces: keep reading
                    }
                    return null;
                }
            }
            catch { return null; }   // not running
        }
    }

    // ---------------- feedback: popup + keys ----------------

    static void Changed(Display d)
    {
        if (lastTargets != null && lastTargets.Contains(d) && (DateTime.UtcNow - lastPressAt).TotalSeconds < 2) Popup();
        RedrawFor(d);
    }

    static void Popup()
    {
        if (lastTargets == null || lastTargets.Count == 0) return;
        int sum = 0;
        foreach (Display d in lastTargets) sum += d.Predicted;
        int avg = (int)Math.Round(sum / (double)lastTargets.Count);
        string where = lastTargets.Count == 1 ? lastTargets[0].Gdi : "";
        string name = lastTargets.Count == 1 ? lastTargets[0].Name : "Displays";
        DeckHost.ShowOsd("S|" + name.Replace("|", "/") + "|" + avg + "|0|" + where);
    }

    static void RedrawFor(Display d)
    {
        foreach (KeyValuePair<string, Key> kv in new List<KeyValuePair<string, Key>>(keys))
            if (Targets(kv.Value.Settings).Contains(d)) Draw(kv.Key);
    }

    static void RedrawAll() { foreach (string c in new List<string>(keys.Keys)) Draw(c); }

    static bool ShowsLevel(Dictionary<string, object> s)
    {
        string look = Str(s, "look") ?? "auto";
        if (look == "auto") { string mode = Mode(s); return mode == "set" || mode == "cycle"; }
        return look == "level";
    }

    static void Draw(string context)
    {
        Key k;
        if (!keys.TryGetValue(context, out k)) return;
        string img;
        if (!ShowsLevel(k.Settings)) img = "";   // "" = the key's own icon
        else
        {
            List<Display> t = Targets(k.Settings);
            string label = Str(k.Settings, "label");
            if (string.IsNullOrEmpty(label))
                label = t.Count == 0 ? "Display" : t.Count == displays.Count && t.Count > 1 ? "All screens" : t.Count == 1 ? "Screen " + t[0].Number : t.Count + " screens";
            int sum = 0;
            foreach (Display d in t) sum += d.Predicted;
            int avg = t.Count == 0 ? 0 : (int)Math.Round(sum / (double)t.Count);
            string color = Str(k.Settings, "color") ?? "gold";
            img = t.Count == 0
                ? HALightPlugin.KeyArt.Gauge(color, label, "--", "not found", -1)
                : HALightPlugin.KeyArt.Gauge(color, label, avg + "%", "brightness", avg / 100.0);
        }
        // a key that has never drawn a level keeps whatever icon you gave it: only reset after switching back from a level
        if (img == "" && string.IsNullOrEmpty(k.LastImage)) { k.LastImage = ""; return; }
        if (img == k.LastImage) return;
        k.LastImage = img;
        DeckHost.Send(new Dictionary<string, object> {
            { "event", "setImage" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "image", img }, { "target", 0 } } } });
    }

    static void Alert(string context)
    {
        DeckHost.Send(new Dictionary<string, object> { { "event", "showAlert" }, { "context", context } });
    }

    // ---------------- settings panel ----------------

    static void FromSettingsPanel(string context, Dictionary<string, object> payload)
    {
        string cmd = payload == null ? null : Str(payload, "cmd");
        if (cmd == "identify") { if (ready) Identify(); else Scan(Identify); return; }
        if (cmd == "rescan") { Scan(delegate { SendList(context); }); return; }
        if (cmd == "list") { if (ready) SendList(context); else Scan(delegate { SendList(context); }); }
    }

    static void SendList(string context)
    {
        List<object> list = new List<object>();
        foreach (Display d in displays)
            list.Add(new Dictionary<string, object> {
                { "id", d.Id }, { "name", d.Name }, { "number", d.Number }, { "primary", d.Primary },
                { "hardware", d.Hardware }, { "level", d.Predicted }, { "twinkle", d.ViaTwinkle },
                { "size", d.Bounds.Width + "\u00d7" + d.Bounds.Height } });
        DeckHost.Send(new Dictionary<string, object> {
            { "event", "sendToPropertyInspector" }, { "action", Action }, { "context", context },
            { "payload", new Dictionary<string, object> { { "displays", list } } } });
    }

    // Big number on every screen for a few seconds, so you know which is which
    static void Identify()
    {
        foreach (Display d in displays)
        {
            Form f = new IdentifyWindow(d.Number, d.Name, d.Hardware, d.ViaTwinkle, d.Bounds);
            f.Show();
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 3500 };
            t.Tick += delegate { t.Stop(); t.Dispose(); f.Close(); };
            t.Start();
        }
    }

    class IdentifyWindow : Form
    {
        readonly int number; readonly string name, how; readonly float k;
        public IdentifyWindow(int number, string name, bool hardware, bool twinkle, Rectangle screen)
        {
            this.number = number; this.name = name;
            how = !hardware ? "Software dimming" : twinkle ? "Hardware, through Twinkle Tray" : "Hardware brightness (DDC/CI)";
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(24, 24, 28);
            k = Native.ScaleFor(screen);
            Size sz = new Size((int)(360 * k), (int)(260 * k));
            Bounds = new Rectangle(screen.Left + (screen.Width - sz.Width) / 2, screen.Top + (screen.Height - sz.Height) / 2, sz.Width, sz.Height);
            Opacity = 0.92;
            DoubleBuffered = true;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams { get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x20 | 0x8000000 | 0x80 | 0x8; return cp; } }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (Pen p = new Pen(Color.FromArgb(255, 200, 80), 3 * k)) g.DrawRectangle(p, 1, 1, Width - 3, Height - 3);
            StringFormat c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
            using (Font big = new Font("Segoe UI", 96 * k, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Font mid = new Font("Segoe UI", 20 * k, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font small = new Font("Segoe UI", 14 * k, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                g.DrawString(number.ToString(), big, Brushes.White, new RectangleF(0, 10 * k, Width, 140 * k), c);
                g.DrawString(name, mid, Brushes.White, new RectangleF(10 * k, 150 * k, Width - 20 * k, 40 * k), c);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(170, 170, 170)))
                    g.DrawString(how, small, b, new RectangleF(10 * k, 195 * k, Width - 20 * k, 30 * k), c);
            }
        }
    }

    // ---------------- display names (Windows' display-config API) ----------------

    // \\.\DISPLAYn -> { friendly name like "DELL S2721DGF", device path that stays the same across restarts }
    static Dictionary<string, string[]> TargetNames()
    {
        Dictionary<string, string[]> r = new Dictionary<string, string[]>();
        uint np, nm;
        if (N.GetDisplayConfigBufferSizes(2, out np, out nm) != 0) return r;
        IntPtr paths = Marshal.AllocHGlobal((int)np * 72), modes = Marshal.AllocHGlobal((int)nm * 64);
        IntPtr src = Marshal.AllocHGlobal(84), tgt = Marshal.AllocHGlobal(420);
        try
        {
            if (N.QueryDisplayConfig(2, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return r;
            for (int i = 0; i < np; i++)
            {
                IntPtr p = paths + i * 72;
                // source: what Windows calls \\.\DISPLAYn
                Header(src, 1, 84, Marshal.ReadInt32(p, 0), Marshal.ReadInt32(p, 4), Marshal.ReadInt32(p, 8));
                if (N.DisplayConfigGetDeviceInfo(src) != 0) continue;
                string gdi = Marshal.PtrToStringUni(src + 20).ToUpperInvariant();
                // target: the monitor plugged in there
                Header(tgt, 2, 420, Marshal.ReadInt32(p, 20), Marshal.ReadInt32(p, 24), Marshal.ReadInt32(p, 28));
                if (N.DisplayConfigGetDeviceInfo(tgt) != 0) continue;
                string friendly = Marshal.PtrToStringUni(tgt + 36), path = Marshal.PtrToStringUni(tgt + 164);
                if (!r.ContainsKey(gdi)) r[gdi] = new string[] { friendly, path };
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(paths); Marshal.FreeHGlobal(modes); Marshal.FreeHGlobal(src); Marshal.FreeHGlobal(tgt); }
        return r;
    }

    static void Header(IntPtr buf, int type, int size, int adapterLow, int adapterHigh, int id)
    {
        for (int o = 0; o < size; o += 4) Marshal.WriteInt32(buf, o, 0);
        Marshal.WriteInt32(buf, 0, type);
        Marshal.WriteInt32(buf, 4, size);
        Marshal.WriteInt32(buf, 8, adapterLow);
        Marshal.WriteInt32(buf, 12, adapterHigh);
        Marshal.WriteInt32(buf, 16, id);
    }

    // ---------------- helpers ----------------

    static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "AdamDeckBrightness.log"), DateTime.Now.ToString("s") + "  " + s + Environment.NewLine); } catch { }
    }

    static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
    static string Str(Dictionary<string, object> d, string k) { object v = Get(d, k); return v == null ? null : v.ToString(); }
    static int Int(Dictionary<string, object> d, string k, int def)
    {
        int r;
        string s = Str(d, k);
        return s != null && int.TryParse(s.Trim().TrimEnd('%'), out r) && r >= 0 ? r : def;
    }

    static class N
    {
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        public struct PHYSICAL_MONITOR
        {
            public IntPtr h;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc;
        }

        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("dxva2.dll", SetLastError = true)] public static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hmon, out uint count);
        [DllImport("dxva2.dll", SetLastError = true)] public static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hmon, uint count, [Out] PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll", SetLastError = true)] public static extern bool DestroyPhysicalMonitor(IntPtr h);
        [DllImport("dxva2.dll", SetLastError = true)] public static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, out uint type, out uint current, out uint max);
        [DllImport("dxva2.dll", SetLastError = true)] public static extern bool SetVCPFeature(IntPtr h, byte code, uint value);

        [DllImport("user32.dll")] public static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
        [DllImport("user32.dll")] public static extern int QueryDisplayConfig(uint flags, ref uint numPaths, IntPtr paths, ref uint numModes, IntPtr modes, IntPtr topology);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(IntPtr packet);
    }
}
