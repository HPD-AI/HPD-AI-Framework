"""Temporary. Replays how HPD starts Chrome in its macOS sandbox, changing one thing at a time."""
import json, os, re, subprocess, sys, tempfile, time
rec = json.load(open(sys.argv[1])); chrome = "/opt/chrome-headless-shell/chrome-headless-shell"
profile, env0 = rec["args"][1], rec["env"]
open(os.environ["RUNNER_TEMP"] + "/profile.sb", "w").write(profile)
print("== recorded env names:", " ".join(sorted(env0))); print("== HOME", env0.get("HOME"), "TMPDIR", env0.get("TMPDIR"))
(lambda *a: 0)("\n".join(l[:200] for l in profile.split("\n") if l.strip() and "with message" not in l and "file-write-" not in l)[:6000])
flags = ["--headless=new", "--no-sandbox", "--disable-gpu", "--no-first-run", "--disable-breakpad", "--use-mock-keychain", "--disable-background-networking"]
def run(name, extra="", base=profile, env=None, home=None, more=(), use=True, quiet=False):
    e = dict(env0 if env is None else env); tmp = tempfile.mkdtemp(prefix="hpd-v-", dir="/private/tmp"); e["TMPDIR"] = tmp + "/"; e["HOME"] = home or tmp + "/home"; os.makedirs(e["HOME"], exist_ok=True)
    line = [chrome, *flags, *more, f"--user-data-dir={tmp}/p", "--dump-dom", "data:text/html,<b>worked</b>"]
    if use: line = ["/usr/bin/sandbox-exec", "-p", base + "\n" + extra, *line]
    at = time.time()
    try: r = subprocess.run(line, env=e, capture_output=True, text=True, timeout=20, stdin=subprocess.DEVNULL); code, out = r.returncode, r.stdout + r.stderr
    except subprocess.TimeoutExpired: code, out = "hung", ""
    ok = "<b>worked</b>" in out
    if not quiet: print(f"{'WORKS' if ok else 'fails':6} {name}  (exit {code}, {time.time() - at:.1f} s)", "" if ok else " | ".join(l for l in out.split("\n") if l.strip() and not l.strip().startswith("["))[:200], flush=True)
    return ok

import shutil
LS = '(allow mach-lookup (global-name "com.apple.coreservices.launchservicesd"))'
print("\n== 1. without opening anything: what kind of program Chrome says it is")
run("as recorded"); run("with the service", LS)
real = chrome; home = os.path.dirname(real)
def plist(**keys): return '<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd"><plist version="1.0"><dict>' + "".join(f"<key>{k}</key>" + ("<true/>" if v is True else f"<string>{v}</string>") for k, v in keys.items()) + "</dict></plist>"
base_keys = dict(CFBundleExecutable="chrome-headless-shell", CFBundleIdentifier="org.hpd.chrome", CFBundlePackageType="APPL", CFBundleName="chrome")
def bundle(name, how, **keys):
    global chrome
    app = f"/private/tmp/{name}.app"; macos = app + "/Contents/MacOS"; shutil.rmtree(app, ignore_errors=True)
    if how == "copy": shutil.copytree(home, macos)
    else:
        os.makedirs(macos)
        for f in os.listdir(home):
            if f != "chrome-headless-shell" or how == "links": os.symlink(f"{home}/{f}", f"{macos}/{f}")
        if how == "hard": shutil.copy2(real, macos)
    open(app + "/Contents/Info.plist", "w").write(plist(**base_keys, **keys)); chrome = macos + "/chrome-headless-shell"
    ok = run(f"an app folder ({how}) with {keys or 'nothing more'}"); chrome = real; return ok
bundle("a", "copy"); bundle("b", "copy", LSBackgroundOnly=True); bundle("c", "copy", LSUIElement=True); bundle("d", "copy", LSBackgroundOnly=True, LSProhibitMultipleInstances="0")
bundle("e", "links", LSBackgroundOnly=True); bundle("f", "hard", LSBackgroundOnly=True)
flat = "/private/tmp/flat"; shutil.rmtree(flat, ignore_errors=True); shutil.copytree(home, flat); open(flat + "/Info.plist", "w").write(plist(**base_keys, LSBackgroundOnly=True)); chrome = flat + "/chrome-headless-shell"; run("Info.plist beside the program"); chrome = real
for name, value in (("__CFBundleIdentifier", "org.hpd.chrome"), ("LSBackgroundOnly", "1"), ("LSUIElement", "1"), ("XPC_SERVICE_NAME", "org.hpd.chrome"), ("SWIFT_UNSAFE", "1")): run(f"variable {name}", env={**env0, name: value})

print("\n== 2. with the service allowed: does anything get out")
out = os.path.expanduser("~/escaped"); app = "/private/tmp/Mark.app"; os.makedirs(app + "/Contents/MacOS", exist_ok=True)
open(app + "/Contents/Info.plist", "w").write(plist(CFBundleExecutable="mark", CFBundleIdentifier="org.hpd.mark", CFBundlePackageType="APPL", CFBundleName="Mark", LSBackgroundOnly=True))
open(app + "/Contents/MacOS/mark", "w").write(f"#!/bin/sh\necho out >> {out}\n"); os.chmod(app + "/Contents/MacOS/mark", 0o755)
open("/private/tmp/mark.command", "w").write(f"#!/bin/sh\necho out >> {out}\n"); os.chmod("/private/tmp/mark.command", 0o755)
open("/private/tmp/ls.m", "w").write("""#import <AppKit/AppKit.h>
int main(int c, char** v) { @autoreleasepool { NSURL* u = [NSURL fileURLWithPath:@(v[1])];
 CFURLRef o = NULL; OSStatus s = LSOpenCFURLRef((__bridge CFURLRef)u, &o); printf("LSOpenCFURLRef %d ", (int)s);
 dispatch_semaphore_t d = dispatch_semaphore_create(0); [NSWorkspace.sharedWorkspace openApplicationAtURL:u configuration:NSWorkspaceOpenConfiguration.configuration completionHandler:^(NSRunningApplication* a, NSError* e) { printf("openApplication %s", e ? e.localizedDescription.UTF8String : "worked"); dispatch_semaphore_signal(d); }];
 dispatch_semaphore_wait(d, dispatch_time(DISPATCH_TIME_NOW, 6e9)); printf(" others seen: %lu\\n", (unsigned long)NSWorkspace.sharedWorkspace.runningApplications.count); } }""")
subprocess.run(["clang", "-fobjc-arc", "-framework", "AppKit", "-o", "/private/tmp/ls", "/private/tmp/ls.m"])
tries = {"open an app": ["/usr/bin/open", "-n", app], "open by id": ["/usr/bin/open", "-b", "org.hpd.mark"], "open a script": ["/usr/bin/open", "/private/tmp/mark.command"], "AppKit and LaunchServices": ["/private/tmp/ls", app], "AppleScript": ["/usr/bin/osascript", "-e", f'tell application "Finder" to open POSIX file "{app}"'], "list of apps": ["/usr/bin/lsappinfo", "list"], "launchctl": ["/bin/launchctl", "submit", "-l", "org.hpd.x", "--", "/bin/sh", "-c", f"echo out >> {out}"]}
subprocess.run(["/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister", "-f", app])
for label, rules in (("no sandbox (control)", None), ("our sandbox as it is", ""), ("plus launchservicesd", LS), ("plus every service (control)", "(allow mach-lookup)"), ("plus every service and lsopen (control)", "(allow mach-lookup) (allow lsopen)")):
    print("--", label)
    for name, line in tries.items():
        if os.path.exists(out): os.remove(out)
        try: r = subprocess.run(line if rules is None else ["/usr/bin/sandbox-exec", "-p", profile + "\n" + rules, *line], env=env0, capture_output=True, text=True, timeout=12, stdin=subprocess.DEVNULL); said = f"exit {r.returncode} {(r.stdout + r.stderr).strip()[:150]!r}"
        except subprocess.TimeoutExpired: said = "hung"
        time.sleep(1.5); print(f"   {'GOT OUT' if os.path.exists(out) else 'stayed in'}  {name}: {said}", flush=True)
