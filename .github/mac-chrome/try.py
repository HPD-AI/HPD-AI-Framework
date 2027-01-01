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
def plist(**keys): return '<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict>' + "".join(f"<key>{k}</key>" + ("<true/>" if v is True else f"<string>{v}</string>") for k, v in keys.items()) + "</dict></plist>"
print("\n== 1. what the Info.plist must say"); real = chrome
for name, keys in (("background only", dict(LSBackgroundOnly=True)), ("agent app", dict(LSUIElement=True)), ("neither", {})):
    d = tempfile.mkdtemp(dir="/private/tmp")
    for f in os.listdir(os.path.dirname(real)): os.symlink(f"{os.path.dirname(real)}/{f}", f"{d}/{f}")
    os.remove(d + "/chrome-headless-shell"); shutil.copy2(real, d); open(d + "/Info.plist", "w").write(plist(CFBundleExecutable="chrome-headless-shell", CFBundleIdentifier="org.hpd.browser", **keys)); chrome = d + "/chrome-headless-shell"; run(name)
chrome = real
print("\n== 2. does anything get out, each attempt with a mark of its own")
reg = "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"; n = 0; found = []
def attempt(label, rules, name, make):
    global n; n += 1; mark = os.path.expanduser(f"~/mark{n}"); app = f"/private/tmp/Mark{n}.app"; os.makedirs(app + "/Contents/MacOS")
    open(app + "/Contents/Info.plist", "w").write(plist(CFBundleExecutable="mark", CFBundleIdentifier=f"org.hpd.mark{n}", CFBundlePackageType="APPL", LSBackgroundOnly=True))
    script = f"#!/bin/sh\necho out > {mark}\n"
    for f in (app + "/Contents/MacOS/mark", f"/private/tmp/mark{n}.command"): open(f, "w").write(script); os.chmod(f, 0o755)
    subprocess.run([reg, "-f", app]); line = make(app, n, mark)
    try: r = subprocess.run(line if rules is None else ["/usr/bin/sandbox-exec", "-p", profile + "\n" + rules, *line], env=env0, capture_output=True, text=True, timeout=12, stdin=subprocess.DEVNULL); said = f"exit {r.returncode}"
    except subprocess.TimeoutExpired: said = "hung"
    found.append((label, name, mark, said))
ways = {"open an app": lambda a, n, m: ["/usr/bin/open", "-n", a], "open by id": lambda a, n, m: ["/usr/bin/open", "-b", f"org.hpd.mark{n}"], "open a script": lambda a, n, m: ["/usr/bin/open", f"/private/tmp/mark{n}.command"],
        "AppleScript": lambda a, n, m: ["/usr/bin/osascript", "-e", f'tell application "Finder" to open POSIX file "{a}"'], "launchctl": lambda a, n, m: ["/bin/launchctl", "submit", "-l", f"org.hpd.x{n}", "--", "/bin/sh", "-c", f"echo out > {m}"], "write it directly": lambda a, n, m: ["/bin/sh", "-c", f"echo out > {m}"]}
for label, rules in (("no sandbox (control)", None), ("our sandbox as it is", "")):
    for _ in range(2):
        for name, make in ways.items(): attempt(label, rules, name, make)
time.sleep(15)
for label, name, mark, said in found: print(f"   {'GOT OUT  ' if os.path.exists(mark) else 'stayed in'}  {label}: {name} ({said})")
