// HASync.cs - keeps a set of Home Assistant helpers in step with this PC, both ways, for the Gaming PC dashboard:
//
//   input_number.pc_sonar_game / chat / media / aux / mic       volume of each Sonar channel
//   input_boolean.pc_sonar_<channel>_mute                       mute of each Sonar channel
//   input_number.pc_display_1 / 2 / 3 ...                       brightness, numbered left to right like the Brightness keys
//                                                               (through Twinkle Tray, or software dimming; never DDC/CI)
//   input_text.pc_game, input_text.pc_game_art                  the Steam or Xbox game that's running, and its picture
//
// Nothing to set up here: it uses the Home Assistant address and token already saved for the HA keys, and only touches
// helpers that exist. No helpers = it does nothing.
//
// The PC always wins when (re)connecting: its real levels are sent first. Only a change made in Home Assistant while
// we're connected moves anything on the PC, so restarting Home Assistant can never change a volume or a screen.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Windows.Forms;

static partial class HALightPlugin
{
    internal static class Sync
    {
        // One helper and the thing on the PC it follows. Read returns null while the value isn't available.
        internal class Link
        {
            public string Entity;
            public Func<string> Read;
            public Action<string> Write;          // null = the PC only reports it

            public bool Exists;                   // the helper is there and its value is known
            public string Known;                  // the value Home Assistant has
            public string LastRead;               // last reading here; only a reading seen twice is sent
            public DateTime QuietUntil;           // just set from Home Assistant: let it settle before reporting back
            public readonly List<KeyValuePair<string, DateTime>> Sent = new List<KeyValuePair<string, DateTime>>();   // our own changes, still to be echoed
        }

        internal static readonly List<Link> links = new List<Link>();
        static readonly object gate = new object();
        static readonly Dictionary<string, string> asked = new Dictionary<string, string>();   // changes from Home Assistant, newest per helper
        static readonly AutoResetEvent wake = new AutoResetEvent(false);
        static bool connected, needStart;
        static DateTime retryAt = DateTime.MinValue;

        internal static int TickMs = 400;
        const int QuietMs = 2500, EchoMs = 5000;

        // ---------------- called by the live connection ----------------

        // Connected and subscribed: compare everything before accepting changes
        internal static void Connected() { lock (gate) { connected = true; needStart = true; asked.Clear(); } wake.Set(); }
        internal static void Disconnected() { lock (gate) { connected = false; asked.Clear(); } }

        // A helper changed in Home Assistant (network thread)
        internal static void Changed(string entity, Dictionary<string, object> before, Dictionary<string, object> after)
        {
            if (entity.IndexOf(".pc_", StringComparison.Ordinal) < 0) return;
            Link l = links.Find(delegate (Link x) { return x.Entity == entity; });
            if (l == null) return;
            string now = Clean(l, S(after, "state")), was = Clean(l, S(before, "state"));
            lock (gate)
            {
                if (now == null) { l.Exists = false; asked.Remove(entity); return; }
                l.Known = now;
                // just created or restored (Home Assistant started, helpers reloaded): not a change someone made
                bool fresh = !l.Exists || was == null;
                l.Exists = true;
                if (fresh || needStart || l.Write == null) { asked.Remove(entity); return; }
                if (IsEcho(l, now)) return;
                if (now == was) return;
                asked[entity] = now;
            }
            wake.Set();
        }

        static bool IsEcho(Link l, string value)
        {
            DateTime t = DateTime.UtcNow;
            l.Sent.RemoveAll(delegate (KeyValuePair<string, DateTime> p) { return p.Value < t; });
            int i = l.Sent.FindIndex(delegate (KeyValuePair<string, DateTime> p) { return p.Key == value; });
            if (i < 0) return false;
            l.Sent.RemoveRange(0, i + 1);   // echoes arrive in order
            return true;
        }

        // "45.0" -> "45"; null when there's no usable value
        static string Clean(Link l, string s)
        {
            if (s == null || s == "unavailable") return null;
            if (l.Entity.StartsWith("input_number."))
            {
                double d;
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                    ? ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture) : null;
            }
            if (l.Entity.StartsWith("input_text.")) return s == "unknown" ? "" : s;
            return s == "on" || s == "off" ? s : null;
        }

        // ---------------- the worker: everything on the PC is read and set from this one thread ----------------

        internal static void Start()
        {
            Thread t = new Thread(delegate ()
            {
                while (true)
                {
                    wake.WaitOne(TickMs);
                    try { Tick(); } catch (Exception ex) { Log("sync: " + ex.Message); }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        static void Tick()
        {
            bool start;
            lock (gate) { if (!connected || DateTime.UtcNow < retryAt) return; start = needStart; }
            if (start && !LoadAll()) { retryAt = DateTime.UtcNow.AddSeconds(5); return; }

            List<KeyValuePair<string, string>> todo;
            lock (gate) { todo = new List<KeyValuePair<string, string>>(asked); asked.Clear(); }
            foreach (KeyValuePair<string, string> kv in todo)
            {
                Link l = links.Find(delegate (Link x) { return x.Entity == kv.Key; });
                try { l.Write(kv.Value); } catch (Exception ex) { Log("sync: couldn't set " + l.Entity + ": " + ex.Message); }
                l.QuietUntil = DateTime.UtcNow.AddMilliseconds(QuietMs);
                l.LastRead = null;
            }

            foreach (Link l in links)
            {
                if (!l.Exists || DateTime.UtcNow < l.QuietUntil) continue;
                string v = null;
                try { v = l.Read(); } catch { }
                bool steady = v != null && v == l.LastRead;
                l.LastRead = v;
                if (!steady || v == l.Known) continue;
                lock (gate) if (asked.ContainsKey(l.Entity)) continue;   // changed in Home Assistant this very moment: that wins
                if (!Report(l, v)) { retryAt = DateTime.UtcNow.AddSeconds(5); return; }
            }
        }

        // Which helpers exist, and what they say now. False = Home Assistant didn't answer, try again shortly.
        static bool LoadAll()
        {
            int found = 0;
            foreach (Link l in links)
            {
                string s = null;
                try { s = Clean(l, S(Json.DeserializeObject(Http("GET", "/api/states/" + l.Entity, null)) as Dictionary<string, object>, "state")); }
                catch (WebException ex)
                {
                    HttpWebResponse r = ex.Response as HttpWebResponse;
                    if (r == null || r.StatusCode != HttpStatusCode.NotFound) return false;
                    r.Close();
                }
                lock (gate) { l.Exists = s != null; l.Known = s; l.LastRead = null; l.QuietUntil = DateTime.MinValue; l.Sent.Clear(); }
                if (s != null) found++;
            }
            lock (gate) { needStart = false; asked.Clear(); }
            Log("sync: " + found + " of " + links.Count + " dashboard helpers found");
            return true;
        }

        static bool Report(Link l, string v)
        {
            Dictionary<string, object> body = new Dictionary<string, object> { { "entity_id", l.Entity } };
            string domain = l.Entity.Substring(0, l.Entity.IndexOf('.')), service = "set_value";
            if (domain == "input_boolean") service = v == "on" ? "turn_on" : "turn_off";
            else if (domain == "input_number") body["value"] = int.Parse(v, CultureInfo.InvariantCulture);
            else body["value"] = v;
            string had;
            lock (gate)
            {
                had = l.Known;
                l.Sent.Add(new KeyValuePair<string, DateTime>(v, DateTime.UtcNow.AddMilliseconds(EchoMs)));
                l.Known = v;
            }
            try { CallService(domain, service, Json.Serialize(body)); return true; }
            catch (Exception ex)
            {
                Log("sync: couldn't send " + l.Entity + ": " + ex.Message);
                lock (gate) { if (l.Known == v) l.Known = had; l.Sent.RemoveAll(delegate (KeyValuePair<string, DateTime> p) { return p.Key == v; }); }
                return false;
            }
        }

        // ---------------- what's linked ----------------

        internal static void LinkEverything()
        {
            foreach (string c in new string[] { "game", "chat", "media", "aux", "mic" })
            {
                string ch = c;
                links.Add(new Link { Entity = "input_number.pc_sonar_" + ch, Read = delegate { int v; bool m; return Sonar.Get(ch, out v, out m) ? v.ToString(CultureInfo.InvariantCulture) : null; },
                    Write = delegate (string s) { Sonar.SetVolume(ch, int.Parse(s, CultureInfo.InvariantCulture)); } });
                links.Add(new Link { Entity = "input_boolean.pc_sonar_" + ch + "_mute", Read = delegate { int v; bool m; return Sonar.Get(ch, out v, out m) ? (m ? "on" : "off") : null; },
                    Write = delegate (string s) { Sonar.SetMute(ch, s == "on"); } });
            }
            for (int i = 1; i <= 6; i++)
            {
                int n = i;
                links.Add(new Link { Entity = "input_number.pc_display_" + n, Read = delegate { int v = DisplayBrightness.SyncLevel(n); return v < 0 ? null : v.ToString(CultureInfo.InvariantCulture); },
                    Write = delegate (string s) { int v = int.Parse(s, CultureInfo.InvariantCulture); DeckHost.Ui.BeginInvoke((MethodInvoker)delegate { DisplayBrightness.SyncSet(n, v); }); } });
            }
            links.Add(new Link { Entity = "input_text.pc_game", Read = delegate { return RunningGame.Name(); } });
            links.Add(new Link { Entity = "input_text.pc_game_art", Read = delegate { return RunningGame.Art(); } });
        }

        // The Sonar channels' own Windows volume. Devices are kept open and looked up again when one goes away
        // (SteelSeries GG restarting) or hasn't been found yet. Only used from the worker thread.
        static class Sonar
        {
            class Ch { public IAudioEndpointVolume Ev; public DateTime LookAgain; }
            static readonly Dictionary<string, Ch> open = new Dictionary<string, Ch>();

            static IAudioEndpointVolume Find(string ch)
            {
                Ch c;
                if (!open.TryGetValue(ch, out c)) open[ch] = c = new Ch();
                if (c.Ev != null) return c.Ev;
                if (DateTime.UtcNow < c.LookAgain) return null;
                c.LookAgain = DateTime.UtcNow.AddSeconds(10);
                try { c.Ev = ch == "mic" ? Audio.Endpoint("Sonar - Microphone", 1) : Audio.Endpoint("Sonar - " + (ch == "game" ? "Gaming" : ch), 0); } catch { }
                return c.Ev;
            }

            public static bool Get(string ch, out int vol, out bool muted)
            {
                vol = 0; muted = false;
                IAudioEndpointVolume ev = Find(ch);
                if (ev == null) return false;
                try
                {
                    float f;
                    ev.GetMasterVolumeLevelScalar(out f);
                    ev.GetMute(out muted);
                    vol = (int)Math.Round(f * 100f);
                    return true;
                }
                catch { open[ch].Ev = null; return false; }
            }

            public static void SetVolume(string ch, int v)
            {
                int was; bool muted;
                if (!Get(ch, out was, out muted)) throw new Exception("Sonar channel not found");
                Guid ctx = Guid.Empty;
                IAudioEndpointVolume ev = Find(ch);
                ev.SetMasterVolumeLevelScalar(Math.Max(0, Math.Min(100, v)) / 100f, ref ctx);
                if (muted && v != was) ev.SetMute(false, ref ctx);   // like the keys and the mixer: changing a muted channel unmutes it
            }

            public static void SetMute(string ch, bool on)
            {
                IAudioEndpointVolume ev = Find(ch);
                if (ev == null) throw new Exception("Sonar channel not found");
                Guid ctx = Guid.Empty;
                try { ev.SetMute(on, ref ctx); } catch { open[ch].Ev = null; throw; }
            }
        }
    }
}

// ---------------- which game is running ----------------

// Steam says which game is running in the registry. Xbox app games are recognised by the program names in the list of
// running programs. No game is ever opened, read or hooked, so anti-cheat has nothing to see.
static class RunningGame
{
    static volatile string[] now;   // name, picture address
    static bool started;
    static string lastKey;
    static List<Game> xbox;
    static DateTime xboxAt = DateTime.MinValue;

    // "" = no game, null = not looked yet. Checked every 5 seconds on a thread of its own, because finding
    // the picture asks the Steam or Microsoft store and must not hold up the volume and brightness sliders.
    public static string Name() { string[] n = Now(); return n == null ? null : n[0]; }
    public static string Art() { string[] n = Now(); return n == null ? null : n[1]; }

    static string[] Now()
    {
        if (!started)
        {
            started = true;
            Thread t = new Thread(delegate () { while (true) { try { Look(); } catch { } Thread.Sleep(5000); } });
            t.IsBackground = true;
            t.Start();
        }
        return now;
    }

    static void Look()
    {
        string id = SteamGame();
        Game g = id == null ? XboxGame() : null;
        string key = id ?? (g == null ? null : g.Family);
        if (now != null && key == lastKey) return;

        string name = "", art = "";
        if (id != null)
        {
            name = SteamName(id);
            if (name != "") art = SteamLibrary.WideArtUrl(id);
        }
        else if (g != null) { art = XboxLibrary.WideArtUrl(g); name = g.Name ?? ""; }
        lastKey = key;
        now = new string[] { Fit(name), art != null && art.Length <= 255 ? art : "" };
    }

    static string Fit(string s) { s = s.Trim(); return s.Length <= 255 ? s : s.Substring(0, 255); }

    static int Reg(string key, string value)
    {
        object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam" + key, value, 0);
        return v is int ? (int)v : 0;
    }

    static string SteamGame()
    {
        try
        {
            if (Reg(@"\ActiveProcess", "pid") == 0) return null;   // Steam is closed
            uint id = (uint)Reg("", "RunningAppID");
            return id == 0 || id == 431960 ? null : id.ToString(CultureInfo.InvariantCulture);   // 431960 = Wallpaper Engine
        }
        catch { return null; }
    }

    static string SteamName(string id)
    {
        try { foreach (Game g in SteamLibrary.Load()) if (g.AppId == id) return g.Name; } catch { }
        try { return Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\Apps\" + id, "Name", null) as string ?? ""; } catch { return ""; }
    }

    static Game XboxGame()
    {
        try
        {
            if (xbox == null || DateTime.UtcNow > xboxAt) { xbox = XboxLibrary.Load(); xboxAt = DateTime.UtcNow.AddMinutes(10); }
            HashSet<string> running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcesses()) { running.Add(p.ProcessName); p.Dispose(); }
            foreach (Game g in xbox) foreach (string exe in g.Programs) if (running.Contains(exe)) return g;
        }
        catch { }
        return null;
    }
}
