#!/usr/bin/env bash
# Spike S5 matrix (not in run-all): which changes arrive as signals UCA could wake on, per framework and window state.
# Three fixtures change by themselves every 2 s: WinForms (Win32 controls), WPF, and a page in Edge (Chromium, a
# throwaway profile without the extension). Each is logged by `uca dev signals` for SEC seconds in front, covered by a
# fixture window, and minimized. Windows show: it waits until the user is idle first; everything is closed at the end.
# Usage: tests/e2e/s5-matrix.sh [path-to-uca.exe] [seconds per state]
set -u
U="${1:-$(cygpath -u "$LOCALAPPDATA")/UCA/bin/uca.exe}"
SEC="${2:-30}"
cd "$(dirname "$0")/../.." || exit 1
EDGE="/c/Program Files (x86)/Microsoft/Edge/Application/msedge.exe"
FIX="$(cygpath -w "$PWD/tests/fixtures")"
PROFILE=""
cleanup() {
  # Only what this script started: the fixtures (by their titles in the command line) and the throwaway Edge.
  powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='powershell.exe'\" | Where-Object { \$_.CommandLine -match 'UCA S5 (winforms|wpf|cover)' } | ForEach-Object { [void](Invoke-CimMethod -InputObject \$_ -MethodName Terminate) }" 2>/dev/null
  if [ -n "$PROFILE" ]; then
    node tests/e2e/cdp-close.mjs "$(cygpath -w "$PROFILE")" 2>/dev/null
    sleep 1
    powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.Name -in @('msedge.exe','identity_helper.exe') -and \$_.CommandLine -match '$(basename "$PROFILE")' } | ForEach-Object { [void](Invoke-CimMethod -InputObject \$_ -MethodName Terminate) }" 2>/dev/null
    sleep 1
    rm -rf "$PROFILE"
  fi
}
trap cleanup EXIT
trap 'exit 130' INT TERM
if [ "${IDLE_SEC:-600}" -gt 0 ]; then "$U" dev waitidle "${IDLE_SEC:-600}" "${MAX_WAIT_MIN:-180}" || exit 1; fi

fixture() { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$FIX\$1" "${@:2}" >/dev/null 2>&1 & }
hwnd_of() { powershell -NoProfile -Command "\$h=(Get-Process | Where-Object { \$_.MainWindowTitle -like '$1' } | Select-Object -First 1).MainWindowHandle; if (\$h) { '0x{0:X}' -f [int64]\$h }" | tr -d '\r'; }
wait_hwnd() { local h=""; for _ in $(seq 60); do h="$(hwnd_of "$1")"; [ -n "$h" ] && break; sleep 0.5; done; echo "$h"; }
act_window() { "$U" dev mcp act "{\"action\":\"window\",\"op\":\"$1\",\"window\":{\"title~\":\"$2\"}}" >/dev/null 2>&1; }

fixture s22-fixture.ps1 -Title "UCA S5 winforms" -X 140 -Y 140 -TickMs 2000 -Seconds 1200
fixture s5-wpf.ps1 -Title "UCA S5 wpf" -X 140 -Y 140 -TickMs 2000 -Seconds 1200
fixture s22-fixture.ps1 -Title "UCA S5 cover" -Front -X 100 -Y 100 -W 760 -H 560 -Seconds 1200
PROFILE="$(mktemp -d "$(cygpath -u "$LOCALAPPDATA")/Temp/uca-s5-XXXX")"
"$EDGE" --user-data-dir="$(cygpath -w "$PROFILE")" --remote-debugging-port=0 --no-first-run --no-default-browser-check \
  --disable-background-networking --disable-sync --disable-component-update --no-service-autorun \
  --window-position=140,140 --window-size=600,420 "file:///$(cygpath -m "$PWD")/tests/web-fixtures/ticker.html" >/dev/null 2>&1 &

for target in "UCA S5 winforms" "UCA S5 wpf" "UCA S5 ticker*"; do
  H="$(wait_hwnd "$target")"
  if [ -z "$H" ]; then echo "===== $target: no window"; continue; fi
  echo "===== $target ($H)"
  name="${target%\*}"
  act_window restore "$name"; act_window activate "$name"
  echo "--- in front"; "$U" dev signals "$H" "$SEC" | tail -n +3
  act_window activate "UCA S5 cover"
  echo "--- covered"; "$U" dev signals "$H" "$SEC" | tail -n +3
  act_window minimize "$name"
  echo "--- minimized"; "$U" dev signals "$H" "$SEC" | tail -n +3
  act_window restore "$name"
done
echo "S5 MATRIX DONE"
