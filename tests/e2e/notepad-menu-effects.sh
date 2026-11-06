#!/usr/bin/env bash
# E2E: a real click on Notepad's File menu reports the menu it opened (its items) in the act's own result, so the
# agent needs no observe to pick an item. Closes the menu (Escape) and then the window.
# Waits until the user is idle first; skipped while the user has Notepad open.
# Usage: tests/e2e/notepad-menu-effects.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"
. "$(dirname "$0")/notepad-lib.sh"

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
require_no_notepad

OUT="$("$U" dev mcp \
  act '{"action":"launch","app":"notepad"}' \
  act '{"action":"click","query":{"role":"menuitem","name/":"^(Файл|File)$"},"method":"input"}' \
  act '{"action":"key","keys":"Escape"}')"
echo "$OUT"
grep -q "(new)" <<<"$OUT" && grep -Eq "Новая вкладка|New tab" <<<"$OUT" && echo "E2E MENU EFFECTS OK" || echo "E2E MENU EFFECTS FAIL"
close_test_notepad
