#!/usr/bin/env bash
# Shared by the Notepad E2E scripts (source it after setting U). A test runs only while the user has no Notepad open,
# so every Notepad window at its end is the test's own, and it closes all of them, also after a failed step: nobody
# has to clean up after a test.
# Notepad reopens the tabs of a closed window on its next start (and its launch reopens the user's old ones): the
# test's own tab is closed first; the window close then leaves any reopened tab of the user's to Notepad's own
# session store. Unsaved text is dropped only in a tab known to be the test's (its file name in the title, or its
# marker text in the editor); any other "save?" prompt is cancelled (the window then stays, and the script says so).

# A minimized window lists as `"title" notepad min` and a hidden one as `… hidden`, not with its rect.
notepad_windows() { "$U" dev list | grep -cE '" notepad( |$)'; }

require_no_notepad() {
  if [ "$(notepad_windows)" != "0" ]; then
    echo "E2E SKIPPED: Notepad is open; the test leaves the user's windows alone"
    exit 2
  fi
  # From here every Notepad window is the test's: closed however the script ends (a failed step, Ctrl+C, a TERM from
  # whoever stops the run). CLEANUP_MARKER / CLEANUP_TITLE: the test's tab, if it types into one.
  trap 'close_test_notepad "${CLEANUP_MARKER:-}" "${CLEANUP_TITLE:-}"' EXIT
  trap 'exit 130' INT TERM
}

# front_is_test MARKER [TITLE]: Notepad's front tab shows the test's file name or holds its marker text.
front_is_test() {
  [ -n "${2:-}" ] && "$U" dev list | grep -E '" notepad( |$)' | grep -qF "$2" && return 0
  "$U" dev mcp run '{"steps":[
 {"read":{"window":{"process":"notepad"},"query":{"role":"doc"}},"prop":"text","all":true,"show":true},
 {"read":{"window":{"process":"notepad"},"query":{"role":"edit"}},"prop":"text","all":true,"show":true}
],"stopOnError":false}' 2>/dev/null | grep -qF "$1"
}

# close_test_notepad [MARKER [TITLE]]: closes the test's tab (unsaved text dropped), then every Notepad window. Without
# a marker an untitled tab in front is the test's new, empty one (closed only when nothing in it asks to be saved).
close_test_notepad() {
  local i
  "$U" dev mcp act '{"action":"key","keys":"Escape","window":{"process":"notepad"}}' >/dev/null 2>&1
  if [ -n "${1:-}" ] && front_is_test "$1" "${2:-}"; then
    "$U" dev mcp run '{"steps":[
 {"action":"key","keys":"Ctrl+W","window":{"process":"notepad"}},
 {"if":{"exists":{"window":{"process":"notepad"},"role":"button","name/":"^(Не сохранять|Don.t save)$"}},"then":[
   {"action":"invoke","window":{"process":"notepad"},"query":{"role":"button","name/":"^(Не сохранять|Don.t save)$"}}],"waitMs":1500}
],"stopOnError":false}' >/dev/null
  fi
  local cancel='{"if":{"exists":{"window":{"process":"notepad"},"role":"button","name/":"^(Отмена|Cancel)$"}},"then":[
   {"action":"invoke","window":{"process":"notepad"},"query":{"role":"button","name/":"^(Отмена|Cancel)$"}}],"waitMs":1500}'
  local untitled='{"if":{"any":[{"window":{"process":"notepad","title~":"Без имени"}},{"window":{"process":"notepad","title~":"Untitled"}}]},"then":[
   {"action":"key","keys":"Ctrl+W","window":{"process":"notepad"}}]},'"$cancel"','
  for i in 1 2 3; do
    [ "$(notepad_windows)" = "0" ] && return 0
    "$U" dev mcp run '{"steps":['"$untitled"'
 {"if":{"window":{"process":"notepad"}},"then":[{"action":"window","op":"close","window":{"process":"notepad"}}]},'"$cancel"'
],"stopOnError":false}' >/dev/null
    untitled="" # once: a cancelled prompt means that tab is not the test's
  done
  [ "$(notepad_windows)" = "0" ] || echo "E2E CLEANUP: a Notepad window is still open (it asked to save something that is not the test's)"
}
