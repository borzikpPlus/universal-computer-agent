// UCA browser bridge: relays requests from the local UCA daemon (via the native host `com.uca.bridge`)
// to tabs and to the on-demand content script. No network access, no storage, no telemetry.
const api = globalThis.browser ?? globalThis.chrome;
const HOST = "com.uca.bridge";
// The bridge protocol (BridgeDoctor.Protocol in UCA): bump both whenever this extension changes. The daemon asks an
// older one to reload itself, so a Load-unpacked install picks up the files a UCA update put in its folder.
const BRIDGE = 13;
const isFirefox = typeof globalThis.browser !== "undefined" && api.runtime.getURL("").startsWith("moz-extension:");
let port = null;
let tabsTimer = null;

function send(msg) {
  try { port?.postMessage(msg); } catch { /* port died; reconnect handles it */ }
}

// The browser's real brand, named like its process (UCA pairs tabs with windows by it): Brave and Opera send a Chrome
// user agent, their brand list (or navigator.brave) tells them apart.
function brand() {
  if (isFirefox) return "firefox";
  const brands = (navigator.userAgentData?.brands ?? []).map((b) => b.brand);
  if (brands.some((b) => /Edge/i.test(b)) || navigator.userAgent.includes("Edg/")) return "msedge";
  if (navigator.brave || brands.some((b) => /Brave/i.test(b))) return "brave";
  if (brands.some((b) => /Opera/i.test(b)) || navigator.userAgent.includes("OPR/")) return "opera";
  return "chrome";
}

function hello() {
  send({ type: "hello", browser: brand(), version: api.runtime.getManifest().version, bridge: BRIDGE });
  pushTabs();
}

function connect() {
  try {
    port = api.runtime.connectNative(HOST);
  } catch (e) {
    setTimeout(connect, 10000);
    return;
  }
  port.onMessage.addListener(onHostMessage);
  port.onDisconnect.addListener(() => {
    port = null;
    setTimeout(connect, 5000);
  });
}

async function onHostMessage(msg) {
  if (msg.type === "ready") return hello();
  if (msg.type === "ping") return send({ type: "pong" });
  if (msg.type === "reload") return api.runtime.reload();
  if (msg.id == null) return;
  try {
    const result = await handle(msg.method, msg.params || {});
    send({ id: msg.id, result: result ?? {} });
  } catch (e) {
    send({ id: msg.id, error: String(e?.message ?? e) });
  }
}

// P3.T10e: tabs UCA opens live in a browser window of its own, made minimized, so the user's tabs never switch and
// nothing shows over their work; real input there restores it for the burst's moment (UCA minimizes it again). Its
// id lives as long as this worker, which the native port keeps alive; a window the user closed is simply made again.
let agentWin = null;
api.windows.onRemoved.addListener((id) => { if (id === agentWin) agentWin = null; });

// One open at a time: two at once would each make a window. known: the agent window the daemon remembers (this worker
// forgot it: the extension reloaded), taken back while it still exists.
let agentOpening = Promise.resolve();
function openAgentTab(url, known) {
  const run = agentOpening.then(async () => {
    if (agentWin === null && typeof known === "number") agentWin = known;
    if (agentWin !== null) {
      try { await api.windows.get(agentWin); } catch { agentWin = null; }
    }
    if (agentWin !== null) return { tab: await api.tabs.create({ windowId: agentWin, url, active: true }), created: false };
    const w = await api.windows.create({ url, state: "minimized", focused: false });
    agentWin = w.id;
    // Edge (156) makes it a normal window all the same, unfocused but over the user's: minimized at once (UCA checks too).
    if (w.state !== "minimized") { try { await api.windows.update(w.id, { state: "minimized" }); } catch { /* UCA minimizes it */ } }
    return { tab: w.tabs?.[0] ?? (await api.tabs.query({ windowId: w.id }))[0], created: true };
  });
  agentOpening = run.catch(() => {});
  return run;
}

const tabInfo = (t) => ({ id: t.id, win: t.windowId, title: t.title ?? "", url: t.url ?? "", active: !!t.active,
                          status: t.status ?? "", incognito: !!t.incognito, agent: t.windowId === agentWin });

// Tab list is pushed (debounced) so the daemon can report changes without asking.
function pushTabs() {
  clearTimeout(tabsTimer);
  tabsTimer = setTimeout(async () => {
    const tabs = await api.tabs.query({});
    send({ type: "tabs", tabs: tabs.map(tabInfo) });
  }, 150);
}
api.tabs.onCreated.addListener(pushTabs);
api.tabs.onRemoved.addListener(pushTabs);
api.tabs.onActivated.addListener(pushTabs);
// Titles too: the daemon finds a tab's OS window by its title, and "Inbox (3)" changes without a navigation.
api.tabs.onUpdated.addListener((_, change) => { if (change.url || change.title || change.status === "complete") pushTabs(); });
api.windows.onFocusChanged.addListener(pushTabs);
// A watched page changed (content.js, P3.T10b): the daemon's waits on that tab check again now.
api.runtime.onMessage.addListener((msg, sender) => { if (msg?.uca_dom && sender.tab) send({ type: "dom", tabId: sender.tab.id }); });

async function waitLoaded(tabId, timeoutMs) {
  const end = Date.now() + timeoutMs;
  await new Promise((r) => setTimeout(r, 100));
  while (Date.now() < end) {
    const t = await api.tabs.get(tabId);
    if (t.status === "complete") return tabInfo(t);
    await new Promise((r) => setTimeout(r, 100));
  }
  return tabInfo(await api.tabs.get(tabId));
}

async function ensureContent(tabId) {
  try {
    if ((await api.tabs.sendMessage(tabId, { uca: "ping" }, { frameId: 0 })) === "pong") return;
  } catch { /* not injected yet */ }
  await api.scripting.executeScript({ target: { tabId }, files: ["content.js"] });
}

// ---- frames of another origin (P3.T10d) ------------------------------------------------------------------------------
// The top document's script walks same-origin frames inline. A frame of another origin (or a sandboxed one) gets a
// script of its own, whose element ids start at its slot * FRAME_ID_SPAN, so "t3.e2000005" names element 5 of the
// tab's second such frame and the daemon's refs stay as they are. The frame's lines replace the top document's
// `frame "host" (not readable)` line for it. Its document is remembered per read: an id of a frame that loaded another
// document since is refused (STALE_REF), like a page that navigated.
const FRAME_ID_SPAN = 1_000_000;
// Ids stay within Int32 (the daemon's refs): at most this many frame scripts per tab, the rest stay "not readable".
const MAX_FRAME_SLOTS = 2000;
// A frame that does not answer (still loading, busy, hostile) is skipped, never waited for by the whole tab.
const FRAME_MS = 1500;
const frames = new Map(); // tabId -> { next, byslot: Map(slot -> {frameId, url, doc, depth}), top }
api.tabs.onRemoved.addListener((id) => frames.delete(id));

function frameState(tabId) {
  let f = frames.get(tabId);
  if (!f) frames.set(tabId, f = { next: 0, byslot: new Map(), top: null });
  return f;
}

const within = (p, ms) => Promise.race([p, new Promise((_, j) => setTimeout(() => j(new Error("TIMEOUT frame did not answer")), ms))]);

async function opaqueFrames(tabId) {
  let res;
  try {
    res = await within(api.scripting.executeScript({ target: { tabId, allFrames: true }, injectImmediately: true,
      func: () => {
        const alive = Object.hasOwn(globalThis, "__ucaAlive") && globalThis.__ucaAlive();
        const base = alive && Object.hasOwn(globalThis, "__ucaIdBase") ? Number(globalThis.__ucaIdBase) || 0 : null;
        return [location.origin, location.href, base, location.ancestorOrigins?.length ?? 1];
      } }), FRAME_MS);
  } catch { return []; }
  const top = res.find((r) => r.frameId === 0)?.result?.[0];
  const f = frameState(tabId);
  // Slots already handed out live on in the frames' scripts (also after this worker restarted): new ones come after.
  for (const r of res) if (Array.isArray(r.result) && r.result[2] != null) f.next = Math.max(f.next, Math.floor(r.result[2] / FRAME_ID_SPAN));
  const out = [];
  for (const r of res) {
    if (r.frameId === 0 || !Array.isArray(r.result) || (r.result[0] === top && top !== "null")) continue;
    let slot = r.result[2] != null ? Math.floor(r.result[2] / FRAME_ID_SPAN) : null;
    if (slot === 0) continue; // a live script without a frame base is not one of these: never numbered over
    if (slot == null) {
      // A new slot for every new document: an id from the frame's previous document can never name one of this one.
      if (f.next >= MAX_FRAME_SLOTS) continue;
      slot = ++f.next;
      try {
        const target = { tabId, frameIds: [r.frameId] };
        await within(api.scripting.executeScript({ target, injectImmediately: true, func: (b) => { globalThis.__ucaIdBase = b; }, args: [slot * FRAME_ID_SPAN] }), FRAME_MS);
        await within(api.scripting.executeScript({ target, injectImmediately: true, files: ["content.js"] }), FRAME_MS);
      } catch { continue; } // a frame that went away, refuses scripts or does not answer stays "not readable"
    }
    out.push({ frameId: r.frameId, slot, url: r.result[1], depth: r.result[3] });
  }
  return out;
}

async function frameAsk(tabId, fr, op, args) {
  const f = frameState(tabId);
  let r;
  try { r = await within(api.tabs.sendMessage(tabId, { uca: op, args }, { frameId: fr.frameId }), FRAME_MS); } catch { return null; }
  if (!r || r.error) return null;
  f.byslot.set(fr.slot, { frameId: fr.frameId, url: fr.url, doc: r.doc, depth: fr.depth });
  return r;
}

const hostOf = (url) => { try { return new URL(url).host; } catch { return ""; } };

async function withFrames(tabId, op, args, top) {
  const f = frameState(tabId);
  f.top = top.doc ?? f.top;
  let text = top.text ?? "", total = top.total ?? 0, count = top.count ?? 0;
  const ids = [...(top.ids ?? [])];
  for (const fr of await opaqueFrames(tabId)) {
    const r = await frameAsk(tabId, fr, op, args);
    if (!r) continue;
    if (op === "find") {
      if (r.text) text += (text ? "\n" : "") + r.text;
      count += r.count ?? 0;
      ids.push(...(r.ids ?? []));
      continue;
    }
    const host = hostOf(fr.url);
    const body = (r.text ?? "").split("\n").filter((l) => l).map((l) => " " + l).join("\n");
    const section = `frame "${host}":` + (body ? "\n" + body : " (empty)");
    const marker = `frame "${host}" (not readable)`;
    // A function, not a string: "$'" in a name the frame controls must not pull other lines into its section.
    text = text.includes(marker) ? text.replace(marker, () => section) : text + (text ? "\n" : "") + section;
    total += r.total ?? 0;
  }
  return op === "find" ? { ...top, text, count, ids } : { ...top, text, total };
}

// A wait's DOM watch (P3.T10b) covers the frames of another origin read so far: their scripts observe their own
// documents and wake it as the top one does. Each "off" goes with the document that frame's "on" answered from, so a
// frame that loaded another page since is not counted down.
async function watchFrames(tabId, args) {
  const f = frameState(tabId);
  f.watched ??= new Map(); // frameId -> { doc: the document its watch was turned on in, n: waits counting on it }
  if (args.on === false) {
    await Promise.all([...f.watched].map(async ([frameId, w]) => {
      if (--w.n <= 0) f.watched.delete(frameId);
      await within(api.tabs.sendMessage(tabId, { uca: "watch", args: { on: false, doc: w.doc } }, { frameId }), FRAME_MS).catch(() => {});
    }));
    return;
  }
  // One per frame: a frame that loaded another document since keeps its old slots in byslot too.
  const frameIds = new Set([...f.byslot.values()].map((fr) => fr.frameId));
  await Promise.all([...frameIds].map(async (frameId) => {
    const fr = { frameId };
    try {
      const r = await within(api.tabs.sendMessage(tabId, { uca: "watch", args: { on: true } }, { frameId: fr.frameId }), FRAME_MS);
      if (!r || r.error) return;
      const w = f.watched.get(fr.frameId);
      if (w && w.doc === r.doc) w.n++;
      else f.watched.set(fr.frameId, { doc: r.doc, n: 1 });
    } catch { /* gone or busy: the daemon's polling covers it */ }
  }));
}

async function frameCall(tabId, op, args) {
  const f = frameState(tabId);
  const fr = f.byslot.get(Math.floor(args.id / FRAME_ID_SPAN));
  if (!fr) throw new Error(`STALE_REF e${args.id}: its frame is gone; observe the tab again`);
  let r;
  try { r = await within(api.tabs.sendMessage(tabId, { uca: op, args }, { frameId: fr.frameId }), FRAME_MS * 2); }
  catch { throw new Error(`STALE_REF e${args.id}: its frame is gone or does not answer; observe the tab again`); }
  if (r && r.error) throw new Error(r.error);
  if (r && r.doc !== fr.doc) throw new Error(`STALE_REF e${args.id}: its frame shows another document now; observe the tab again`);
  if (r && op === "act" && args.action === "rect") {
    // A frame inside another frame of another origin: where it sits is that frame's secret. The DOM click still works.
    if ((fr.depth ?? 1) > 1) throw new Error(`NOT_INTERACTABLE e${args.id} is in a nested frame of another origin: a real click there is not supported; click without method:"input"`);
    // Frame-relative: moved by where the frame sits in the top document, measured in its viewport.
    const at = await api.tabs.sendMessage(tabId, { uca: "frameRect", args: { url: fr.url } }, { frameId: 0 });
    if (!at || at.error) throw new Error(`NOT_INTERACTABLE e${args.id}: its frame was not found on the page`);
    Object.assign(r, { x: r.x + at.x, y: r.y + at.y, vw: at.vw, vh: at.vh });
  }
  return r && typeof r === "object" ? { ...r, doc: f.top ?? r.doc } : r;
}

// What a key press would hit, also inside a frame of another origin: the frame whose document has the focus answers.
// One that cannot be asked stays role "frame" (the daemon then asks the user before an Enter or Space goes there).
async function focusedIn(tabId) {
  const top = await api.tabs.sendMessage(tabId, { uca: "focused", args: {} }, { frameId: 0 });
  if (!top || top.error || !top.opaque) return top;
  const f = frameState(tabId);
  for (const fr of await opaqueFrames(tabId)) {
    const r = await frameAsk(tabId, fr, "focused", {});
    if (r && r.has && r.role && r.role !== "frame") return { ...r, doc: f.top ?? top.doc, frame: hostOf(fr.url) };
  }
  return { role: "frame", name: top.name, unreadable: true, doc: top.doc };
}

async function handle(method, p) {
  switch (method) {
    case "tabs.list":
      return (await api.tabs.query({})).map(tabInfo);
    case "tabs.activate": {
      const t = await api.tabs.update(p.tabId, { active: true });
      // focus:false: UCA brings the window up itself. A request from the browser while another app is in front is
      // refused by Windows and flashes the browser's taskbar button. The agent window is restored by UCA itself, which
      // minimizes it again after the burst.
      if (t.windowId !== agentWin && p.focus !== false) await api.windows.update(t.windowId, { focused: true });
      return tabInfo(t);
    }
    case "tabs.open": {
      if (p.agent) {
        const { tab, created } = await openAgentTab(p.url, p.agentWindow);
        return { ...(p.wait === false ? tabInfo(tab) : await waitLoaded(tab.id, p.timeoutMs ?? 15000)), agent: true, created };
      }
      const t = await api.tabs.create({ url: p.url, active: p.active ?? true });
      return p.wait === false ? tabInfo(t) : waitLoaded(t.id, p.timeoutMs ?? 15000);
    }
    case "tabs.navigate":
      await api.tabs.update(p.tabId, { url: p.url });
      return p.wait === false ? {} : waitLoaded(p.tabId, p.timeoutMs ?? 15000);
    case "tabs.close":
      await api.tabs.remove(p.tabId);
      return {};
    case "tabs.reload":
      await api.tabs.reload(p.tabId);
      return waitLoaded(p.tabId, p.timeoutMs ?? 15000);
    case "tabs.back":
      await api.tabs.goBack(p.tabId);
      return waitLoaded(p.tabId, p.timeoutMs ?? 15000);
    case "tabs.forward":
      await api.tabs.goForward(p.tabId);
      return waitLoaded(p.tabId, p.timeoutMs ?? 15000);
    case "page": {
      await ensureContent(p.tabId);
      const args = p.args ?? {};
      if (p.op === "focused") return focusedIn(p.tabId);
      // An element of a frame the top document cannot read lives in that frame's own script (P3.T10d).
      if (typeof args.id === "number" && args.id >= FRAME_ID_SPAN) return frameCall(p.tabId, p.op, args);
      const r = await api.tabs.sendMessage(p.tabId, { uca: p.op, args }, { frameId: 0 });
      if (r && r.error) throw new Error(r.error);
      // (Not for an action's settle: its effects are read from the top document, and a busy frame must not slow it.)
      if (p.op === "watch" && args.frames !== false) await watchFrames(p.tabId, args);
      return p.op === "snapshot" || p.op === "find" ? withFrames(p.tabId, p.op, args, r) : r;
    }
    case "eval": {
      const [res] = await api.scripting.executeScript({
        target: { tabId: p.tabId },
        world: "MAIN",
        func: async (code, host) => {
          // The user approved this code for one site; the tab may have navigated since (location is unforgeable).
          if (host && location.hostname !== host)
            return { error: `STALE_HOST the tab now shows ${location.hostname}, not ${host}; nothing was run` };
          try {
            const v = await (0, eval)(code);
            return { value: typeof v === "string" ? v : JSON.stringify(v) ?? String(v) };
          } catch (e) { return { error: String(e) }; }
        },
        args: [p.code, p.host ?? null],
      });
      return res?.result ?? {};
    }
  }
  throw new Error("unknown method " + method);
}

connect();
