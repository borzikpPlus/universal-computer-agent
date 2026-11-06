// MCP protocol check of `uca mcp` as a generic client would see it (P5.T1: any MCP client), no windows: raw JSON-RPC over
// stdio, no SDK and nothing Claude-specific. Checks:
// - initialize answers each supported version with that version; an unknown newer one gets UnsupportedProtocolVersion
//   (-32022) with the supported list, so a client can fall back (MCP 2026-07-28, SEP-2575);
// - the 2026-07-28 path: server/discover, then tools/list with the per-request _meta;
// - tool input schemas use only keywords strict clients accept (type, description, required, enum, items, properties);
// - a read-only call (observe of the window list) answers with text. Window titles are never printed.
// Usage: node tests/mcp-protocol.mjs [path-to-uca.exe]
import { spawn } from "node:child_process";

const exe = process.argv[2] ?? `${process.env.LOCALAPPDATA}\\UCA\\bin\\uca.exe`;
const fails = [];
const check = (ok, what) => { if (!ok) fails.push(what); };

function connect() {
  const p = spawn(exe, ["mcp"], { stdio: ["pipe", "pipe", "inherit"] });
  let buf = "", id = 0;
  const waiting = new Map();
  p.stdout.on("data", d => {
    buf += d;
    for (let i; (i = buf.indexOf("\n")) >= 0;) {
      const line = buf.slice(0, i).trim();
      buf = buf.slice(i + 1);
      if (!line) continue;
      const m = JSON.parse(line);
      if (m.id != null && waiting.has(m.id)) { waiting.get(m.id)(m); waiting.delete(m.id); }
    }
  });
  const call = (method, params, ms = 15000) => new Promise((resolve, reject) => {
    const n = ++id;
    const t = setTimeout(() => { waiting.delete(n); reject(new Error(`${method}: no answer in ${ms} ms`)); }, ms);
    waiting.set(n, m => { clearTimeout(t); resolve(m); });
    p.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: n, method, params }) + "\n");
  });
  const notify = (method, params) => p.stdin.write(JSON.stringify({ jsonrpc: "2.0", method, params }) + "\n");
  const close = () => { p.stdin.end(); p.kill(); };
  return { call, notify, close };
}

const SCHEMA_KEYWORDS = new Set(["type", "description", "required", "enum", "items", "properties"]);
function keywords(schema, out = new Set()) {
  if (Array.isArray(schema)) { schema.forEach(s => keywords(s, out)); return out; }
  if (!schema || typeof schema !== "object") return out;
  for (const [k, v] of Object.entries(schema)) {
    out.add(k);
    if (k === "properties") Object.values(v).forEach(s => keywords(s, out));
    else if (k === "items") keywords(v, out);
  }
  return out;
}

const initParams = v => ({ protocolVersion: v, capabilities: {}, clientInfo: { name: "uca-protocol-test", version: "1" } });

try {
  // initialize-era versions: each answered with itself.
  let supported = [];
  {
    const c = connect();
    const r = await c.call("initialize", initParams("2099-01-01"));
    check(r.error?.code === -32022, `unknown version: expected error -32022, got ${JSON.stringify(r.error ?? r.result?.protocolVersion)}`);
    supported = r.error?.data?.supported ?? [];
    check(supported.length > 0, "unknown version: no supported list in the error");
    c.close();
  }
  for (const v of supported) {
    const c = connect();
    const r = await c.call("initialize", initParams(v));
    check(r.result?.protocolVersion === v, `initialize ${v}: answered ${r.result?.protocolVersion ?? JSON.stringify(r.error)}`);
    c.notify("notifications/initialized", {});
    const tl = await c.call("tools/list", {});
    const tools = tl.result?.tools ?? [];
    check(tools.length > 0, `tools/list after initialize ${v}: no tools`);
    if (v === supported[supported.length - 1]) {
      for (const t of tools) {
        check(t.inputSchema?.type === "object", `${t.name}: input schema type is ${t.inputSchema?.type}, not object`);
        const extra = [...keywords(t.inputSchema)].filter(k => !SCHEMA_KEYWORDS.has(k));
        check(extra.length === 0, `${t.name}: schema keywords strict clients may refuse: ${extra.join(", ")}`);
      }
      const o = await c.call("tools/call", { name: "observe", arguments: {} });
      check(!o.error && !o.result?.isError && o.result?.content?.[0]?.type === "text", `observe {}: ${JSON.stringify(o.error ?? o.result?.isError)}`);
      console.log(`initialize ${supported.join(", ")}: ok; ${tools.length} tools: ${tools.map(t => t.name).join(", ")}`);
    }
    c.close();
  }
  // The 2026-07-28 revision: no initialize, server/discover and per-request _meta instead.
  {
    const c = connect();
    const meta = { "io.modelcontextprotocol/protocolVersion": "2026-07-28", "io.modelcontextprotocol/clientCapabilities": {} };
    const d = await c.call("server/discover", { _meta: { ...meta, "io.modelcontextprotocol/clientInfo": { name: "uca-protocol-test", version: "1" } } });
    const versions = d.result?.supportedVersions ?? [];
    check(versions.includes("2026-07-28"), `server/discover: supportedVersions ${JSON.stringify(versions)} ${JSON.stringify(d.error ?? "")}`);
    const tl = await c.call("tools/list", { _meta: meta });
    check((tl.result?.tools ?? []).length > 0, `tools/list (2026-07-28): ${JSON.stringify(tl.error ?? "no tools")}`);
    console.log(`server/discover: ${versions.join(", ")}; tools/list: ${(tl.result?.tools ?? []).length} tools`);
    c.close();
  }
} catch (e) {
  fails.push(String(e?.message ?? e));
}

if (fails.length === 0) console.log("MCP PROTOCOL OK");
else { for (const f of fails) console.log("MCP PROTOCOL FAIL: " + f); process.exitCode = 1; }
