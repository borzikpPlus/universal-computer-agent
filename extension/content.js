// UCA content script, injected on demand. Produces the same compact element lines as the desktop side
// ("e12 button \"Send\" disabled") and performs DOM-level actions. Element ids are stable while the node lives.
(() => {
  const api = globalThis.browser ?? globalThis.chrome;
  // Own properties only: a page element with id="__ucaAlive" is a named property of window, not this script's. A script
  // left from before an extension reload is dead (its runtime is gone): this one takes over then.
  if (Object.hasOwn(globalThis, "__ucaAlive") && globalThis.__ucaAlive()) return;
  globalThis.__ucaAlive = () => { try { return !!api?.runtime?.id; } catch { return false; } };

  const ids = new WeakMap();
  const els = new Map();
  // A frame of another origin numbers its elements from its slot's base (set by the background before it injects this).
  const idBase = Object.hasOwn(globalThis, "__ucaIdBase") ? Number(globalThis.__ucaIdBase) || 0 : 0;
  let nextId = idBase + 1;
  // This script instance = this document. Ids start over on every page, so the daemon refuses an eN from another one.
  let doc = Math.random().toString(36).slice(2, 10);
  // Ids stay inside this document's span (FRAME_ID_SPAN in background.js: a frame's start at its slot * span), and the
  // map behind them does not keep every element a long-lived page (a chat open for days) ever showed.
  // (__ucaIdSpan: tests only; a page cannot set this isolated world's globals.)
  const ID_SPAN = Object.hasOwn(globalThis, "__ucaIdSpan") ? Number(globalThis.__ucaIdSpan) : 1_000_000;
  const PRUNE_EVERY = Math.min(50_000, ID_SPAN);
  // gone: only elements the page let go of (a virtual list's row, detached for a moment, keeps its id); detached ones
  // too when the span is full and their ids are needed.
  function prune(detachedToo) {
    for (const [id, ref] of els) {
      const e = ref.deref();
      if (!e || (detachedToo && !e.isConnected)) { els.delete(id); if (e) ids.delete(e); }
    }
  }
  const idOf = (el) => {
    let id = ids.get(el);
    if (!id) {
      if ((nextId - idBase) % PRUNE_EVERY === 0) prune(false);
      if (nextId >= idBase + ID_SPAN) {
        // Past the span's end: ids of elements gone from the page are given out again, under a new document id, so
        // the daemon refuses every ref from before (one could now name another element) and the agent observes again.
        prune(true);
        if (els.size >= ID_SPAN - 1) throw new Error("NOT_INTERACTABLE this page holds too many elements to number");
        nextId = idBase + 1;
        doc = Math.random().toString(36).slice(2, 10);
      }
      while (els.has(nextId)) nextId++;
      id = nextId++; ids.set(el, id); els.set(id, new WeakRef(el));
    }
    return id;
  };
  const byId = (id) => {
    const el = els.get(id)?.deref();
    if (!el || !el.isConnected) throw new Error(`STALE_REF e${id} is gone; observe again`);
    return el;
  };

  const INVISIBLE = /[​-‏‪-‮⁦-⁩﻿]/g;
  const clip = (s, n) => {
    s = (s ?? "").replace(INVISIBLE, "").replace(/\s+/g, " ").trim().replace(/"/g, "'");
    return s.length <= n ? s : s.slice(0, n - 1) + "…";
  };

  const ARIA = {
    button: "button", link: "link", checkbox: "check", switch: "check", radio: "radio", tab: "tabitem",
    menuitem: "menuitem", menuitemcheckbox: "menuitem", menuitemradio: "menuitem", option: "item",
    treeitem: "treeitem", textbox: "edit", searchbox: "edit", combobox: "combo", slider: "slider",
    spinbutton: "spinner", dialog: "dialog", alertdialog: "dialog", alert: "alert", heading: "header",
  };

  function roleOf(el) {
    const ar = el.getAttribute("role");
    if (ar) {
      const m = ARIA[ar.split(" ")[0]];
      if (m) return m;
      if (ar === "presentation" || ar === "none") return null;
    }
    switch (el.tagName) {
      case "A": return el.hasAttribute("href") ? "link" : null;
      case "BUTTON": case "SUMMARY": return "button";
      case "INPUT": {
        const t = (el.type || "text").toLowerCase();
        if (t === "hidden") return null;
        if (t === "checkbox") return "check";
        if (t === "radio") return "radio";
        if (t === "range") return "slider";
        if (["button", "submit", "reset", "image", "file", "color"].includes(t)) return "button";
        return "edit";
      }
      case "TEXTAREA": return "edit";
      case "SELECT": return "combo";
      case "H1": case "H2": case "H3": return "header";
      case "DIALOG": return el.open ? "dialog" : null;
      case "VIDEO": case "AUDIO": return "media";
      case "IFRAME": return null;
    }
    if (el.isContentEditable && !el.parentElement?.isContentEditable) return "edit";
    if (el.hasAttribute("onclick")) return "button";
    if (el.hasAttribute("tabindex") && el.tabIndex >= 0 && el.childElementCount < 6) return "button";
    return null;
  }

  function textOf(el) {
    // innerText respects CSS visibility; textContent is the cheap fallback for detached/shadow cases.
    return el.innerText ?? el.textContent ?? "";
  }

  function nameOf(el, role) {
    let n = el.getAttribute("aria-label");
    if (!n) {
      const lb = el.getAttribute("aria-labelledby");
      if (lb) n = lb.split(/\s+/).map((i) => el.getRootNode().getElementById?.(i)?.textContent ?? "").join(" ");
    }
    if (!n && el.labels?.length) n = el.labels[0].textContent;
    if (!n) n = el.getAttribute("alt") || el.getAttribute("title") || "";
    if (!n && el.tagName === "INPUT" && ["button", "submit", "reset"].includes(el.type)) n = el.value;
    if (!n && !["INPUT", "TEXTAREA", "SELECT"].includes(el.tagName) && role !== "edit" && role !== "dialog")
      n = textOf(el).slice(0, 300);
    if (!n && role === "dialog") n = el.querySelector("h1,h2,h3,[role=heading]")?.textContent ?? "";
    if (!n) n = el.getAttribute("placeholder") || el.getAttribute("name") || "";
    if (!n && role === "link") n = el.getAttribute("href") ?? "";
    return clip(n, role === "header" ? 120 : 80);
  }

  // Passwords and card data (number, security code, expiry) are never read out: masked and flagged pwd.
  const secret = (el) => el.tagName === "INPUT"
    && (el.type === "password" || /\bcc-(number|csc|exp)/.test(el.getAttribute("autocomplete") ?? ""));

  function valueOf(el, role) {
    if (el.tagName === "INPUT") {
      if (secret(el)) return el.value ? "••••" : "";
      if (["checkbox", "radio", "button", "submit", "reset", "file", "image"].includes(el.type)) return "";
      return el.value;
    }
    if (el.tagName === "TEXTAREA") return el.value;
    if (el.tagName === "SELECT") return el.selectedOptions?.[0]?.textContent ?? "";
    if (role === "edit" && el.isContentEditable) return textOf(el);
    return "";
  }

  // The button an Enter in this field presses (a form's implicit submission): its default button's name, "" when the
  // form has none to name; null when Enter submits nothing (no form, a textarea, a checkbox). The daemon judges that
  // Enter like a click on it, so "500\n" in a transfer form is no way around the "Pay" button's check.
  function submitOf(el) {
    if (el.tagName !== "INPUT" || !el.form) return null;
    if (["checkbox", "radio", "button", "submit", "reset", "file", "image", "hidden", "range", "color"].includes(el.type)) return null;
    for (const b of el.form.elements) {
      if ((b.tagName === "BUTTON" && b.type === "submit") || (b.tagName === "INPUT" && (b.type === "submit" || b.type === "image")))
        return clip(nameOf(b, "button") || b.value || "", 80);
    }
    return "";
  }

  function deepActive() {
    let a = document.activeElement;
    while (a?.shadowRoot?.activeElement) a = a.shadowRoot.activeElement;
    return a;
  }

  function flags(el, role, active) {
    const f = [];
    if (el === active) f.push("focus");
    if (el.disabled || el.getAttribute("aria-disabled") === "true") f.push("disabled");
    const checked = el.tagName === "INPUT" && (el.type === "checkbox" || el.type === "radio") ? el.checked
      : el.getAttribute("aria-checked") === "true" ? true : el.getAttribute("aria-checked") === "false" ? false
      : el.getAttribute("aria-pressed") === "true" ? true : null;
    if (checked === true) f.push("on");
    else if (checked === false && (role === "check" || role === "radio")) f.push("off");
    if (el.getAttribute("aria-selected") === "true") f.push("sel");
    const exp = el.getAttribute("aria-expanded");
    if (exp) f.push(exp === "true" ? "open" : "closed");
    if (el.readOnly && role === "edit") f.push("ro");
    if (secret(el)) f.push("pwd");
    if (el.required) f.push("required");
    if (el.tagName === "A" && el.target === "_blank") f.push("newtab");
    return f;
  }

  const shadowOf = (el) => el.openOrClosedShadowRoot ?? api.dom?.openOrClosedShadowRoot?.(el) ?? el.shadowRoot;

  // DOM order, through open/closed shadow roots and same-origin iframes.
  function* walk(root) {
    const stack = [root];
    while (stack.length) {
      const n = stack.pop();
      if (n.nodeType === 1) {
        yield n;
        const sr = shadowOf(n);
        if (sr) stack.push(...Array.from(sr.children).reverse());
        if (n.tagName === "IFRAME" || n.tagName === "FRAME") {
          try { if (n.contentDocument?.documentElement) stack.push(n.contentDocument.documentElement); } catch { /* cross-origin */ }
        }
      }
      const kids = n.children ?? [];
      for (let i = kids.length - 1; i >= 0; i--) stack.push(kids[i]);
    }
  }

  function frameOffset(el) {
    let x = 0, y = 0;
    let w = el.ownerDocument.defaultView;
    while (w && w !== window) {
      const fe = w.frameElement;
      if (!fe) break;
      const r = fe.getBoundingClientRect();
      x += r.left; y += r.top;
      w = fe.ownerDocument.defaultView;
    }
    return { x, y };
  }

  function rectOf(el) {
    const r = el.getBoundingClientRect();
    const o = frameOffset(el);
    return { x: r.left + o.x, y: r.top + o.y, w: r.width, h: r.height };
  }

  function hidden(el, r) {
    if (r.w <= 0 || r.h <= 0) return true;
    if (el.closest?.("[aria-hidden=true],[inert]")) return true;
    const cs = el.ownerDocument.defaultView.getComputedStyle(el);
    return cs.visibility === "hidden" || cs.opacity === "0";
  }

  function line(el, role, active) {
    const id = idOf(el);
    let s = `e${id} ${role}`;
    const name = nameOf(el, role);
    if (name) s += ` "${name}"`;
    const v = clip(valueOf(el, role), 100);
    if (v && v !== name) s += ` ="${v}"`;
    const f = flags(el, role, active);
    if (f.length) s += " " + f.join(" ");
    return s;
  }

  // A frame this script cannot enter (cross-origin, or sandboxed without same-origin): its host ("" when it has none),
  // null when the frame is readable (its elements are walked inline).
  function opaqueFrame(el) {
    if (el.tagName !== "IFRAME" && el.tagName !== "FRAME") return null;
    try { if (el.contentDocument?.documentElement) return null; } catch { /* cross-origin */ }
    try { return new URL(el.getAttribute("src") || "about:blank", location.href).host; } catch { return ""; }
  }

  function* candidates(full) {
    const vh = innerHeight, vw = innerWidth;
    for (const el of walk(document.documentElement)) {
      const host = opaqueFrame(el);
      if (host !== null) {
        // Listed, not skipped: a page that is mostly a cross-origin frame (a payment form, an embed) must not read as empty.
        const r = rectOf(el);
        if (!hidden(el, r)) yield { el, role: "frame", r, inView: r.x < vw && r.y < vh && r.x + r.w > 0 && r.y + r.h > 0, opaque: host };
        continue;
      }
      const role = roleOf(el);
      if (!role) continue;
      // Controls nested in an already-listed control (icon spans inside a button) add nothing.
      if (role !== "dialog" && role !== "header" && el.parentElement?.closest?.("button,a[href],[role=button],[role=link],[role=menuitem],[role=tab],[role=option]")) continue;
      const r = rectOf(el);
      if (hidden(el, r)) continue;
      const inView = r.x < vw && r.y < vh && r.x + r.w > 0 && r.y + r.h > 0;
      yield { el, role, r, inView };
    }
  }

  function snapshot({ max = 150, offset = 0, full = false }) {
    const active = deepActive();
    const lines = [];
    let below = 0, above = 0;
    for (const c of candidates(full)) {
      if (!full && !c.inView) { if (c.r.y >= innerHeight) below++; else above++; continue; }
      lines.push(c.opaque != null ? `frame${c.opaque ? ` "${c.opaque}"` : ""} (not readable)` : line(c.el, c.role, active));
    }
    const out = lines.slice(offset, offset + max);
    let text = out.join("\n");
    if (lines.length > offset + max) text += `\n… +${lines.length - offset - max} more (offset=${offset + max})`;
    if (!full && (below || above)) text += `\n(${above} above, ${below} below the viewport: scroll or full:true)`;
    return { title: document.title, url: location.href, text, total: lines.length };
  }

  function matches(el, role, s) {
    if (s.role && s.role !== role) return false;
    const name = nameOf(el, role).toLowerCase();
    if (s.name != null && name !== String(s.name).toLowerCase()) return false;
    if (s["name~"] != null && !name.includes(String(s["name~"]).toLowerCase())) return false;
    if (s["name^"] != null && !name.startsWith(String(s["name^"]).toLowerCase())) return false;
    if (s["name/"] != null && !new RegExp(s["name/"], "i").test(name)) return false;
    if (s.id != null && el.id !== s.id && el.getAttribute("data-testid") !== s.id && el.getAttribute("name") !== s.id) return false;
    if (s.css != null && !el.matches(s.css)) return false;
    return true;
  }

  function find({ sel = {}, max = 30 }) {
    const active = deepActive();
    const out = [];
    if (sel.css && !sel.role && !sel.name && !sel["name~"]) {
      for (const el of document.querySelectorAll(sel.css)) {
        if (out.length >= max) break;
        out.push(line(el, roleOf(el) ?? el.tagName.toLowerCase(), active));
      }
    } else {
      for (const c of candidates(true)) {
        if (out.length >= max) break;
        if (c.opaque != null) continue; // nothing in it can be acted on from here
        if (matches(c.el, c.role, sel)) out.push(line(c.el, c.role, active) + (c.inView ? "" : " offscreen"));
      }
    }
    return { text: out.join("\n"), count: out.length, ids: out.map((l) => +l.slice(1, l.indexOf(" "))) };
  }

  function setValue(el, text, clear) {
    el.focus();
    if (el.isContentEditable) {
      if (clear) document.execCommand("selectAll", false);
      // insertText goes through the editor's own input pipeline (works for Slack, Discord, Telegram Web, Gmail).
      document.execCommand("insertText", false, text);
      return;
    }
    if (el.tagName === "SELECT") {
      const opt = Array.from(el.options).find((o) => o.textContent.trim().toLowerCase() === text.toLowerCase() || o.value === text)
               ?? Array.from(el.options).find((o) => o.textContent.toLowerCase().includes(text.toLowerCase()));
      if (!opt) throw new Error(`NOT_FOUND option '${text}'`);
      el.value = opt.value;
    } else {
      // Prototype setter bypasses React's instance tracker, so onChange fires.
      const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
      Object.getOwnPropertyDescriptor(proto, "value").set.call(el, clear ? text : el.value + text);
    }
    el.dispatchEvent(new InputEvent("input", { bubbles: true, composed: true, inputType: "insertText", data: text }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
  }

  function click(el, count) {
    el.scrollIntoView({ block: "center", inline: "nearest" });
    const r = el.getBoundingClientRect();
    const o = { bubbles: true, cancelable: true, composed: true, clientX: r.left + r.width / 2, clientY: r.top + r.height / 2, button: 0, view: el.ownerDocument.defaultView };
    for (let i = 0; i < count; i++) {
      el.dispatchEvent(new PointerEvent("pointerdown", o));
      el.dispatchEvent(new MouseEvent("mousedown", o));
      el.focus?.({ preventScroll: true });
      el.dispatchEvent(new PointerEvent("pointerup", o));
      el.dispatchEvent(new MouseEvent("mouseup", o));
      el.click();
    }
    if (count === 2) el.dispatchEvent(new MouseEvent("dblclick", o));
  }

  function scrollTarget(el) {
    for (let p = el; p && p !== document.documentElement; p = p.parentElement) {
      const cs = getComputedStyle(p);
      if (/(auto|scroll)/.test(cs.overflowY + cs.overflowX) && (p.scrollHeight > p.clientHeight || p.scrollWidth > p.clientWidth)) return p;
    }
    return null;
  }

  function act({ id, action, text, clear, dx = 0, dy = 0, max = 6000 }) {
    if (action === "text" && id == null) return { text: clip(document.body?.innerText ?? "", max) };
    if (action === "scroll" && id == null) { scrollBy(dx * 120, dy * 120); return {}; }
    const el = byId(id);
    const role = roleOf(el) ?? "";
    switch (action) {
      case "rect": {
        el.scrollIntoView({ block: "center", inline: "nearest" });
        const r = rectOf(el);
        const needTrusted = (el.tagName === "INPUT" && el.type === "file") || (el.tagName === "A" && el.target === "_blank");
        // What a real click at its centre would hit: an overlay there (a banner, a lookalike) takes it instead (P3.T10c).
        const own = el.getBoundingClientRect(), root = el.getRootNode();
        const hit = (typeof root.elementFromPoint === "function" ? root : el.ownerDocument).elementFromPoint(own.left + own.width / 2, own.top + own.height / 2);
        const covered = !!hit && hit !== el && !el.contains(hit);
        const by = covered ? (() => { const hr = roleOf(hit) ?? hit.tagName.toLowerCase(); return `${hr}${nameOf(hit, hr) ? ` "${nameOf(hit, hr)}"` : ""}`; })() : null;
        return { ...r, vw: innerWidth, vh: innerHeight, dpr: devicePixelRatio, needTrusted, covered, by,
                 sx: globalThis.mozInnerScreenX ?? null, sy: globalThis.mozInnerScreenY ?? null };
      }
      case "click": case "invoke": click(el, 1); return {};
      case "double_click": click(el, 2); return {};
      case "expand": case "collapse": {
        // Idempotent where the state is known: expanding an open section must not close it (P3.T10c).
        const want = action === "expand";
        const state = el.tagName === "DETAILS" ? String(el.open) : el.getAttribute("aria-expanded");
        if (state === String(want)) return { already: true };
        if (el.tagName === "DETAILS") { el.open = want; return {}; }
        click(el, 1); return {};
      }
      case "toggle": case "select":
        if (action === "select" && el.tagName === "SELECT") { setValue(el, text ?? "", true); return {}; }
        // Selecting what is selected already changes nothing (a second click on some widgets would deselect it).
        if (action === "select" && (el.getAttribute("aria-selected") === "true" || (el.tagName === "INPUT" && el.type === "radio" && el.checked)))
          return { already: true };
        click(el, 1); return {};
      case "focus": el.focus(); return {};
      case "type": setValue(el, text ?? "", !!clear); return { value: clip(valueOf(el, role), 60) };
      case "set_value": setValue(el, text ?? "", true); return { value: clip(valueOf(el, role), 60) };
      case "scroll": {
        if (!dx && !dy) { el.scrollIntoView({ block: "center" }); return {}; }
        (scrollTarget(el) ?? document.scrollingElement).scrollBy(dx * 120, dy * 120);
        return {};
      }
      case "text": return { text: clip(el.innerText ?? el.value ?? "", max) };
    }
    throw new Error(`BAD_ARGS action ${action} not supported on web elements`);
  }

  // ---- watch (P3.T10b): DOM changes wake the daemon's waits on this tab instead of its next poll ----------------------
  // Only while a wait asks for it: a count, so overlapping waits share one observer, and gone after 5 min without being
  // asked again (a daemon that died mid-wait leaves nothing running). The first change signals at once, from the
  // observer itself: a background tab's timers fire up to a second late, its observers do not. Further changes within
  // 150 ms coalesce into one trailing signal, never postponed again, so a page that keeps changing still wakes the wait.
  // Same-origin frames there when the watch starts are observed too (one of another origin has its own script, which
  // the background turns on with this one). Shadow roots and later frames are not: the daemon's polling covers them.
  const WatchSignalMs = 150, WatchExpiryMs = 310_000;
  const WATCH_OPTS = { subtree: true, childList: true, attributes: true, characterData: true };

  function observeFrames(o, root, depth = 0) {
    if (depth > 3) return;
    for (const fr of root.querySelectorAll("iframe, frame")) {
      let d = null;
      try { d = fr.contentDocument; } catch { /* another origin */ }
      if (!d?.documentElement) continue;
      try { o.observe(d.documentElement, WATCH_OPTS); } catch { continue; }
      observeFrames(o, d, depth + 1);
    }
  }
  let observer = null, watchers = 0, signalTimer = null, expiry = null, lastSignal = -Infinity;

  function notifyDom() {
    if (globalThis.__ucaOnDom) return globalThis.__ucaOnDom(); // tests
    try { api?.runtime?.sendMessage?.({ uca_dom: true })?.catch?.(() => {}); } catch { /* extension reloaded */ }
  }

  function signal() {
    const now = performance.now();
    if (now - lastSignal >= WatchSignalMs) {
      lastSignal = now;
      notifyDom();
      return;
    }
    if (signalTimer) return;
    signalTimer = setTimeout(() => { signalTimer = null; lastSignal = performance.now(); notifyDom(); }, WatchSignalMs - (now - lastSignal));
  }

  function watch({ on = true, reset = false, doc: forDoc = null }) {
    // An "off" meant for the document this frame showed before is not this one's count.
    if (!on && !reset && forDoc && forDoc !== doc) return { watching: watchers };
    watchers = reset ? 0 : Math.max(0, watchers + (on ? 1 : -1));
    clearTimeout(expiry);
    if (watchers > 0) {
      if (!observer) {
        observer = new MutationObserver(signal);
        observer.observe(document.documentElement, WATCH_OPTS);
        observeFrames(observer, document);
      }
      expiry = setTimeout(() => watch({ reset: true }), WatchExpiryMs);
    } else if (observer) {
      observer.disconnect();
      observer = null;
      clearTimeout(signalTimer);
      signalTimer = null;
    }
    return { watching: watchers };
  }

  function handle(op, a) {
    switch (op) {
      case "ping": return "pong";
      case "watch": return watch(a);
      case "frameRect": {
        // Where a frame of another origin sits (its content box), by the URL it shows or, failing that, the only such frame.
        const all = [];
        for (const el of walk(document.documentElement)) if (opaqueFrame(el) !== null) all.push(el);
        const same = (el) => { try { return new URL(el.getAttribute("src") || "about:blank", location.href).href === a.url; } catch { return false; } };
        const el = all.find(same) ?? (all.length === 1 ? all[0] : null);
        if (!el) return { error: "NOT_FOUND frame" };
        el.scrollIntoView({ block: "nearest", inline: "nearest" });
        const r = rectOf(el);
        return { x: r.x + el.clientLeft, y: r.y + el.clientTop, vw: innerWidth, vh: innerHeight };
      }
      case "snapshot": return snapshot(a);
      case "find": return find(a);
      case "act": return act(a);
      case "describe": {
        const el = byId(a.id);
        const role = roleOf(el) ?? el.tagName.toLowerCase();
        // value: what the field holds now, for the confirmation dialog (typing appends to it); never a secret's.
        return { role, name: nameOf(el, role), pwd: secret(el), value: secret(el) ? "" : clip(valueOf(el, role), 200), submit: submitOf(el) };
      }
      case "focused": {
        // What a key press would hit: the focused element, through open shadow roots and frames this script can read.
        // Focus inside a frame of another origin is that frame's to tell (the background asks it): role "frame" here.
        let el = document.activeElement;
        for (let depth = 0; depth < 10; depth++) {
          while (el?.shadowRoot?.activeElement) el = el.shadowRoot.activeElement;
          if (!el || (el.tagName !== "IFRAME" && el.tagName !== "FRAME")) break;
          const host = opaqueFrame(el);
          if (host !== null) return { role: "frame", name: host, opaque: true, has: document.hasFocus() };
          const inner = el.contentDocument?.activeElement;
          // A frame whose body is the editor (TinyMCE, CKEditor 4: contenteditable or designMode) has it focused, not the frame.
          const editorBody = inner === el.contentDocument?.body && (inner?.isContentEditable || el.contentDocument?.designMode === "on");
          if (!inner || (!editorBody && (inner === el.contentDocument.body || inner === el.contentDocument.documentElement))) break;
          el = inner;
          if (editorBody) break;
        }
        // vis: Chromium drops real input to a page it counts as hidden (a window wholly covered by another).
        const vis = document.visibilityState;
        if (!el || el === document.body || el === document.documentElement) return { role: null, name: null, has: document.hasFocus(), vis };
        const role = roleOf(el) ?? el.tagName.toLowerCase();
        // value: what an Enter would send from there, for the confirmation dialog; never a secret's.
        return { id: idOf(el), role, name: nameOf(el, role), pwd: secret(el), has: document.hasFocus(), submit: submitOf(el),
                 value: secret(el) ? "" : clip(valueOf(el, role), 200), vis };
      }
    }
    return { error: "unknown op " + op };
  }

  // Isolated world: the page cannot see this; tests drive it directly.
  globalThis.__ucaContent = (op, a = {}) => {
    try {
      const r = handle(op, a);
      return r && typeof r === "object" ? { ...r, doc } : r;
    } catch (e) { return { error: String(e?.message ?? e) }; }
  };

  api?.runtime?.onMessage?.addListener((msg, _sender, reply) => {
    if (!msg?.uca) return;
    reply(globalThis.__ucaContent(msg.uca, msg.args ?? {}));
  });
})();
