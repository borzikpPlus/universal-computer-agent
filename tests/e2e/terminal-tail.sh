#!/usr/bin/env bash
# E2E (P3.T6): observe of a terminal window shows its visible text as "~term" lines. Launches cmd (no arguments: no
# command runs), reads it, closes that window. Skipped while the user has any terminal open (a new tab could join
# their Windows Terminal window, and closing it would close theirs). Waits until the user is idle first.
# Usage: tests/e2e/terminal-tail.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
TERMS='" (cmd|conhost|openconsole|windowsterminal|powershell|pwsh)( |$)'

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
if "$U" dev list | grep -qE "$TERMS"; then echo "E2E SKIPPED: a terminal is open; the test leaves the user's windows alone"; exit 2; fi

# However the script ends from here (a failed step, Ctrl+C, a TERM from whoever stops the run): the window it opened closes.
W=""
cleanup() {
  [ -n "$W" ] && "$U" dev mcp act '{"action":"window","op":"close","target":"'"$W"'"}' >/dev/null 2>&1
  "$U" dev list | grep -qE "$TERMS" && echo "E2E CLEANUP: a terminal window is still open" || true
}
trap cleanup EXIT
trap 'exit 130' INT TERM

L="$("$U" dev mcp act '{"action":"launch","app":"cmd"}')"
W="$(grep -oE '^w[0-9]+ ' <<<"$L" | head -1 | tr -d ' ')"
if [ -z "$W" ]; then echo "$L"; echo "E2E TERMINAL FAIL: no window"; exit 1; fi
OUT="$("$U" dev mcp observe '{"target":"'"$W"'"}')"
echo "$OUT" | head -30
grep -q "^~term" <<<"$OUT" && grep -qiE "microsoft|корпорация|C:\\\\" <<<"$OUT" && echo "E2E TERMINAL OK" || echo "E2E TERMINAL FAIL"
