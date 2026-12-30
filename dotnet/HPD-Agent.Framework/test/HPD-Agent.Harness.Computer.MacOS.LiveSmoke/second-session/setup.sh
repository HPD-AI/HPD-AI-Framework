#!/usr/bin/env bash
# macOS host desktop on CI: an agent account set up by the product's own command (hpd-session-launcher setup), then a
# second account on the console with a sentinel window that counts every event reaching the screen. CI does by
# script only what a person does by hand: the logins (through Screen Sharing here; Fast User Switching on a Mac
# someone uses) and the two permission approvals (written to the TCC database, which works with SIP off, as on the
# runners). Run as the runner user (passwordless sudo). Never run it on a Mac someone uses.
#
#   setup.sh <helper binary> <launcher binary> <fixture> <sentinel> [<control>]
#
# With SIGN_IDENTITY (and KEYCHAIN) set, setup signs the launcher and the helper with it (--sign), and the helper's
# grant is keyed to that signature, as System Settings keys it; otherwise grants are keyed to the path alone.
#
# The readiness check (hpd-session-launcher check) must fail before the agent's login and pass after. The helper
# and the launcher end up in /usr/local/libexec/hpd; the fixture, sentinel and control in $STAGE.
set -uo pipefail
HELPER="${1:?helper binary}" LAUNCHER="${2:?launcher binary}" FIXTURE="${3:?fixture binary}" SENTINEL="${4:?sentinel binary}" CONTROL="${5:-}"
INSTALLED_HELPER=/usr/local/libexec/hpd/hpd-computer-helper
HERE="$(cd "$(dirname "$0")" && pwd)"
STAGE=/Users/Shared/hpd-spike
AGENT=hpdagent CONSOLE=hpdconsole
PASSWORD="hpd-$(/usr/bin/openssl rand -hex 12)"

say() { echo "== $*"; }
diag() {
  echo "   console: $(stat -f %Su /dev/console); loginwindows: $(pgrep -x loginwindow | wc -l | tr -d ' ')"
  for u in "$AGENT" "$CONSOLE"; do
    uid=$(id -u "$u" 2>/dev/null) || continue
    if sudo launchctl print "gui/$uid" >/dev/null 2>&1; then echo "   $u ($uid): has a GUI session"; else echo "   $u ($uid): no GUI session"; fi
  done
}
fail() { echo "SECOND SESSION SETUP FAILED: $*"; diag; exit 1; }

say "macOS $(sw_vers -productVersion) ($(sw_vers -buildVersion)); SIP: $(csrutil status 2>&1 | head -1)"
diag

# ---- the console stand-in: a standard user, Setup Assistant and the idle lock suppressed
for u in "$CONSOLE"; do
  say "account $u"
  if ! dscl . -read "/Users/$u" UniqueID >/dev/null 2>&1; then
    sudo sysadminctl -addUser "$u" -fullName "HPD $u" -password "$PASSWORD" -home "/Users/$u" 2>&1 | tail -2
  fi
  sudo dscl . -passwd "/Users/$u" "$PASSWORD"
  dscl . -authonly "$u" "$PASSWORD" || fail "$u's password does not authenticate"
  [ -d "/Users/$u" ] || sudo createhomedir -c -u "$u" >/dev/null
  prefs="/Users/$u/Library/Preferences" sa="/Users/$u/Library/Preferences/com.apple.SetupAssistant.plist"
  sudo -u "$u" touch "/Users/$u/.skipbuddy"
  sudo -u "$u" mkdir -p "$prefs/ByHost"
  sudo -u "$u" sh -c '[ -f "$1" ] || plutil -create xml1 "$1"' sh "$sa"
  for key in DidSeeCloudSetupFinished DidSeePrivacySetup DidSeeSiriSetup DidScreenTimeSetup DidSeeTrueToneSetup \
             DidSeeAppearanceSetup DidSeeTouchIDSetup DidSeeBiometricSetup DidSeeUnlockWithWatchSetup \
             DidSeeiCloudStorageSetup DidSeeDefaultBrowserSetup DidSeeWelcome; do
    sudo -u "$u" plutil -replace "$key" -bool YES "$sa"
  done
  uuid=$(ioreg -rd1 -c IOPlatformExpertDevice | awk -F'"' '/IOPlatformUUID/ {print $4}')
  for f in "$prefs/com.apple.screensaver.plist" "$prefs/ByHost/com.apple.screensaver.$uuid.plist"; do
    sudo -u "$u" sh -c '[ -f "$1" ] || plutil -create xml1 "$1"; plutil -replace idleTime -integer 0 "$1"; plutil -replace askForPassword -integer 0 "$1"' sh "$f"
  done
done

# ---- a file of the console account's that any local account may read (mode 644 in its home), for the
# confinement check: the account boundary alone does not keep the agent out of it, the app profile must
sudo -u "$CONSOLE" sh -c 'echo "hpd probe: readable by any local account" > "$1"; chmod 644 "$1"' sh "/Users/$CONSOLE/hpd-probe.txt"
# and one where no home's ACL reaches (/Users/Shared, outside the stage): only Seatbelt keeps an app out of it
sudo -u "$CONSOLE" sh -c 'echo "hpd probe: shared" > "$1"; chmod 644 "$1"' sh /Users/Shared/hpd-shared-probe.txt

# ---- the agent account, by the product's setup command: account, Setup Assistant, launcher and helper installed,
# the launcher's LaunchAgent, every other home closed to it by ACL. Its readiness check then names what is missing.
say "hpd-session-launcher setup"
sign=(); [ -z "${SIGN_IDENTITY:-}" ] || sign=(--sign "$SIGN_IDENTITY" ${KEYCHAIN:+--keychain "$KEYCHAIN"})
"$LAUNCHER" setup --account "$AGENT" --password "$PASSWORD" --grant "$HELPER" "${sign[@]}" --yes --no-wait || fail "the setup command failed"
codesign -dv "$INSTALLED_HELPER" 2>&1 | grep -E '^(Identifier|Authority|Signature|Runtime)|flags=' | sed 's/^/   installed helper: /' || true
for home in /Users/*; do ls -led "$home" | sed -n 2p | sed "s|^ *|   $home: |"; done
say "readiness before the agent's login (must fail)"
if "$LAUNCHER" check --account "$AGENT" --grant "$INSTALLED_HELPER"; then fail "the account reads as ready before it ever logged in"; fi

# ---- Screen Sharing on 127.0.0.1:5900, open to the two accounts
say "Screen Sharing"
sudo dseditgroup -o read com.apple.access_screensharing >/dev/null 2>&1 || sudo dseditgroup -o create -q com.apple.access_screensharing
for u in "$AGENT" "$CONSOLE"; do sudo dseditgroup -o edit -a "$u" -t user com.apple.access_screensharing; done
sudo launchctl enable system/com.apple.screensharing
sudo launchctl bootstrap system /System/Library/LaunchDaemons/com.apple.screensharing.plist 2>/dev/null || true
for _ in $(seq 1 30); do nc -z 127.0.0.1 5900 2>/dev/null && break; sleep 1; done
if ! nc -z 127.0.0.1 5900 2>/dev/null; then
  say "screensharingd is not listening; trying Remote Management's kickstart"
  sudo /System/Library/CoreServices/RemoteManagement/ARDAgent.app/Contents/Resources/kickstart \
    -activate -configure -access -on -allowAccessFor -allUsers -privs -all -restart -agent 2>&1 | tail -3
  for _ in $(seq 1 30); do nc -z 127.0.0.1 5900 2>/dev/null && break; sleep 1; done
fi
nc -z 127.0.0.1 5900 2>/dev/null || fail "nothing listens on 127.0.0.1:5900"

# ---- stage the binaries where both accounts can read them; permissions for the helper
say "stage $STAGE"
sudo rm -rf "$STAGE"; sudo mkdir -p "$STAGE/run"
sudo cp "$FIXTURE" "$STAGE/hpd-ax-fixture"; sudo cp "$SENTINEL" "$STAGE/hpd-console-sentinel"
[ -z "$CONTROL" ] || sudo cp "$CONTROL" "$STAGE/hpd-post-events"
sudo chmod -R a+rX "$STAGE"; sudo chmod 1777 "$STAGE/run"
# What the agent account's owner approves in System Settings, written to the TCC database instead (SIP is off here).
if [ -n "${SIGN_IDENTITY:-}" ]; then "$HERE/grant-signed.sh" "$INSTALLED_HELPER"; else "$HERE/../macos-grant-accessibility.sh" "$INSTALLED_HELPER" | grep -v '^---' || true; fi
for bin in ${CONTROL:+"$STAGE/hpd-post-events"}; do
  "$HERE/../macos-grant-accessibility.sh" "$bin" | grep -v '^---' || true
done
# tccd caches the database: a row written behind its back may or may not be seen (one run had the grant, the next
# did not). Restart every tccd, the system's and each session's, so the grants are read before anything asks.
sudo pkill -x tccd || true
sleep 2

# ---- LaunchAgents of the CI's own: the sentinel and the controls
agent_plist() { # label, then the plist body
  cat <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>Label</key><string>$1</string><key>LimitLoadToSessionType</key><string>Aqua</string>$2</dict></plist>
EOF
}
# Written before the accounts log in, so launchd loads them itself at login, as on a Mac someone set up. A job that
# `sudo launchctl bootstrap` loads from here can have its permission requests charged to the runner's own agent
# (/opt/hca/hosted-compute-agent, which holds no grant): tccd logged exactly that for a control started that way.
install_agent() { # user, label, body
  local user="$1" label="$2" body="$3"
  sudo -u "$user" mkdir -p "/Users/$user/Library/LaunchAgents"
  agent_plist "$label" "$body" | sudo -u "$user" tee "/Users/$user/Library/LaunchAgents/$label.plist" >/dev/null
}
# A control: posts a key press and a click (to the given tap) each time its trigger file changes.
install_control() { # user, tap
  sudo -u "$1" touch "$STAGE/run/trigger-$1"
  install_agent "$1" dev.hpd.control "
<key>ProgramArguments</key><array><string>$STAGE/hpd-post-events</string><string>$2</string></array>
<key>WatchPaths</key><array><string>$STAGE/run/trigger-$1</string></array>
<key>StandardOutPath</key><string>$STAGE/run/control-$1.log</string><key>StandardErrorPath</key><string>$STAGE/run/control-$1.log</string>"
}
say "LaunchAgents"
install_agent "$CONSOLE" dev.hpd.sentinel "
<key>ProgramArguments</key><array><string>$STAGE/hpd-console-sentinel</string><string>$STAGE/run/sentinel.txt</string></array><key>RunAtLoad</key><true/>
<key>StandardOutPath</key><string>$STAGE/run/sentinel.log</string><key>StandardErrorPath</key><string>$STAGE/run/sentinel.log</string>"
if [ -n "$CONTROL" ]; then install_control "$AGENT" hid; install_control "$CONSOLE" session; fi

# ---- the logins: the agent first (it takes the console), then the console account (the agent moves behind it)
say "log $AGENT in through Screen Sharing"
python3 -u "$HERE/ard_login.py" "$AGENT" "$PASSWORD" --hold 420 || fail "the Screen Sharing login did not give $AGENT the console"
diag
say "log $CONSOLE in through Screen Sharing (moves $AGENT off the console)"
python3 -u "$HERE/ard_login.py" "$CONSOLE" "$PASSWORD" --hold 420 || fail "the Screen Sharing login did not give $CONSOLE the console"
sleep 5
diag
AGENT_UID=$(id -u "$AGENT") CONSOLE_UID=$(id -u "$CONSOLE")
sudo launchctl print "gui/$AGENT_UID" >/dev/null 2>&1 || fail "$AGENT's GUI session did not survive the console moving to $CONSOLE"
[ "$(stat -f %Su /dev/console)" = "$CONSOLE" ] || fail "the console is not $CONSOLE's"

LAUNCHER_SOCKET="/Users/$AGENT/.hpd-session/launcher.sock"
for _ in $(seq 1 30); do [ -S "$LAUNCHER_SOCKET" ] && [ -s "$STAGE/run/sentinel.txt" ] && break; sleep 1; done
[ -S "$LAUNCHER_SOCKET" ] || fail "launchd made no session launcher socket ($(sudo launchctl print "gui/$AGENT_UID/dev.hpd.session-launcher" 2>&1 | head -20))"
[ -s "$STAGE/run/sentinel.txt" ] || fail "the console sentinel did not start ($(cat "$STAGE/run/sentinel.log" 2>/dev/null))"
say "ready: session launcher $(ls -l "$LAUNCHER_SOCKET" | awk '{print $1, $3}'), sentinel: $(head -1 "$STAGE/run/sentinel.txt") events"
diag
say "readiness after the login (must pass)"
"$LAUNCHER" check --account "$AGENT" --grant "$INSTALLED_HELPER" || fail "the account is not ready after its login"
# The count now is the baseline: whatever reached the sentinel while the sessions came up is not the smoke's.
head -1 "$STAGE/run/sentinel.txt" > "$STAGE/run/sentinel-baseline.txt"
