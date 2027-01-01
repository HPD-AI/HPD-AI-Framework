#!/usr/bin/env bash
# Runs one live test of the browser harness, and ends it when it hangs, with what was running. For a CI step, whose own time limit gives no log.
#   eng/run-live-test.sh <part of the test's name>
set -u
cd "$(dirname "$0")/.."
export HPD_TEST_CHROME_HEADLESS_SHELL="${HPD_TEST_CHROME_HEADLESS_SHELL:-/opt/chrome-headless-shell/chrome-headless-shell}"
[ ! -x /Applications/Firefox.app/Contents/MacOS/firefox ] || export HPD_TEST_FIREFOX=/Applications/Firefox.app/Contents/MacOS/firefox
log=$(mktemp)
name=${1//\(/\\(}; name=${name//\)/\\)}
dotnet test test/HPD-Agent.Harness.Browser.Tests -f net10.0 --no-build --filter "DisplayName~$name" --logger "console;verbosity=detailed" > "$log" 2>&1 < /dev/null &
tests=$!
for _ in $(seq 75); do kill -0 $tests 2> /dev/null || break; sleep 1; done
if kill -0 $tests 2> /dev/null; then
    cat "$log"
    ps -axo pid,ppid,pgid,stat,etime,command | grep -iE "testhost|chrome|firefox|sandbox|/bin/sh" | grep -v grep | cut -c1-240
    pkill -9 -f testhost; pkill -9 -f chrome-headless; pkill -9 -i firefox; kill -9 $tests
    echo "::error::$1 did not end"
    exit 1
fi
cat "$log"
wait $tests
