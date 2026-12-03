// DeckHost.cs - the single program behind the combined plugin.
// It owns the one connection to the Fifine software and hands each message to the right part:
//   com.adam.sonardeck.*  -> SonarDeckPlugin  (Sonar volume, output, presets, mic, mode)
//   com.adam.deck.*       -> Updater          (the "Deck Update" key)
//   com.adam.pc.steam     -> SteamLauncher    (Steam library overlay)
//   com.adam.pc.brightness-> DisplayBrightness (monitor brightness, DDC/CI or software dimming)
//   com.adam.pc.*         -> PcStats          (CPU / GPU / RAM keys)
//   everything else       -> HALightPlugin    (Home Assistant buttons + shared HA settings)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static class DeckHost
{
    public static Control Ui;
    public static string PluginUUID;
    public static string PluginDir = AppDomain.CurrentDomain.BaseDirectory;

    static ClientWebSocket ws;
    static readonly object sendLock = new object();
    static Osd osd;

    [STAThread]
    static void Main(string[] args)
    {
        Native.MakeDpiAware();

        // Test mode: "AdamDeck.exe --steam" opens the Steam Library overlay on its own, without the deck
        if (Array.IndexOf(args, "--steam") >= 0)
        {
            Application.EnableVisualStyles();
            Ui = new Control(); Ui.CreateControl(); IntPtr h0 = Ui.Handle;
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            SteamLauncher.Open(new Dictionary<string, object>());
            Form f = SteamLauncher.Current;
            if (f == null)
            {
                // something went wrong (no Steam / no games): leave the error popup up for a few seconds
                System.Windows.Forms.Timer quit = new System.Windows.Forms.Timer { Interval = 4000 };
                quit.Tick += delegate { Application.Exit(); };
                quit.Start();
            }
            else f.FormClosed += delegate { Application.Exit(); };
            Application.Run();
            return;
        }

        string port = null, registerEvent = null;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "-port": port = args[i + 1]; break;
                case "-pluginUUID": PluginUUID = args[i + 1]; break;
                case "-registerEvent": registerEvent = args[i + 1]; break;
            }
        }
        if (port == null || PluginUUID == null || registerEvent == null) return;   // only the Fifine software starts this

        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
        // Valid certificates always pass; self-signed ones only for this PC (SteelSeries GG) and your own network (Home Assistant)
        ServicePointManager.ServerCertificateValidationCallback = delegate (object s,
            System.Security.Cryptography.X509Certificates.X509Certificate c,
            System.Security.Cryptography.X509Certificates.X509Chain ch, System.Net.Security.SslPolicyErrors e)
        {
            if (e == System.Net.Security.SslPolicyErrors.None) return true;
            HttpWebRequest r = s as HttpWebRequest;
            return r != null && HALightPlugin.IsLocalHost(r.RequestUri.Host);
        };

        Application.EnableVisualStyles();
        Ui = new Control();
        Ui.CreateControl();
        IntPtr force = Ui.Handle;

        SonarDeckPlugin.Init();
        HALightPlugin.Init();
        Updater.Init();
        DisplayBrightness.Init();
        SonarMixer.Init();     // tray icon + Sonar volume flyout

        Thread net = new Thread(delegate () { RunSocket(port, registerEvent); });
        net.IsBackground = true;
        net.Start();

        Application.Run();
    }

    static void RunSocket(string port, string registerEvent)
    {
        try
        {
            ws = new ClientWebSocket();
            ws.ConnectAsync(new Uri("ws://127.0.0.1:" + port), CancellationToken.None).Wait();
            Send(new Dictionary<string, object> { { "event", registerEvent }, { "uuid", PluginUUID } });
            HALightPlugin.OnConnected(PluginUUID);

            byte[] buf = new byte[65536];
            using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
            {
                while (ws.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult r = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buf, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    string msg = Encoding.UTF8.GetString(ms.ToArray());
                    ms.SetLength(0);
                    Ui.BeginInvoke((MethodInvoker)delegate { Dispatch(msg); });
                }
            }
        }
        catch { }
        // Connection gone: the Fifine software closed or restarted the plugin
        Ui.BeginInvoke((MethodInvoker)delegate { Application.Exit(); });
    }

    static void Dispatch(string msg)
    {
        string action = null;
        try
        {
            Dictionary<string, object> m = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(msg) as Dictionary<string, object>;
            object a;
            if (m != null && m.TryGetValue("action", out a) && a != null) action = a.ToString();
        }
        catch { return; }

        try
        {
            if (action != null && action.StartsWith("com.adam.sonardeck.")) SonarDeckPlugin.Handle(msg);
            else if (action != null && action.StartsWith("com.adam.deck.")) Updater.Handle(msg);
            else if (action == "com.adam.pc.steam") SteamLauncher.Handle(msg);
            else if (action == "com.adam.pc.brightness") DisplayBrightness.Handle(msg);
            else if (action != null && action.StartsWith("com.adam.pc.")) PcStats.Handle(msg);
            else HALightPlugin.Handle(msg);
        }
        catch { }   // one bad message must never take the whole plugin down
    }

    public static void Send(object obj)
    {
        byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(obj));
        lock (sendLock)
        {
            try { ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, CancellationToken.None).Wait(); }
            catch { }
        }
    }

    // Put the popup back on top (the software dimming layer is "always on top" too)
    public static void RaiseOsd()
    {
        if (osd != null && !osd.IsDisposed && osd.Visible)
            SetWindowPos(osd.Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    // One popup shared by everything, so Sonar and light changes never stack two popups
    public static void ShowOsd(string payload)
    {
        if (osd == null || osd.IsDisposed)
        {
            osd = new Osd("SonarOSD_Popup", payload);
            osd.Show();
        }
        else osd.UpdatePayload(payload);
    }
}
