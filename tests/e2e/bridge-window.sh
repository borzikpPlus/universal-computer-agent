#!/usr/bin/env bash
# E2E of P3.T7 on a real browser window: an Edge window of a throwaway profile (the installed extension loaded, no
# background services) shows a heavy fixture page. observe of that window reads through UI Automation only Edge's own
# UI and appends the page as the extension reads it; the same window read whole (full:true) is the yardstick.
# Checks: the header, then the tab's page lines and no page lines read through UI Automation; the journal says
# strategy "chrome" and its read is faster than the whole one; a later page (offset) does not say "no accessible
# elements"; an action on Edge's own UI (Refresh, through UI Automation) does not list the page as its effect.
# P3.T10c: "\n" in text typed into a page element arrives as a real (trusted) Enter, each one (chat fixture).
# No burst of the test flashes the taskbar button of a window UCA worked with (journal flash_ours).
# The window shows for the test's few seconds: it waits until the user is idle first. Edge, its profile and the
# fixture server are removed at the end, also on failure.
# Usage: tests/e2e/bridge-window.sh [path-to-uca.exe]
set -u
U="${1:-$(cygpath -u "$LOCALAPPDATA")/UCA/bin/uca.exe}"
cd "$(dirname "$0")/../.." || exit 1
EDGE="/c/Program Files (x86)/Microsoft/Edge/Application/msedge.exe"
EXT="$(cygpath -w "$(cygpath -u "$LOCALAPPDATA")/UCA/bin/extension")"
TITLE="UCA heavy page"
BPID="" SPID="" PROFILE="" LOG=""

cleanup() {
  [ -z "$PROFILE" ] && return
  # Closed through its DevTools endpoint first: a killed Edge leaves an identity_helper.exe nobody can end.
  if [ -n "$BPID" ] && node tests/e2e/cdp-close.mjs "$(cygpath -w "$PROFILE")" 2>/dev/null; then
    for _ in $(seq 50); do "$U" dev mcp observe '{}' | grep -qE "^${W:-none} " || break; sleep 0.1; done
  fi
  [ -n "$BPID" ] && kill "$BPID" 2>/dev/null
  [ -n "$SPID" ] && kill "$SPID" 2>/dev/null
  # (WMI Terminate: Stop-Process cannot end identity_helper.exe.)
  powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.Name -in @('msedge.exe','identity_helper.exe') -and \$_.CommandLine -match '$(basename "$PROFILE")' } | ForEach-Object { [void](Invoke-CimMethod -InputObject \$_ -MethodName Terminate) }" 2>/dev/null
  sleep 1
  rm -rf "$PROFILE" "$LOG"
}

"$U" dev waitidle "${IDLE_SEC:-45}" "${MAX_WAIT_MIN:-120}" || exit 1
# The day's journal once the wait is over (it can last past midnight), and its lines from before this test.
JOURNAL="$(cygpath -u "$LOCALAPPDATA")/UCA/journal/$(date +%F).jsonl"
J0="$({ wc -l < "$JOURNAL"; } 2>/dev/null || echo 0)"
PROFILE="$(mktemp -d "$(cygpath -u "$LOCALAPPDATA")/Temp/uca-window-XXXX")"
LOG="$PROFILE.server.log"
trap cleanup EXIT
trap 'exit 130' INT TERM

python -u -m http.server 0 --bind 127.0.0.1 > "$LOG" 2>&1 & SPID=$!
for _ in $(seq 50); do PORT="$(grep -oE 'port [0-9]+' "$LOG" | grep -oE '[0-9]+')"; [ -n "$PORT" ] && break; sleep 0.1; done
[ -n "${PORT:-}" ] || { echo "E2E WINDOW FAIL: no fixture server"; exit 1; }

"$EDGE" --remote-debugging-port=0 --user-data-dir="$(cygpath -w "$PROFILE")" --no-first-run --no-default-browser-check \
  --disable-background-networking --disable-sync --disable-component-update --no-service-autorun \
  --disable-features=msEdgeSignInPromo,msImplicitSignin,msWebAppDomainScopedIdentity \
  --window-position=80,80 --window-size=1280,900 \
  --load-extension="$EXT" --disable-extensions-except="$EXT" "http://127.0.0.1:$PORT/tests/web-fixtures/heavy.html" >/dev/null 2>&1 & BPID=$!

# The window (the daemon's id: `dev list` numbers windows on its own), and its tab in the extension's list. The
# desktop observe lists both; it reads no window.
W="" TAB=""
for _ in $(seq 60); do
  DESK="$("$U" dev mcp observe '{}')"
  W="$(grep -E "^w[0-9]+ app +\"$TITLE" <<<"$DESK" | grep -oE '^w[0-9]+' | head -1)"
  TAB="$(grep -E "^t[0-9]+ msedge \"$TITLE\"" <<<"$DESK" | grep -oE '^t[0-9]+' | head -1)"
  [ -n "$W" ] && [ -n "$TAB" ] && break
  sleep 0.5
done
[ -n "$W" ] && [ -n "$TAB" ] || { "$U" doctor | head -4; echo "E2E WINDOW FAIL: no window ($W) or no extension tab ($TAB) for the fixture"; exit 1; }
sleep 2.5 # past the snapshot cache's 2 s: every read below is live
fails=()

step_of() { grep '"kind":"step"' "$JOURNAL" | grep '"tool":"observe"' | grep "\"target\":\"$W\"" | tail -1; }
field() { grep -oE "\"$1\":(\"[a-z]+\"|[0-9]+)" <<<"$2" | head -1 | cut -d: -f2 | tr -d '"'; }

# The default observe: Edge's own UI through UI Automation, the page from the extension.
best_chrome=999999
for i in 1 2 3; do
  OBS="$("$U" dev mcp observe "{\"target\":\"$W\"}")"
  E="$(step_of)"
  [ "$(field strategy "$E")" = "chrome" ] || fails+=("observe $W #$i: strategy $(field strategy "$E"), not chrome")
  ms="$(field snapshot_ms "$E")"; [ -n "$ms" ] && [ "$ms" -lt "$best_chrome" ] && best_chrome=$ms
  nodes_chrome="$(field nodes "$E")"
done
UI="$(sed -n '/⟦untrusted:ui⟧/,/⟦\/untrusted⟧/p' <<<"$OBS")"
WEB="$(sed -n '/⟦untrusted:web⟧/,/⟦\/untrusted⟧/p' <<<"$OBS")"
grep -q '^tabs: ' <<<"$UI" || fails+=("no tabs line in the header")
grep -qE ' url ".*heavy\.html' <<<"$UI" || fails+=("no address line in the header")
grep -q 'Heavy item' <<<"$UI" && fails+=("page lines read through UI Automation")
grep -qE "^$TAB msedge \"$TITLE\"" <<<"$OBS" || fails+=("the tab line of $TAB is not appended")
grep -q 'Heavy item 1"' <<<"$WEB" || fails+=("the page lines from the extension are missing")
grep -q 'page content: observe' <<<"$OBS" && fails+=("the page was not read through the extension")
echo "$OBS" | head -8

# A later page: the page continues from the extension; no "no accessible elements" for the header's part.
OFF="$("$U" dev mcp observe "{\"target\":\"$W\",\"offset\":40}")"
grep -q 'no accessible elements' <<<"$OFF" && fails+=("offset:40 says no accessible elements")
grep -q 'Heavy item' <<<"$OFF" || fails+=("offset:40 shows no page lines")

# The yardstick: the whole window through UI Automation, once Chromium built the page's tree for it (it does so only
# after a client asks into the page: the first whole reads show the browser's UI alone).
best_full=999999 nodes_full=0
for i in $(seq 8); do
  "$U" dev mcp observe "{\"target\":\"$W\",\"full\":true,\"max\":5}" >/dev/null
  E="$(step_of)"
  n="$(field nodes "$E")"; ms="$(field snapshot_ms "$E")"
  if [ "${n:-0}" -ge 1000 ]; then
    nodes_full=$n
    [ -n "$ms" ] && [ "$ms" -lt "$best_full" ] && best_full=$ms
    [ "$i" -ge 3 ] && break
  else sleep 0.5; fi
done
echo "bench: chrome ${best_chrome} ms (${nodes_chrome:-?} nodes), whole window ${best_full} ms (${nodes_full} nodes)"
if [ "$nodes_full" -ge 1000 ]; then
  [ "$best_chrome" -lt "$best_full" ] || fails+=("the chrome read (${best_chrome} ms) is not faster than the whole one (${best_full} ms)")
else echo "bench: the page never showed in a whole UI Automation read; nothing to compare"; fi

# An action on Edge's own UI after a page-less read: its effects are its surroundings, never the page as "added".
"$U" dev mcp observe "{\"target\":\"$W\"}" >/dev/null
ACT="$("$U" dev mcp act "{\"action\":\"invoke\",\"target\":\"$W\",\"query\":{\"role\":\"button\",\"name/\":\"^(Reload|Refresh|Обновить)\"}}")"
echo "$ACT" | head -4
grep -qE '^ok ' <<<"$ACT" || fails+=("invoke of Refresh failed")
grep -q 'Heavy item' <<<"$ACT" && fails+=("the Refresh effects list page lines")

# P3.T10c: "\n" typed into a page element is a real Enter (the fixture sends on a trusted keydown only), each one.
"$U" dev mcp act "{\"action\":\"navigate\",\"target\":\"$TAB\",\"url\":\"http://127.0.0.1:$PORT/tests/web-fixtures/chat.html\"}" | head -1
TYPE="$("$U" dev mcp act "{\"action\":\"type\",\"target\":\"$TAB\",\"query\":{\"name\":\"Message\"},\"text\":\"line one\\nline two\\n\"}")"
echo "$TYPE" | head -3
grep -qE '^ok type .*via=dom\+enter' <<<"$TYPE" || fails+=("type with \\n did not go through dom+enter")
LOGTXT="$("$U" dev mcp observe "{\"target\":\"$TAB\",\"text\":true}")"
grep -q 'sent (trusted): line one' <<<"$LOGTXT" && grep -q 'sent (trusted): line two' <<<"$LOGTXT" \
  || { echo "$LOGTXT" | head -8; fails+=("the page did not get two trusted Enters"); }
grep -q 'ignored an untrusted Enter' <<<"$LOGTXT" && fails+=("an Enter reached the page untrusted")
# An Enter that would submit a form through its "Pay now" button is refused before anything is typed.
PAY="$("$U" dev mcp act "{\"action\":\"type\",\"target\":\"$TAB\",\"query\":{\"name\":\"Amount\"},\"text\":\"500\\n\"}" 2>&1)"
echo "$PAY" | head -2
grep -q 'submits its form through the button "Pay now"' <<<"$PAY" || fails+=("type 500\\n into the pay form was not refused")
"$U" dev mcp observe "{\"target\":\"$TAB\",\"text\":true}" | grep -q 'paid' && fails+=("the pay form was submitted")
# The same through UI Automation (a w-ref of the window the extension shows): the form's button is asked of the tab.
# (One call: a ref from another session's observe is refused.)
PAYW="$("$U" dev mcp act "{\"action\":\"type\",\"target\":\"$W\",\"query\":{\"role\":\"edit\",\"name\":\"Amount\"},\"text\":\"500\\n\"}" 2>&1)"
echo "$PAYW" | grep -E '^(ok|ERR)' | head -1
if grep -q 'TARGET_NOT_FOUND' <<<"$PAYW"; then echo "skipped: the page's Amount field is not in UI Automation (Chromium has not built the page tree)"
else
  grep -q 'submits its form through the button "Pay now"' <<<"$PAYW" || fails+=("type 500\\n into $W's Amount (UI Automation) was not refused")
  "$U" dev mcp observe "{\"target\":\"$TAB\",\"text\":true}" | grep -q 'paid' && fails+=("the pay form was submitted through UI Automation")
fi

# P3.T10e: a tab UCA opens lives in a browser window of its own, made minimized. Real input there (5 rounds) leaves
# the other window's tab active and untouched, and the agent window minimized again. Both show a page of the same
# title: the agent window is told apart by its handle, not by its title.
OPEN="$("$U" dev mcp act "{\"action\":\"tab\",\"op\":\"open\",\"browser\":\"msedge\",\"url\":\"http://127.0.0.1:$PORT/tests/web-fixtures/chat.html?agent\"}")"
echo "$OPEN" | head -3
AT="$(grep -E '^t[0-9]+ msedge .* agent$' <<<"$OPEN" | grep -oE '^t[0-9]+' | head -1)"
AW="$("$U" dev mcp observe '{}' | grep -E '^w[0-9]+ app +"UCA chat fixture.*" msedge min' | grep -vE "^$W " | grep -oE '^w[0-9]+' | head -1)"
if [ -z "$AT" ] || [ -z "$AW" ]; then fails+=("the agent tab ($AT) or its minimized window ($AW) is missing")
else
  for i in 1 2 3 4 5; do
    R="$("$U" dev mcp act "{\"action\":\"type\",\"target\":\"$AT\",\"query\":{\"name\":\"Message\"},\"text\":\"round $i\\n\"}")"
    grep -qE '^ok type .*via=dom\+enter' <<<"$R" || { echo "$R" | head -2; fails+=("round $i: type into the agent tab failed"); break; }
    DESK="$("$U" dev mcp observe '{"tabs":true}')"
    grep -qE "^$AW .* min" <<<"$DESK" || fails+=("round $i: the agent window $AW is not minimized again")
    grep -qE "^$TAB .* active" <<<"$DESK" || fails+=("round $i: the other window's tab $TAB is no longer active")
  done
  AGT="$("$U" dev mcp observe "{\"target\":\"$AT\",\"text\":true}")"
  for i in 1 2 3 4 5; do grep -q "sent (trusted): round $i" <<<"$AGT" || fails+=("the agent tab did not get round $i"); done
  "$U" dev mcp observe "{\"target\":\"$TAB\",\"text\":true}" | grep -q 'round' && fails+=("keys of the agent's rounds reached the other window's page")
fi

# The roadmap's "UCA-caused taskbar flashes = 0". tabs.activate in a burst does not ask the browser for the window's
# focus: Edge's own request, refused while another app is in front, would flash its button. (A notification flash of
# the app that was in front when the test began counts too: UCA gave the focus back to it.)
FLASH="$(tail -n +$((J0 + 1)) "$JOURNAL" | grep -cE '"flash_ours":[1-9]')"
echo "flashes: $FLASH burst steps flashed a window UCA worked with"
[ "$FLASH" -eq 0 ] || fails+=("$FLASH burst steps flashed the taskbar button of a window UCA worked with (flash_ours)")

if [ ${#fails[@]} -eq 0 ]; then echo "E2E WINDOW OK"; else printf 'E2E WINDOW FAIL: %s\n' "${fails[@]}"; fi
