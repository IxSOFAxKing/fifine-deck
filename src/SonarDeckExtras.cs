// SonarDeckExtras.cs - EQ preset switcher, microphone mute and Classic/Streamer mode buttons.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

static partial class SonarDeckPlugin
{
    // Buttons of these types currently on the deck: context -> (action, settings)
    class KeyInfo { public string Action; public Dictionary<string, object> Settings; }
    static readonly Dictionary<string, KeyInfo> extraKeys = new Dictionary<string, KeyInfo>();
    static readonly Dictionary<string, string> lastTitle = new Dictionary<string, string>();
    static readonly Dictionary<string, int> lastState = new Dictionary<string, int>();

    static void HandleExtra(string ev, string action, string context, Dictionary<string, object> settings)
    {
        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                extraKeys[context] = new KeyInfo { Action = action, Settings = settings };
                lastTitle.Remove(context); lastState.Remove(context);
                RefreshKeysSoon();
                break;
            case "willDisappear":
                extraKeys.Remove(context);
                Held old;
                if (held.TryGetValue(context, out old)) { old.Timer.Stop(); old.Timer.Dispose(); held.Remove(context); }
                break;
            case "keyDown":
                Held staleX;
                if (held.TryGetValue(context, out staleX)) { staleX.Timer.Stop(); staleX.Timer.Dispose(); held.Remove(context); }
                extraKeys[context] = new KeyInfo { Action = action, Settings = settings };
                if (action == MicAction) MicTap(context);
                else if (action == ModeAction) ModeTap(context);
                else PresetDown(context, settings);
                break;
            case "keyUp":
                Held h;
                if (!held.TryGetValue(context, out h)) return;
                held.Remove(context);
                h.Timer.Stop(); h.Timer.Dispose();
                if (!h.HoldFired) PresetStep(context, settings, +1);
                break;
        }
    }

    static void SetTitle(string context, string title)
    {
        string old;
        if (lastTitle.TryGetValue(context, out old) && old == title) return;
        lastTitle[context] = title;
        Send(new Dictionary<string, object> { { "event", "setTitle" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "title", title }, { "target", 0 } } } });
    }

    static void SetState(string context, int state)
    {
        int old;
        if (lastState.TryGetValue(context, out old) && old == state) return;
        lastState[context] = state;
        Send(new Dictionary<string, object> { { "event", "setState" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "state", state } } } });
    }

    static bool ShowName(Dictionary<string, object> settings) { return S(settings, "showName") != "false"; }

    // ---------------- EQ presets ----------------

    static void PresetDown(string context, Dictionary<string, object> settings)
    {
        Held h = new Held();
        h.Timer = new System.Windows.Forms.Timer();
        h.Timer.Interval = HoldMs;
        h.Timer.Tick += delegate { h.Timer.Stop(); h.HoldFired = true; PresetStep(context, settings, -1); };
        held[context] = h;
        h.Timer.Start();
    }

    // Which presets this key cycles through: the ones picked in its settings, else your favorites, else all
    static List<string[]> PresetCycle(Dictionary<string, object> settings, out string channel)
    {
        channel = S(settings, "channel") ?? "game";
        List<string[]> all = SonarApi.Presets(channel);
        List<string[]> pick = new List<string[]>();
        string chosen = S(settings, "presets") ?? "";
        if (chosen.Length > 0)
        {
            foreach (string id in chosen.Split(','))
                foreach (string[] p in all) if (p[0] == id.Trim()) pick.Add(p);
        }
        if (pick.Count == 0) foreach (string[] p in all) if (p[2] == "1") pick.Add(p);
        if (pick.Count == 0) pick = all;
        return pick;
    }

    static string Nice(string channel)
    {
        channel = channel ?? "";
        return channel.Length == 0 ? "" : char.ToUpper(channel[0]) + channel.Substring(1);
    }

    static void PresetStep(string context, Dictionary<string, object> settings, int dir)
    {
        try
        {
            string channel;
            List<string[]> cycle = PresetCycle(settings, out channel);
            if (cycle.Count == 0) { ShowAlert(context); return; }
            string[] cur = SonarApi.SelectedPreset(channel);
            int i = -1;
            if (cur != null) for (int k = 0; k < cycle.Count; k++) if (cycle[k][0] == cur[0]) { i = k; break; }
            int next = i < 0 ? (dir > 0 ? 0 : cycle.Count - 1) : ((i + dir) % cycle.Count + cycle.Count) % cycle.Count;
            SonarApi.SelectPreset(cycle[next][0]);
            ShowOsd("T|E9E9|" + (Nice(channel) + "  →  " + cycle[next][1]).Replace("|", "/"));
            if (ShowName(settings)) SetTitle(context, cycle[next][1]);
        }
        catch { ShowAlert(context); }
    }

    // ---------------- Microphone ----------------

    static void MicTap(string context)
    {
        try
        {
            bool muted = Audio.ToggleMic();
            SetState(context, muted ? 1 : 0);
            ShowOsd(muted ? "T|EC54|Microphone muted" : "T|E720|Microphone on");
        }
        catch { ShowAlert(context); }
    }

    // ---------------- Classic / Streamer mode ----------------

    static void ModeTap(string context)
    {
        try
        {
            string now = SonarApi.GetMode() == "stream" ? "classic" : "stream";
            SonarApi.SetMode(now);
            string label = now == "stream" ? "Streamer" : "Classic";
            ShowOsd("T|E7F4|Sonar: " + label + " mode");
            SetState(context, now == "stream" ? 1 : 0);
            Dictionary<string, object> st = extraKeys.ContainsKey(context) ? extraKeys[context].Settings : null;
            if (ShowName(st)) SetTitle(context, label);
        }
        catch { ShowAlert(context); }
    }

    // ---------------- Keeping the keys up to date ----------------
    // Every couple of seconds (in the background) check mic mute, mode and selected presets,
    // so the keys stay right even when you change things in Sonar itself.

    static int refreshing;

    static void StartPoller()
    {
        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
        t.Interval = 2000;
        t.Tick += delegate { RefreshKeysSoon(); };
        t.Start();
    }

    static void RefreshKeysSoon()
    {
        if (extraKeys.Count == 0) return;
        if (Interlocked.Exchange(ref refreshing, 1) == 1) return;
        List<KeyValuePair<string, KeyInfo>> keys = new List<KeyValuePair<string, KeyInfo>>(extraKeys);
        ThreadPool.QueueUserWorkItem(delegate
        {
            Dictionary<string, string> titles = new Dictionary<string, string>();
            Dictionary<string, int> states = new Dictionary<string, int>();
            try
            {
                bool? mic = null; string mode = null;
                Dictionary<string, string[]> selected = new Dictionary<string, string[]>();
                foreach (KeyValuePair<string, KeyInfo> kv in keys)
                {
                    try
                    {
                        if (kv.Value.Action == MicAction)
                        {
                            if (mic == null) mic = Audio.MicMuted();
                            states[kv.Key] = mic.Value ? 1 : 0;
                        }
                        else if (kv.Value.Action == ModeAction)
                        {
                            if (mode == null) mode = SonarApi.GetMode();
                            states[kv.Key] = mode == "stream" ? 1 : 0;
                            if (ShowName(kv.Value.Settings)) titles[kv.Key] = mode == "stream" ? "Streamer" : "Classic";
                        }
                        else if (kv.Value.Action == PresetAction && ShowName(kv.Value.Settings))
                        {
                            string ch = S(kv.Value.Settings, "channel") ?? "game";
                            string[] cur;
                            if (!selected.TryGetValue(ch, out cur)) { cur = SonarApi.SelectedPreset(ch); selected[ch] = cur; }
                            if (cur != null) titles[kv.Key] = cur[1];
                        }
                    }
                    catch { }
                }
            }
            finally
            {
                ui.BeginInvoke((MethodInvoker)delegate
                {
                    foreach (KeyValuePair<string, int> st in states) if (extraKeys.ContainsKey(st.Key)) SetState(st.Key, st.Value);
                    foreach (KeyValuePair<string, string> tt in titles) if (extraKeys.ContainsKey(tt.Key)) SetTitle(tt.Key, tt.Value);
                    Interlocked.Exchange(ref refreshing, 0);
                });
            }
        });
    }

    // ---------------- Lists for the preset settings page ----------------

    static void HandlePropertyInspector(string action, string context, Dictionary<string, object> payload)
    {
        if (S(payload, "cmd") != "presets") return;
        string channel = S(payload, "channel") ?? "game";
        ThreadPool.QueueUserWorkItem(delegate
        {
            Dictionary<string, object> reply = new Dictionary<string, object>();
            try
            {
                List<object> list = new List<object>();
                foreach (string[] p in SonarApi.Presets(channel)) list.Add(p);
                reply["presets"] = list;
                reply["channel"] = channel;
            }
            catch (Exception ex) { reply["error"] = ex.Message; }
            Send(new Dictionary<string, object> { { "event", "sendToPropertyInspector" }, { "action", action }, { "context", context }, { "payload", reply } });
        });
    }
}
