// Closes a headless Chromium browser cleanly through its DevTools endpoint (Browser.close), so it leaves no helper
// process behind (Edge's identity_helper.exe outlives a killed browser and cannot be killed from outside).
//   node tests/e2e/cdp-close.mjs <user-data-dir>   (the browser was started with --remote-debugging-port=0)
// Exit code 0 when the browser acknowledged, 1 otherwise (the caller then kills it).
import { readFileSync } from "node:fs";
import { join } from "node:path";
try {
  const port = readFileSync(join(process.argv[2], "DevToolsActivePort"), "utf8").split("\n")[0].trim();
  const { webSocketDebuggerUrl } = await (await fetch(`http://127.0.0.1:${port}/json/version`)).json();
  const ws = new WebSocket(webSocketDebuggerUrl);
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; setTimeout(j, 3000); });
  const done = new Promise((r) => { ws.onmessage = r; ws.onclose = r; setTimeout(r, 3000); });
  ws.send(JSON.stringify({ id: 1, method: "Browser.close" }));
  await done;
  process.exit(0);
} catch { process.exit(1); }
