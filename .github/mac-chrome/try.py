"""Temporary. Replays how HPD starts Chrome in its macOS sandbox, changing one thing at a time."""
import json, os, re, subprocess, sys, tempfile, time
rec = json.load(open(sys.argv[1])); chrome = "/opt/chrome-headless-shell/chrome-headless-shell"
profile, env0 = rec["args"][1], rec["env"]
open(os.environ["RUNNER_TEMP"] + "/profile.sb", "w").write(profile)
print("== recorded env names:", " ".join(sorted(env0))); print("== HOME", env0.get("HOME"), "TMPDIR", env0.get("TMPDIR"))
print("== profile without paths"); print("\n".join(l[:200] for l in profile.split("\n") if l.strip() and "with message" not in l and "file-write-" not in l)[:6000])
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
full = dict(os.environ)
print("\n== one change at a time")
run("no sandbox, recorded variables", use=False); run("no sandbox, all variables", use=False, env=full)
run("as recorded"); run("all variables", env=full); run("the real home", home=os.path.expanduser("~")); run("all variables and the real home", env=full, home=os.path.expanduser("~"))
trial = r'''(allow mach-register mach-lookup (global-name-regex #"^(com\.google\.[Cc]hrome|org\.chromium)[A-Za-z0-9.]*\.(MachPortRendezvousServer)"))'''
run("names as the trial had them", trial); run("names as the trial had them, all variables, real home", trial, env=full, home=os.path.expanduser("~"))
kinds = {"every service": "(allow mach-lookup)", "every registration": "(allow mach-register)", "every sysctl": "(allow sysctl-read)", "iokit": "(allow iokit-open)", "every file read": "(allow file-read*)", "every file write": "(allow file-write*)",
         "file extensions": "(allow file-issue-extension)", "preferences": "(allow user-preference-write) (allow user-preference-read)", "network": "(allow network*)", "process info": "(allow process-info*)", "system": "(allow system*)", "ioctl": "(allow file-ioctl)", "notifications": "(allow distributed-notification-post)", "ipc": "(allow ipc*)"}
good = [n for n, rule in kinds.items() if run("plus " + n, rule)]
if not good and run("plus all of these", " ".join(kinds.values())):
    left = dict(kinds)
    for n in list(left):
        rest = {k: v for k, v in left.items() if k != n}
        if run("without " + n, " ".join(rest.values())): left = rest
    print("== needed together:", list(left)); good = list(left)
# which services, when it is services
if any("service" in g for g in good):
    rest = " ".join(kinds[g] for g in good if g != "every service"); since = time.strftime("%Y-%m-%d %H:%M:%S"); run("for its refusals", rest)
    time.sleep(2); log = subprocess.run(["/usr/bin/log", "show", "--start", since, "--style", "compact", "--predicate", 'eventMessage CONTAINS "deny(" AND eventMessage CONTAINS "mach-lookup"'], capture_output=True, text=True).stdout
    names = sorted(set(re.findall(r"chrome-headless-shell.*?mach-lookup ([\w.@-]+)", log))); print("== refused services:", names)
    allow = lambda ns: rest + " (allow mach-lookup " + " ".join(f'(global-name "{n}")' for n in ns) + ")"
    for _ in range(6):
        if run(f"plus these {len(names)}", allow(names)): break
        since = time.strftime("%Y-%m-%d %H:%M:%S"); run("again", allow(names), quiet=True); time.sleep(2)
        log = subprocess.run(["/usr/bin/log", "show", "--start", since, "--style", "compact", "--predicate", 'eventMessage CONTAINS "deny(" AND eventMessage CONTAINS "mach-lookup"'], capture_output=True, text=True).stdout
        more = sorted(set(names) | set(re.findall(r"chrome-headless-shell.*?mach-lookup ([\w.@-]+)", log)))
        if more == names: break
        names = more; print("== and:", names)
    for n in list(names):
        if run("without " + n, allow([x for x in names if x != n]), quiet=True): names.remove(n)
    print("== smallest set of services:", names)
since = time.strftime("%Y-%m-%d %H:%M:%S"); run("for its log"); time.sleep(2)
log = subprocess.run(["/usr/bin/log", "show", "--start", since, "--info", "--debug", "--style", "compact", "--predicate", 'process CONTAINS "headless"'], capture_output=True, text=True).stdout.split("\n")
print("== what the system logged in it"); print("\n".join(l[24:330] for l in log[-45:]))
