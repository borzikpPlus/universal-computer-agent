#!/usr/bin/env bash
# E2E: real mouse clicks (method:"input") through Notepad's menu: the click hit test must let clicks on the app's own
# menu and its popup through, and the burst must give the user's window back. Opens a new tab, closes only that tab.
# Waits until the user is idle first.
# Usage: tests/e2e/notepad-menu.sh [path-to-uca.exe]
set -u
U="${1:-src/Uca.Host/bin/Release/net10.0-windows10.0.26100.0/uca.exe}"

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1

OUT="$("$U" dev mcp run "$(cat <<'EOF'
{"steps":[
 {"action":"launch","app":"notepad"},
 {"action":"click","query":{"role":"menuitem","name/":"^(Файл|File)$"},"method":"input"},
 {"wait":{"exists":{"role":"menuitem","name/":"^(Новая вкладка|New tab)$"}},"timeoutMs":3000},
 {"action":"click","query":{"role":"menuitem","name/":"^(Новая вкладка|New tab)$"},"method":"input"},
 {"wait":{"any":[{"window":{"process":"notepad","title~":"Без имени"}},{"window":{"process":"notepad","title~":"Untitled"}}]},"timeoutMs":4000},
 {"action":"key","keys":"Ctrl+W"}
],"stopOnError":true}
EOF
)")"
echo "$OUT"
grep -q "^run ok" <<<"$OUT" && echo "E2E MENU OK" || echo "E2E MENU FAIL"
