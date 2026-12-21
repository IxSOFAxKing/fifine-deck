// HAEntity.cs - general Home Assistant entity buttons (like the Home Assistant plugin's
// "Entity (custom icons)"), plus entity/service lists for the settings pages and live state updates.
//
//   Tap  = run a service (toggle by default)
//   Hold = run a different service (optional)
//   The key shows the entity's on/off state (two images) and can show a live title, e.g. "{{state}}".

using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static partial class HALightPlugin
{
    const string EntityAction = "com.adam.halight.entity";
    const int EntityHoldMs = 450;

    // Entity buttons currently on screen: context -> settings
    static readonly Dictionary<string, Dictionary<string, object>> entityButtons = new Dictionary<string, Dictionary<string, object>>();
    static readonly Dictionary<string, Held> entityHeld = new Dictionary<string, Held>();
    // Latest known state per entity
    static readonly Dictionary<string, Dictionary<string, object>> states = new Dictionary<string, Dictionary<string, object>>();

    // ---------------- Events for entity buttons ----------------

    static void HandleEntityEvent(string ev, string context, Dictionary<string, object> settings)
    {
        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                entityButtons[context] = settings;
                RefreshEntityButton(context);
                break;
            case "willDisappear":
                entityButtons.Remove(context);
                Held old;
                if (entityHeld.TryGetValue(context, out old)) { old.Timer.Stop(); old.Timer.Dispose(); entityHeld.Remove(context); }
                break;
            case "keyDown":
                if (entityHeld.ContainsKey(context)) return;   // repeated keyDown while held
                entityButtons[context] = settings;
                EntityDown(context, settings);
                break;
            case "keyUp":
                Held h;
                if (!entityHeld.TryGetValue(context, out h)) return;
                entityHeld.Remove(context);
                h.Timer.Stop(); h.Timer.Dispose();
                if (h.Confirm) { if (!h.HoldFired) SetImage(context, ""); break; }   // let go too early: cancel
                if (!h.HoldFired) RunService(context, settings, false);
                break;
        }
    }

    static void EntityDown(string context, Dictionary<string, object> settings)
    {
        if (haUrl.Length == 0 || haToken.Length == 0) { ShowAlert(context); return; }

        // "Hold to confirm": nothing happens on a tap; keep holding while a ring fills, then it runs
        if (S(settings, "confirm") == "true")
        {
            double secs = D(settings, "confirmSeconds", 1.5);
            if (secs < 0.3) secs = 0.3;
            DateTime start = DateTime.UtcNow;
            string color = S(settings, "confirmColor") ?? "red";
            Held hc = new Held();
            hc.Timer = new System.Windows.Forms.Timer();
            hc.Timer.Interval = 60;
            hc.Timer.Tick += delegate
            {
                double pct = (DateTime.UtcNow - start).TotalSeconds / secs;
                if (pct >= 1)
                {
                    hc.Timer.Stop();
                    hc.HoldFired = true;
                    SetImage(context, KeyArt.HoldProgress(color, null, 1, true));
                    RunService(context, settings, false);
                    System.Windows.Forms.Timer reset = new System.Windows.Forms.Timer();
                    reset.Interval = 1200;
                    reset.Tick += delegate { reset.Stop(); reset.Dispose(); SetImage(context, ""); };
                    reset.Start();
                    return;
                }
                SetImage(context, KeyArt.HoldProgress(color, "Hold...", pct, false));
            };
            hc.Confirm = true;
            entityHeld[context] = hc;
            hc.Timer.Start();
            return;
        }

        // No hold action set: act immediately on press, it feels snappier
        if (string.IsNullOrEmpty((S(settings, "holdService") ?? "").Trim()))
        {
            RunService(context, settings, false);
            return;
        }

        Held h = new Held();
        h.Timer = new System.Windows.Forms.Timer();
        h.Timer.Interval = EntityHoldMs;
        h.Timer.Tick += delegate
        {
            h.Timer.Stop();
            h.HoldFired = true;
            RunService(context, settings, true);
        };
        entityHeld[context] = h;
        h.Timer.Start();
    }

    // ---------------- Running services ----------------

    static string DefaultService(string entity)
    {
        string domain = entity.Contains(".") ? entity.Substring(0, entity.IndexOf('.')) : "";
        switch (domain)
        {
            case "button": case "input_button": return "press";
            case "script": case "scene": return "turn_on";
            case "automation": return "trigger";
            default: return "toggle";
        }
    }

    static void RunService(string context, Dictionary<string, object> settings, bool hold)
    {
        string entity = (S(settings, "entity") ?? "").Trim();
        string service = (S(settings, hold ? "holdService" : "service") ?? "").Trim();
        string dataText = (S(settings, hold ? "holdData" : "data") ?? "").Trim();
        if (service.Length == 0) service = DefaultService(entity);

        string domain;
        if (service.Contains("."))
        {
            domain = service.Substring(0, service.IndexOf('.'));
            service = service.Substring(service.IndexOf('.') + 1);
        }
        else
        {
            domain = entity.Contains(".") ? entity.Substring(0, entity.IndexOf('.')) : "homeassistant";
            if (service == "toggle" && !HasToggle(domain)) domain = "homeassistant";
        }

        Dictionary<string, object> data;
        try
        {
            data = dataText.Length == 0 ? new Dictionary<string, object>()
                 : (Dictionary<string, object>)Json.DeserializeObject(dataText);
        }
        catch { ShowAlert(context); return; }   // the extra data isn't valid JSON
        if (entity.Length > 0 && !data.ContainsKey("entity_id")) data["entity_id"] = entity;

        string body = Json.Serialize(data);
        string path = "/api/services/" + domain + "/" + service;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try { Http("POST", path, body); }
            catch { ui.BeginInvoke((MethodInvoker)delegate { ShowAlert(context); }); }
        });
    }

    static bool HasToggle(string domain)
    {
        switch (domain)
        {
            case "light": case "switch": case "fan": case "input_boolean": case "media_player":
            case "cover": case "climate": case "humidifier": case "automation": case "script":
            case "siren": case "remote": case "vacuum": case "water_heater": case "valve":
                return true;
            default: return false;
        }
    }

    // ---------------- Showing state on the key ----------------

    static readonly HashSet<string> offStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "off", "closed", "idle", "paused", "standby", "unavailable", "unknown", "not_home",
        "locked", "docked", "disarmed", "below_horizon", "none", ""
    };

    static void RefreshAllEntityButtons()
    {
        foreach (string ctx in new List<string>(entityButtons.Keys)) RefreshEntityButton(ctx);
        foreach (string ctx in new List<string>(gaugeButtons.Keys)) { lastGaugeImage.Remove(ctx); RefreshGauge(ctx); }
        foreach (string ctx in new List<string>(mediaKeys.Keys)) { mediaKeys[ctx].LastImage = null; RefreshMedia(ctx); }
    }

    static void RefreshEntityButton(string context)
    {
        Dictionary<string, object> settings;
        if (!entityButtons.TryGetValue(context, out settings)) return;
        string entity = (S(settings, "entity") ?? "").Trim();
        if (entity.Length == 0 || haUrl.Length == 0 || haToken.Length == 0) return;

        Dictionary<string, object> st;
        if (states.TryGetValue(entity, out st)) { ApplyState(context, settings, st); return; }

        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Dictionary<string, object> fetched = Json.DeserializeObject(Http("GET", "/api/states/" + entity, null)) as Dictionary<string, object>;
                ui.BeginInvoke((MethodInvoker)delegate { OnState(entity, fetched); });
            }
            catch { }
        });
    }

    // Called (on the UI thread) whenever an entity's state is known or changes
    static void OnState(string entity, Dictionary<string, object> st)
    {
        if (st == null) return;
        states[entity] = st;
        UpdateGaugesFor(entity, st);
        UpdateMediaFor(entity, st);
        foreach (KeyValuePair<string, Dictionary<string, object>> kv in new List<KeyValuePair<string, Dictionary<string, object>>>(entityButtons))
            if (string.Equals((S(kv.Value, "entity") ?? "").Trim(), entity, StringComparison.OrdinalIgnoreCase))
                ApplyState(kv.Key, kv.Value, st);

        // Keep the dimmer's idea of brightness in step with changes made elsewhere
        // (but not right after we changed it ourselves: HA's reports lag behind and would drag it backwards)
        if (entity.StartsWith("light.") && !AnyDimmerHeld() && !RecentlyCommanded(entity))
        {
            int pct = 0;
            if (S(st, "state") == "on")
            {
                object b = Get(Get(st, "attributes") as Dictionary<string, object>, "brightness");
                int raw;
                pct = b != null && int.TryParse(b.ToString(), out raw) ? (int)Math.Round(raw * 100 / 255.0) : 100;
            }
            Remember(entity, pct);
        }
    }

    static bool AnyDimmerHeld() { return held.Count > 0; }

    static void ApplyState(string context, Dictionary<string, object> settings, Dictionary<string, object> st)
    {
        string state = S(st, "state") ?? "";
        if (S(settings, "showState") != "false")
            Send(new Dictionary<string, object> {
                { "event", "setState" }, { "context", context },
                { "payload", new Dictionary<string, object> { { "state", offStates.Contains(state) ? 0 : 1 } } } });

        string template = S(settings, "title");
        if (!string.IsNullOrEmpty(template))
            Send(new Dictionary<string, object> {
                { "event", "setTitle" }, { "context", context },
                { "payload", new Dictionary<string, object> { { "title", FillTemplate(template, st) }, { "target", 0 } } } });
    }

    // {{state}}, {{friendly_name}}, {{entity_id}}, {{brightness_pct}}, or any attribute: {{attributes.volume_level}}
    static string FillTemplate(string template, Dictionary<string, object> st)
    {
        Dictionary<string, object> attrs = Get(st, "attributes") as Dictionary<string, object>;
        return Regex.Replace(template, @"\{\{\s*([\w\.]+)\s*\}\}", delegate (Match m)
        {
            string key = m.Groups[1].Value;
            if (key == "state") return S(st, "state") ?? "";
            if (key == "entity_id") return S(st, "entity_id") ?? "";
            if (key == "brightness_pct")
            {
                if (S(st, "state") != "on") return "0%";
                int raw;
                object b = Get(attrs, "brightness");
                return b != null && int.TryParse(b.ToString(), out raw) ? Math.Round(raw * 100 / 255.0) + "%" : "";
            }
            if (key.StartsWith("attributes.")) key = key.Substring(11);
            object v = Get(attrs, key);
            if (v is decimal || v is double)
            {
                double d = Convert.ToDouble(v);
                return Math.Abs(d) < 1 && key.Contains("level") ? Math.Round(d * 100) + "%" : Math.Round(d, 1).ToString();
            }
            return v == null ? "" : v.ToString();
        }).Replace("\\n", "\n");
    }

    // ---------------- Lists for the settings pages ----------------

    static void HandlePropertyInspector(string action, string context, Dictionary<string, object> payload)
    {
        string cmd = S(payload, "cmd");
        if (cmd != "lists") return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            Dictionary<string, object> reply = new Dictionary<string, object>();
            try
            {
                if (haUrl.Length == 0 || haToken.Length == 0) throw new Exception("Enter your Home Assistant address and token first.");

                List<object> entities = new List<object>();
                object[] all = Json.DeserializeObject(Http("GET", "/api/states", null)) as object[];
                if (all != null)
                    foreach (object o in all)
                    {
                        Dictionary<string, object> e = o as Dictionary<string, object>;
                        string id = S(e, "entity_id");
                        string name = S(Get(e, "attributes") as Dictionary<string, object>, "friendly_name") ?? id;
                        if (id != null) entities.Add(new object[] { id, name });
                    }
                entities.Sort(delegate (object a, object b) { return string.Compare((string)((object[])a)[0], (string)((object[])b)[0], StringComparison.OrdinalIgnoreCase); });
                reply["entities"] = entities;

                Dictionary<string, object> services = new Dictionary<string, object>();
                object[] doms = Json.DeserializeObject(Http("GET", "/api/services", null)) as object[];
                if (doms != null)
                    foreach (object o in doms)
                    {
                        Dictionary<string, object> d = o as Dictionary<string, object>;
                        Dictionary<string, object> sv = Get(d, "services") as Dictionary<string, object>;
                        if (d != null && sv != null) services[S(d, "domain")] = new List<string>(sv.Keys);
                    }
                reply["services"] = services;
            }
            catch (Exception ex) { reply["error"] = ex.Message; }

            Send(new Dictionary<string, object> {
                { "event", "sendToPropertyInspector" }, { "action", action }, { "context", context }, { "payload", reply } });
        });
    }

    // ---------------- Live updates from Home Assistant ----------------

    static ClientWebSocket haSocket;
    static int liveGeneration;

    static void StartLiveUpdates()
    {
        Thread t = new Thread(LiveLoop);
        t.IsBackground = true;
        t.Start();
    }

    static void RestartLiveUpdates()
    {
        Interlocked.Increment(ref liveGeneration);
        ClientWebSocket s = haSocket;
        if (s != null) try { s.Abort(); } catch { }
    }

    static void LiveLoop()
    {
        while (true)
        {
            int gen = liveGeneration;
            string url = haUrl, token = haToken;
            if (url.Length == 0 || token.Length == 0) { Thread.Sleep(2000); continue; }

            try
            {
                string wsUrl = (url.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" + url.Substring(5) : "ws" + url.Substring(4)) + "/api/websocket";
                ClientWebSocket s = new ClientWebSocket();
                haSocket = s;
                s.ConnectAsync(new Uri(wsUrl), CancellationToken.None).Wait();

                LiveReceive(s);   // auth_required
                LiveSend(s, "{\"type\":\"auth\",\"access_token\":" + Json.Serialize(token) + "}");
                Dictionary<string, object> auth = Json.DeserializeObject(LiveReceive(s)) as Dictionary<string, object>;
                if (S(auth, "type") != "auth_ok") throw new Exception("auth failed");
                LiveSend(s, "{\"id\":1,\"type\":\"subscribe_events\",\"event_type\":\"state_changed\"}");
                Sync.Connected();

                while (s.State == WebSocketState.Open && gen == liveGeneration)
                {
                    string msg = LiveReceive(s);
                    if (msg == null) break;
                    if (msg.IndexOf("state_changed", StringComparison.Ordinal) < 0) continue;
                    Dictionary<string, object> m = Json.DeserializeObject(msg) as Dictionary<string, object>;
                    Dictionary<string, object> data = Get(Get(m, "event") as Dictionary<string, object>, "data") as Dictionary<string, object>;
                    string entity = S(data, "entity_id");
                    Dictionary<string, object> ns = Get(data, "new_state") as Dictionary<string, object>;
                    if (entity == null || ns == null) continue;
                    Sync.Changed(entity, Get(data, "old_state") as Dictionary<string, object>, ns);
                    ui.BeginInvoke((MethodInvoker)delegate { if (IsTracked(entity)) OnState(entity, ns); });
                }
            }
            catch { }
            Sync.Disconnected();
            if (gen == liveGeneration) Thread.Sleep(10000);   // lost connection: try again shortly
        }
    }

    static bool IsTracked(string entity)
    {
        if (level.ContainsKey(entity) || states.ContainsKey(entity)) return true;
        if (MediaTracks(entity)) return true;
        foreach (Dictionary<string, object> st in gaugeButtons.Values)
            if (string.Equals((S(st, "entity") ?? "").Trim(), entity, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (Dictionary<string, object> st in entityButtons.Values)
            if (string.Equals((S(st, "entity") ?? "").Trim(), entity, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static void LiveSend(ClientWebSocket s, string text)
    {
        byte[] d = Encoding.UTF8.GetBytes(text);
        s.SendAsync(new ArraySegment<byte>(d), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
    }

    static string LiveReceive(ClientWebSocket s)
    {
        byte[] buf = new byte[65536];
        using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
        {
            while (true)
            {
                WebSocketReceiveResult r = s.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                if (r.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buf, 0, r.Count);
                if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
