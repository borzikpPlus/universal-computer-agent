#!/usr/bin/env bash
# E2E (P1.T11): a run that used a session window ref is saved as a workflow that names the window by process/class
# instead (refs mean nothing after a restart), and the saved workflow replays. Read-only in Notepad; deletes the test
# workflow and closes the window at the end (also when a step failed).
# Waits until the user is idle first; skipped while the user has Notepad open.
# Usage: tests/e2e/notepad-workflow.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
. "$(dirname "$0")/notepad-lib.sh"
WF="e2e-locator-$$"

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
require_no_notepad

L="$("$U" dev mcp act '{"action":"launch","app":"notepad"}')"
W="$(grep -oE '\bw[0-9]+\b' <<<"$L" | head -1)"
echo "launched: $W"
OUT="$("$U" dev mcp \
  run '{"steps":[{"read":{"target":"'"$W"'","query":{"role":"menuitem","name/":"^(Файл|File)$"}},"prop":"name","as":"m"}]}' \
  workflow '{"op":"save","name":"'"$WF"'","fromLastRun":true}' \
  workflow '{"op":"get","name":"'"$WF"'"}' \
  workflow '{"op":"run","name":"'"$WF"'"}' \
  workflow '{"op":"delete","name":"'"$WF"'"}')"
echo "$OUT"
grep -q "1 ref(s) saved as window/element selectors" <<<"$OUT" && grep -q '"process":"notepad"' <<<"$OUT" \
  && ! grep -q "\"target\":\"$W\"" <<<"$OUT" && grep -q "workflow $WF ok" <<<"$OUT" \
  && echo "E2E WORKFLOW OK" || echo "E2E WORKFLOW FAIL"
close_test_notepad
