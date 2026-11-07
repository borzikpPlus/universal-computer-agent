#!/usr/bin/env bash
# Spike S22 (not in run-all): do background pattern calls steal the foreground less with AutoSetFocus = FALSE?
# Two fixture windows (tests/fixtures/s22-fixture.ps1, WinForms) show for about a minute, so it waits until the user
# is idle first. The bench closes them itself; this script checks that none is left.
# Usage: tests/e2e/s22-autosetfocus.sh [path-to-uca.exe] [trials]
set -u
U="${1:-$(cygpath -u "$LOCALAPPDATA")/UCA/bin/uca.exe}"
TRIALS="${2:-10}"
cd "$(dirname "$0")/../.." || exit 1
"$U" dev waitidle "${IDLE_SEC:-600}" "${MAX_WAIT_MIN:-120}" || exit 1
OUT="$("$U" dev autosetfocus tests/fixtures/s22-fixture.ps1 "$TRIALS" 2>&1)"
echo "$OUT"
sleep 1
LEFT="$("$U" dev mcp observe '{}' | grep -c 'UCA S22 ' || true)"
if [ "$LEFT" -gt 0 ]; then echo "S22 FAIL: $LEFT fixture window(s) left"; exit 1; fi
grep -q '^verdict: ' <<<"$OUT" && echo "S22 DONE" || { echo "S22 FAIL: no verdict"; exit 1; }
