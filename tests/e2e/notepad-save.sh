#!/usr/bin/env bash
# E2E: launch Notepad, open a NEW tab through its button (Notepad restores old documents, and a Ctrl+N right after
# launch can be lost while it restores them), verify it is untitled, type ru/en text,
# Save As into a temp folder; then closes that tab and the window, and deletes the file (also when a step failed).
# Types only once the tab count went up by one (else the text could land in a restored tab of the user's), and
# deletes the file only when it holds the test's text. Waits until the user is idle first; skipped while the user
# has Notepad open.
# Usage: tests/e2e/notepad-save.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
. "$(dirname "$0")/notepad-lib.sh"
DIR_W="$(cygpath -w "$LOCALAPPDATA")\\Temp\\uca-e2e"
mkdir -p "$(cygpath -u "$DIR_W")"
FILE_W="$DIR_W\\note-$(date +%s).txt"
FILE_U="$(cygpath -u "$FILE_W")"
BASE="$(basename "$FILE_U")"
FILE_J="$(python -c 'import json,sys;print(json.dumps(sys.argv[1])[1:-1])' "$FILE_W")"
TEXT="Привет из UCA! Hello 123"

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
if [ "${#COUNTS[@]}" != 2 ] || [ "${COUNTS[1]}" != "$((COUNTS[0] + 1))" ]; then
  echo "$NEW"
  echo "E2E FAIL: the new tab did not open (tabs: ${COUNTS[*]:-?}); nothing typed"
  close_test_notepad
  exit 1
fi

# From here the front tab is the test's (the count went up by one): an interrupted run drops its text too.
CLEANUP_MARKER="$TEXT"
CLEANUP_TITLE="$BASE"
"$U" dev mcp run "$(cat <<EOF
{"steps":[
 {"action":"type","window":{"process":"notepad"},"text":"$TEXT\nВторая строка."},
 {"action":"key","window":{"process":"notepad"},"keys":"Ctrl+S"},
 {"wait":{"any":[{"window":{"title~":"Save"}},{"window":{"title~":"Сохран"}}]},"timeoutMs":6000},
 {"action":"set_value","query":{"role":"edit","name/":"File name|Имя файла"},"text":"$FILE_J"},
 {"action":"key","keys":"Enter"},
 {"wait":{"window":{"process":"notepad","title~":"$BASE"}},"timeoutMs":6000}
],"stopOnError":true}
EOF
)"
echo "--- file:"
cat "$FILE_U" 2>/dev/null && echo && echo "E2E OK" || echo "E2E FAIL: file not written"
close_test_notepad "$TEXT" "$BASE"
# Only the test's own file: its first line is the test text and nothing else is in it.
[ -f "$FILE_U" ] && [ "$(wc -l < "$FILE_U")" -le 1 ] && [ "$(head -1 "$FILE_U" | tr -d '\r')" = "$TEXT" ] && rm -f "$FILE_U"
