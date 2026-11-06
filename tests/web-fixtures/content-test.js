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
  check(/1 below the viewport/.test(snap.text), 'offscreen summary');
  check(/^frame "localhost:\d+" \(not readable\)$/m.test(snap.text), 'cross-origin frame listed as not readable');
  check(!/frame/.test(u('find', { sel: { role: 'frame' } }).text), 'an unreadable frame is never a find result');
  u('act', { id: id('Email'), action: 'set_value', text: 'a@b.c' });
  u('act', { id: id('Message'), action: 'type', text: 'Привет, мир!' });
  u('act', { id: id('Controlled'), action: 'set_value', text: 'react ok' });
  u('act', { id: id('Согласен с условиями'), action: 'click' });
  u('act', { id: id('Город'), action: 'select', text: 'Одесса' });
  u('act', { id: id('Custom div button'), action: 'click' });
  check(u('act', { id: id('Docs'), action: 'rect' }).needTrusted === true, 'target=_blank needs trusted click');
  u('act', { id: id('Отправить'), action: 'click' });
  check(document.getElementById('status').textContent === 'submitted:a@b.c', 'form submit with value');
  check(document.getElementById('editor').innerText === 'Привет, мир!', 'contenteditable');
  check(document.querySelector('[aria-label=Controlled]').dataset.onchange === 'react ok', 'controlled input onChange');
  check(document.getElementById('divbtn').dataset.clicked === 'yes', 'div button');
  check(/on$/.test(u('find', { sel: { role: 'check' } }).text), 'checkbox on');
  check(/STALE_REF/.test(u('act', { id: 9999, action: 'click' }).error), 'stale ref error');
  return fails.length ? { FAIL: fails } : 'OK';
}
