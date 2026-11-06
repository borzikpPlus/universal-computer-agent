// UCA browser bridge: relays requests from the local UCA daemon (via the native host `com.uca.bridge`)
// to tabs and to the on-demand content script. No network access, no storage, no telemetry.
const api = globalThis.browser ?? globalThis.chrome;
const HOST = "com.uca.bridge";
// The bridge protocol (BridgeDoctor.Protocol in UCA): bump both whenever this extension changes. The daemon asks an
// older one to reload itself, so a Load-unpacked install picks up the files a UCA update put in its folder.
const BRIDGE = 4;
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

const tabInfo = (t) => ({ id: t.id, win: t.windowId, title: t.title ?? "", url: t.url ?? "", active: !!t.active,
                          status: t.status ?? "", incognito: !!t.incognito });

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

async function handle(method, p) {
  switch (method) {
    case "tabs.list":
      return (await api.tabs.query({})).map(tabInfo);
    case "tabs.activate": {
      const t = await api.tabs.update(p.tabId, { active: true });
      await api.windows.update(t.windowId, { focused: true });
      return tabInfo(t);
    }
    case "tabs.open": {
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
      const r = await api.tabs.sendMessage(p.tabId, { uca: p.op, args: p.args ?? {} }, { frameId: 0 });
      if (r && r.error) throw new Error(r.error);
      return r;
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
