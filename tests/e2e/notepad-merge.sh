#!/usr/bin/env bash
# E2E (P2.T19): plan steps in one app share one burst. Launches Notepad, opens a NEW tab through its button (as
# notepad-save does: types only once the tab count went up by one), then runs type + key + key on that window by its
# ref in one plan and checks the journal: that call opened one burst and the other two steps joined it, and the text
# arrived. Closes the test's tab and the window at the end (also when a step failed). Skipped while the user has
# Notepad open; waits until the user is idle first.
# Usage: tests/e2e/notepad-merge.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
. "$(dirname "$0")/notepad-lib.sh"
TEXT="UCA merge test $(date +%s)"
JOURNAL="$(cygpath -u "$LOCALAPPDATA")/UCA/journal/$(date +%F).jsonl"

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
require_no_notepad

TABS='{"read":{"window":{"process":"notepad"},"query":{"role":"tabitem"}},"prop":"name","all":true,"as":"tabs"}'
NEW="$("$U" dev mcp run "$(cat <<EOF
{"steps":[
 {"action":"launch","app":"notepad"},
 $TABS,
 {"action":"invoke","window":{"process":"notepad"},"query":{"role":"button","name/":"Добавить новую вкладку|Add new tab|New tab"}},
 {"wait":{"any":[{"window":{"process":"notepad","title~":"Без имени"}},{"window":{"process":"notepad","title~":"Безымян"}},{"window":{"process":"notepad","title~":"Untitled"}}]},"timeoutMs":4000},
 $TABS
],"stopOnError":true}
EOF
)")"
COUNTS=($(grep -oE 'ok read [0-9]+ item' <<<"$NEW" | grep -oE '[0-9]+'))
WIN="$(grep -oE '^ *w[0-9]+ app ' <<<"$NEW" | head -1 | grep -oE 'w[0-9]+')"
if [ "${#COUNTS[@]}" != 2 ] || [ "${COUNTS[1]}" != "$((COUNTS[0] + 1))" ] || [ -z "$WIN" ]; then
  echo "$NEW"
  echo "E2E FAIL: the new tab did not open (tabs: ${COUNTS[*]:-?}, window: ${WIN:-?}); nothing typed"
  exit 1
fi

CLEANUP_MARKER="$TEXT"
OUT="$("$U" dev mcp run "$(cat <<EOF
{"steps":[
 {"action":"type","target":"$WIN","text":"$TEXT"},
 {"action":"key","target":"$WIN","keys":"Home"},
 {"action":"key","target":"$WIN","keys":"End"}
],"stopOnError":true}
EOF
)")"
echo "$OUT"
# The run's own call entry: the last one of tool run in today's journal.
ENTRY="$(grep '"kind":"call"' "$JOURNAL" | grep '"tool":"run"' | tail -1)"
FLIPS="$(grep -oE '"flips":[0-9]+' <<<"$ENTRY" | grep -oE '[0-9]+')"
MERGED="$(grep -oE '"merged":[0-9]+' <<<"$ENTRY" | grep -oE '[0-9]+')"
echo "journal: flips=${FLIPS:-?} merged=${MERGED:-?}"
if grep -q "^run ok 3/3" <<<"$OUT" && [ "${FLIPS:-}" = 1 ] && [ "${MERGED:-}" = 2 ] && front_is_test "$TEXT"; then
  echo "E2E MERGE OK"
else
  echo "E2E MERGE FAIL"
fi
