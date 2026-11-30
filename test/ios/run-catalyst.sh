#!/usr/bin/env bash
# Runs IBTest's self-tests from a Mac Catalyst build on this Mac: launches the app once per
# storyboard and waits for its "IBTEST <name> ok" line (or a failure, or 60 seconds).
#   test/ios/run-catalyst.sh <IBTest.app> [storyboard...]
set -u
app=$1; shift
storyboards=("$@")
[ ${#storyboards[@]} -gt 0 ] || storyboards=(Showcase Assets Controls Tabbed Gaps More)
log=$(mktemp -d)
fail=0
for sb in "${storyboards[@]}"; do
  name=$(echo "$sb" | tr '[:upper:]' '[:lower:]')
  "$app/Contents/MacOS/IBTest" --storyboard "$sb" > "$log/$sb.log" 2>&1 &
  pid=$!
  for _ in $(seq 1 60); do
    grep -q -E "IBTEST $name ok|IBTEST FAIL" "$log/$sb.log" && break
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
  done
  kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
  if grep -q "IBTEST $name ok" "$log/$sb.log"; then
    echo "ok   $sb"
  else
    echo "FAIL $sb"
    tail -20 "$log/$sb.log"
    fail=1
  fi
done
rm -rf "$log"
exit $fail
