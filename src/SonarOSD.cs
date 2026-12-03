// SonarOSD.cs - control SteelSeries Sonar from a Stream Deck-style button (works while in Remote Desktop)
// and show a Windows 11-style popup.
//
// Compile once on Windows with the built-in C# compiler:
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /out:C:\Tools\SonarOSD.exe C:\Tools\SonarOSD.cs
//
// Volume:
//   SonarOSD.exe Media 5            -> Media up 5%
//   SonarOSD.exe Media -5           -> Media down 5%
//   SonarOSD.exe Chat mute          -> toggle mute on Chat
// Press and hold (key down / key up commands, e.g. OpenDeck Run Command):
//   key down: SonarOSD.exe Media 5 --hold Media mute     key up: SonarOSD.exe release
// Output device (changes where Sonar sends Game, Chat, Media and Aux):
//   SonarOSD.exe output list                    -> show the device names Sonar sees (excluded ones are skipped)
//   SonarOSD.exe output raw                     -> save Sonar's raw device info to sonar-devices.txt on the Desktop
//   SonarOSD.exe output next                    -> move to the next output device in Sonar's list (wraps around)
//   SonarOSD.exe output game,media next         -> same, but only Game and Media move ("prev" goes backwards)
//   SonarOSD.exe output game,media next -skip "Realtek" "Steam Streaming"
//                                               -> cycle, leaving out any device whose name contains those words
//   SonarOSD.exe output "Speakers"              -> switch to the device whose name contains "Speakers"
//   SonarOSD.exe output "Speakers" "Headphones" -> toggle between the two (add more names to cycle through more)
//   SonarOSD.exe output game,media "Speakers" "Headphones"
//                                               -> same, but only for Game and Media (Chat/Aux stay where they are)

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static class Program
{
    const string WindowTitle = "SonarOSD_Popup";

    [STAThread]
    static void Main(string[] args)
    {
        // Tell Windows we're up and running right away, so it drops the spinning "app starting" cursor.
        // Kept in a tiny Main so this runs before the big UI/web libraries get loaded.
        Native.MSG msg;
        Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, 0 /* PM_NOREMOVE */);
        Run(args);
    }

    // ---------- Press-and-hold (needs separate key-down / key-up commands, e.g. OpenDeck's Run Command) ----------
    //   Key down:  SonarOSD.exe Media 5 --hold Media mute
    //   Key up:    SonarOSD.exe release
    // A quick tap runs the part before --hold; holding past HoldMs runs the part after it.
    const int HoldMs = 450;          // how long counts as a hold
    const int ReleaseGraceMs = 250;  // allowance for the key-up command to start up

    static string ReleaseFile()
    {
        return Path.Combine(Path.GetTempPath(), "SonarOSD_release.txt");
    }

    static long MyStartTicks()
    {
        // When this process was launched (~ when the key went down/up), so startup time doesn't skew the timing
        try { return System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks; }
        catch { return DateTime.UtcNow.Ticks; }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Run(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "release", StringComparison.OrdinalIgnoreCase))
        {
            try { File.WriteAllText(ReleaseFile(), MyStartTicks().ToString()); } catch { }
            return;
        }

        int split = Array.FindIndex(args, delegate(string a) { return string.Equals(a, "--hold", StringComparison.OrdinalIgnoreCase); });
        if (split >= 0)
        {
            string[] tapArgs = new string[split];
            Array.Copy(args, 0, tapArgs, 0, split);
            string[] holdArgs = new string[args.Length - split - 1];
            Array.Copy(args, split + 1, holdArgs, 0, holdArgs.Length);

            long pressed = MyStartTicks();
            long holdTicks = TimeSpan.FromMilliseconds(HoldMs).Ticks;
            long deadline = pressed + holdTicks + TimeSpan.FromMilliseconds(ReleaseGraceMs).Ticks;
            bool tap = false;

            while (DateTime.UtcNow.Ticks < deadline)
            {
                long released = ReadRelease();
                if (released >= pressed)
                {
                    tap = (released - pressed) < holdTicks;
                    break;
                }
                System.Threading.Thread.Sleep(15);
            }
            Execute(tap ? tapArgs : holdArgs);
            return;
        }

        Execute(args);
    }

    static long ReadRelease()
    {
        try
        {
            long t;
            string path = ReleaseFile();
            if (File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out t)) return t;
        }
        catch { }
        return 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Execute(string[] args)
    {
        Native.MakeDpiAware();   // crisp at 125%/150% scaling, right place on every display

        string payload;
        try
        {
            if (args.Length > 0 && string.Equals(args[0], "output", StringComparison.OrdinalIgnoreCase))
            {
                // Everything after -skip is a list of device names to leave out of the rotation
                List<string> nameList = new List<string>();
                bool inSkip = false;
                for (int i = 1; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "-skip", StringComparison.OrdinalIgnoreCase)) { inSkip = true; continue; }
                    if (inSkip) SonarApi.Skip.Add(args[i]); else nameList.Add(args[i]);
                }
                string[] names = nameList.ToArray();
                if (names.Length > 0 && string.Equals(names[0], "raw", StringComparison.OrdinalIgnoreCase))
                {
                    string path = SonarApi.DumpRaw();
                    System.Diagnostics.Process.Start("notepad.exe", "\"" + path + "\"");
                    return;
                }
                if (names.Length == 0 || string.Equals(names[0], "list", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(SonarApi.ListOutputs(), "SonarOSD - output devices Sonar can use");
                    return;
                }
                string[] channels = null;
                if (SonarApi.IsChannelList(names[0]))
                {
                    channels = names[0].ToLowerInvariant().Split(new char[] { ',', '+' }, StringSplitOptions.RemoveEmptyEntries);
                    string[] rest = new string[names.Length - 1];
                    Array.Copy(names, 1, rest, 0, rest.Length);
                    names = rest;
                    if (names.Length == 0) names = new string[] { "next" };
                }
                string picked = SonarApi.SwitchOutput(names, channels);
                string label = picked;
                if (channels != null)
                {
                    string[] nice = new string[channels.Length];
                    for (int i = 0; i < channels.Length; i++)
                        nice[i] = char.ToUpper(channels[i][0]) + channels[i].Substring(1);
                    label = string.Join(" + ", nice) + "  \u2192  " + picked;
                }
                bool headphones = picked.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0
                               || picked.IndexOf("arctis", StringComparison.OrdinalIgnoreCase) >= 0;
                payload = "D|" + label.Replace("|", "/") + "|" + (headphones ? "1" : "0");
            }
            else
            {
                string channel = args.Length > 0 ? args[0] : "Media";
                string action  = args.Length > 1 ? args[1] : "0";
                int vol; bool muted;
                Audio.Apply(channel, action, out vol, out muted);
                payload = "V|" + channel + "|" + vol + "|" + (muted ? "1" : "0");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "SonarOSD");
            return;
        }

        // If a popup is already on screen, update it instead of opening another one.
        IntPtr existing = Native.FindWindow(null, WindowTitle);
        if (existing != IntPtr.Zero)
        {
            Native.SendCopyData(existing, payload);
            return;
        }

        Application.EnableVisualStyles();
        Application.Run(new Osd(WindowTitle, payload));
    }
}

// ---------------- Sonar's local API (unofficial; used by SteelSeries GG itself) ----------------

static class SonarApi
{
    static readonly string[] OutputChannels = { "game", "chat", "media", "aux" };
    static JavaScriptSerializer Json { get { JavaScriptSerializer j = new JavaScriptSerializer(); j.MaxJsonLength = int.MaxValue; return j; } }   // fresh each time: safe across threads
    public static readonly List<string> Skip = new List<string>();

    static string baseUrl;

    static string BaseUrl()
    {
        if (baseUrl != null) return baseUrl;

        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
        // GG uses a self-signed certificate on localhost only
        if (ServicePointManager.ServerCertificateValidationCallback == null)
            ServicePointManager.ServerCertificateValidationCallback = delegate(object s, System.Security.Cryptography.X509Certificates.X509Certificate c,
                System.Security.Cryptography.X509Certificates.X509Chain ch, System.Net.Security.SslPolicyErrors e)
            {
                if (e == System.Net.Security.SslPolicyErrors.None) return true;
                HttpWebRequest r = s as HttpWebRequest;
                return r != null && (r.RequestUri.Host == "127.0.0.1" || r.RequestUri.Host == "localhost");
            };

        string propsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                        @"SteelSeries\GG\coreProps.json");
        if (!File.Exists(propsPath))
            throw new Exception("Couldn't find SteelSeries GG (" + propsPath + "). Is GG installed and running?");

        Dictionary<string, object> props = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(propsPath));
        string gg = Str(props, "ggEncryptedAddress");
        if (gg == null) throw new Exception("coreProps.json has no ggEncryptedAddress. GG may have changed its format.");

        object sub = Json.DeserializeObject(Request("GET", "https://" + gg + "/subApps"));
        object sonar = Get(Get(sub, "subApps"), "sonar");
        string addr = Str(Get(sonar, "metadata"), "webServerAddress");
        if (string.IsNullOrEmpty(addr)) throw new Exception("Sonar isn't running (no address from GG). Open GG and make sure Sonar is on.");

        if (!addr.StartsWith("http", StringComparison.OrdinalIgnoreCase)) addr = "http://" + addr;
        baseUrl = addr.TrimEnd('/');
        return baseUrl;
    }

    class Device { public string Id; public string Name; }

    static List<Device> Outputs()
    {
        object data = Json.DeserializeObject(Request("GET", BaseUrl() + "/audioDevices"));
        List<Device> list = new List<Device>();
        object[] arr = data as object[];
        if (arr == null) return list;
        foreach (object o in arr)
        {
            string flow = Str(o, "dataFlow") ?? Str(o, "flow") ?? "";
            if (flow.Length > 0 && flow.IndexOf("render", StringComparison.OrdinalIgnoreCase) < 0) continue;   // skip mics
            string name = Str(o, "friendlyName") ?? Str(o, "name") ?? "";
            string id = Str(o, "id") ?? "";
            if (id.Length == 0 || name.IndexOf("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase) >= 0) continue; // skip Sonar's own virtual devices
            if (Get(o, "isVad") is bool && (bool)Get(o, "isVad")) continue;
            if (LooksExcluded(o)) continue;
            bool skipped = false;
            foreach (string sk in Skip)
                if (name.IndexOf(sk, StringComparison.OrdinalIgnoreCase) >= 0) { skipped = true; break; }
            if (skipped) continue;
            Device d = new Device(); d.Id = id; d.Name = name;
            list.Add(d);
        }
        return list;
    }

    // Sonar doesn't document how it marks devices you've excluded, so check for the likely flags.
    static bool LooksExcluded(object o)
    {
        Dictionary<string, object> d = o as Dictionary<string, object>;
        if (d == null) return false;
        foreach (KeyValuePair<string, object> kv in d)
        {
            if (!(kv.Value is bool)) continue;
            bool v = (bool)kv.Value;
            string k = kv.Key.ToLowerInvariant();
            if (v && (k.Contains("exclud") || k.Contains("hidden") || k.Contains("ignor") || k.Contains("blacklist") || k.Contains("disabled")))
                return true;
            if (!v && (k == "isenabled" || k == "enabled" || k == "isincluded" || k == "included" || k == "isvisible" || k == "visible"))
                return true;
        }
        return false;
    }

    // Saves exactly what Sonar reports about each device, for troubleshooting
    public static string DumpRaw()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "sonar-devices.txt");
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("=== /audioDevices ===");
        sb.AppendLine(Request("GET", BaseUrl() + "/audioDevices"));
        sb.AppendLine();
        sb.AppendLine("=== /classicRedirections ===");
        sb.AppendLine(Request("GET", BaseUrl() + "/classicRedirections"));
        sb.AppendLine();
        sb.AppendLine("=== /mode ===");
        sb.AppendLine(Request("GET", BaseUrl() + "/mode"));
        sb.AppendLine();
        sb.AppendLine("=== /configs/selected ===");
        sb.AppendLine(Request("GET", BaseUrl() + "/configs/selected"));
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    public static bool IsChannelList(string arg)
    {
        string[] parts = arg.ToLowerInvariant().Split(new char[] { ',', '+' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (string p in parts)
            if (Array.IndexOf(OutputChannels, p.Trim()) < 0) return false;
        return true;
    }

    public static string ListOutputs()
    {
        StringBuilder sb = new StringBuilder();
        foreach (Device d in Outputs()) sb.AppendLine(d.Name);
        List<Device> outs = Outputs();
        sb.AppendLine();
        foreach (string ch in OutputChannels)
        {
            string cur = CurrentOutputId(ch);
            string curName = "(unknown)";
            foreach (Device d in outs) if (d.Id == cur) curName = d.Name;
            sb.AppendLine(char.ToUpper(ch[0]) + ch.Substring(1) + " is on: " + curName);
        }
        sb.AppendLine();
        sb.AppendLine("Use any unique part of a name in the button, e.g.:  output \"Speakers\" \"Headphones\"");
        sb.AppendLine("Only some channels:  output game,media \"Speakers\" \"Headphones\"");
        sb.AppendLine("Cycle through all of them:  output next   or   output game,media next");
        sb.AppendLine("Leave some out:  output game,media next -skip \"Realtek\" \"Steam Streaming\"");
        return sb.ToString();
    }

    static string CurrentOutputId(string channel)
    {
        object data = Json.DeserializeObject(Request("GET", BaseUrl() + "/classicRedirections"));
        object[] arr = data as object[];
        if (arr != null)
        {
            foreach (object o in arr)
            {
                string id = Str(o, "id") ?? "";
                // Sonar may report Chat as "chatRender" (with "chatCapture" for the mic side)
                if (string.Equals(id, channel, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(id, channel + "Render", StringComparison.OrdinalIgnoreCase))
                    return Str(o, "deviceId");
            }
        }
        else
        {
            object g = Get(data, channel) ?? Get(data, channel + "Render");
            if (g != null) return Str(g, "deviceId");
        }
        return null;
    }

    public static string SwitchOutput(string[] names, string[] channels)
    {
        if (channels == null || channels.Length == 0) channels = OutputChannels;
        string mode = Json.DeserializeObject(Request("GET", BaseUrl() + "/mode")) as string;
        if (mode != null && mode.IndexOf("stream", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new Exception("Sonar is in Streamer mode. Output switching here only works in Classic mode.");

        List<Device> outs = Outputs();
        if (outs.Count == 0) throw new Exception("Sonar didn't report any output devices.");
        List<Device> targets = new List<Device>();

        bool cycleAll = names.Length == 1 &&
            (string.Equals(names[0], "next", StringComparison.OrdinalIgnoreCase) || string.Equals(names[0], "prev", StringComparison.OrdinalIgnoreCase));
        if (cycleAll)
        {
            targets.AddRange(outs);
            if (string.Equals(names[0], "prev", StringComparison.OrdinalIgnoreCase)) targets.Reverse();
            names = new string[0];
        }

        foreach (string n in names)
        {
            Device match = null;
            foreach (Device d in outs)
                if (d.Name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) { match = d; break; }
            if (match == null)
                throw new Exception("No output device matching \"" + n + "\".\n\nDevices Sonar sees:\n" + ListOutputs());
            targets.Add(match);
        }

        // Pick the next one after whatever Sonar is using now
        Device next = targets[0];
        if (targets.Count > 1)
        {
            string current = CurrentOutputId(channels[0]);
            for (int i = 0; i < targets.Count; i++)
                if (targets[i].Id == current) { next = targets[(i + 1) % targets.Count]; break; }
        }

        foreach (string ch in channels) SetRedirection(ch.Trim(), next.Id);
        return next.Name;
    }

    static void SetRedirection(string channel, string deviceId)
    {
        string url = BaseUrl() + "/classicRedirections/" + channel + "/deviceId/";
        Exception last = null;
        foreach (string id in new string[] { Uri.EscapeDataString(deviceId), deviceId })
        {
            try { Request("PUT", url + id); return; }
            catch (Exception ex) { last = ex; }
        }
        throw new Exception("Sonar refused the output change for " + channel + ": " + (last != null ? last.Message : ""));
    }

    // ---------- EQ presets ("configs") ----------
    // Sonar names the channels a little differently in its preset list
    public static string Vad(string channel)
    {
        switch ((channel ?? "").ToLowerInvariant())
        {
            case "chat": return "chatRender";
            case "mic": case "microphone": return "chatCapture";
            case "gaming": return "game";
            default: return (channel ?? "game").ToLowerInvariant();
        }
    }

    // Returns [id, name, isFavorite("1"/"0")] for every preset on that channel
    public static List<string[]> Presets(string channel)
    {
        string vad = Vad(channel);
        List<string[]> list = new List<string[]>();
        object[] arr = Json.DeserializeObject(Request("GET", BaseUrl() + "/configs")) as object[];
        if (arr == null) return list;
        foreach (object o in arr)
        {
            if (!string.Equals(ChannelOf(o), vad, StringComparison.OrdinalIgnoreCase)) continue;
            object fav = Get(o, "isFavorite");
            list.Add(new string[] { Str(o, "id"), Str(o, "name") ?? "(unnamed)", fav is bool && (bool)fav ? "1" : "0" });
        }
        return list;
    }

    // Which channel a preset belongs to (Sonar doesn't document the field name, so look for the likely ones)
    static readonly string[] VadNames = { "game", "chatRender", "media", "aux", "chatCapture" };
    static string ChannelOf(object o)
    {
        foreach (string k in new string[] { "virtualAudioDevice", "vad", "virtualAudioDeviceName", "channel" })
        {
            string v = Str(o, k);
            if (v != null) return v;
        }
        Dictionary<string, object> d = o as Dictionary<string, object>;
        if (d != null)
            foreach (object v in d.Values)
                if (v is string && Array.IndexOf(VadNames, (string)v) >= 0) return (string)v;
        return null;
    }

    public static string[] SelectedPreset(string channel)
    {
        string vad = Vad(channel);
        object[] arr = Json.DeserializeObject(Request("GET", BaseUrl() + "/configs/selected")) as object[];
        if (arr != null)
            foreach (object o in arr)
                if (string.Equals(ChannelOf(o), vad, StringComparison.OrdinalIgnoreCase))
                    return new string[] { Str(o, "id"), Str(o, "name") };
        return null;
    }

    public static void SelectPreset(string id)
    {
        Request("PUT", BaseUrl() + "/configs/" + Uri.EscapeDataString(id) + "/select");
    }

    // ---------- Classic / Streamer mode ----------
    public static string GetMode()
    {
        string m = (Json.DeserializeObject(Request("GET", BaseUrl() + "/mode")) as string) ?? "classic";
        return m.ToLowerInvariant().StartsWith("stream") ? "stream" : "classic";
    }

    public static void SetMode(string mode)
    {
        Request("PUT", BaseUrl() + "/mode/" + mode);
    }

    static string Request(string method, string url)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.Timeout = 3000;
        req.Proxy = null;
        if (method != "GET") { req.ContentLength = 0; }
        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
        using (StreamReader r = new StreamReader(resp.GetResponseStream()))
            return r.ReadToEnd();
    }

    static object Get(object o, string key)
    {
        Dictionary<string, object> d = o as Dictionary<string, object>;
        if (d == null) return null;
        foreach (KeyValuePair<string, object> kv in d)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }

    static string Str(object o, string key)
    {
        object v = Get(o, key);
        return v == null ? null : v.ToString();
    }
}

class Osd : Form
{
    // How see-through the blur is: 0 = clear glass, 255 = solid. Tweak to taste.
    const int TintAlphaDark  = 0x55;   // matched to the Windows 11 volume flyout: mostly see-through
    const int TintAlphaLight = 0x60;

    string channel;
    int vol;
    bool muted;
    bool deviceMode;          // true = showing an output-device switch
    bool lightMode;           // true = showing a light's brightness (bulb icon)
    bool screenMode;          // true = showing a display's brightness (sun icon)
    string onScreen;          // "\\.\DISPLAY2": show the popup on that display instead of the main one
    string customGlyph;       // set for "T|glyph|text" popups (preset names, mic, mode)
    string deviceName;
    bool headphones;
    readonly Timer timer = new Timer();

    float s;                       // DPI scale of the display the popup is on
    readonly bool dark;
    readonly Color fg, track, accent, thumbOuter, tint;
    Font textFont, iconFont;

    // 32-bit drawing surface with real alpha, so the blur shows through behind the content
    IntPtr hBmp = IntPtr.Zero, bits = IntPtr.Zero;
    Bitmap surface;

    public Osd(string title, string payload)
    {
        Parse(payload);

        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) s = g.DpiX / 96f;

        dark = Theme.IsDark();
        Color[] pal = Theme.AccentPalette();
        accent     = dark ? pal[1] : pal[4];   // SystemAccentColorLight2 / Dark1, like WinUI
        fg         = dark ? Color.White : Color.Black;
        track      = dark ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(120, 0, 0, 0);   // translucent, like Windows
        thumbOuter = dark ? Color.FromArgb(69, 69, 69) : Color.White;
        tint       = dark ? Color.FromArgb(TintAlphaDark, 32, 32, 32) : Color.FromArgb(TintAlphaLight, 243, 243, 243);

        MakeFonts();

        Text = title;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = false;   // we blit our own alpha surface
        BackColor = Color.Black;

        Layout_();
        CaptureBehind();
        Render();

        timer.Interval = 1500;
        timer.Tick += delegate { timer.Stop(); Close(); };
        timer.Start();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; // NOACTIVATE | TOOLWINDOW | TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        int darkFlag = dark ? 1 : 0;
        Native.DwmSetWindowAttribute(Handle, 20, ref darkFlag, 4);           // immersive dark mode

        int round = 2;                                                      // DWMWCP_ROUND
        if (Native.DwmSetWindowAttribute(Handle, 33, ref round, 4) != 0)
        {
            using (System.Drawing.Drawing2D.GraphicsPath p = RoundRect(new RectangleF(0, 0, Width, Height), 8 * s))
                Region = new Region(p);
        }

        ApplyBackdrop();
    }

    // How the see-through background is made. Set it with a small text file:
    //   %APPDATA%\SonarOSD\backdrop.txt   containing   <mode> [darkness 0-100]
    //   system  = Windows 11's own flyout material, the same as the real volume popup (default on Win 11)
    //   acrylic = older blur method (default on Windows 10); darkness sets how dark the tint is
    //   clear   = no blur, just a see-through tint; darkness sets how dark it is (default 45)
    //   blur    = blur what's behind, plus a light see-through tint, no outline
    //             "blur <darkness> <blur amount>", both 0-100, e.g. "blur 30 60" (defaults 30 and 40)
    //             or by name: "blur darkness=30 blur=60"
    //             ("windhawk" also means clear)
    //   e.g.  "blur 30"  or  "clear 60"  or  "acrylic 30"  or  "system"
    static string bdMode;
    static int bdDarkness = -1;
    static int bdBlur = -1;
    internal static int BlurAmount() { ReadBackdropFile(); return bdBlur >= 0 ? bdBlur : 40; }

    static void ReadBackdropFile()
    {
        if (bdMode != null) return;
        try
        {
            string f = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"SonarOSD\backdrop.txt");
            if (System.IO.File.Exists(f))
            {
                string[] parts = System.IO.File.ReadAllText(f).Trim().ToLowerInvariant().Split(new char[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    string v = parts[0] == "windhawk" ? "clear" : parts[0];
                    if (v == "system" || v == "acrylic" || v == "clear" || v == "blur") bdMode = v;
                }
                // numbers after the mode: darkness, then blur amount; or named: darkness=30 blur=60
                int pos = 0;
                for (int i = 1; i < parts.Length; i++)
                {
                    string key = null, val = parts[i];
                    int eq = val.IndexOf('=');
                    if (eq > 0) { key = val.Substring(0, eq); val = val.Substring(eq + 1); }
                    int n;
                    if (!int.TryParse(val.TrimEnd('%'), out n)) continue;
                    n = Math.Max(0, Math.Min(100, n));
                    if (key == null) key = pos++ == 0 ? "darkness" : "blur";
                    if (key.StartsWith("dark") || key.StartsWith("tint") || key.StartsWith("clear")) bdDarkness = key.StartsWith("clear") ? 100 - n : n;
                    else if (key.StartsWith("blur")) bdBlur = n;
                }
            }
        }
        catch { }
        if (bdMode == null) bdMode = WindowsBuild() >= 22621 ? "system" : "acrylic";
    }

    internal static string BackdropMode() { ReadBackdropFile(); return bdMode; }

    internal static int Darkness(int def) { ReadBackdropFile(); return bdDarkness >= 0 ? bdDarkness : def; }

    static int WindowsBuild()
    {
        try
        {
            object v = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0");
            return int.Parse(v.ToString());
        }
        catch { return 0; }
    }

    void ApplyBackdrop() { ApplyBackdropTo(Handle, dark, tint); }

    // Shared with the Sonar mixer flyout, so both look the same
    internal static void ApplyBackdropTo(IntPtr Handle, bool dark, Color tint)
    {
        string mode = BackdropMode();
        if (mode == "blur")
        {
            int none = unchecked((int)0xFFFFFFFE);   // no outline
            Native.DwmSetWindowAttribute(Handle, 34, ref none, 4);
            Native.SetWindowDisplayAffinity(Handle, 0x11);   // WDA_EXCLUDEFROMCAPTURE: lets us snapshot what's behind the popup
            return;
        }
        if (mode == "system" || mode == "clear")
        {
            // Let DWM paint under the whole window; our drawing has real transparency where the background shows
            Native.MARGINS m = new Native.MARGINS();
            m.Left = m.Right = m.Top = m.Bottom = -1;
            Native.DwmExtendFrameIntoClientArea(Handle, ref m);
            if (mode == "clear")
            {
                int none = unchecked((int)0xFFFFFFFE);   // DWMWA_COLOR_NONE: no outline around the popup
                Native.DwmSetWindowAttribute(Handle, 34, ref none, 4);
                return;
            }
            int backdrop = 3;   // DWMSBT_TRANSIENTWINDOW: Windows' own flyout acrylic
            if (Native.DwmSetWindowAttribute(Handle, 38, ref backdrop, 4) == 0) return;
        }
        // Older acrylic blur, tinted like the Windows flyout
        int a = (int)Math.Round(Darkness(dark ? TintAlphaDark * 100 / 255 : TintAlphaLight * 100 / 255) * 2.55);
        Color t = Color.FromArgb(a, tint.R, tint.G, tint.B);
        uint abgr = ((uint)t.A << 24) | ((uint)t.B << 16) | ((uint)t.G << 8) | t.R;
        Native.EnableAcrylic(Handle, abgr);
    }

    void Parse(string payload)
    {
        string[] p = payload.Split('|');
        screenMode = false; onScreen = null;
        if (p[0] == "D" && p.Length >= 3)
        {
            deviceMode = true; lightMode = false; customGlyph = null; deviceName = p[1]; headphones = p[2] == "1";
        }
        else if (p[0] == "T" && p.Length >= 3)
        {
            deviceMode = true; lightMode = false; deviceName = p[2];
            int code;
            customGlyph = int.TryParse(p[1], System.Globalization.NumberStyles.HexNumber, null, out code) ? ((char)code).ToString() : null;
        }
        else if ((p[0] == "V" || p[0] == "L" || p[0] == "S") && p.Length >= 4)
        {
            deviceMode = false; lightMode = p[0] == "L"; screenMode = p[0] == "S"; customGlyph = null;
            channel = p[1]; int.TryParse(p[2], out vol); muted = p[3] == "1";
            if (screenMode && p.Length >= 5 && p[4].Length > 0) onScreen = p[4];
        }
    }

    // Size/position the pill for what we're showing (wider for device names)
    void MakeFonts()
    {
        textFont = Theme.PickFont(new string[] { "Segoe UI Variable Text", "Segoe UI" }, 14f * s);
        iconFont = Theme.PickFont(new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 16f * s);
    }

    void Layout_()
    {
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        if (onScreen != null)
            foreach (Screen sc in Screen.AllScreens)
                if (string.Equals(sc.DeviceName, onScreen, StringComparison.OrdinalIgnoreCase)) area = sc.WorkingArea;
        // size the popup for that display's own scaling
        float ns = Native.ScaleFor(area);
        if (Math.Abs(ns - s) > 0.01f) { s = ns; MakeFonts(); }

        int h = (int)(50 * s), w = (int)(192 * s);
        if (deviceMode)
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                w = (int)Math.Max(200 * s, Math.Min(420 * s, g.MeasureString(deviceName, textFont).Width + 70 * s));
        }
        Rectangle b = new Rectangle(area.Left + (area.Width - w) / 2, area.Bottom - h - (int)(24 * s), w, h);
        if (surface == null || surface.Width != w || surface.Height != h)
        {
            if (surface != null) { surface.Dispose(); surface = null; }
            if (hBmp != IntPtr.Zero) { Native.DeleteObject(hBmp); hBmp = IntPtr.Zero; }
            CreateSurface(w, h);
        }
        Bounds = b;
    }

    void CreateSurface(int w, int h)
    {
        Native.BITMAPINFOHEADER bi = new Native.BITMAPINFOHEADER();
        bi.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
        bi.biWidth = w;
        bi.biHeight = -h;      // top-down
        bi.biPlanes = 1;
        bi.biBitCount = 32;
        hBmp = Native.CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
        surface = new Bitmap(w, h, w * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
    }

    internal static System.Drawing.Drawing2D.GraphicsPath RoundRect(RectangleF r, float rad)
    {
        float d = rad * 2;
        System.Drawing.Drawing2D.GraphicsPath p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    string Glyph()
    {
        if (screenMode) return "\uE706"; // Brightness (sun)
        if (lightMode) return "\uE82F";  // Lightbulb
        if (muted)     return "";   // Mute
        if (vol == 0)  return "";   // Volume0
        if (vol < 34)  return "";   // Volume1
        if (vol < 67)  return "";   // Volume2
        return "";                  // Volume3
    }

    Bitmap behind;   // blurred copy of the screen behind the popup (blur mode)

    Rectangle lastCapture = Rectangle.Empty;
    DateTime lastCaptureTime = DateTime.MinValue;

    void CaptureBehind()
    {
        if (BackdropMode() != "blur") return;
        // While a key is held the popup updates many times a second: reuse the same blurred
        // background unless the popup moved or it's been a moment, so it stays quick
        if (behind != null && Bounds == lastCapture && (DateTime.UtcNow - lastCaptureTime).TotalMilliseconds < 1500) return;
        lastCapture = Bounds; lastCaptureTime = DateTime.UtcNow;
        try
        {
            Rectangle r = Bounds;
            using (Bitmap shot = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(shot)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
                if (behind != null) behind.Dispose();
                behind = BlurImage(shot, BlurAmount(), s);
            }
        }
        catch { behind = null; }
    }

    // Shrink then enlarge with smooth scaling: a fast, good-looking blur. amount 0-100.
    internal static Bitmap BlurImage(Bitmap src, int amount, float s)
    {
        // Blur a slightly bigger picture (edges extended outward) and keep the middle,
        // so the corners never fade or darken
        int pad = Math.Max(8, Math.Min(src.Width, src.Height) / 2);
        using (Bitmap padded = new Bitmap(src.Width + pad * 2, src.Height + pad * 2, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(padded))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(src, new Rectangle(0, 0, padded.Width, padded.Height));   // stretched copy fills the border
                g.DrawImage(src, pad, pad, src.Width, src.Height);                     // real picture in the middle
            }
            using (Bitmap blurred = BlurCore(padded, amount, s))
            {
                Bitmap result = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(result))
                {
                    g.Clear(Color.Black);
                    g.DrawImage(blurred, new Rectangle(0, 0, src.Width, src.Height), pad, pad, src.Width, src.Height, GraphicsUnit.Pixel);
                }
                return result;
            }
        }
    }

    static Bitmap BlurCore(Bitmap src, int amount, float s)
    {
        Bitmap result = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        float factor = 1f + amount * 0.24f * s;   // 0 = sharp, 100 = very soft
        using (Graphics g = Graphics.FromImage(result))
        {
            if (factor <= 1.05f) { g.DrawImage(src, 0, 0, src.Width, src.Height); return result; }
            Bitmap cur = src;
            bool owned = false;
            // a few gentle steps give a smoother result than one big jump
            for (int pass = 0; pass < 3; pass++)
            {
                float f = (float)Math.Pow(factor, (pass + 1) / 3.0);
                int w = Math.Max(1, (int)(src.Width / f)), h = Math.Max(1, (int)(src.Height / f));
                Bitmap small = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics gs = Graphics.FromImage(small))
                {
                    gs.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                    gs.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    using (System.Drawing.Imaging.ImageAttributes ia0 = new System.Drawing.Imaging.ImageAttributes())
                    {
                        ia0.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);   // keep edges as bright as the middle
                        gs.DrawImage(cur, new Rectangle(0, 0, w, h), 0, 0, cur.Width, cur.Height, GraphicsUnit.Pixel, ia0);
                    }
                }
                if (owned) cur.Dispose();
                cur = small; owned = true;
            }
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            using (System.Drawing.Imaging.ImageAttributes ia = new System.Drawing.Imaging.ImageAttributes())
            {
                ia.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);   // no dark fringe at the edges
                g.DrawImage(cur, new Rectangle(0, 0, src.Width, src.Height), 0, 0, cur.Width, cur.Height, GraphicsUnit.Pixel, ia);
            }
            cur.Dispose();
        }
        return result;
    }

    void Render()
    {
        using (Graphics g = Graphics.FromImage(surface))
        {
            g.Clear(Color.Transparent);   // transparent = blur shows through
            if (BackdropMode() == "clear" || BackdropMode() == "blur")
            {
                int a = (int)Math.Round(Darkness(BackdropMode() == "blur" ? 30 : 45) * 2.55);
                using (System.Drawing.Drawing2D.GraphicsPath p = RoundRect(new RectangleF(0, 0, surface.Width, surface.Height), 8 * s))
                {
                    if (BackdropMode() == "blur" && behind != null)
                    {
                        g.SetClip(p);
                        g.DrawImage(behind, 0, 0, surface.Width, surface.Height);
                        g.ResetClip();
                    }
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(a, tint.R, tint.G, tint.B)))
                        g.FillPath(b, p);
                }
            }
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            StringFormat sf = new StringFormat();
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;

            int W = surface.Width, H = surface.Height;

            if (deviceMode)
            {
                StringFormat sfl = new StringFormat();
                sfl.Alignment = StringAlignment.Near;
                sfl.LineAlignment = StringAlignment.Center;
                sfl.Trimming = StringTrimming.EllipsisCharacter;
                sfl.FormatFlags = StringFormatFlags.NoWrap;
                using (SolidBrush b = new SolidBrush(fg))
                {
                    g.DrawString(customGlyph ?? (headphones ? "\uE7F6" : "\uE7F5"), iconFont, b, new RectangleF(10 * s, 0, 28 * s, H), sf);
                    g.DrawString(deviceName, textFont, b, new RectangleF(46 * s, 0, W - 60 * s, H), sfl);
                }
                return;
            }

            using (SolidBrush b = new SolidBrush(fg))
            {
                g.DrawString(Glyph(), iconFont, b, new RectangleF(8 * s, 0, 28 * s, H), sf);
                g.DrawString(vol.ToString(), textFont, b, new RectangleF(W - 42 * s, 0, 34 * s, H), sf);
            }

            float left  = 46 * s;
            float right = W - 50 * s;
            float cy    = H / 2f;
            float pct   = Math.Min(100, Math.Max(0, vol)) / 100f;
            float tx    = left + (right - left) * pct;

            using (Pen p = new Pen(track, 4 * s))
            {
                p.StartCap = p.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                g.DrawLine(p, left, cy, right, cy);
            }
            if (tx > left)
            {
                using (Pen p = new Pen(accent, 4 * s))
                {
                    p.StartCap = p.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                    g.DrawLine(p, left, cy, tx, cy);
                }
            }

            // no knob: the Windows volume flyout shows just the filled bar
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }   // nothing: keep it transparent

    protected override void OnPaint(PaintEventArgs e)
    {
        IntPtr hdc = e.Graphics.GetHdc();
        try
        {
            IntPtr mem = Native.CreateCompatibleDC(hdc);
            IntPtr old = Native.SelectObject(mem, hBmp);
            Native.BitBlt(hdc, 0, 0, surface.Width, surface.Height, mem, 0, 0, 0x00CC0020 /* SRCCOPY */);
            Native.SelectObject(mem, old);
            Native.DeleteDC(mem);
        }
        finally { e.Graphics.ReleaseHdc(hdc); }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_COPYDATA)
        {
            Native.COPYDATASTRUCT cds = (Native.COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(Native.COPYDATASTRUCT));
            UpdatePayload(Marshal.PtrToStringUni(cds.lpData));
            m.Result = (IntPtr)1;
            return;
        }
        base.WndProc(ref m);
    }

    // Show new content in the popup that's already on screen and keep it up a bit longer
    public void UpdatePayload(string payload)
    {
        Parse(payload);
        Layout_();
        CaptureBehind();
        if (IsHandleCreated && Region != null)
            using (System.Drawing.Drawing2D.GraphicsPath p = RoundRect(new RectangleF(0, 0, Width, Height), 8 * s))
                Region = new Region(p);
        Render();
        Invalidate();
        timer.Stop();
        timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (surface != null) { surface.Dispose(); surface = null; }
        if (hBmp != IntPtr.Zero) { Native.DeleteObject(hBmp); hBmp = IntPtr.Zero; }
        base.Dispose(disposing);
    }
}

static class Theme
{
    public static bool IsDark()
    {
        object v = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 1);
        return v is int && (int)v == 0;
    }

    // Returns the 8-color accent palette: Light3, Light2, Light1, Base, Dark1, Dark2, Dark3, (unused)
    public static Color[] AccentPalette()
    {
        Color[] pal = new Color[8];
        for (int i = 0; i < 8; i++) pal[i] = Color.FromArgb(0, 120, 212);   // default Windows blue
        byte[] b = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
        if (b != null && b.Length >= 32)
            for (int i = 0; i < 8; i++) pal[i] = Color.FromArgb(b[i * 4], b[i * 4 + 1], b[i * 4 + 2]);
        return pal;
    }

    public static Font PickFont(string[] names, float px)
    {
        foreach (string n in names)
        {
            Font f = new Font(n, px, GraphicsUnit.Pixel);
            if (string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)) return f;
            f.Dispose();
        }
        return new Font("Segoe UI", px, GraphicsUnit.Pixel);
    }
}

static class Native
{
    public const int WM_COPYDATA = 0x004A;

    [StructLayout(LayoutKind.Sequential)]
    public struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    // Work in each monitor's real pixels (per-monitor DPI aware, v2), so positions are right on every
    // display even when they use different Windows scaling. Falls back to the older mode on old Windows.
    public static void MakeDpiAware()
    {
        try { if (SetProcessDpiAwarenessContext((IntPtr)(-4))) return; } catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DPIRECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromRect(ref DPIRECT r, uint flags);

    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);

    // Windows scaling of the display holding this rectangle (1.0 = 100%, 1.5 = 150%)
    public static float ScaleFor(System.Drawing.Rectangle area)
    {
        try
        {
            DPIRECT r = new DPIRECT { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom };
            IntPtr mon = MonitorFromRect(ref r, 2);
            uint x, y;
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out x, out y) == 0 && x > 0) return x / 96f;
        }
        catch { }
        using (System.Drawing.Graphics g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }

    [DllImport("user32.dll")]
    public static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    // --- GDI ---
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int biSize; public int biWidth; public int biHeight;
        public short biPlanes; public short biBitCount; public int biCompression;
        public int biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public int biClrUsed; public int biClrImportant;
    }
    [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, int usage, out IntPtr bits, IntPtr section, int offset);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

    // --- Acrylic blur (SetWindowCompositionAttribute) ---
    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy { public int AccentState; public int AccentFlags; public uint GradientColor; public int AnimationId; }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowCompositionAttributeData { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    public static void EnableAcrylic(IntPtr hwnd, uint tintAbgr) { EnableAccent(hwnd, 4, tintAbgr); }

    // state 3 = ACCENT_ENABLE_BLURBEHIND (plain blur), 4 = ACCENT_ENABLE_ACRYLICBLURBEHIND
    public static void EnableAccent(IntPtr hwnd, int state, uint tintAbgr)
    {
        AccentPolicy accent = new AccentPolicy();
        accent.AccentState = state;
        accent.AccentFlags = 2;
        accent.GradientColor = tintAbgr;
        int size = Marshal.SizeOf(accent);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            WindowCompositionAttributeData data = new WindowCompositionAttributeData();
            data.Attribute = 19;         // WCA_ACCENT_POLICY
            data.Data = ptr;
            data.SizeOfData = size;
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref COPYDATASTRUCT lParam);

    public static void SendCopyData(IntPtr hwnd, string text)
    {
        IntPtr buf = Marshal.StringToHGlobalUni(text);
        try
        {
            COPYDATASTRUCT cds = new COPYDATASTRUCT();
            cds.dwData = IntPtr.Zero;
            cds.cbData = (text.Length + 1) * 2;
            cds.lpData = buf;
            SendMessage(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}

// ---------------- Windows Core Audio interop ----------------

static class Audio
{
    // Set mute on/off directly (rather than toggling); returns the channel's volume
    public static int SetMute(string channel, bool mute)
    {
        string devName = string.Equals(channel, "game", StringComparison.OrdinalIgnoreCase) ? "Gaming" : channel;
        IAudioEndpointVolume ev = FindEndpoint("Sonar - " + devName);
        Guid ctx = Guid.Empty;
        ev.SetMute(mute, ref ctx);
        float level;
        ev.GetMasterVolumeLevelScalar(out level);
        return (int)Math.Round(level * 100f);
    }

    public static bool IsMuted(string channel)
    {
        string devName = string.Equals(channel, "game", StringComparison.OrdinalIgnoreCase) ? "Gaming" : channel;
        bool m;
        FindEndpoint("Sonar - " + devName).GetMute(out m);
        return m;
    }

    public static void Apply(string channel, string action, out int vol, out bool muted)
    {
        // Sonar's Windows device is "Sonar - Gaming", but accept "Game" too
        string devName = string.Equals(channel, "game", StringComparison.OrdinalIgnoreCase) ? "Gaming" : channel;
        IAudioEndpointVolume ev = FindEndpoint("Sonar - " + devName);
        Guid ctx = Guid.Empty;

        if (string.Equals(action, "mute", StringComparison.OrdinalIgnoreCase))
        {
            bool m;
            ev.GetMute(out m);
            ev.SetMute(!m, ref ctx);
        }
        else
        {
            int delta;
            if (!int.TryParse(action, out delta))
                throw new ArgumentException("Second argument must be a number (like 5 or -5) or 'mute'. Got: " + action);
            if (delta != 0)
            {
                float cur;
                ev.GetMasterVolumeLevelScalar(out cur);
                float next = (float)Math.Round(cur * 100f + delta) / 100f;
                if (next < 0f) next = 0f;
                if (next > 1f) next = 1f;
                ev.SetMasterVolumeLevelScalar(next, ref ctx);
                // like Windows' own volume keys: changing the volume of a muted channel unmutes it
                bool wasMuted;
                ev.GetMute(out wasMuted);
                if (wasMuted) ev.SetMute(false, ref ctx);
            }
        }

        float level;
        ev.GetMasterVolumeLevelScalar(out level);
        vol = (int)Math.Round(level * 100f);
        ev.GetMute(out muted);
    }

    // ---- for the mixer flyout ----

    // Every active Sonar device Windows has: { friendly name, flow } (flow 0 = playback, 1 = recording)
    public static List<KeyValuePair<string, int>> SonarDevices()
    {
        List<KeyValuePair<string, int>> r = new List<KeyValuePair<string, int>>();
        for (int flow = 0; flow <= 1; flow++)
        {
            IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDeviceCollection col;
            en.EnumAudioEndpoints(flow, 1, out col);
            int count;
            col.GetCount(out count);
            PropertyKey friendlyName = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
            for (int i = 0; i < count; i++)
            {
                IMMDevice dev;
                col.Item(i, out dev);
                IPropertyStore ps;
                dev.OpenPropertyStore(0, out ps);
                PropVariant pv;
                ps.GetValue(ref friendlyName, out pv);
                string name = pv.vt == 31 ? Marshal.PtrToStringUni(pv.p) : "";
                if (name.IndexOf("Sonar - ", StringComparison.OrdinalIgnoreCase) >= 0) r.Add(new KeyValuePair<string, int>(name, flow));
            }
        }
        return r;
    }

    // The volume control of one device, found by its exact friendly name
    public static IAudioEndpointVolume Endpoint(string exactName, int flow)
    {
        return FindEndpoint(exactName, flow);
    }

    // The Sonar microphone is a recording device, so it's looked up among capture endpoints
    public static bool MicMuted()
    {
        bool m;
        FindEndpoint("Sonar - Microphone", 1).GetMute(out m);
        return m;
    }

    public static bool ToggleMic()
    {
        IAudioEndpointVolume ev = FindEndpoint("Sonar - Microphone", 1);
        bool m; ev.GetMute(out m);
        Guid ctx = Guid.Empty;
        ev.SetMute(!m, ref ctx);
        return !m;
    }

    static IAudioEndpointVolume FindEndpoint(string match)
    {
        return FindEndpoint(match, 0);
    }

    static IAudioEndpointVolume FindEndpoint(string match, int flow)
    {
        IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDeviceCollection col;
        en.EnumAudioEndpoints(flow /* 0 = playback, 1 = recording */, 1 /* DEVICE_STATE_ACTIVE */, out col);

        int count;
        col.GetCount(out count);
        PropertyKey friendlyName = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

        for (int i = 0; i < count; i++)
        {
            IMMDevice dev;
            col.Item(i, out dev);
            IPropertyStore ps;
            dev.OpenPropertyStore(0 /* STGM_READ */, out ps);
            PropVariant pv;
            ps.GetValue(ref friendlyName, out pv);
            string name = pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.p) : "";

            if (name.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                object o;
                dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out o);
                return (IAudioEndpointVolume)o;
            }
        }
        throw new Exception("Couldn't find a " + (flow == 1 ? "recording" : "playback") + " device matching: " + match);
    }
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
class MMDeviceEnumeratorComObject { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
    void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    void RegisterEndpointNotificationCallback(IntPtr client);
    void UnregisterEndpointNotificationCallback(IntPtr client);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection
{
    void GetCount(out int count);
    void Item(int index, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    void OpenPropertyStore(int access, out IPropertyStore store);
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    void GetState(out int state);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    void GetCount(out int count);
    void GetAt(int index, out PropertyKey key);
    void GetValue(ref PropertyKey key, out PropVariant value);
    void SetValue(ref PropertyKey key, ref PropVariant value);
    void Commit();
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioEndpointVolume
{
    void RegisterControlChangeNotify(IntPtr notify);
    void UnregisterControlChangeNotify(IntPtr notify);
    void GetChannelCount(out int count);
    void SetMasterVolumeLevel(float levelDB, ref Guid ctx);
    void SetMasterVolumeLevelScalar(float level, ref Guid ctx);
    void GetMasterVolumeLevel(out float levelDB);
    void GetMasterVolumeLevelScalar(out float level);
    void SetChannelVolumeLevel(int channel, float levelDB, ref Guid ctx);
    void SetChannelVolumeLevelScalar(int channel, float level, ref Guid ctx);
    void GetChannelVolumeLevel(int channel, out float levelDB);
    void GetChannelVolumeLevelScalar(int channel, out float level);
    void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

[StructLayout(LayoutKind.Sequential)]
struct PropertyKey
{
    public Guid fmtid;
    public int pid;
    public PropertyKey(Guid f, int p) { fmtid = f; pid = p; }
}

[StructLayout(LayoutKind.Explicit)]
struct PropVariant
{
    [FieldOffset(0)] public short vt;
    [FieldOffset(8)] public IntPtr p;
    [FieldOffset(8)] public long pad;
}
