// Drives extension/content.js against form.html without the extension runtime.
// Serve the repo (python -m http.server 8765 --bind 127.0.0.1), open
// http://127.0.0.1:8765/tests/web-fixtures/form.html in any browser/Playwright and evaluate this function.
async () => {
  await new Promise((r, j) => { const s = document.createElement('script'); s.src = '/extension/content.js?' + Date.now(); s.onload = r; s.onerror = j; document.head.appendChild(s); });
  const u = globalThis.__ucaContent;
  const id = (label) => +u('find', { sel: { name: label } }).text.match(/^e(\d+)/)[1];
  const snap = u('snapshot', {});
  const fails = [];
  const check = (ok, what) => { if (!ok) fails.push(what); };
  check(!/Hidden|Aria hidden/.test(snap.text), 'hidden elements must be skipped');
  check(/Shadow button/.test(snap.text) && /In frame/.test(snap.text), 'shadow DOM and same-origin iframe');
  check(/"Пароль" ="••••" pwd/.test(snap.text), 'password masked');
  check(/"Карта" ="••••" pwd/.test(snap.text) && !snap.text.includes('4111'), 'card number masked like a password');
  check(/^e1 /m.test(snap.text), 'ids start at 1 although the page has an element id="__ucaIdBase"');
  check(/\(\d+ above, [1-9]\d* below the viewport/.test(snap.text) && !/Far below/.test(snap.text), 'offscreen summary');
  check(/^frame "localhost:\d+" \(not readable\)$/m.test(snap.text), 'cross-origin frame listed as not readable');
  check(!/frame/.test(u('find', { sel: { role: 'frame' } }).text), 'an unreadable frame is never a find result');
  u('act', { id: id('Email'), action: 'set_value', text: 'a@b.c' });
  u('act', { id: id('Message'), action: 'type', text: 'Привет, мир!' });
  u('act', { id: id('Controlled'), action: 'set_value', text: 'react ok' });
  u('act', { id: id('Согласен с условиями'), action: 'click' });
  u('act', { id: id('Город'), action: 'select', text: 'Одесса' });
  u('act', { id: id('Custom div button'), action: 'click' });
  check(u('act', { id: id('Docs'), action: 'rect' }).needTrusted === true, 'target=_blank needs trusted click');
  // P3.T10c: a real click is checked against what is on top; expand/collapse/select do not flip a known state back.
  check(u('act', { id: id('Under overlay'), action: 'rect' }).covered === true, 'an overlaid button is covered');
  check(u('act', { id: id('Отправить'), action: 'rect' }).covered === false, 'a free button is not covered');
  check(u('act', { id: id('Section'), action: 'expand' }).already === true && !document.getElementById('sect').dataset.clicks, 'expand of an open section clicks nothing');
  u('act', { id: id('Section'), action: 'collapse' });
  check(document.getElementById('sect').dataset.clicks === '1', 'collapse of an open section clicks it');
  u('act', { id: id('Отправить'), action: 'click' });
  check(document.getElementById('status').textContent === 'submitted:a@b.c', 'form submit with value');
  check(document.getElementById('editor').innerText === 'Привет, мир!', 'contenteditable');
  check(document.querySelector('[aria-label=Controlled]').dataset.onchange === 'react ok', 'controlled input onChange');
  check(document.getElementById('divbtn').dataset.clicked === 'yes', 'div button');
  check(/on$/.test(u('find', { sel: { role: 'check' } }).text), 'checkbox on');
  check(/STALE_REF/.test(u('act', { id: 9999, action: 'click' }).error), 'stale ref error');
  // P3.T10c: an Enter in a form field presses the form's default button (judged like a click on it); a textarea, a
  // checkbox or a field without a form submit nothing. The field's value goes to the dialog, a secret's never.
  const em = u('describe', { id: id('Email') });
  check(em.submit === 'Отправить' && em.value === 'a@b.c', `describe: the default button and the value (${em.submit}, ${em.value})`);
  check(u('describe', { id: id('Комментарий') }).submit === null, 'a textarea submits nothing');
  check(u('describe', { id: id('Согласен с условиями') }).submit === null, 'a checkbox submits nothing');
  check(u('describe', { id: id('Controlled') }).submit === null, 'a field outside a form submits nothing');
  const pw = u('describe', { id: id('Пароль') });
  check(pw.pwd === true && pw.value === '' && pw.submit === 'Отправить', 'a password field: no value, the form\'s button');
  document.getElementById('email').focus();
  check(u('focused', {}).submit === 'Отправить', 'focused: the default button of the focused field');
  check(u('focused', {}).vis === document.visibilityState, 'focused: whether the page is shown (the browser drops input to a hidden one)');
  // P3.T10b watch: changes signal within 150 ms (several coalesce into one), nothing once unwatched, counted per wait.
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const signals = [];
  globalThis.__ucaOnDom = () => signals.push(performance.now());
  const mutate = () => document.body.appendChild(document.createElement('span'));
  mutate(); await sleep(250);
  check(signals.length === 0, 'no signal without a watch');
  check(u('watch', { on: true }).watching === 1, 'watch on');
  const t0 = performance.now();
  mutate(); mutate(); document.getElementById('status').setAttribute('data-x', '1');
  await sleep(300);
  check(signals.length === 1, `changes coalesce into one signal (got ${signals.length})`);
  check(signals.length > 0 && signals[0] - t0 <= 50, `the first change signals at once (took ${Math.round((signals[0] ?? 1e9) - t0)} ms)`);
  const tick = () => new Promise((r) => setTimeout(r, 0));
  mutate(); await tick(); mutate(); await tick(); mutate();
  await sleep(300);
  check(signals.length === 3, `one signal at once, the changes right after it into one trailing signal (got ${signals.length})`);
  u('watch', { on: true });
  check(u('watch', { on: false }).watching === 1, 'a second wait keeps it on');
  mutate(); await sleep(250);
  check(signals.length === 4, 'still signals while one wait remains');
  check(u('watch', { on: false }).watching === 0, 'last wait off');
  mutate(); await sleep(250);
  check(signals.length === 4, 'no signal once unwatched');
  check(u('watch', { on: false }).watching === 0, 'never below zero');
  delete globalThis.__ucaOnDom;
  // P3.T10c: a frame whose body is the editor (TinyMCE, CKEditor 4) has the focus on that body, not on the frame.
  const ed = document.createElement('iframe');
  ed.srcdoc = '<body contenteditable="true" aria-label="Rich editor"></body>';
  await new Promise((r) => { ed.onload = r; document.body.appendChild(ed); });
  ed.contentDocument.body.focus();
  const fr = u('focused', {});
  check(fr.role === 'edit' && fr.id === id('Rich editor'), `focused: the frame's editor body (${fr.role}, ${fr.id})`);
  // Ids stay inside the document's span: past its end those of removed elements are reused, under a new document id
  // (so the daemon refuses every older ref). A frame with its own script instance and a span of 10.
  const sp = document.createElement('iframe');
  sp.srcdoc = '<body>' + [1, 2, 3, 4, 5].map((i) => `<button>Old ${i}</button>`).join('') + '</body>';
  await new Promise((r) => { sp.onload = r; document.body.appendChild(sp); });
  sp.contentWindow.__ucaIdSpan = 10;
  await new Promise((r, j) => { const s = sp.contentDocument.createElement('script'); s.src = '/extension/content.js?' + Date.now(); s.onload = r; s.onerror = j; sp.contentDocument.head.appendChild(s); });
  const fu = sp.contentWindow.__ucaContent;
  const doc1 = fu('snapshot', {}).doc;
  sp.contentDocument.querySelectorAll('button').forEach((b, i) => { if (i < 3) b.remove(); });
  for (let i = 1; i <= 6; i++) sp.contentDocument.body.insertAdjacentHTML('beforeend', `<button>New ${i}</button>`);
  const s2 = fu('snapshot', {});
  const got = [...s2.text.matchAll(/^e(\d+) /gm)].map((m) => +m[1]);
  check(s2.doc !== doc1, 'past the span the document id changes');
  check(got.length === 8 && got.every((n) => n >= 1 && n < 10) && new Set(got).size === got.length, `ids stay in the span, unique (${got})`);
  return fails.length ? { FAIL: fails } : 'OK';
}
