#!/usr/bin/env bash
# macOS second-session spike, CI only: gives an agent account a GUI session of its own that is not on the console,
# with the computer helper serving it, while a second account sits on the console with a sentinel window that
# counts every event reaching the screen. Run as the runner user (passwordless sudo). Creates accounts, turns on
# Screen Sharing and logs accounts in: never run it on a Mac someone uses.
#
#   setup.sh <helper publish dir> <fixture binary> <sentinel binary> [<event-posting control binary> [<app profile>]]
#
# With an app profile (a Seatbelt profile, from the smoke's --desktop-app-profile) the fixture runs confined by it.
#
# Afterwards: the helper answers on $STAGE/run/helper.sock (connect as $AGENT, e.g. sudo -u $AGENT nc -U ...),
# the fixture runs in the agent's session, the sentinel in the console's, writing its count to $STAGE/run/sentinel.txt.
# With a control binary, touching $STAGE/run/trigger-<account> posts a key press and a click from that account's
# session (to the HID tap from the agent's, to the session tap from the console's).
set -uo pipefail
HELPER_DIR="${1:?helper publish dir}" FIXTURE="${2:?fixture binary}" SENTINEL="${3:?sentinel binary}" CONTROL="${4:-}" PROFILE="${5:-}"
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

# ---- accounts: standard users, Setup Assistant and the idle lock suppressed (as Offstage does)
for u in "$AGENT" "$CONSOLE"; do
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

# ---- every other account's home closed to the agent account, for every process it runs (the helper, Finder, a
# shell): an ACL entry that denies looking inside, which the kernel checks before the mode bits, so nothing below
# is reachable whatever its own permissions. Homes are drwxr-x--- with group staff, and every standard account
# is in staff, so without it the agent account reads whatever the owner left readable to the group or everyone.
say "close other homes to $AGENT"
for home in /Users/*; do
  case "$(basename "$home")" in "$AGENT"|Shared|Guest|.localized) continue ;; esac
  [ -d "$home" ] || continue
  sudo chmod +a "user:$AGENT deny list,search,readattr,readextattr,readsecurity" "$home" \
    && echo "   $home: $(ls -led "$home" | sed -n 2p | sed 's/^ *//')" || fail "could not close $home"
done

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
sudo rm -rf "$STAGE"; sudo mkdir -p "$STAGE/helper" "$STAGE/run"
sudo cp -R "$HELPER_DIR/." "$STAGE/helper/"
sudo cp "$FIXTURE" "$STAGE/hpd-ax-fixture"; sudo cp "$SENTINEL" "$STAGE/hpd-console-sentinel"
[ -z "$CONTROL" ] || sudo cp "$CONTROL" "$STAGE/hpd-post-events"
[ -z "$PROFILE" ] || sudo cp "$PROFILE" "$STAGE/desktop-app.sb"
sudo chmod -R a+rX "$STAGE"; sudo chmod 1777 "$STAGE/run"
for bin in "$STAGE/helper/hpd-computer-helper" ${CONTROL:+"$STAGE/hpd-post-events"}; do
  "$HERE/../macos-grant-accessibility.sh" "$bin" | grep -v '^---' || true
done
# tccd caches the database: a row written behind its back may or may not be seen (one run had the grant, the next
# did not). Restart every tccd, the system's and each session's, so the grants are read before anything asks.
sudo pkill -x tccd || true
sleep 2

# ---- LaunchAgents: the helper (one process per connection on a Unix socket only $AGENT can open, launchd's
# inetd mode) and the fixture in the agent's session; the sentinel in the console's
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
install_agent "$AGENT" dev.hpd.computer-helper "
<key>ProgramArguments</key><array><string>/bin/sh</string><string>-c</string><string>exec \"\$0\" 2>>$STAGE/run/helper.log</string><string>$STAGE/helper/hpd-computer-helper</string></array>
<key>Sockets</key><dict><key>Listener</key><dict><key>SockPathName</key><string>$STAGE/run/helper.sock</string><key>SockPathMode</key><integer>384</integer></dict></dict>
<key>inetdCompatibility</key><dict><key>Wait</key><false/></dict>"
if [ -n "$PROFILE" ]; then fixture_args="<string>/usr/bin/sandbox-exec</string><string>-f</string><string>$STAGE/desktop-app.sb</string><string>$STAGE/hpd-ax-fixture</string>"
else fixture_args="<string>$STAGE/hpd-ax-fixture</string>"; fi
install_agent "$AGENT" dev.hpd.fixture "
<key>ProgramArguments</key><array>$fixture_args</array><key>RunAtLoad</key><true/>
<key>StandardOutPath</key><string>$STAGE/run/fixture.log</string><key>StandardErrorPath</key><string>$STAGE/run/fixture.log</string>"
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

for _ in $(seq 1 30); do [ -S "$STAGE/run/helper.sock" ] && [ -s "$STAGE/run/sentinel.txt" ] && pgrep -u "$AGENT" -f hpd-ax-fixture >/dev/null && break; sleep 1; done
[ -S "$STAGE/run/helper.sock" ] || fail "launchd made no helper socket"
pgrep -u "$AGENT" -f hpd-ax-fixture >/dev/null || fail "the fixture is not running in $AGENT's session ($(cat "$STAGE/run/fixture.log" 2>/dev/null))"
[ -s "$STAGE/run/sentinel.txt" ] || fail "the console sentinel did not start ($(cat "$STAGE/run/sentinel.log" 2>/dev/null))"
say "ready: helper socket $(ls -l "$STAGE/run/helper.sock" | awk '{print $1, $3}'), fixture pid $(pgrep -u "$AGENT" -f hpd-ax-fixture | head -1), sentinel: $(head -1 "$STAGE/run/sentinel.txt") events"
diag
# The count now is the baseline: whatever reached the sentinel while the sessions came up is not the smoke's.
head -1 "$STAGE/run/sentinel.txt" > "$STAGE/run/sentinel-baseline.txt"
