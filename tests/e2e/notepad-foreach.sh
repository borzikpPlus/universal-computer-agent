#!/usr/bin/env bash
# E2E: a plan's foreach runs its steps once per match with ${item} = that element's ref: reads the names of Notepad's
# top menu items in one run, read-only. Closes the window at the end (also when a step failed).
# Waits until the user is idle first; skipped while the user has Notepad open.
# Usage: tests/e2e/notepad-foreach.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
. "$(dirname "$0")/notepad-lib.sh"

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
require_no_notepad

OUT="$("$U" dev mcp run "$(cat <<'EOF'
{"steps":[
 {"action":"launch","app":"notepad"},
 {"foreach":{"window":{"process":"notepad"},"query":{"role":"menuitem"}},"max":3,"steps":[
   {"read":{"target":"${item}"},"prop":"name","show":true}]}
],"stopOnError":true}
EOF
)")"
echo "$OUT"
grep -q "^run ok" <<<"$OUT" && grep -q "foreach [1-3] item(s)" <<<"$OUT" && grep -Eq "Файл|File" <<<"$OUT" \
  && echo "E2E FOREACH OK" || echo "E2E FOREACH FAIL"
close_test_notepad
