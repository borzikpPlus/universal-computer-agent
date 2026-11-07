#!/usr/bin/env bash
# E2E of the browser bridge without any window: a headless Edge (throwaway profile) loads the installed extension,
# which attaches to the running daemon through the registered native host. Checks: `uca doctor` says connected;
# a tab's page shows a cross-origin frame through its own script and a click inside it lands (P3.T10d); a wait on a tab wakes on the page's DOM change
# (P3.T10b: the journal says the wake was an event). Nothing is shown on screen and no input is sent, so it needs no
# idle user. The browser, its profile and the fixture server are removed at the end, also on failure.
# Usage: tests/e2e/bridge-headless.sh [path-to-uca.exe]
set -u
U="${1:-$(cygpath -u "$LOCALAPPDATA")/UCA/bin/uca.exe}"
cd "$(dirname "$0")/../.." || exit 1
EDGE="/c/Program Files (x86)/Microsoft/Edge/Application/msedge.exe"
EXT="$(cygpath -w "$(cygpath -u "$LOCALAPPDATA")/UCA/bin/extension")"
JOURNAL="$(cygpath -u "$LOCALAPPDATA")/UCA/journal/$(date +%F).jsonl"
PROFILE="$(mktemp -d "$(cygpath -u "$LOCALAPPDATA")/Temp/uca-headless-XXXX")"
LOG="$PROFILE.server.log"
BPID="" SPID=""

cleanup() {
  # Closed through its DevTools endpoint first: a killed Edge leaves an identity_helper.exe nobody can end.
  if [ -n "$BPID" ] && node tests/e2e/cdp-close.mjs "$(cygpath -w "$PROFILE")" 2>/dev/null; then
    for _ in $(seq 30); do kill -0 "$BPID" 2>/dev/null || break; sleep 0.1; done
  fi
  [ -n "$BPID" ] && kill "$BPID" 2>/dev/null
  [ -n "$SPID" ] && kill "$SPID" 2>/dev/null
  # Edge's helper processes of this profile, if any outlived the browser process.
  # (WMI Terminate: Stop-Process cannot end identity_helper.exe.)
  powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.Name -in @('msedge.exe','identity_helper.exe') -and \$_.CommandLine -match '$(basename "$PROFILE")' } | ForEach-Object { [void](Invoke-CimMethod -InputObject \$_ -MethodName Terminate) }" 2>/dev/null
  sleep 1
  rm -rf "$PROFILE" "$LOG"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

python -u -m http.server 0 --bind 127.0.0.1 > "$LOG" 2>&1 & SPID=$!
for _ in $(seq 50); do PORT="$(grep -oE 'port [0-9]+' "$LOG" | grep -oE '[0-9]+')"; [ -n "$PORT" ] && break; sleep 0.1; done
[ -n "${PORT:-}" ] || { echo "E2E BRIDGE FAIL: no fixture server"; exit 1; }
BASE="http://127.0.0.1:$PORT/tests/web-fixtures"

# No background services; closed through DevTools at the end (cleanup).
"$EDGE" --headless=new --remote-debugging-port=0 --user-data-dir="$(cygpath -w "$PROFILE")" --no-first-run --no-default-browser-check --disable-gpu \
  --disable-background-networking --disable-sync --disable-component-update --no-service-autorun \
  --disable-features=msEdgeSignInPromo,msImplicitSignin,msWebAppDomainScopedIdentity \
  --load-extension="$EXT" --disable-extensions-except="$EXT" about:blank >/dev/null 2>&1 & BPID=$!
fails=()
for _ in $(seq 30); do "$U" doctor 2>/dev/null | grep -q '^msedge: connected$' && break; sleep 0.5; done
"$U" doctor | head -4
"$U" doctor | grep -q '^msedge: connected$' || fails+=("doctor: msedge not connected")

# Always in the test's own Edge: another browser with the extension (the user's Firefox) may be connected too.
open_tab() { "$U" dev mcp act "{\"action\":\"tab\",\"op\":\"open\",\"browser\":\"msedge\",\"url\":\"$1\"}" | grep -oE '^t[0-9]+' | head -1; }

# P3.T10d: a cross-origin frame is listed, not skipped.
TF="$(open_tab "$BASE/form.html")"
if [ -n "$TF" ]; then
  OBS="$("$U" dev mcp observe "{\"target\":\"$TF\"}")"
  # Its own script reads it (ids from 1000000 up), in place of the not-readable line; a click there lands.
  FE="$(grep -A3 -E '^frame "localhost:[0-9]+":$' <<<"$OBS" | grep -oE 'e[0-9]{7,} button "Inside another origin"' | grep -oE '^e[0-9]+')"
  if [ -n "$FE" ]; then
    "$U" dev mcp act "{\"action\":\"click\",\"target\":\"$TF.$FE\"}" | grep -E '^ok ' | head -1
    "$U" dev mcp observe "{\"target\":\"$TF\"}" | grep -q 'button "Clicked inside"' || fails+=("click on $TF.$FE inside the frame did not land")
  else echo "$OBS" | head -30; fails+=("observe $TF: the cross-origin frame's button is not listed"); fi
  # P3.T10c: expand of a section already open clicks nothing (it would close it).
  EX="$("$U" dev mcp act "{\"action\":\"expand\",\"target\":\"$TF\",\"query\":{\"role\":\"button\",\"name\":\"Section\"}}")"
  grep -q "already expanded: nothing clicked" <<<"$EX" || { echo "$EX" | head -5; fails+=("expand of an open section was not a no-op"); }
  "$U" dev mcp act "{\"action\":\"tab\",\"op\":\"close\",\"target\":\"$TF\"}" >/dev/null
else fails+=("tab open form.html"); fi

# P3.T10b: the wait wakes on the DOM change (the button appears 1.5 s after load).
TL="$(open_tab "$BASE/late.html")"
if [ -n "$TL" ]; then
  W="$("$U" dev mcp wait "{\"until\":{\"exists\":{\"window\":\"$TL\",\"role\":\"button\",\"name\":\"Late\"}},\"timeoutMs\":8000}")"
  echo "$W" | head -5
  ENTRY="$(grep '"kind":"call"' "$JOURNAL" | grep '"tool":"wait"' | tail -1)"
  echo "journal: $(grep -oE '"(checks|wakes_event|wakes_poll|wakes_dom|wake)":("[a-z]+"|[0-9]+)' <<<"$ENTRY" | tr '\n' ' ')"
  grep -qE '"ok":true' <<<"$ENTRY" || fails+=("wait on $TL did not succeed")
  grep -q '"wake":"dom"' <<<"$ENTRY" || fails+=("wait on $TL was not woken by the page's DOM change")
  "$U" dev mcp act "{\"action\":\"tab\",\"op\":\"close\",\"target\":\"$TL\"}" >/dev/null
else fails+=("tab open late.html"); fi

# A frame of another origin is watched too: a wait on a button it adds 1.5 s after load wakes on that change.
TF2="$(open_tab "$BASE/late-frame.html")"
if [ -n "$TF2" ]; then
  W2="$("$U" dev mcp wait "{\"until\":{\"exists\":{\"window\":\"$TF2\",\"role\":\"button\",\"name\":\"Late in frame\"}},\"timeoutMs\":8000}")"
  ENTRY="$(grep '"kind":"call"' "$JOURNAL" | grep '"tool":"wait"' | tail -1)"
  echo "frame wait journal: $(grep -oE '"(checks|wakes_dom|wake)":("[a-z]+"|[0-9]+)' <<<"$ENTRY" | tr '\n' ' ')"
  grep -qE '"ok":true' <<<"$ENTRY" || { echo "$W2" | head -3; fails+=("wait on the frame of $TF2 did not succeed"); }
  grep -q '"wake":"dom"' <<<"$ENTRY" || fails+=("wait on the frame of $TF2 was not woken by the frame's DOM change")
  "$U" dev mcp act "{\"action\":\"tab\",\"op\":\"close\",\"target\":\"$TF2\"}" >/dev/null
else fails+=("tab open late-frame.html"); fi

# Tab effects settle on the page's DOM signals: a result rendered 250 ms after the click is in the act's answer.
TS="$(open_tab "$BASE/spa.html")"
if [ -n "$TS" ]; then
  "$U" dev mcp observe "{\"target\":\"$TS\"}" >/dev/null # the baseline the effects diff against
  CL="$("$U" dev mcp act "{\"action\":\"click\",\"target\":\"$TS\",\"query\":{\"role\":\"button\",\"name\":\"Load\"}}")"
  grep -q 'Loaded item' <<<"$CL" || { echo "$CL" | head -8; fails+=("the click's effects in $TS miss what the page rendered 250 ms later"); }
  "$U" dev mcp act "{\"action\":\"tab\",\"op\":\"close\",\"target\":\"$TS\"}" >/dev/null
else fails+=("tab open spa.html"); fi

if [ ${#fails[@]} -eq 0 ]; then echo "E2E BRIDGE OK"; else printf 'E2E BRIDGE FAIL: %s\n' "${fails[@]}"; fi
