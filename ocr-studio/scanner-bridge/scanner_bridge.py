#!/usr/bin/env python3
"""OCR Studio scanner bridge.

A browser cannot talk to scanner drivers, so this small program runs on the
computer the scanner is plugged into and hands scans to OCR Studio.

  Windows : uses the scanner's WIA driver (no extra install).
  Linux / macOS : uses SANE's `scanimage` (install sane / sane-backends).

Only Python 3.7+ is needed. It listens on 127.0.0.1 only, and only pages
from allowed addresses can use it.

  python scanner_bridge.py
  python scanner_bridge.py --allow-origin https://your-site.example
"""
import argparse, json, os, platform, shutil, subprocess, sys, tempfile, threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse, parse_qs

ALLOWED = {"https://bhoomitechapps.github.io"}
LOCAL = ("http://localhost", "http://127.0.0.1")
IS_WIN = platform.system() == "Windows"
LOCK = threading.Lock()          # one scan at a time
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

PS_LIST = r"""
$ErrorActionPreference='Stop'
$dm = New-Object -ComObject WIA.DeviceManager
$out = @()
foreach ($di in $dm.DeviceInfos) {
  if ($di.Type -eq 1) { $out += [pscustomobject]@{ id = $di.DeviceID; name = [string]$di.Properties.Item('Name').Value } }
}
ConvertTo-Json -InputObject @($out) -Compress
"""

PS_SCAN = r"""
param($Id, [int]$Dpi, [int]$Intent, $Out, [double]$X, [double]$Y, [double]$W, [double]$H)
$ErrorActionPreference='Stop'
$dm = New-Object -ComObject WIA.DeviceManager
$di = $null
foreach ($d in $dm.DeviceInfos) { if ($d.DeviceID -eq $Id) { $di = $d } }
if (-not $di) { throw 'Scanner not found. Is it switched on and connected?' }
$dev  = $di.Connect()
$item = $dev.Items.Item(1)
function SetP($o, $n, $v) { try { $o.Properties.Item($n).Value = $v } catch {} }
function GetP($o, $n) { try { return [double]$o.Properties.Item($n).Value } catch { return 0 } }
SetP $item 'Current Intent' $Intent                       # colour / greyscale
SetP $item 'Data Type' ($(if ($Intent -eq 1) { 3 } else { 2 }))
SetP $item 'Horizontal Resolution' $Dpi; SetP $item 'Vertical Resolution' $Dpi  # resolution
$w = GetP $dev 'Horizontal Bed Size'; $h = GetP $dev 'Vertical Bed Size'   # 1/1000 inch
if ($w -le 0) { $w = 8267 }; if ($h -le 0) { $h = 11693 }                  # A4 fallback
$pw = $w / 1000 * $Dpi; $ph = $h / 1000 * $Dpi
SetP $item 'Horizontal Start Position' ([int]($X * $pw)); SetP $item 'Vertical Start Position' ([int]($Y * $ph))
SetP $item 'Horizontal Extent' ([Math]::Max(8, [int]($W * $pw))); SetP $item 'Vertical Extent' ([Math]::Max(8, [int]($H * $ph)))
$img = $item.Transfer('{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}')               # PNG
$img.SaveFile($Out)
"""

def ps(script_text, *args, timeout=60):
    d = tempfile.mkdtemp(prefix="ocrs-")
    try:
        f = os.path.join(d, "s.ps1")
        with open(f, "w", encoding="utf-8-sig") as fh:
            fh.write(script_text)
        r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", f, *map(str, args)],
                           capture_output=True, text=True, timeout=timeout, creationflags=NO_WINDOW)
        if r.returncode:
            raise RuntimeError((r.stderr or r.stdout).strip().splitlines()[0] if (r.stderr or r.stdout).strip() else "Scanner error")
        return r.stdout
    finally:
        shutil.rmtree(d, ignore_errors=True)

def list_devices():
    if IS_WIN:
        out = ps(PS_LIST).strip()
        return json.loads(out) if out else []
    if not shutil.which("scanimage"):
        raise RuntimeError("scanimage not found. Install SANE (sane-utils on Linux, sane-backends on macOS).")
    r = subprocess.run(["scanimage", "-L", "-f", "%d|%v %m%n"], capture_output=True, text=True, timeout=60)
    devs = []
    for line in r.stdout.splitlines():
        if "|" in line:
            i, n = line.split("|", 1)
            devs.append({"id": i.strip(), "name": n.strip()})
    return devs

def scan(dev, dpi, mode, region=(0, 0, 1, 1)):
    if IS_WIN:
        d = tempfile.mkdtemp(prefix="ocrs-")
        out = os.path.join(d, "scan.png")
        try:
            ps(PS_SCAN, "-Id", dev, "-Dpi", dpi, "-Intent", 1 if mode == "Color" else 2, "-Out", out, "-X", region[0], "-Y", region[1], "-W", region[2], "-H", region[3], timeout=240)
            with open(out, "rb") as fh:
                return fh.read()
        finally:
            shutil.rmtree(d, ignore_errors=True)
    r = subprocess.run(["scanimage", "-d", dev, "--resolution", str(dpi), "--mode", "Color" if mode == "Color" else "Gray", "--format=png"],
                       capture_output=True, timeout=240)
    if r.returncode or not r.stdout:
        raise RuntimeError((r.stderr.decode(errors="replace").strip().splitlines() or ["Scan failed"])[-1])
    return r.stdout

class H(BaseHTTPRequestHandler):
    server_version = "OCRStudioScannerBridge/1"

    def log_message(self, *a):
        pass

    def origin_ok(self):
        o = self.headers.get("Origin")
        if not o or o in ALLOWED:
            return True
        return any(o == l or o.startswith(l + ":") for l in LOCAL)

    def send(self, code, body=b"", ctype="application/json"):
        self.send_response(code)
        o = self.headers.get("Origin")
        if o and self.origin_ok():
            self.send_header("Access-Control-Allow-Origin", o)
            self.send_header("Vary", "Origin")
            self.send_header("Access-Control-Allow-Private-Network", "true")
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def err(self, code, msg):
        self.send(code, json.dumps({"error": msg}).encode())

    def do_OPTIONS(self):
        if not self.origin_ok():
            return self.err(403, "Origin not allowed")
        self.send_response(204)
        o = self.headers.get("Origin")
        if o:
            self.send_header("Access-Control-Allow-Origin", o)
            self.send_header("Vary", "Origin")
            self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
            self.send_header("Access-Control-Allow-Headers", "Content-Type")
            self.send_header("Access-Control-Allow-Private-Network", "true")
            self.send_header("Access-Control-Max-Age", "600")
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_GET(self):
        if not self.origin_ok():
            return self.err(403, "Origin not allowed")
        p = urlparse(self.path).path
        if p == "/ping":
            return self.send(200, b'{"ok":true,"name":"ocr-studio-scanner-bridge"}')
        if p == "/devices":
            try:
                with LOCK:
                    return self.send(200, json.dumps(list_devices()).encode())
            except Exception as e:
                return self.err(500, str(e))
        self.err(404, "Not found")

    def do_POST(self):
        if not self.origin_ok():
            return self.err(403, "Origin not allowed")
        u = urlparse(self.path)
        if u.path != "/scan":
            return self.err(404, "Not found")
        q = parse_qs(u.query)
        dev = (q.get("device") or [""])[0]
        try:
            dpi = max(75, min(1200, int((q.get("dpi") or ["300"])[0])))
        except ValueError:
            dpi = 300
        mode = "Color" if (q.get("mode") or [""])[0] == "Color" else "Gray"
        def fr(k, d):
            try:
                return max(0.0, min(1.0, float((q.get(k) or [d])[0])))
            except ValueError:
                return d
        rx, ry = fr("x", 0.0), fr("y", 0.0)
        region = (rx, ry, min(fr("w", 1.0), 1 - rx), min(fr("h", 1.0), 1 - ry))
        if not dev:
            return self.err(400, "No scanner chosen")
        if not LOCK.acquire(blocking=False):
            return self.err(409, "A scan is already running")
        try:
            self.send(200, scan(dev, dpi, mode, region), "image/png")
        except Exception as e:
            self.err(500, str(e))
        finally:
            LOCK.release()

def main():
    ap = argparse.ArgumentParser(description="OCR Studio scanner bridge")
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--allow-origin", action="append", default=[], help="extra site allowed to use the scanner, e.g. https://example.org")
    a = ap.parse_args()
    ALLOWED.update(o.rstrip("/") for o in a.allow_origin)
    srv = ThreadingHTTPServer(("127.0.0.1", a.port), H)
    print("OCR Studio scanner bridge running on http://127.0.0.1:%d" % a.port)
    print("Allowed sites:", ", ".join(sorted(ALLOWED)), "+ localhost")
    print("Leave this window open while scanning. Press Ctrl+C to stop.")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass

if __name__ == "__main__":
    main()
