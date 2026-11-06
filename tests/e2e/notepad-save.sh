#!/usr/bin/env bash
# E2E: launch Notepad, open a NEW tab through its button (Notepad restores old documents, and a Ctrl+N right after
# launch can be lost while it restores them), verify it is untitled, type ru/en text,
# Save As into a temp folder; then closes that tab and the window, and deletes the file (also when a step failed).
# Waits until the user is idle first; skipped while the user has Notepad open.
# Usage: tests/e2e/notepad-save.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
. "$(dirname "$0")/notepad-lib.sh"
DIR_W="$(cygpath -w "$LOCALAPPDATA")\\Temp\\uca-e2e"
mkdir -p "$(cygpath -u "$DIR_W")"
FILE_W="$DIR_W\\note-$(date +%s).txt"
BASE="$(basename "$(cygpath -u "$FILE_W")")"
FILE_J="$(python -c 'import json,sys;print(json.dumps(sys.argv[1])[1:-1])' "$FILE_W")"

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
require_no_notepad

"$U" dev mcp run "$(cat <<EOF
{"steps":[
 {"action":"launch","app":"notepad"},
 {"action":"invoke","query":{"role":"button","name/":"Добавить новую вкладку|Add new tab|New tab"}},
 {"wait":{"any":[{"window":{"process":"notepad","title~":"Без имени"}},{"window":{"process":"notepad","title~":"Безымян"}},{"window":{"process":"notepad","title~":"Untitled"}}]},"timeoutMs":4000},
 {"action":"type","text":"Привет из UCA! Hello 123\nВторая строка."},
 {"action":"key","keys":"Ctrl+S"},
 {"wait":{"any":[{"window":{"title~":"Save"}},{"window":{"title~":"Сохран"}}]},"timeoutMs":6000},
 {"action":"set_value","query":{"role":"edit","name/":"File name|Имя файла"},"text":"$FILE_J"},
 {"action":"key","keys":"Enter"},
 {"wait":{"window":{"process":"notepad","title~":"$BASE"}},"timeoutMs":6000}
],"stopOnError":true}
EOF
)"
echo "--- file:"
cat "$(cygpath -u "$FILE_W")" 2>/dev/null && echo && echo "E2E OK" || echo "E2E FAIL: file not written"
close_test_notepad "Привет из UCA" "$BASE"
rm -f "$(cygpath -u "$FILE_W")"
