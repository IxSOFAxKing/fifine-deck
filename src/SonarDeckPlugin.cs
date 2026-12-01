// SonarDeckPlugin.cs - a Fifine / StreamDock plugin that controls SteelSeries Sonar.
// It reuses everything in SonarOSD.cs (volume, output switching, popup) but stays running
// inside the Fifine software, so it knows when a key is pressed AND released.
//
//   Sonar Volume  : tap = one step; hold = keeps stepping until you let go
//   Sonar Output  : tap = next output device; hold = mute / unmute those channels
//   Sonar Preset  : tap = next EQ preset on a channel; hold = previous one; key shows the preset name
//   Sonar Mic     : tap = mute / unmute the Sonar microphone; key image follows the real state
//   Sonar Mode    : tap = switch between Classic and Streamer mode; key shows the current mode
//
// Build (from the folder holding both .cs files):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /main:SonarDeckPlugin
//     /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll
//     /out:com.adam.sonardeck.sdPlugin\SonarDeck.exe SonarOSD.cs SonarDeckPlugin.cs SonarDeckExtras.cs

using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static partial class SonarDeckPlugin
{
    const string VolumeAction = "com.adam.sonardeck.volume";
    const string OutputAction = "com.adam.sonardeck.output";
    const string PresetAction = "com.adam.sonardeck.preset";
    const string MicAction = "com.adam.sonardeck.mic";
    const string ModeAction = "com.adam.sonardeck.mode";

    const int HoldMs = 450;          // output key: how long before a press counts as a hold
    const int RepeatDelayMs = 400;   // volume key: wait before it starts repeating
    const int RepeatEveryMs = 110;   // volume key: time between repeats while held

    static JavaScriptSerializer Json { get { JavaScriptSerializer j = new JavaScriptSerializer(); j.MaxJsonLength = int.MaxValue; return j; } }   // fresh each time: safe across threads
    static Control ui { get { return DeckHost.Ui; } }   // shared UI thread

    // One entry per key currently held down
    class Held
    {
        public System.Windows.Forms.Timer Timer;
        public bool HoldFired;
    }
    static readonly Dictionary<string, Held> held = new Dictionary<string, Held>();

    // Started by DeckHost (the combined plugin), which owns the connection to the Fifine software
    internal static void Init()
    {
        StartPoller();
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
        Dictionary<string, object> settings = null;
        Dictionary<string, object> payload = Get(m, "payload") as Dictionary<string, object>;
        if (payload != null) settings = Get(payload, "settings") as Dictionary<string, object>;
        if (settings == null) settings = new Dictionary<string, object>();
        if (context == null) return;

        if (ev == "sendToPlugin") { HandlePropertyInspector(action, context, payload); return; }
        if (action == PresetAction || action == MicAction || action == ModeAction)
        {
            HandleExtra(ev, action, context, settings);
            return;
        }

        if (ev == "keyDown")
        {
            // If this key is still marked as held, its release never arrived: stop the old repeat first
            Held stale;
            if (held.TryGetValue(context, out stale)) { stale.Timer.Stop(); stale.Timer.Dispose(); held.Remove(context); }
            if (action == VolumeAction) VolumeDown(context, settings);
            else if (action == OutputAction) OutputDown(context, settings);
        }
        else if (ev == "keyUp")
        {
            Held h;
            if (!held.TryGetValue(context, out h)) return;
            held.Remove(context);
            h.Timer.Stop();
            h.Timer.Dispose();
            if (action == OutputAction && !h.HoldFired) OutputTap(context, settings);
        }
        else if (ev == "willDisappear")
        {
            Held h;
            if (held.TryGetValue(context, out h)) { h.Timer.Stop(); h.Timer.Dispose(); held.Remove(context); }
        }
    }

    // ---------------- Sonar Volume ----------------

    static void VolumeDown(string context, Dictionary<string, object> settings)
    {
        string channel = S(settings, "channel") ?? "Media";
        int step = I(settings, "step", 5);
        if (S(settings, "direction") == "down") step = -step;

        if (VolumeStep(context, channel, step) == StepResult.Failed) return;

        Held h = new Held();
        DateTime started = DateTime.UtcNow;
        h.Timer = new System.Windows.Forms.Timer();
        h.Timer.Interval = RepeatDelayMs;
        h.Timer.Tick += delegate
        {
            h.Timer.Interval = RepeatEveryMs;
            bool tooLong = (DateTime.UtcNow - started).TotalSeconds > MaxRepeatSeconds;
            if (tooLong || !held.ContainsKey(context) || VolumeStep(context, channel, step) != StepResult.Moved)
            {
                h.Timer.Stop();   // reached the end, held too long, or the key was released/replaced
            }
        };
        held[context] = h;
        h.Timer.Start();
    }

    enum StepResult { Moved, AtLimit, Failed }
    const int MaxRepeatSeconds = 6;   // a held volume key stops repeating after this long, no matter what

    static StepResult VolumeStep(string context, string channel, int step)
    {
        try
        {
            int vol; bool muted;
            Audio.Apply(channel, step.ToString(), out vol, out muted);
            ShowOsd("V|" + channel + "|" + vol + "|" + (muted ? "1" : "0"));
            return (step > 0 && vol >= 100) || (step < 0 && vol <= 0) ? StepResult.AtLimit : StepResult.Moved;
        }
        catch { ShowAlert(context); return StepResult.Failed; }
    }

    // ---------------- Sonar Output (tap = next device, hold = mute) ----------------

    static string[] Channels(Dictionary<string, object> settings)
    {
        string list = S(settings, "channels");
        if (string.IsNullOrEmpty(list)) list = "game,chat,media,aux";
        return list.ToLowerInvariant().Split(new char[] { ',', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
    }

    static string[] Words(string s)
    {
        if (string.IsNullOrEmpty(s)) return new string[0];
        List<string> r = new List<string>();
        foreach (string w in s.Split(new char[] { ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            if (w.Trim().Length > 0) r.Add(w.Trim());
        return r.ToArray();
    }

    static void OutputDown(string context, Dictionary<string, object> settings)
    {
        Held h = new Held();
        h.Timer = new System.Windows.Forms.Timer();
        h.Timer.Interval = HoldMs;
        h.Timer.Tick += delegate
        {
            h.Timer.Stop();
            h.HoldFired = true;
            OutputHold(context, settings);
        };
        held[context] = h;
        h.Timer.Start();
    }

    static string Nice(string[] channels)
    {
        string[] n = new string[channels.Length];
        for (int i = 0; i < channels.Length; i++) n[i] = char.ToUpper(channels[i][0]) + channels[i].Substring(1);
        return string.Join(" + ", n);
    }

    static void OutputTap(string context, Dictionary<string, object> settings)
    {
        try
        {
            string[] channels = Channels(settings);
            SonarApi.Skip.Clear();
            SonarApi.Skip.AddRange(Words(S(settings, "skip")));
            string[] devices = Words(S(settings, "devices"));
            if (devices.Length == 0) devices = new string[] { S(settings, "mode") == "prev" ? "prev" : "next" };

            string picked = SonarApi.SwitchOutput(devices, channels);
            bool headphones = picked.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0
                           || picked.IndexOf("arctis", StringComparison.OrdinalIgnoreCase) >= 0;
            ShowOsd("D|" + (Nice(channels) + "  \u2192  " + picked).Replace("|", "/") + "|" + (headphones ? "1" : "0"));
        }
        catch { ShowAlert(context); }
    }

    static void OutputHold(string context, Dictionary<string, object> settings)
    {
        try
        {
            string[] channels = Channels(settings);
            bool mute = !Audio.IsMuted(channels[0]);
            int vol = 0;
            foreach (string ch in channels) vol = Audio.SetMute(ch, mute);
            ShowOsd("V|" + Nice(channels) + "|" + vol + "|" + (mute ? "1" : "0"));
        }
        catch { ShowAlert(context); }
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
