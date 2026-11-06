// Runs tests/web-fixtures/*-test.js against their fixtures in a headless Chromium (no window on screen), no npm deps.
//   node tests/web-fixtures/run-headless.mjs [browser.exe] [test.js ...]
// Serves the repo on 127.0.0.1 (random port), starts the browser with --headless=new and a throwaway profile, and
// evaluates each test function (an async arrow, see content-test.js) in its fixture page via the DevTools protocol.
// Prints OK or the failures per test; exit code 1 when any failed. The browser and its profile are removed at the end.
import { createServer } from "node:http";
import { readFile, mkdtemp, rm } from "node:fs/promises";
import { existsSync, readFileSync } from "node:fs";
import { spawn } from "node:child_process";
import { tmpdir } from "node:os";
import { join, resolve, extname, dirname, basename } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, "..", "..");
const args = process.argv.slice(2);
const exe = args.find((a) => a.toLowerCase().endsWith(".exe")) ?? [
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
].find(existsSync);
const tests = args.filter((a) => a.endsWith(".js"));
if (tests.length === 0) tests.push(join(here, "content-test.js"));
if (!exe) { console.error("no Chrome or Edge found"); process.exit(2); }

const types = { ".html": "text/html", ".js": "text/javascript", ".json": "application/json", ".css": "text/css" };
const server = createServer(async (req, res) => {
  try {
    const path = resolve(repo, "." + decodeURIComponent(new URL(req.url, "http://x").pathname));
    if (!path.startsWith(repo)) throw new Error("outside the repo");
    const data = await readFile(path);
    res.writeHead(200, { "content-type": types[extname(path)] ?? "application/octet-stream" });
    res.end(data);
  } catch { if (!res.headersSent) res.writeHead(404); res.end(); }
});
await new Promise((r) => server.listen(0, "127.0.0.1", r));
const base = `http://127.0.0.1:${server.address().port}`;

const profile = await mkdtemp(join(tmpdir(), "uca-headless-"));
const browser = spawn(exe, ["--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`, "--no-first-run",
  "--no-default-browser-check", "--disable-extensions", "--disable-gpu", "about:blank"], { stdio: "ignore" });
// A crash of this script must not leave the browser running.
process.on("exit", () => { try { browser.kill(); } catch { } });

let failed = 0;
try {
  const portFile = join(profile, "DevToolsActivePort");
  for (let i = 0; i < 100 && !existsSync(portFile); i++) await new Promise((r) => setTimeout(r, 100));
  const port = readFileSync(portFile, "utf8").split("\n")[0].trim();
  const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
  const page = targets.find((t) => t.type === "page");
  const ws = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  let next = 1;
  const waiting = new Map();
  const events = [];
  ws.onmessage = (m) => {
    const msg = JSON.parse(m.data);
    if (msg.id && waiting.has(msg.id)) { waiting.get(msg.id)(msg); waiting.delete(msg.id); }
    else if (msg.method) events.push(msg.method);
  };
  const call = (method, params = {}) => new Promise((r) => { const id = next++; waiting.set(id, r); ws.send(JSON.stringify({ id, method, params })); });
  await call("Page.enable");
  for (const test of tests) {
    // Each test names its fixture in a "// fixture: name.html" line; content-test.js uses form.html.
    const src = await readFile(resolve(test), "utf8");
    const fixture = (src.match(/\/\/ fixture: (\S+)/) ?? [, "form.html"])[1];
    events.length = 0;
    await call("Page.navigate", { url: `${base}/tests/web-fixtures/${fixture}` });
    for (let i = 0; i < 100 && !events.includes("Page.loadEventFired"); i++) await new Promise((r) => setTimeout(r, 50));
    const body = src.replace(/^\s*\/\/.*$/gm, "").trim();
    const r = await call("Runtime.evaluate", { expression: `(${body})()`, awaitPromise: true, returnByValue: true, timeout: 30000 });
    const value = r.result?.result?.value;
    const ok = value === "OK";
    if (!ok) failed++;
    console.log(`${basename(test)}: ${ok ? "OK" : JSON.stringify(value ?? r.result?.exceptionDetails ?? r)}`);
  }
  ws.close();
} finally {
  browser.kill();
  server.close();
  await new Promise((r) => setTimeout(r, 500));
  await rm(profile, { recursive: true, force: true }).catch(() => {});
}
process.exit(failed ? 1 : 0);
