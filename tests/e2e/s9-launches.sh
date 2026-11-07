#!/usr/bin/env bash
# Spike S9 (not in run-all): do apps launched from a background process (no burst, no hold) come in front by themselves,
# and where do their windows end up? A fixture "user" window stays in front; Notepad (skipped if the user has it open),
# Calculator, an Explorer folder window and a topmost-splash fixture are launched, each window closed again.
# Windows show: it waits until the user is idle first. With IDLE_SEC=0 and the user typing in the "UCA S9 front" window
# during the run, the "someone else's input last" case is measured too.
# Usage: tests/e2e/s9-launches.sh [path-to-uca.exe] [trials] [apps]
set -u
U="${1:-$(cygpath -u "$LOCALAPPDATA")/UCA/bin/uca.exe}"
TRIALS="${2:-5}"
APPS="${3:-notepad,calc,explorer,splash}"
cd "$(dirname "$0")/../.." || exit 1
if [ "${IDLE_SEC:-600}" -gt 0 ]; then "$U" dev waitidle "${IDLE_SEC:-600}" "${MAX_WAIT_MIN:-120}" || exit 1; fi
"$U" dev launches tests/fixtures/s22-fixture.ps1 "$TRIALS" "$APPS" 2>&1
sleep 1
LEFT="$("$U" dev mcp observe '{}' | grep -cE 'UCA S9 |uca-s9-folder' || true)"
if [ "$LEFT" -gt 0 ]; then echo "S9 FAIL: $LEFT window(s) left"; exit 1; fi
echo "S9 DONE"
