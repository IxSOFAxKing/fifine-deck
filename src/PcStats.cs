// PcStats.cs - "PC Monitor" keys: live CPU / GPU / RAM usage, temperatures, VRAM and GPU power,
// drawn on the key with a little history graph in the same style as the custom icons.
//
// Where the numbers come from:
//   CPU usage, RAM          - Windows itself
//   GPU usage, temp, VRAM,  - nvidia-smi, which comes with the NVIDIA driver
//   power, fan                (other GPUs: usage only, from Windows' GPU counters)
//   CPU temperature         - Libre Hardware Monitor, if it's running with its web server on (Options > Remote Web Server)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

static class PcStats
{
    const string StatAction = "com.adam.pc.stat";
    const int HistoryLength = 30;   // about 30 seconds of graph

    class Key { public Dictionary<string, object> Settings; public string LastImage; }
    static readonly Dictionary<string, Key> keys = new Dictionary<string, Key>();
    static readonly Dictionary<string, List<double>> history = new Dictionary<string, List<double>>();

    // ---------------- events ----------------

    public static void Handle(string msg)
    {
        Dictionary<string, object> m = new JavaScriptSerializer().DeserializeObject(msg) as Dictionary<string, object>;
        if (m == null) return;
        string ev = Str(m, "event"), context = Str(m, "context");
        Dictionary<string, object> payload = Get(m, "payload") as Dictionary<string, object>;
        Dictionary<string, object> settings = (payload != null ? Get(payload, "settings") : null) as Dictionary<string, object> ?? new Dictionary<string, object>();
        if (context == null) return;

        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                keys[context] = new Key { Settings = settings };
                EnsureTimer();
                Draw(context);
                break;
            case "willDisappear":
                keys.Remove(context);
                break;
            case "keyDown":
                // tap opens Task Manager on the Performance tab
                try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
                break;
        }
    }

    // ---------------- sampling (once a second, only while a PC Monitor key is on screen) ----------------

    static System.Windows.Forms.Timer timer;
    static int sampling;
    static readonly Dictionary<string, double> latest = new Dictionary<string, double>();

    static void EnsureTimer()
    {
        if (timer != null) return;
        timer = new System.Windows.Forms.Timer();
        timer.Interval = 1000;
        timer.Tick += delegate
        {
            if (keys.Count == 0) return;
            if (Interlocked.Exchange(ref sampling, 1) == 1) return;
            HashSet<string> wanted = new HashSet<string>();
            foreach (Key k in keys.Values) wanted.Add(Metric(k.Settings));
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, double> sample = new Dictionary<string, double>();
                try { Sample(wanted, sample); } catch { }
                DeckHost.Ui.BeginInvoke((MethodInvoker)delegate
                {
                    foreach (KeyValuePair<string, double> kv in sample)
                    {
                        latest[kv.Key] = kv.Value;
                        List<double> h;
                        if (!history.TryGetValue(kv.Key, out h)) history[kv.Key] = h = new List<double>();
                        h.Add(kv.Value);
                        if (h.Count > HistoryLength) h.RemoveAt(0);
                    }
                    foreach (string ctx in new List<string>(keys.Keys)) Draw(ctx);
                    Interlocked.Exchange(ref sampling, 0);
                });
            });
        };
        timer.Start();
    }

    static string Metric(Dictionary<string, object> s) { return Str(s, "metric") ?? "cpu"; }

    static PerformanceCounter cpuCounter;

    static void Sample(HashSet<string> wanted, Dictionary<string, double> o)
    {
        if (wanted.Contains("cpu"))
        {
            if (cpuCounter == null) { cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpuCounter.NextValue(); }
            else o["cpu"] = cpuCounter.NextValue();
        }
        if (wanted.Contains("ram") || wanted.Contains("ram_gb"))
        {
            MEMORYSTATUSEX ms = new MEMORYSTATUSEX(); ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref ms))
            {
                o["ram"] = ms.dwMemoryLoad;
                o["ram_gb"] = (ms.ullTotalPhys - ms.ullAvailPhys) / 1073741824.0;
                o["ram_total"] = ms.ullTotalPhys / 1073741824.0;
            }
        }
        if (wanted.Contains("gpu") || wanted.Contains("gpu_temp") || wanted.Contains("vram") || wanted.Contains("gpu_power") || wanted.Contains("gpu_fan"))
        {
            if (!NvidiaSmi(o) && wanted.Contains("gpu")) { double u; if (GpuCounters(out u)) o["gpu"] = u; }
        }
        if (wanted.Contains("cpu_temp"))
        {
            double t;
            if (LhmCpuTemp(out t)) o["cpu_temp"] = t;
        }
    }

    // ---- NVIDIA ----
    static string smiPath;
    static bool NvidiaSmi(Dictionary<string, double> o)
    {
        if (smiPath == null)
        {
            string[] tries = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
                @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe" };
            smiPath = "";
            foreach (string t in tries) if (File.Exists(t)) { smiPath = t; break; }
        }
        if (smiPath.Length == 0) return false;
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(smiPath,
                "--query-gpu=utilization.gpu,temperature.gpu,memory.used,memory.total,power.draw,fan.speed --format=csv,noheader,nounits");
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true;
            using (Process p = Process.Start(psi))
            {
                string line = p.StandardOutput.ReadLine();
                p.WaitForExit(2000);
                if (line == null) return false;
                string[] f = line.Split(',');
                double v;
                if (f.Length > 0 && Num(f[0], out v)) o["gpu"] = v;
                if (f.Length > 1 && Num(f[1], out v)) o["gpu_temp"] = v;
                double used, total;
                if (f.Length > 3 && Num(f[2], out used) && Num(f[3], out total) && total > 0)
                {
                    o["vram"] = used / total * 100; o["vram_gb"] = used / 1024; o["vram_total"] = total / 1024;
                }
                if (f.Length > 4 && Num(f[4], out v)) o["gpu_power"] = v;
                if (f.Length > 5 && Num(f[5], out v)) o["gpu_fan"] = v;
                return true;
            }
        }
        catch { return false; }
    }

    // ---- any GPU: Windows' "GPU Engine" counters (3D engine utilization) ----
    static bool GpuCounters(out double usage)
    {
        usage = 0;
        try
        {
            PerformanceCounterCategory cat = new PerformanceCounterCategory("GPU Engine");
            double sum = 0;
            foreach (string inst in cat.GetInstanceNames())
            {
                if (!inst.EndsWith("engtype_3D")) continue;
                using (PerformanceCounter pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", inst))
                {
                    pc.NextValue(); Thread.Sleep(50); sum += pc.NextValue();
                }
            }
            usage = Math.Min(100, sum);
            return true;
        }
        catch { return false; }
    }

    // ---- CPU temperature from Libre Hardware Monitor's web server ----
    static bool LhmCpuTemp(out double temp)
    {
        temp = 0;
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://localhost:8085/data.json");
            req.Timeout = 800; req.Proxy = null;
            string json;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader r = new StreamReader(resp.GetResponseStream())) json = r.ReadToEnd();
            object root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json);
            double best = double.NaN; int bestRank = 99;
            FindCpuTemp(root, false, false, ref best, ref bestRank);
            if (double.IsNaN(best)) return false;
            temp = best;
            return true;
        }
        catch { return false; }
    }

    // Walk Libre Hardware Monitor's tree: CPU hardware -> Temperatures -> the package / Tctl sensor
    static void FindCpuTemp(object node, bool inCpu, bool inTemps, ref double best, ref int bestRank)
    {
        Dictionary<string, object> d = node as Dictionary<string, object>;
        if (d == null) return;
        string text = Str(d, "Text") ?? "";
        string image = Str(d, "ImageURL") ?? "";
        if (image.Contains("cpu")) inCpu = true;
        if (text == "Temperatures") inTemps = true;
        if (inCpu && inTemps)
        {
            string[] order = { "Core (Tctl/Tdie)", "CPU Package", "Package", "Tctl", "Tdie", "Core Average", "Core Max" };
            for (int i = 0; i < order.Length; i++)
            {
                double v;
                if (text.IndexOf(order[i], StringComparison.OrdinalIgnoreCase) >= 0 && i < bestRank && Num(Str(d, "Value"), out v))
                { best = v; bestRank = i; }
            }
        }
        object[] kids = Get(d, "Children") as object[];
        if (kids != null) foreach (object k in kids) FindCpuTemp(k, inCpu, inTemps, ref best, ref bestRank);
    }

    static bool Num(string s, out double v)
    {
        v = 0;
        if (s == null) return false;
        Match m = Regex.Match(s.Replace(',', '.'), @"-?\d+(\.\d+)?");
        return m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    // ---------------- drawing ----------------

    static void Draw(string context)
    {
        Key k;
        if (!keys.TryGetValue(context, out k)) return;
        string metric = Metric(k.Settings);
        string label = Str(k.Settings, "label");
        string color = Str(k.Settings, "color") ?? "auto";
        bool graph = Str(k.Settings, "graph") != "false";

        double max; string unit; string defLabel; string key = metric; int dec = 0;
        switch (metric)
        {
            case "cpu":       max = 100; unit = "%";  defLabel = "CPU"; break;
            case "cpu_temp":  max = 95;  unit = "°";  defLabel = "CPU temp"; break;
            case "gpu":       max = 100; unit = "%";  defLabel = "GPU"; break;
            case "gpu_temp":  max = 90;  unit = "°";  defLabel = "GPU temp"; break;
            case "vram":      max = 100; unit = "%";  defLabel = "VRAM"; break;
            case "gpu_power": max = Dbl(k.Settings, "max", 300); unit = "W"; defLabel = "GPU power"; break;
            case "gpu_fan":   max = 100; unit = "%";  defLabel = "GPU fan"; break;
            case "ram":       max = 100; unit = "%";  defLabel = "RAM"; break;
            default:          max = 100; unit = "";   defLabel = metric; break;
        }
        if (string.IsNullOrEmpty(label)) label = defLabel;

        double v;
        string text;
        double pct = -1;
        if (latest.TryGetValue(key, out v))
        {
            pct = Math.Max(0, Math.Min(1, v / max));
            text = Math.Round(v, dec).ToString(CultureInfo.CurrentCulture);
            if (metric == "vram" && latest.ContainsKey("vram_gb") && Str(k.Settings, "show") == "gb")
            { text = Math.Round(latest["vram_gb"], 1).ToString("0.0"); unit = "G"; }
            if (metric == "ram" && latest.ContainsKey("ram_gb") && Str(k.Settings, "show") == "gb")
            { text = Math.Round(latest["ram_gb"], 1).ToString("0.0"); unit = "G"; }
        }
        else text = metric == "cpu_temp" ? "LHM?" : "--";

        string col = color == "auto" ? HALightPlugin.KeyArt.HeatColor(pct < 0 ? 0 : pct) : color;
        List<double> h = null;
        if (graph && history.TryGetValue(key, out h))
        {
            List<double> scaled = new List<double>();
            foreach (double x in h) scaled.Add(x / max);
            h = scaled;
        }
        string img = graph
            ? HALightPlugin.KeyArt.Graph(col, label, text, latest.ContainsKey(key) ? unit : "", pct, h)
            : HALightPlugin.KeyArt.Gauge(col, label, text, latest.ContainsKey(key) ? unit : "", pct);
        if (img == k.LastImage) return;
        k.LastImage = img;
        DeckHost.Send(new Dictionary<string, object> { { "event", "setImage" }, { "context", context },
            { "payload", new Dictionary<string, object> { { "image", img }, { "target", 0 } } } });
    }

    // ---------------- helpers ----------------

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
    static string Str(Dictionary<string, object> d, string k) { object v = Get(d, k); return v == null ? null : v.ToString(); }
    static double Dbl(Dictionary<string, object> d, string k, double def)
    {
        double r; return double.TryParse(Str(d, k), NumberStyles.Float, CultureInfo.InvariantCulture, out r) && r > 0 ? r : def;
    }
}
