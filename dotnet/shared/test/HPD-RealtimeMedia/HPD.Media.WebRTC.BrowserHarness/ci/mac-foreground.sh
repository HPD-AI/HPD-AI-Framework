#!/bin/bash
# Runs a command on macOS with the priority of a program that someone uses: mac-foreground.sh COMMAND ARGS...
# What the GitHub runner service starts has the scheduling priority 20, below every ordinary program (31) and the system's helpers
# (37 to 46), and its children inherit that. A call would stand still whenever one of those is busy. launchd starts a job of its own
# instead, of the process type Interactive. The environment, the directory, the output and the exit code are the command's.
set -uo pipefail
umask 077
dir=$(mktemp -d)
label="ai.hpd.foreground.$$"
domain="gui/$(id -u)"
{
  export -p
  printf 'cd %q\n' "$PWD"
  printf '%q ' "$@"
  printf '> %q 2>&1\n' "$dir/log"
  printf 'echo $? > %q; mv %q %q\n' "$dir/code" "$dir/code" "$dir/exit"
} > "$dir/run.sh"
cat > "$dir/job.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>$label</string>
  <key>ProgramArguments</key><array><string>/bin/bash</string><string>$dir/run.sh</string></array>
  <key>ProcessType</key><string>Interactive</string>
  <key>RunAtLoad</key><true/>
</dict></plist>
PLIST
touch "$dir/log"
launchctl bootstrap "$domain" "$dir/job.plist" || { echo "launchd did not take the job"; exit 1; }
trap 'launchctl bootout "$domain/$label" 2>/dev/null; kill "$follow" 2>/dev/null; rm -rf "${dir:?}"' EXIT
tail -n +1 -f "$dir/log" & follow=$!
sleep 1
echo "priority and nice value of this shell: $(ps -o pri=,nice= -p $$); of the job: $(ps -Ao pri=,nice=,command= | grep -F "$dir/run.sh" | grep -v grep | head -1)"
while [ ! -f "$dir/exit" ]; do
  launchctl print "$domain/$label" 2>/dev/null | grep -q 'state = not running' && [ ! -f "$dir/exit" ] && { echo "the job ended without an exit code"; exit 1; }
  sleep 1
done
sleep 1
exit "$(cat "$dir/exit")"
