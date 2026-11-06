#!/usr/bin/env bash
# Runs every live E2E script one after another: the first waits for 10 min of user idle (IDLE_SEC to change it), the
# rest follow right away (15 s idle each); the headless bridge test last. Ends by listing any Notepad, terminal or test
# Edge window and test browser profile left (there should be none: each script closes what it opened, also when interrupted).
# Stop a waiting run by killing its `uca dev waitidle` process only, never a script mid-test.
# Usage: tests/e2e/run-all.sh [path-to-uca.exe] > log 2>&1   (run it in the background)
U="${1:-$(cygpath -u "$LOCALAPPDATA")/UCA/bin/uca.exe}"
cd "$(dirname "$0")/../.." || exit 1
first="${IDLE_SEC:-600}"
for t in notepad-save notepad-menu notepad-menu-effects notepad-foreach notepad-workflow notepad-merge terminal-tail bridge-window; do
  echo "===== $t $(date +%T)"
  IDLE_SEC=$first bash "tests/e2e/$t.sh" "$U" 2>&1 | grep -vE '^\s*$' | tail -25
  first=15
done
# No window and no input: needs no idle user.
echo "===== bridge-headless $(date +%T)"
bash tests/e2e/bridge-headless.sh "$U" 2>&1 | grep -vE '^\s*$' | tail -8
echo "===== leftovers $(date +%T)"
"$U" dev list | grep -E '" (notepad|cmd|conhost|openconsole|windowsterminal)( |$)|"UCA (heavy page|chat fixture)' || echo "no Notepad, terminal or test Edge windows left"
T="$(cygpath -u "$LOCALAPPDATA")/Temp"
ls -d "$T"/uca-window-* "$T"/uca-headless-* 2>/dev/null || echo "no test browser profiles left"
