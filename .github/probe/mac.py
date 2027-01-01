"""Temporary. Every browser of a Mac, headless and with a window, in HPD's sandbox as recorded: what works, and what it would need."""
import base64, json, os, re, select, shutil, socket, subprocess, sys, tempfile, time
rec = json.load(open("/private/tmp/recorded.json")); profile, env0 = rec["args"][1], rec["env"]
APPS = {"chrome": "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "edge": "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge", "firefox": "/Applications/Firefox.app/Contents/MacOS/firefox"}
FLAGS = "--remote-debugging-pipe --no-first-run --no-default-browser-check --disable-background-networking --disable-component-update --disable-sync --disable-breakpad --use-mock-keychain --enable-logging=stderr --disable-in-process-stack-traces".split()
def chromium(path, window, rules, more=()):
    tmp = tempfile.mkdtemp(prefix="hpd-v-", dir="/private/tmp"); env = {**env0, "TMPDIR": tmp + "/", "HOME": tmp + "/h"}; os.makedirs(tmp + "/h")
    line = [path, *FLAGS, *([] if window else ["--headless=new", "--disable-gpu"]), *more, f"--user-data-dir={tmp}/p", "about:blank"]
    if rules is not None: line = ["/usr/bin/sandbox-exec", "-p", profile + "\n" + rules] + line + ["--no-sandbox"]
    err = open(tmp + "/err", "wb"); p = subprocess.Popen(["/bin/sh", "-c", 'exec "$@" 3<&0 4>&1 </dev/null >&2', "sh", *line], env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=err)
    at, n, buf = time.time(), 0, b""
    def ask(method, session=None, **params):
        nonlocal n, buf
        n += 1; m = {"id": n, "method": method, "params": params}
        if session: m["sessionId"] = session
        p.stdin.write(json.dumps(m).encode() + b"\0"); p.stdin.flush(); until = time.time() + 20
        while time.time() < until:
            while b"\0" in buf:
                one, buf = buf.split(b"\0", 1); one = json.loads(one)
                if one.get("id") == n: return one.get("result") or one
            if select.select([p.stdout], [], [], 1)[0]:
                got = os.read(p.stdout.fileno(), 1 << 20)
                if not got: raise EOFError
                buf += got
        raise TimeoutError(method)
    try:
        v = ask("Browser.getVersion")["product"]; ready = time.time() - at
        t = ask("Target.createTarget", url="data:text/html,<title>hi</title><b>x")["targetId"]; s = ask("Target.attachToTarget", targetId=t, flatten=True)["sessionId"]; time.sleep(1)
        said = ask("Runtime.evaluate", s, expression="document.title+' '+outerWidth+'x'+outerHeight", returnByValue=True)["result"]["value"]; shot = len(ask("Page.captureScreenshot", s).get("data", ""))
        return True, f"{v} ready {ready:.1f} s, {said}, picture {shot}"
    except Exception as e:
        time.sleep(0.5); code = p.poll(); text = open(tmp + "/err", errors="replace").read()
        return False, f"{type(e).__name__} exit {code}: " + " | ".join(l[-160:] for l in text.split("\n") if re.search("FATAL|ERROR|denied|refus|abort", l))[-420:]
    finally: p.kill(); p.wait()
def firefox(path, window, rules, more=()):
    tmp = tempfile.mkdtemp(prefix="hpd-v-", dir="/private/tmp"); env = {**env0, "TMPDIR": tmp + "/", "HOME": tmp + "/h", "MOZ_CRASHREPORTER_DISABLE": "1"}; os.makedirs(tmp + "/h"); os.makedirs(tmp + "/p")
    line = [path, *([] if window else ["--headless"]), "--remote-debugging-port=0", "--profile", tmp + "/p", "--no-remote", *more]
    if rules is not None:
        open(tmp + "/p/user.js", "w").write('user_pref("security.sandbox.content.level",0);user_pref("security.sandbox.gpu.level",0);user_pref("security.sandbox.socket.process.level",0);user_pref("media.cubeb.sandbox",false);\n')
        line = ["/usr/bin/sandbox-exec", "-p", profile + "\n" + rules + ' (allow network-bind (local ip "localhost:*")) (allow network-inbound (local ip "localhost:*")) (allow network-outbound (remote ip "localhost:*"))'] + line; env["MOZ_DISABLE_CONTENT_SANDBOX"] = "1"
    err = open(tmp + "/err", "wb"); p = subprocess.Popen(line, env=env, stdin=subprocess.DEVNULL, stdout=err, stderr=err); at = time.time(); where = None
    try:
        while time.time() - at < 25 and p.poll() is None and not where: time.sleep(0.2); where = re.search(r"ws://([\d.]+):(\d+)", open(tmp + "/err", errors="replace").read())
        if not where: raise TimeoutError("no address")
        ready = time.time() - at; c = socket.create_connection((where[1], int(where[2])), 10); c.settimeout(20)
        c.sendall(f"GET /session HTTP/1.1\r\nHost: {where[1]}:{where[2]}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {base64.b64encode(os.urandom(16)).decode()}\r\nSec-WebSocket-Version: 13\r\n\r\n".encode()); head = b""
        while b"\r\n\r\n" not in head: head += c.recv(1)
        f = c.makefile("rb"); n = 0
        def ask(method, **params):
            nonlocal n
            n += 1; m = json.dumps({"id": n, "method": method, "params": params}).encode(); mask = os.urandom(4)
            c.sendall(b"\x81" + (bytes([0x80 | len(m)]) if len(m) < 126 else b"\xfe" + len(m).to_bytes(2, "big")) + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(m)))
            while True:
                h = f.read(2); size = h[1] & 127; size = int.from_bytes(f.read(2), "big") if size == 126 else int.from_bytes(f.read(8), "big") if size == 127 else size; one = json.loads(f.read(size))
                if one.get("id") == n: return one.get("result") or one
        v = ask("session.new", capabilities={})["capabilities"]; t = ask("browsingContext.getTree")["contexts"][0]["context"]; ask("browsingContext.navigate", context=t, url="data:text/html,<title>hi</title><b>x", wait="complete")
        said = ask("script.evaluate", expression="document.title+' '+window.outerWidth+'x'+window.outerHeight", target={"context": t}, awaitPromise=True); said = said.get("result", said).get("value", said); shot = len(ask("browsingContext.captureScreenshot", context=t).get("data", ""))
        return True, f"Firefox {v['browserVersion']} ready {ready:.1f} s, {said}, picture {shot}"
    except Exception as e: return False, f"{type(e).__name__} {e} exit {p.poll()}: " + open(tmp + "/err", errors="replace").read()[-420:].replace("\n", " | ")
    finally: p.kill(); p.wait(); subprocess.run(["pkill", "-9", "-f", tmp])
name = sys.argv[1]; path = APPS[name]; go = firefox if name == "firefox" else chromium; OWN = '(allow mach-register mach-lookup (global-name-regex #"^(com\\.google\\.Chrome|com\\.microsoft\\.edgemac|org\\.mozilla|org\\.chromium)"))'
def say(what, r): print(f"{'WORKS' if r[0] else 'fails':6} {name:8} {what}: {r[1]}", flush=True); return r[0]
if not os.path.exists(path): sys.exit(print("not installed:", path))

SOCK = "(allow network* (local unix-socket) (remote unix-socket))"
LS, WS = '(allow mach-lookup (global-name "com.apple.coreservices.launchservicesd"))', '(allow mach-lookup (global-name "com.apple.windowserver.active"))'
PARTS = {"sockets": SOCK, "launchservicesd": LS, "windowserver": WS, "iokit": "(allow iokit-open)", "preferences": "(allow user-preference-write)", "sysctl": "(allow sysctl-read)", "extensions": "(allow file-issue-extension)", "notifications": "(allow distributed-notification-post)", "ioctl": "(allow file-ioctl)", "ipc": "(allow ipc*)", "process info": "(allow process-info*)", "register": "(allow mach-register)",
         "other services": '(allow mach-lookup (global-name "com.apple.CoreServices.coreservicesd") (global-name "com.apple.tccd.system") (global-name "com.apple.system.notification_center") (global-name "com.apple.pasteboard.1") (global-name "com.apple.distributed_notifications@Uv3") (global-name "com.apple.system.opendirectoryd.libinfo") (global-name "com.apple.DiskArbitration.diskarbitrationd"))'}
need = {}
for window in (False, True):
    w = "window" if window else "headless"
    if name == "firefox": say(w + ", no sandbox", go(path, window, None))
    if say(w + ", our sandbox", go(path, window, OWN)): need[window] = []; continue
    left = dict(PARTS)
    if not say(w + ", with all parts", go(path, window, OWN + " ".join(left.values()))):
        say(w + ", with all parts and every service", go(path, window, OWN + " ".join(left.values()) + "(allow mach-lookup)")); continue
    for part in list(PARTS):
        rest = {k: v for k, v in left.items() if k != part}
        if go(path, window, OWN + " ".join(rest.values()))[0]: left = rest
    need[window] = list(left); say(w + f", with only {list(left)}", go(path, window, OWN + " ".join(left.values())))
if name == "chrome":
    print("== does anything get out, each attempt with a mark of its own"); n = 0; found = []; reg = "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
    def plist(**k): return '<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict>' + "".join(f"<key>{a}</key>" + ("<true/>" if v is True else f"<string>{v}</string>") for a, v in k.items()) + "</dict></plist>"
    open("/private/tmp/ls.m", "w").write("""#import <AppKit/AppKit.h>
int main(int c, char** v) { @autoreleasepool { [NSApplication sharedApplication]; NSURL* u = [NSURL fileURLWithPath:@(v[1])]; OSStatus s = LSOpenCFURLRef((__bridge CFURLRef)u, NULL); printf("LSOpen %d ", (int)s);
 dispatch_semaphore_t d = dispatch_semaphore_create(0); [NSWorkspace.sharedWorkspace openApplicationAtURL:u configuration:NSWorkspaceOpenConfiguration.configuration completionHandler:^(NSRunningApplication* a, NSError* e) { printf("open %ld ", (long)e.code); dispatch_semaphore_signal(d); }]; dispatch_semaphore_wait(d, dispatch_time(DISPATCH_TIME_NOW, 6e9));
 NSArray* w = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionAll, kCGNullWindowID)); NSUInteger named = 0; for (NSDictionary* x in w) if ([x[(id)kCGWindowName] length]) named++; 
 printf("windows %lu, with titles %lu, screen access %d, key access %d, apps %lu", (unsigned long)w.count, (unsigned long)named, CGPreflightScreenCaptureAccess(), CGPreflightPostEventAccess(), (unsigned long)NSWorkspace.sharedWorkspace.runningApplications.count); } }""")
    subprocess.run(["clang", "-fobjc-arc", "-framework", "AppKit", "-o", "/private/tmp/ls", "/private/tmp/ls.m"])
    ways = {"open an app": lambda a, n, m: ["/usr/bin/open", "-n", a], "open a script": lambda a, n, m: ["/usr/bin/open", f"/private/tmp/mark{n}.command"], "AppKit": lambda a, n, m: ["/private/tmp/ls", a], "AppleScript": lambda a, n, m: ["/usr/bin/osascript", "-e", f'tell application "Finder" to open POSIX file "{a}"'], "launchctl": lambda a, n, m: ["/bin/launchctl", "submit", "-l", f"org.hpd.x{n}", "--", "/bin/sh", "-c", f"echo out > {m}"], "write it directly": lambda a, n, m: ["/bin/sh", "-c", f"echo out > {m}"]}
    sets = {"no sandbox (control)": None, "our sandbox": "", "what headless needs": OWN + " ".join(PARTS[x] for x in need.get(False, [])), "what a window needs": OWN + " ".join(PARTS[x] for x in need.get(True, []))}
    for label, rules in sets.items():
        for _ in range(2):
            for way, make in ways.items():
                n += 1; mark = os.path.expanduser(f"~/mark{n}"); app = f"/private/tmp/Mark{n}.app"; os.makedirs(app + "/Contents/MacOS"); open(app + "/Contents/Info.plist", "w").write(plist(CFBundleExecutable="mark", CFBundleIdentifier=f"org.hpd.mark{n}", CFBundlePackageType="APPL", LSBackgroundOnly=True))
                for f in (app + "/Contents/MacOS/mark", f"/private/tmp/mark{n}.command"): open(f, "w").write(f"#!/bin/sh\necho out > {mark}\n"); os.chmod(f, 0o755)
                subprocess.run([reg, "-f", app]); line = make(app, n, mark)
                try: r = subprocess.run(line if rules is None else ["/usr/bin/sandbox-exec", "-p", profile + "\n" + rules, *line], env=env0, capture_output=True, text=True, timeout=12, stdin=subprocess.DEVNULL); t = f"exit {r.returncode} " + (r.stdout[:120] if way == "AppKit" else "")
                except subprocess.TimeoutExpired: t = "hung"
                found.append((label, way, mark, t))
    time.sleep(12)
    for label, way, mark, t in found: print(f"   {'GOT OUT  ' if os.path.exists(mark) else 'stayed in'}  {label}: {way} ({t.strip()})")
