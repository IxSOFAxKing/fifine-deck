// HALightPlugin.cs - a Fifine / StreamDock plugin for Home Assistant: light dimmer (this file)
// and general entity buttons (HAEntity.cs).
//   Tap  = brighten / dim one step (or toggle on/off)
//   Hold = keep ramping until you let go   (or, if set, jump straight to 100% / off)
// Shows the same Windows-style popup as Sonar Deck, with a light bulb icon.
//
// Build (from the folder holding both .cs files):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /main:HALightPlugin
//     /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll
//     /out:com.adam.halight.sdPlugin\HALight.exe SonarOSD.cs HALightPlugin.cs HAEntity.cs HAGauge.cs

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static partial class HALightPlugin
{
    const string LightAction = "com.adam.halight.dimmer";
    const string ToggleAction = "com.adam.halight.toggle";

    const int HoldMs = 400;          // how long before a press counts as a hold
    const int RampEveryMs = 200;     // time between steps while ramping

    // A fresh serializer each time: safe to use from several threads, and allows big state lists
    static JavaScriptSerializer Json { get { JavaScriptSerializer j = new JavaScriptSerializer(); j.MaxJsonLength = int.MaxValue; return j; } }
    static Control ui { get { return DeckHost.Ui; } }   // shared UI thread

    // Home Assistant connection (entered once, shared by every light button)
    static string haUrl = "", haToken = "";

    class Held
    {
        public System.Windows.Forms.Timer Timer;
        public bool HoldFired;
        public bool Failed;
        public DateTime Started = DateTime.UtcNow;
        public bool Confirm;
    }
    const int MaxRampSeconds = 8;
    static readonly Dictionary<string, Held> held = new Dictionary<string, Held>();

    // Last known brightness per light (0 = off), so ramping doesn't have to ask HA every step
    static readonly Dictionary<string, int> level = new Dictionary<string, int>();
    static readonly Dictionary<string, DateTime> levelTime = new Dictionary<string, DateTime>();
    const int StaleMs = 3000;   // after this long idle, re-read the light in case it changed elsewhere

    static bool Fresh(string entity)
    {
        DateTime t;
        return level.ContainsKey(entity) && levelTime.TryGetValue(entity, out t) && (DateTime.UtcNow - t).TotalMilliseconds < StaleMs;
    }

    static readonly Dictionary<string, DateTime> lastCommand = new Dictionary<string, DateTime>();
    const int IgnoreReportsMs = 2500;

    // True if we changed this light recently, so a state report from HA is probably out of date
    static bool RecentlyCommanded(string entity)
    {
        DateTime t;
        return lastCommand.TryGetValue(entity, out t) && (DateTime.UtcNow - t).TotalMilliseconds < IgnoreReportsMs;
    }

    static readonly Dictionary<string, int> lastOn = new Dictionary<string, int>();

    static void Remember(string entity, int pct)
    {
        if (pct > 0) lastOn[entity] = pct;
        level[entity] = pct;
        levelTime[entity] = DateTime.UtcNow;
    }

    // Started by DeckHost (the combined plugin)
    internal static void Init()
    {
        Sync.LinkEverything();
        Sync.Start();
        StartLiveUpdates();
    }

    // Once connected: ask the Fifine software for the saved Home Assistant address/token
    internal static void OnConnected(string pluginUUID)
    {
        Send(new Dictionary<string, object> { { "event", "getGlobalSettings" }, { "context", pluginUUID } });
    }

    internal static bool IsLocalHost(string host)
    {
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host == "localhost") return true;
        IPAddress ip;
        if (!IPAddress.TryParse(host, out ip)) return false;
        byte[] b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 || b[0] == 127 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
    }

    static void Send(object obj) { DeckHost.Send(obj); }

    static void ShowAlert(string context)
    {
        Send(new Dictionary<string, object> { { "event", "showAlert" }, { "context", context } });
    }

    // ---------------- Events ----------------

    internal static void Handle(string msg)
    {
        Dictionary<string, object> m;
        try { m = Json.DeserializeObject(msg) as Dictionary<string, object>; } catch { return; }
        if (m == null) return;

        string ev = S(m, "event"), action = S(m, "action"), context = S(m, "context");
        Dictionary<string, object> payload = Get(m, "payload") as Dictionary<string, object>;
        Dictionary<string, object> settings = payload != null ? Get(payload, "settings") as Dictionary<string, object> : null;
        if (settings == null) settings = new Dictionary<string, object>();

        if (ev == "didReceiveGlobalSettings")
        {
            string newUrl = (S(settings, "url") ?? "").Trim().TrimEnd('/');
            string newToken = (S(settings, "token") ?? "").Trim();
            bool changed = newUrl != haUrl || newToken != haToken;
            haUrl = newUrl; haToken = newToken;
            if (changed) { RestartLiveUpdates(); RefreshAllEntityButtons(); }
            return;
        }
        if (context == null) return;
        if (ev == "sendToPlugin") { HandlePropertyInspector(action, context, payload); return; }
        if (action == EntityAction) { HandleEntityEvent(ev, context, settings); return; }
        if (action == GaugeAction) { HandleGaugeEvent(ev, context, settings); return; }
        if (action == MediaAction) { HandleMediaEvent(ev, context, settings); return; }
        if (action == ToggleAction)
        {
            // Press = on/off. The key's two images follow the light's real state, like an entity button.
            if (ev == "keyDown")
            {
                Log("keyDown toggle " + context);
                string ent = (S(settings, "entity") ?? "").Trim();
                if (ent.Length == 0 || haUrl.Length == 0 || haToken.Length == 0) ShowAlert(context);
                else Toggle(context, settings);
            }
            else if (ev != "keyUp") HandleEntityEvent(ev, context, settings);
            return;
        }
        if (action != LightAction) return;

        if (ev == "keyDown" || ev == "keyUp") Log(ev + " " + context);
        if (ev == "keyDown") LightDown(context, settings);
        else if (ev == "keyUp")
        {
            Held h;
            if (!held.TryGetValue(context, out h)) return;
            held.Remove(context);
            h.Timer.Stop();
            h.Timer.Dispose();
            if (!h.HoldFired && !h.Failed)   // it was a tap
            {
                if (S(settings, "tap") == "toggle") Toggle(context, settings);
                else Step(context, settings, false);
            }
        }
        else if (ev == "willDisappear")
        {
            Held h;
            if (held.TryGetValue(context, out h)) { h.Timer.Stop(); h.Timer.Dispose(); held.Remove(context); }
        }
        else if (ev == "didReceiveSettings")
        {
            string ent = S(settings, "entity");
            if (ent != null) level.Remove(ent);
        }
    }

    // ---------------- Light button ----------------

    static void LightDown(string context, Dictionary<string, object> settings)
    {
        Held staleL;
        if (held.TryGetValue(context, out staleL)) { Log("release never arrived, restarting " + context); staleL.Timer.Stop(); staleL.Timer.Dispose(); held.Remove(context); }
        string entity = (S(settings, "entity") ?? "").Trim();
        if (entity.Length == 0 || haUrl.Length == 0 || haToken.Length == 0) { ShowAlert(context); return; }

        // Get the light's current brightness once, in the background, while we wait to see if this is a hold
        if (!Fresh(entity)) RefreshLevel(entity);

        Held h = new Held();
        h.Timer = new System.Windows.Forms.Timer();
        h.Timer.Interval = HoldMs;
        h.Timer.Tick += delegate
        {
            if (!h.HoldFired)
            {
                h.HoldFired = true;
                string holdMode = S(settings, "hold");
                if (holdMode == "jump" || holdMode == "toggle")
                {
                    h.Timer.Stop();
                    if (holdMode == "jump") Jump(context, settings); else Toggle(context, settings);
                    return;
                }
                h.Timer.Interval = RampEveryMs;
            }
            if ((DateTime.UtcNow - h.Started).TotalSeconds > MaxRampSeconds || !Step(context, settings, true))
            {
                h.Timer.Stop();
                h.HoldFired = true;
            }
        };
        held[context] = h;
        h.Timer.Start();
    }

    // One step brighter/dimmer. Returns false if it couldn't go any further (or failed).
    static bool Step(string context, Dictionary<string, object> settings, bool ramping)
    {
        string entity = S(settings, "entity").Trim();
        int step = I(settings, "step", 10);
        bool up = S(settings, "direction") != "down";

        if (!Fresh(entity) && !RefreshLevelNow(entity)) { ShowAlert(context); return false; }
        int cur = level[entity];

        int target = up ? Math.Min(100, cur + step) : Math.Max(0, cur - step);
        if (ramping && target == cur) return false;   // already at 100% / off
        SetLevel(context, entity, target);
        return true;
    }

    // Off if it's on; if it's off, back on at the brightness it had last time
    static void Toggle(string context, Dictionary<string, object> settings)
    {
        string entity = S(settings, "entity").Trim();
        if (!Fresh(entity) && !RefreshLevelNow(entity)) { ShowAlert(context); return; }
        int cur = level[entity];
        int back;
        if (!lastOn.TryGetValue(entity, out back) || back <= 0) back = 100;
        SetLevel(context, entity, cur > 0 ? 0 : back);
    }

    static void Jump(string context, Dictionary<string, object> settings)
    {
        string entity = S(settings, "entity").Trim();
        SetLevel(context, entity, S(settings, "direction") == "down" ? 0 : 100);
    }

    static void SetLevel(string context, string entity, int pct)
    {
        Remember(entity, pct);
        lastCommand[entity] = DateTime.UtcNow;
        Log("set " + entity + " -> " + pct + "%");
        ShowOsd("L|" + entity + "|" + pct + "|" + (pct == 0 ? "1" : "0"));
        Sender.Queue(entity, pct, context);
    }

    // Sends only the newest brightness for each light, so a fast ramp never builds up a backlog
    static class Sender
    {
        static readonly Dictionary<string, int> pending = new Dictionary<string, int>();
        static readonly Dictionary<string, string> pendingCtx = new Dictionary<string, string>();
        static readonly HashSet<string> busy = new HashSet<string>();
        static readonly object gate = new object();

        public static void Queue(string entity, int pct, string context)
        {
            lock (gate)
            {
                pending[entity] = pct;
                pendingCtx[entity] = context;
                if (busy.Contains(entity)) return;
                busy.Add(entity);
            }
            ThreadPool.QueueUserWorkItem(delegate { Pump(entity); });
        }

        static void Pump(string entity)
        {
            while (true)
            {
                int pct; string ctx;
                lock (gate)
                {
                    if (!pending.TryGetValue(entity, out pct)) { busy.Remove(entity); return; }
                    ctx = pendingCtx[entity];
                    pending.Remove(entity);
                }
                try
                {
                    string domain = entity.Contains(".") ? entity.Substring(0, entity.IndexOf('.')) : "light";
                    if (pct <= 0)
                        CallService(domain, "turn_off", "{\"entity_id\":\"" + entity + "\"}");
                    else
                        CallService(domain, "turn_on", "{\"entity_id\":\"" + entity + "\",\"brightness_pct\":" + pct + ",\"transition\":0.2}");
                }
                catch
                {
                    string c = ctx;
                    ui.BeginInvoke((MethodInvoker)delegate { level.Remove(entity); ShowAlert(c); });
                }
            }
        }
    }

    // ---------------- Home Assistant REST API ----------------

    static void RefreshLevel(string entity)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            int pct;
            if (TryReadLevel(entity, out pct))
                ui.BeginInvoke((MethodInvoker)delegate { if (!Fresh(entity) && !RecentlyCommanded(entity)) Remember(entity, pct); });
        });
    }

    static bool RefreshLevelNow(string entity)
    {
        int pct;
        if (!TryReadLevel(entity, out pct)) return false;
        Remember(entity, pct);
        return true;
    }

    static bool TryReadLevel(string entity, out int pct)
    {
        pct = 0;
        try
        {
            Dictionary<string, object> st = Json.DeserializeObject(Http("GET", "/api/states/" + entity, null)) as Dictionary<string, object>;
            if (S(st, "state") != "on") { pct = 0; return true; }
            object b = Get(Get(st, "attributes") as Dictionary<string, object>, "brightness");
            int raw;
            pct = b != null && int.TryParse(b.ToString(), out raw) ? (int)Math.Round(raw * 100 / 255.0) : 100;
            return true;
        }
        catch { return false; }
    }

    static void CallService(string domain, string service, string body)
    {
        Http("POST", "/api/services/" + domain + "/" + service, body);
    }

    static string Http(string method, string path, string body)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(haUrl + path);
        req.Method = method;
        req.Timeout = 4000;
        req.Headers["Authorization"] = "Bearer " + haToken;
        req.ContentType = "application/json";
        if (body != null)
        {
            byte[] data = Encoding.UTF8.GetBytes(body);
            req.ContentLength = data.Length;
            using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
        }
        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
        using (StreamReader r = new StreamReader(resp.GetResponseStream()))
            return r.ReadToEnd();
    }

    // ---------------- Troubleshooting log (%TEMP%\HADeck.log) ----------------

    static readonly object logLock = new object();
    static void Log(string line)
    {
        try
        {
            lock (logLock)
            {
                string path = Path.Combine(Path.GetTempPath(), "HADeck.log");
                if (File.Exists(path) && new FileInfo(path).Length > 500000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + Environment.NewLine);
            }
        }
        catch { }
    }

    // ---------------- Popup ----------------

    static void ShowOsd(string payload) { DeckHost.ShowOsd(payload); }

    // ---------------- JSON helpers ----------------

    static object Get(Dictionary<string, object> d, string k)
    {
        object v;
        return d != null && d.TryGetValue(k, out v) ? v : null;
    }

    static string S(Dictionary<string, object> d, string k)
    {
        object v = Get(d, k);
        return v == null ? null : v.ToString();
    }

    static int I(Dictionary<string, object> d, string k, int def)
    {
        int r;
        return int.TryParse(S(d, k), out r) && r > 0 ? r : def;
    }
}
