// HAMedia.cs - "HA Media" keys for Home Assistant media players (TV, projector, speakers, Spotify...).
//
//   Display : "Now playing" shows the album art / show artwork with the title on the key, or just an icon.
//   Tap/Hold: each can be play/pause, next, previous, volume up/down (repeats while held), mute, power, or nothing.
//   Volume changes show the Windows-style popup.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

static partial class HALightPlugin
{
    const string MediaAction = "com.adam.halight.media";
    const int MediaHoldMs = 450, MediaRepeatMs = 160;

    class MediaKey { public Dictionary<string, object> Settings; public string LastImage; }
    static readonly Dictionary<string, MediaKey> mediaKeys = new Dictionary<string, MediaKey>();
    static readonly Dictionary<string, Held> mediaHeld = new Dictionary<string, Held>();
    // artwork cache: picture URL -> image
    static readonly Dictionary<string, Image> artCache = new Dictionary<string, Image>();
    static readonly HashSet<string> artLoading = new HashSet<string>();
    // our own idea of the volume while stepping, since HA's reports lag behind
    static readonly Dictionary<string, double> mediaVol = new Dictionary<string, double>();
    static readonly Dictionary<string, DateTime> mediaVolTime = new Dictionary<string, DateTime>();

    // ---------------- events ----------------

    static void HandleMediaEvent(string ev, string context, Dictionary<string, object> settings)
    {
        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                mediaKeys[context] = new MediaKey { Settings = settings };
                RefreshMedia(context);
                break;
            case "willDisappear":
                mediaKeys.Remove(context);
                StopMediaHold(context);
                break;
            case "keyDown":
            {
                StopMediaHold(context);   // a release that never arrived must not leave it repeating
                mediaKeys[context] = new MediaKey { Settings = settings };
                if (haUrl.Length == 0 || haToken.Length == 0 || Ent(settings).Length == 0) { ShowAlert(context); return; }
                string tap = S(settings, "tap") ?? "play_pause", hold = S(settings, "hold") ?? "next";
                bool tapRepeats = tap == "volume_up" || tap == "volume_down";

                Held h = new Held();
                h.Timer = new System.Windows.Forms.Timer();
                if (tapRepeats)
                {
                    // volume key: step now, then keep stepping while held
                    MediaDo(context, settings, tap);
                    h.Timer.Interval = 400;
                    h.Timer.Tick += delegate
                    {
                        h.HoldFired = true; h.Timer.Interval = MediaRepeatMs;
                        if ((DateTime.UtcNow - h.Started).TotalSeconds > 6) { h.Timer.Stop(); return; }   // never run away
                        MediaDo(context, settings, tap);
                    };
                }
                else
                {
                    h.Timer.Interval = MediaHoldMs;
                    h.Timer.Tick += delegate
                    {
                        if (!h.HoldFired)
                        {
                            h.HoldFired = true;
                            if (hold == "none") { h.Timer.Stop(); return; }
                            MediaDo(context, settings, hold);
                            if (hold == "volume_up" || hold == "volume_down") h.Timer.Interval = MediaRepeatMs; else h.Timer.Stop();
                            return;
                        }
                        if ((DateTime.UtcNow - h.Started).TotalSeconds > 6) { h.Timer.Stop(); return; }   // never run away
                        MediaDo(context, settings, hold);   // repeating volume hold
                    };
                }
                mediaHeld[context] = h;
                h.Timer.Start();
                break;
            }
            case "keyUp":
            {
                Held h;
                if (!mediaHeld.TryGetValue(context, out h)) return;
                StopMediaHold(context);
                string tap = S(settings, "tap") ?? "play_pause";
                bool tapRepeats = tap == "volume_up" || tap == "volume_down";
                if (!h.HoldFired && !tapRepeats) MediaDo(context, settings, tap);
                break;
            }
        }
    }

    static void StopMediaHold(string context)
    {
        Held h;
        if (mediaHeld.TryGetValue(context, out h)) { h.Timer.Stop(); h.Timer.Dispose(); mediaHeld.Remove(context); }
    }

    static string Ent(Dictionary<string, object> s) { return (S(s, "entity") ?? "").Trim(); }

    // ---------------- actions ----------------

    static void MediaDo(string context, Dictionary<string, object> settings, string what)
    {
        string entity = Ent(settings);
        Dictionary<string, object> st;
        states.TryGetValue(entity, out st);
        Dictionary<string, object> attrs = st != null ? Get(st, "attributes") as Dictionary<string, object> : null;

        switch (what)
        {
            case "play_pause": MediaCall(context, "media_play_pause", entity, null); break;
            case "next": MediaCall(context, "media_next_track", entity, null); break;
            case "previous": MediaCall(context, "media_previous_track", entity, null); break;
            case "power": MediaCall(context, "toggle", entity, null); break;
            case "mute":
            {
                bool muted = S(attrs, "is_volume_muted") == "True" || S(attrs, "is_volume_muted") == "true";
                MediaCall(context, "volume_mute", entity, "\"is_volume_muted\":" + (muted ? "false" : "true"));
                ShowOsd(muted ? "T|E767|Unmuted" : "T|E74F|Muted");
                break;
            }
            case "volume_up":
            case "volume_down":
            {
                bool up = what == "volume_up";
                double step = D(settings, "step", 5) / 100.0;
                double cur;
                DateTime t;
                bool fresh = mediaVol.TryGetValue(entity, out cur) && mediaVolTime.TryGetValue(entity, out t) && (DateTime.UtcNow - t).TotalSeconds < 3;
                if (!fresh)
                {
                    string lv = S(attrs, "volume_level");
                    if (lv == null || !double.TryParse(lv, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out cur))
                    {
                        // the player doesn't report a level: use its own volume up / down buttons
                        MediaCall(context, up ? "volume_up" : "volume_down", entity, null);
                        ShowOsd(up ? "T|E995|Volume up" : "T|E993|Volume down");
                        return;
                    }
                }
                double next = Math.Max(0, Math.Min(1, Math.Round((cur + (up ? step : -step)) * 100) / 100));
                mediaVol[entity] = next; mediaVolTime[entity] = DateTime.UtcNow;
                ShowOsd("V|media|" + (int)Math.Round(next * 100) + "|0");
                MediaVolumeQueue(context, entity, next);
                break;
            }
        }
    }

    static void MediaCall(string context, string service, string entity, string extraJson)
    {
        string body = "{\"entity_id\":\"" + entity + "\"" + (extraJson != null ? "," + extraJson : "") + "}";
        ThreadPool.QueueUserWorkItem(delegate
        {
            try { CallService("media_player", service, body); }
            catch { ui.BeginInvoke((MethodInvoker)delegate { ShowAlert(context); }); }
        });
    }

    // Like the dimmer: only ever send the newest volume, so holding doesn't build a backlog
    static readonly Dictionary<string, double> volPending = new Dictionary<string, double>();
    static readonly HashSet<string> volBusy = new HashSet<string>();
    static readonly object volGate = new object();

    static void MediaVolumeQueue(string context, string entity, double level)
    {
        lock (volGate)
        {
            volPending[entity] = level;
            if (volBusy.Contains(entity)) return;
            volBusy.Add(entity);
        }
        ThreadPool.QueueUserWorkItem(delegate
        {
            while (true)
            {
                double lv;
                lock (volGate)
                {
                    if (!volPending.TryGetValue(entity, out lv)) { volBusy.Remove(entity); return; }
                    volPending.Remove(entity);
                }
                try
                {
                    CallService("media_player", "volume_set", "{\"entity_id\":\"" + entity + "\",\"volume_level\":" +
                        lv.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
                }
                catch { ui.BeginInvoke((MethodInvoker)delegate { ShowAlert(context); }); }
            }
        });
    }

    // ---------------- showing what's playing ----------------

    static void RefreshMedia(string context)
    {
        MediaKey k;
        if (!mediaKeys.TryGetValue(context, out k)) return;
        string entity = Ent(k.Settings);
        if (entity.Length == 0 || haUrl.Length == 0) { DrawMedia(context, null); return; }
        Dictionary<string, object> st;
        if (states.TryGetValue(entity, out st)) { DrawMedia(context, st); return; }
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Dictionary<string, object> fetched = Json.DeserializeObject(Http("GET", "/api/states/" + entity, null)) as Dictionary<string, object>;
                ui.BeginInvoke((MethodInvoker)delegate { OnState(entity, fetched); });
            }
            catch { ui.BeginInvoke((MethodInvoker)delegate { DrawMedia(context, null); }); }
        });
    }

    static void UpdateMediaFor(string entity, Dictionary<string, object> st)
    {
        foreach (KeyValuePair<string, MediaKey> kv in new List<KeyValuePair<string, MediaKey>>(mediaKeys))
            if (string.Equals(Ent(kv.Value.Settings), entity, StringComparison.OrdinalIgnoreCase)) DrawMedia(kv.Key, st);
    }

    static bool MediaTracks(string entity)
    {
        foreach (MediaKey k in mediaKeys.Values) if (string.Equals(Ent(k.Settings), entity, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static void DrawMedia(string context, Dictionary<string, object> st)
    {
        MediaKey k;
        if (!mediaKeys.TryGetValue(context, out k)) return;
        Dictionary<string, object> attrs = st != null ? Get(st, "attributes") as Dictionary<string, object> : null;
        string state = st != null ? (S(st, "state") ?? "") : "";
        string title = S(attrs, "media_title") ?? S(attrs, "app_name") ?? S(attrs, "source") ?? "";
        string sub = S(attrs, "media_artist") ?? S(attrs, "media_series_title") ?? S(attrs, "media_album_name") ?? "";
        string label = S(k.Settings, "label");
        if (string.IsNullOrEmpty(title)) title = !string.IsNullOrEmpty(label) ? label : (S(attrs, "friendly_name") ?? "Media");
        if (state == "off" || state == "unavailable") { sub = state == "off" ? "Off" : "Unavailable"; }

        string tap = S(k.Settings, "tap") ?? "play_pause";
        bool artwork = S(k.Settings, "display") != "icon";
        Image art = null;
        string pic = S(attrs, "entity_picture");
        if (artwork && !string.IsNullOrEmpty(pic) && state != "off")
        {
            if (!artCache.TryGetValue(pic, out art)) { LoadArt(pic); art = null; }
        }

        string img = KeyArt.Media(S(k.Settings, "color") ?? "cyan", art, title, sub, state, tap, artwork);
        if (img == k.LastImage) return;
        k.LastImage = img;
        SetImage(context, img);
    }

    static void LoadArt(string pic)
    {
        if (artLoading.Contains(pic)) return;
        artLoading.Add(pic);
        ThreadPool.QueueUserWorkItem(delegate
        {
            Image img = null;
            try
            {
                string url = pic.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? pic : haUrl + pic;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 6000;
                if (!pic.StartsWith("http", StringComparison.OrdinalIgnoreCase)) req.Headers["Authorization"] = "Bearer " + haToken;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    ms.Position = 0;
                    using (Image raw = Image.FromStream(ms)) img = new Bitmap(raw);
                }
            }
            catch { }
            ui.BeginInvoke((MethodInvoker)delegate
            {
                artLoading.Remove(pic);
                if (img == null) return;
                if (artCache.Count > 20) { foreach (Image i in artCache.Values) i.Dispose(); artCache.Clear(); }
                artCache[pic] = img;
                foreach (KeyValuePair<string, MediaKey> kv in new List<KeyValuePair<string, MediaKey>>(mediaKeys))
                {
                    Dictionary<string, object> st;
                    if (states.TryGetValue(Ent(kv.Value.Settings), out st)) DrawMedia(kv.Key, st);
                }
            });
        });
    }
}
