// OCR Studio scanner bridge for Windows (7 and later). No Python or installs needed:
// start-scanner-bridge.bat compiles this file with the C# compiler that comes with Windows.
// Uses the scanner's WIA driver. Listens on 127.0.0.1 only; only allowed sites may use it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

class ScannerBridge
{
    static List<string> Allowed = new List<string>(new string[] { "https://bhoomitechapps.github.io" });
    static object ScanLock = new object();
    static bool Scanning = false;

    // ---- late-bound COM helpers (no interop assembly needed) ----
    static object Get(object o, string n, params object[] a) { return o.GetType().InvokeMember(n, BindingFlags.GetProperty, null, o, a); }
    static object Call(object o, string n, params object[] a) { return o.GetType().InvokeMember(n, BindingFlags.InvokeMethod, null, o, a); }
    static void Put(object o, string n, object v) { o.GetType().InvokeMember(n, BindingFlags.SetProperty, null, o, new object[] { v }); }
    static void SetProp(object holder, string name, object v)
    {
        try { object p = Get(Get(holder, "Properties"), "Item", name); Put(p, "Value", v); } catch { }
    }
    static double GetProp(object holder, string name)
    {
        try { return Convert.ToDouble(Get(Get(Get(holder, "Properties"), "Item", name), "Value")); } catch { return 0; }
    }
    static object NewManager() { return Activator.CreateInstance(Type.GetTypeFromProgID("WIA.DeviceManager")); }

    static string Esc(string s)
    {
        StringBuilder b = new StringBuilder();
        foreach (char c in s ?? "")
        {
            if (c == '"' || c == '\\') { b.Append('\\').Append(c); }
            else if (c < 32) { b.Append(' '); }
            else b.Append(c);
        }
        return b.ToString();
    }

    static string ListDevices()
    {
        object dm = NewManager();
        object infos = Get(dm, "DeviceInfos");
        int n = Convert.ToInt32(Get(infos, "Count"));
        StringBuilder b = new StringBuilder("[");
        bool first = true;
        for (int i = 1; i <= n; i++)
        {
            object di = Get(infos, "Item", i);
            if (Convert.ToInt32(Get(di, "Type")) != 1) continue;
            string id = Convert.ToString(Get(di, "DeviceID"));
            string name = Convert.ToString(Get(Get(Get(di, "Properties"), "Item", "Name"), "Value"));
            if (!first) b.Append(",");
            first = false;
            b.Append("{\"id\":\"" + Esc(id) + "\",\"name\":\"" + Esc(name) + "\"}");
        }
        return b.Append("]").ToString();
    }

    static byte[] Scan(string deviceId, int dpi, bool color, double rx, double ry, double rw, double rh)
    {
        object dm = NewManager();
        object infos = Get(dm, "DeviceInfos");
        int n = Convert.ToInt32(Get(infos, "Count"));
        object di = null;
        for (int i = 1; i <= n; i++)
        {
            object d = Get(infos, "Item", i);
            if (Convert.ToString(Get(d, "DeviceID")) == deviceId) di = d;
        }
        if (di == null) throw new Exception("Scanner not found. Is it switched on and connected?");
        object dev = Call(di, "Connect");
        object item = Get(Get(dev, "Items"), "Item", 1);
        SetProp(item, "Current Intent", color ? 1 : 2);
        SetProp(item, "Data Type", color ? 3 : 2);
        SetProp(item, "Horizontal Resolution", dpi);
        SetProp(item, "Vertical Resolution", dpi);
        double w = GetProp(dev, "Horizontal Bed Size"), h = GetProp(dev, "Vertical Bed Size"); // 1/1000 inch
        if (w <= 0) w = 8267;
        if (h <= 0) h = 11693; // A4 fallback
        double pw = w / 1000.0 * dpi, ph = h / 1000.0 * dpi;   // full bed in pixels
        int sx = (int)(rx * pw), sy = (int)(ry * ph);
        int ex = Math.Max(8, (int)(rw * pw)), ey = Math.Max(8, (int)(rh * ph));
        SetProp(item, "Horizontal Start Position", sx);
        SetProp(item, "Vertical Start Position", sy);
        SetProp(item, "Horizontal Extent", ex);
        SetProp(item, "Vertical Extent", ey);
        string path = Path.Combine(Path.GetTempPath(), "ocrs-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            object img = Call(item, "Transfer", "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}"); // PNG
            Call(img, "SaveFile", path);
            return File.ReadAllBytes(path);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    // ---- tiny HTTP server ----
    static bool OriginOk(string o)
    {
        if (string.IsNullOrEmpty(o)) return true;
        if (Allowed.Contains(o)) return true;
        return o == "http://localhost" || o.StartsWith("http://localhost:") || o == "http://127.0.0.1" || o.StartsWith("http://127.0.0.1:");
    }

    static void Send(Stream s, int code, string ctype, byte[] body, string origin, bool preflight)
    {
        StringBuilder h = new StringBuilder();
        string text = code == 200 ? "OK" : code == 204 ? "No Content" : "Error";
        h.Append("HTTP/1.1 " + code + " " + text + "\r\n");
        if (!string.IsNullOrEmpty(origin) && OriginOk(origin))
        {
            h.Append("Access-Control-Allow-Origin: " + origin + "\r\nVary: Origin\r\nAccess-Control-Allow-Private-Network: true\r\n");
            if (preflight) h.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\nAccess-Control-Max-Age: 600\r\n");
        }
        h.Append("Content-Type: " + ctype + "\r\nContent-Length: " + body.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        byte[] head = Encoding.ASCII.GetBytes(h.ToString());
        s.Write(head, 0, head.Length);
        if (body.Length > 0) s.Write(body, 0, body.Length);
        s.Flush();
    }

    static void Json(Stream s, int code, string json, string origin)
    {
        Send(s, code, "application/json", Encoding.UTF8.GetBytes(json), origin, false);
    }

    static string Query(string q, string key)
    {
        foreach (string part in q.Split('&'))
        {
            int i = part.IndexOf('=');
            if (i > 0 && part.Substring(0, i) == key) return Uri.UnescapeDataString(part.Substring(i + 1));
        }
        return "";
    }

    static double Frac(string q, string key, double def)
    {
        double v;
        if (!double.TryParse(Query(q, key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) return def;
        return Math.Max(0, Math.Min(1, v));
    }

    static void Handle(object state)
    {
        TcpClient c = (TcpClient)state;
        try
        {
            c.ReceiveTimeout = 10000;
            Stream s = c.GetStream();
            StringBuilder sb = new StringBuilder();
            byte[] buf = new byte[1];
            while (sb.Length < 16384 && !sb.ToString().EndsWith("\r\n\r\n"))
            {
                if (s.Read(buf, 0, 1) <= 0) break;
                sb.Append((char)buf[0]);
            }
            string[] lines = sb.ToString().Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string[] rl = lines[0].Split(' ');
            if (rl.Length < 2) return;
            string method = rl[0], target = rl[1], origin = "";
            foreach (string l in lines)
                if (l.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase)) origin = l.Substring(7).Trim();
            if (!OriginOk(origin)) { Json(s, 403, "{\"error\":\"Origin not allowed\"}", ""); return; }
            string path = target, query = "";
            int qi = target.IndexOf('?');
            if (qi >= 0) { path = target.Substring(0, qi); query = target.Substring(qi + 1); }

            if (method == "OPTIONS") { Send(s, 204, "text/plain", new byte[0], origin, true); return; }
            if (method == "GET" && path == "/ping") { Json(s, 200, "{\"ok\":true}", origin); return; }
            if (method == "GET" && path == "/devices")
            {
                string res = null, err = null;
                Thread t = new Thread(delegate () { try { res = ListDevices(); } catch (Exception e) { err = e.Message; } });
                t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
                if (err != null) Json(s, 500, "{\"error\":\"" + Esc(err) + "\"}", origin); else Json(s, 200, res, origin);
                return;
            }
            if (method == "POST" && path == "/scan")
            {
                string dev = Query(query, "device");
                int dpi; if (!int.TryParse(Query(query, "dpi"), out dpi)) dpi = 300;
                dpi = Math.Max(75, Math.Min(1200, dpi));
                bool color = Query(query, "mode") == "Color";
                double rx = Frac(query, "x", 0), ry = Frac(query, "y", 0), rw = Frac(query, "w", 1), rh = Frac(query, "h", 1);
                rw = Math.Min(rw, 1 - rx); rh = Math.Min(rh, 1 - ry);
                if (dev == "") { Json(s, 400, "{\"error\":\"No scanner chosen\"}", origin); return; }
                lock (ScanLock) { if (Scanning) { Json(s, 409, "{\"error\":\"A scan is already running\"}", origin); return; } Scanning = true; }
                byte[] png = null; string err = null;
                try
                {
                    Thread t = new Thread(delegate () { try { png = Scan(dev, dpi, color, rx, ry, rw, rh); } catch (Exception e) { err = e.InnerException != null ? e.InnerException.Message : e.Message; } });
                    t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
                }
                finally { lock (ScanLock) { Scanning = false; } }
                if (err != null) Json(s, 500, "{\"error\":\"" + Esc(err) + "\"}", origin);
                else Send(s, 200, "image/png", png, origin, false);
                return;
            }
            Json(s, 404, "{\"error\":\"Not found\"}", origin);
        }
        catch { }
        finally { try { c.Close(); } catch { } }
    }

    static void Main(string[] args)
    {
        int port = 8765;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--port") port = int.Parse(args[i + 1]);
            if (args[i] == "--allow-origin") Allowed.Add(args[i + 1].TrimEnd('/'));
        }
        TcpListener l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        Console.WriteLine("OCR Studio scanner bridge running on http://127.0.0.1:" + port);
        Console.WriteLine("Allowed sites: " + string.Join(", ", Allowed.ToArray()) + " + localhost");
        Console.WriteLine("Leave this window open while scanning. Close it to stop.");
        while (true) ThreadPool.QueueUserWorkItem(Handle, l.AcceptTcpClient());
    }
}
