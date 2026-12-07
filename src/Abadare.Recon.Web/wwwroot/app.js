/* Abadare Recon Portal – single-page app. Talks to the JSON API under /api.
   No inline scripts or styles (strict CSP): all actions go through data-a attributes handled at the bottom.
   Screens: Home · Upload · Day statements · Cheques · Petty cash · Exports · Bank reconciliation · Administration · Audit log. */

// ---------- helpers ----------
const $ = s => document.querySelector(s);
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmt = n => (n == null || isNaN(n)) ? '–' : Number(n).toLocaleString('en-KE', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const fmt0 = n => (n == null || isNaN(n)) ? '–' : Number(n).toLocaleString('en-KE', { maximumFractionDigits: 0 });
const MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const dshow = d => { if (!d) return '–'; const [y, m, dd] = String(d).slice(0, 10).split('-'); return `${dd} ${MON[+m - 1]} ${y}`; };
const dtshow = t => { if (!t) return '–'; const x = new Date(t); return `${dshow(iso(x))} ${String(x.getHours()).padStart(2, '0')}:${String(x.getMinutes()).padStart(2, '0')}`; };
const iso = d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
const today = () => iso(new Date());
const addDays = (s, n) => { const d = new Date(s + 'T00:00:00'); d.setDate(d.getDate() + n); return iso(d); };
const monthStart = () => today().slice(0, 8) + '01';
const ROLE = { Accountant: 'Accountant', Auditor: 'Internal Auditor', SystemAdmin: 'System Admin' };
const KIND = { Customer: 'Customer receipt', Vendor: 'Supplier payment', GlAccount: 'G/L account', PettyCashTopUp: 'Petty cash (top-up / banking)', Excluded: 'Excluded' };
const PKIND = { Receipt: 'Cash received', Payment: 'Payment voucher', TopUp: 'Top-up from bank', Banking: 'Cash banked', CountAdjustment: 'Count difference' };
const JNL = { CASHRECEIPT: 'Cash Receipt Journal', PAYMENT: 'Payment Journal', GENERAL: 'General Journal' };
const pill = (t, cls) => `<span class="pill ${cls || ''}">${esc(t)}</span>`;
const sel = (id, opts, v, attrs = '') => `<select id="${id}" ${attrs}>${opts.map(([k, l]) => `<option value="${esc(k)}" ${String(k) === String(v ?? '') ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`;
const val = id => { const e = document.getElementById(id); return e ? (e.type === 'checkbox' ? e.checked : e.value.trim()) : ''; };
const num = id => { const v = val(id).replace(/,/g, ''); return v === '' ? 0 : Number(v); };

class ApiError extends Error { constructor(msg, status) { super(msg); this.status = status; } }
async function api(method, url, body, form) {
  const opt = { method, headers: { Accept: 'application/json' }, credentials: 'same-origin' };
  if (form) opt.body = form;
  else if (body !== undefined) { opt.headers['Content-Type'] = 'application/json'; opt.body = JSON.stringify(body); }
  const r = await fetch(url, opt);
  if (r.status === 401 && !url.startsWith('/api/auth/login')) { S.me = null; render(); throw new ApiError('Your session ended. Sign in again.', 401); }
  const ct = r.headers.get('content-type') || '';
  const data = r.status === 204 ? null : ct.includes('json') ? await r.json() : await r.text();
  if (!r.ok) throw new ApiError((data && data.error) || (r.status === 403 ? 'You are not allowed to do that.' : r.status === 429 ? 'Too many attempts. Wait a minute and try again.' : `Request failed (${r.status}).`), r.status);
  return data;
}
function toast(msg, bad) { const t = $('#toast'); t.innerHTML = `<div class="toast ${bad ? 'bad' : ''}" role="status">${esc(msg)}</div>`; clearTimeout(toast.h); toast.h = setTimeout(() => t.innerHTML = '', bad ? 7000 : 3500); }
function modal(html) { $('#modal').innerHTML = html ? `<div class="modal-bg" data-a="modal-bg"><div class="modal" role="dialog" aria-modal="true">${html}</div></div>` : ''; const f = $('#modal input:not([type=checkbox]),#modal select,#modal textarea'); if (f) f.focus(); }
const busy = async (el, fn) => { el?.classList.add('spin'); if (el) el.disabled = true; try { return await fn(); } catch (e) { toast(e.message, true); } finally { el?.classList.remove('spin'); if (el) el.disabled = false; } };
async function download(url) {
  const r = await fetch(url, { credentials: 'same-origin' });
  if (!r.ok) { let m = `Download failed (${r.status}).`; try { m = (await r.json()).error || m; } catch { } throw new Error(m); }
  const cd = r.headers.get('content-disposition') || ''; const m = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(cd);
  const blob = await r.blob(); const a = document.createElement('a'); a.href = URL.createObjectURL(blob); a.download = m ? decodeURIComponent(m[1]) : 'download';
  document.body.appendChild(a); a.click(); a.remove(); setTimeout(() => URL.revokeObjectURL(a.href), 5000);
}

// ---------- state ----------
const S = { me: null, lk: null, version: null, notes: null };
const UI = { days: { account: '', from: addDays(today(), -14), to: today() }, cq: { status: 'Open' }, petty: { from: monthStart(), to: today() }, rec: { account: '', from: monthStart(), to: today() }, admin: 'users', day: null };
const route = () => { const h = location.hash.replace(/^#\/?/, '') || 'home'; return h.split('/'); };
const go = h => { if (location.hash === '#/' + h) render(); else location.hash = '#/' + h; };
const isRole = (...r) => S.me && r.includes(S.me.role);
const acc = () => isRole('Accountant');
const ACCT = id => (S.lk?.accounts || []).find(a => a.id === id) || { id, name: id, currency: '' };
const cur = a => a?.currency || 'KES';
const parties = k => (S.lk?.parties || []).filter(p => p.kind === k && !p.blocked);
const pname = (k, no) => (S.lk?.parties || []).find(p => p.kind === k && p.no === no)?.name || '';

// ---------- theme (Auto / Light / Dark per user on this browser) ----------
const THEME = { auto: 'Auto', light: 'Light', dark: 'Dark' };
const themeKey = () => `theme:${S.me?.id ?? 'signed-out'}`;
function getTheme() { try { return localStorage.getItem(themeKey()) || 'auto'; } catch { return 'auto'; } }
function applyTheme() { const t = getTheme(); if (t === 'auto') delete document.documentElement.dataset.theme; else document.documentElement.dataset.theme = t; }
function nextTheme() { const k = Object.keys(THEME); const t = k[(k.indexOf(getTheme()) + 1) % k.length]; try { localStorage.setItem(themeKey(), t); } catch { } applyTheme(); }
const BELL = '<svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9"/><path d="M10.3 21a1.94 1.94 0 0 0 3.4 0"/></svg>';

// ---------- boot ----------
async function boot() {
  try { S.version = await api('GET', '/api/version'); } catch { S.version = { label: 'Abadare Recon Portal', environment: 'live' }; }
  try { S.me = await api('GET', '/api/me'); } catch { S.me = null; }
  if (S.me && !S.me.mustChangePin) await loadLookups();
  render();
}
async function loadLookups() { S.lk = await api('GET', '/api/lookups'); }
async function loadNotes() { try { S.notes = await api('GET', '/api/notifications'); } catch { S.notes = S.notes || { items: [] }; } }
window.addEventListener('hashchange', () => render());

async function render() {
  const root = $('#root');
  applyTheme();
  if (!S.me) { root.innerHTML = loginView(); return; }
  if (S.me.mustChangePin) { root.innerHTML = changePinView(); return; }
  if (!S.lk) await loadLookups();
  const [view, a1] = route();
  await loadNotes();
  let body = '';
  try {
    body = await ({
      home: homeView, upload: uploadView, days: daysView, day: () => dayView(+a1), cheques: chequesView, petty: pettyView,
      exports: exportsView, bankrec: bankrecView, admin: () => adminView(a1 || UI.admin), audit: auditView, pin: () => changePinView(true)
    }[view] || homeView)();
  } catch (e) { body = `<div class="note bad">${esc(e.message)}</div>`; }
  root.innerHTML = shell(view, body);
}

function shell(view, body) {
  const v = S.version || {}; const test = v.environment && v.environment !== 'live';
  const nav = [['home', 'Home', true], ['upload', 'Uploads', acc() || isRole('Auditor')], ['days', 'Day statements', true], ['cheques', 'Cheques', true],
    ['petty', 'Petty cash', true], ['exports', 'BC exports', true], ['bankrec', 'Bank reconciliation', true],
    ['admin', 'Administration', isRole('SystemAdmin')], ['audit', 'Audit log', isRole('SystemAdmin', 'Auditor')]].filter(n => n[2]);
  const on = k => view === k || (k === 'days' && view === 'day');
  const n = S.notes?.items?.length || 0;
  return `<div class="app"><nav class="nav noprint" aria-label="Main">
    <div class="brand"><img src="logo.png?v=2" alt="Abadare Chemicals"><div><b>Recon Portal</b><span class="small">${esc(S.lk?.settings?.companyName || 'Abadare Chemicals')}</span></div></div>
    ${nav.map(([k, l]) => `<button class="navbtn ${on(k) ? 'on' : ''}" data-a="go" data-h="${k}">${l}</button>`).join('')}
    <div class="foot">${esc(S.me.name)}<br>${ROLE[S.me.role] || S.me.role}<br><button class="lnk small" data-a="go" data-h="pin">Change PIN</button> · <button class="lnk small" data-a="theme">Theme: ${THEME[getTheme()]}</button> · <button class="lnk small" data-a="logout">Sign out</button></div></nav>
   <div class="main"><div class="top noprint"><div class="grow"><span class="eyebrow">Abadare Recon Portal</span></div>${test ? `<span class="badge-test">${esc(String(v.environment).toUpperCase())}</span>` : ''}
    <button class="bell ${n ? 'on' : ''}" data-a="notes" aria-label="Reminders: ${n}" title="Reminders">${BELL}${n ? `<span class="cnt">${n}</span>` : ''}</button><span class="small muted">${esc(S.me.name)}</span></div>
    <div class="mobile-nav noprint"><label class="f">Go to<select data-c="mnav" aria-label="Go to page">${nav.map(([k, l]) => `<option value="${k}" ${on(k) ? 'selected' : ''}>${esc(l)}</option>`).join('')}<option value="pin">Change PIN</option></select></label><button class="btn sm ghost" data-a="logout">Sign out</button></div>
    <div class="work">${body}</div>
    <div class="footer noprint"><span>${esc(v.label || '')}</span><span>Product developed by <span class="zelo">Zelo AI</span> · © 2026 Zelo Technologies</span></div></div></div>`;
}

function loginView() {
  const v = S.version || {};
  return `<div class="login"><div class="login-card"><div class="login-side"><img class="logo-full" src="logo-full.png?v=2" alt="Abadare Chemicals Ltd"><h1>Recon Portal</h1><p>Receipts, cheques, petty cash and bank reconciliation for Abadare Chemicals.</p><p class="small">${esc(v.label || '')}</p></div>
   <div class="login-main"><form class="pinbox" data-f="login"><h2>Sign in</h2>
    <label class="f">Phone number<input type="tel" id="lg-phone" autocomplete="username" placeholder="07xx xxx xxx" required></label>
    <label class="f">PIN<input type="password" id="lg-pin" inputmode="numeric" autocomplete="current-password" required></label>
    <div id="lg-err" class="err"></div><button class="btn primary" type="submit">Sign in</button>
    <p class="small muted">Forgot your PIN or locked out? Ask the System Admin to issue a new one.</p></form>
    <p class="small muted">Product developed by <span class="zelo">Zelo AI</span> · © 2026 Zelo Technologies</p></div></div></div>`;
}
function changePinView(voluntary) {
  const form = `<form class="pinbox panel" data-f="pin"><h2>${voluntary ? 'Change your PIN' : 'Choose your own PIN'}</h2>${voluntary ? '' : '<p class="small muted">You signed in with a temporary PIN. Choose a personal PIN before you continue.</p>'}
   <label class="f">Current PIN<input type="password" id="cp-cur" inputmode="numeric" autocomplete="current-password" required></label>
   <label class="f">New PIN (4–6 digits)<input type="password" id="cp-new" inputmode="numeric" autocomplete="new-password" required></label>
   <label class="f">Repeat new PIN<input type="password" id="cp-new2" inputmode="numeric" autocomplete="new-password" required></label>
   <div id="cp-err" class="err"></div><div class="row"><button class="btn primary" type="submit">Save PIN</button>${voluntary ? '' : '<button class="btn ghost" type="button" data-a="logout">Sign out</button>'}</div></form>`;
  return voluntary ? form : `<div class="login">${form}</div>`;
}
function notesModal() {
  const items = S.notes?.items || [];
  modal(`<h2>Reminders</h2>${items.length ? `<div class="grid gap6">${items.map(i => `<div class="note warn small"><b>${esc(i.title)}</b><br>${esc(i.text)} <button class="lnk small" data-a="go-close" data-h="${esc(i.link)}">Open</button></div>`).join('')}</div>` : '<p>Nothing to do.</p>'}
   <div class="row"><button class="btn ghost" data-a="close">Close</button></div>`);
}

// ---------- home ----------
async function homeView() {
  const d = await api('GET', '/api/dashboard');
  const tile = (l, v, h, alert, sub) => `<button class="kpi ${alert ? 'alert' : ''}" data-a="go" data-h="${h}"><span class="eyebrow">${l}</span><span class="v">${v}</span>${sub ? `<span class="sub">${sub}</span>` : ''}</button>`;
  return `<div><div class="eyebrow">${esc(S.lk.settings.companyName)}</div><h1>Good ${new Date().getHours() < 12 ? 'morning' : 'afternoon'}, ${esc(S.me.name.split(' ')[0])}</h1></div>
   <div class="grid g4">
    ${tile('Lines not allocated (90 days)', fmt0(d.unallocated.n), 'days', d.unallocated.n > 0, `in ${fmt0(d.unallocated.amountIn)} · out ${fmt0(d.unallocated.amountOut)}`)}
    ${tile('Days open', d.openDays, 'days', d.openDays > 0)}
    ${tile('Allocations waiting for export', d.notExported, 'exports', d.notExported > 0)}
    ${tile('Cheques held (not banked)', d.chequesHeld.n, 'cheques', d.chequesHeld.due > 0, `KES ${fmt0(d.chequesHeld.amount)} · ${d.chequesHeld.due} due to bank`)}
    ${tile('Cheques banked, not cleared', d.banked, 'cheques', false)}
    ${tile('Petty cash balance', fmt0(d.petty.balance), 'petty', d.petty.float > 0 && d.petty.balance < d.petty.float * 0.25, `float ${fmt0(d.petty.float)}`)}
   </div>
   <div class="panel"><div class="row between"><h2>Bank statements loaded</h2>${acc() ? '<button class="btn primary" data-a="go" data-h="upload">Upload</button>' : ''}</div>
    <div class="tablewrap mt8"><table><thead><tr><th>Account</th><th>Currency</th><th>Used for</th><th>Latest statement date</th></tr></thead><tbody>
    ${d.statements.map(s => `<tr><td><b>${esc(s.name)}</b> <span class="small muted mono">${esc(s.id)}</span></td><td>${esc(s.currency || 'KES')}</td><td>${esc(s.purpose)}</td><td>${s.to ? dshow(s.to) : '<span class="muted">none yet</span>'}</td></tr>`).join('') || '<tr><td colspan="4" class="muted">No bank accounts yet. The System Admin adds them under Administration → Bank accounts.</td></tr>'}</tbody></table></div></div>
   <div class="panel"><h2>How the day works</h2><ol class="small">
    <li>Upload yesterday's bank statement CSV for each account, and (when BC has new invoices) the open Customer / Vendor Ledger Entries.</li>
    <li>Open the day statement. The portal suggests the customer and invoices for each receipt (customer no., invoice no., a payer seen before, or the payer's name). Check each one, change it where needed, and allocate bank charges, transfers and petty cash top-ups.</li>
    <li>Finalise the day and download the BC journals (Cash Receipt, Payment, General). Import them in BC.</li>
    <li>Record cheques when they are received; bank post-dated ones on their date (the bell reminds you). Keep the petty cash book and count the cash.</li></ol></div>`;
}

// ---------- uploads ----------
async function uploadView() {
  const [ups, lups] = await Promise.all([api('GET', '/api/statements/uploads'), api('GET', '/api/ledger/uploads')]);
  const accts = S.lk.accounts.filter(a => a.isActive);
  const us = Object.fromEntries(accts.map(a => [a.id, a.name]));
  return `<h1>Uploads</h1>
  ${acc() ? `<div class="grid g2">
   <div class="panel"><h2>Bank statement (CSV)</h2><p class="small muted">Download the statement as CSV from Co-op internet banking. Lines already uploaded are skipped, so overlapping periods are safe.</p>
    <div class="row end"><label class="f">Account${sel('up-acct', [['', '— choose —'], ...accts.map(a => [a.id, `${a.name} (${cur(a)})`])], '')}</label>
    <label class="f">File<input type="file" id="up-file" accept=".csv,text/csv"></label><button class="btn" data-a="stmt-preview">Check file</button></div><div id="up-res" class="mt8"></div></div>
   <div class="panel"><h2>BC open ledger entries</h2><p class="small muted">In BC open <b>Customer Ledger Entries</b> (or <b>Vendor Ledger Entries</b>), filter <i>Open = Yes</i>, show Remaining Amount, Due Date and External Document No., then <i>Open in Excel</i>. The upload replaces the previous open entries of that kind.</p>
    <div class="row end"><label class="f">Ledger${sel('lg-kind', [['C', 'Customer Ledger Entries'], ['V', 'Vendor Ledger Entries']], 'C')}</label>
    <label class="f">File<input type="file" id="lg-file" accept=".xlsx,.csv"></label><button class="btn" data-a="ledger-preview">Check file</button></div><div id="lg-res" class="mt8"></div>
    <details class="mt12"><summary class="small">Customer / vendor list (optional: adds phone numbers)</summary><div class="row end mt8"><label class="f">List${sel('pt-kind', [['C', 'Customers'], ['V', 'Vendors']], 'C')}</label><label class="f">File<input type="file" id="pt-file" accept=".xlsx,.csv"></label><button class="btn" data-a="parties-upload">Upload list</button></div></details></div>
  </div>` : ''}
  <div class="panel"><h2>Statement uploads</h2><div class="tablewrap mt8 mh420"><table><thead><tr><th>When</th><th>By</th><th>Account</th><th>File</th><th>Period</th><th class="num">Lines</th><th class="num">New</th></tr></thead><tbody>
   ${ups.map(u => `<tr><td>${dtshow(u.uploadedAt)}</td><td>${esc(u.by)}</td><td>${esc(us[u.bankAccountId] || u.bankAccountId)}</td><td class="small">${esc(u.fileName)}</td><td>${dshow(u.fromDate)} – ${dshow(u.toDate)}</td><td class="num">${u.linesInFile}</td><td class="num">${u.linesAdded}</td></tr>`).join('') || '<tr><td colspan="7" class="muted">None yet.</td></tr>'}</tbody></table></div></div>
  <div class="panel"><h2>Ledger uploads</h2><div class="tablewrap mt8 mh320"><table><thead><tr><th>When</th><th>By</th><th>Ledger</th><th>File</th><th class="num">Open entries</th><th class="num">Remaining</th></tr></thead><tbody>
   ${lups.map(u => `<tr><td>${dtshow(u.uploadedAt)}</td><td>${esc(u.by)}</td><td>${u.kind === 'V' ? 'Vendor' : 'Customer'}</td><td class="small">${esc(u.fileName)}</td><td class="num">${u.rows}</td><td class="num">${fmt(u.total)}</td></tr>`).join('') || '<tr><td colspan="6" class="muted">None yet.</td></tr>'}</tbody></table></div></div>`;
}
function stmtForm(confirm) {
  const f = $('#up-file')?.files?.[0]; if (!val('up-acct')) throw new Error('Choose the account.'); if (!f) throw new Error('Choose the CSV file.');
  const fd = new FormData(); fd.append('file', f, f.name); fd.append('accountId', val('up-acct')); fd.append('confirm', confirm ? 'true' : 'false'); return fd;
}
function ledgerForm(confirm) {
  const f = $('#lg-file')?.files?.[0]; if (!f) throw new Error('Choose the exported file.');
  const fd = new FormData(); fd.append('file', f, f.name); fd.append('kind', val('lg-kind')); fd.append('confirm', confirm ? 'true' : 'false'); return fd;
}

// ---------- day statements ----------
async function daysView() {
  const f = UI.days;
  const rows = await api('GET', `/api/days?account=${encodeURIComponent(f.account)}&from=${f.from}&to=${f.to}`);
  const st = s => s === 'Finalised' ? pill('Finalised', 'p-closed') : s === 'Open' ? pill('Open', 'p-rev') : pill('Not started', 'p-draft');
  return `<div class="row between"><h1>Day statements</h1></div>
   <div class="filters"><label class="f">Account${sel('dy-acct', [['', 'All accounts'], ...S.lk.accounts.map(a => [a.id, a.name])], f.account, 'data-c="days"')}</label>
    <label class="f">From<input type="date" id="dy-from" value="${f.from}" data-c="days"></label><label class="f">To<input type="date" id="dy-to" value="${f.to}" data-c="days"></label></div>
   <div class="panel"><div class="tablewrap mh560"><table><thead><tr><th>Date</th><th>Account</th><th>Status</th><th class="num">Lines</th><th class="num">Money in</th><th class="num">Money out</th><th class="num">Not allocated</th><th>Prepared by</th><th></th></tr></thead><tbody>
   ${rows.map(r => `<tr><td>${dshow(r.date)}</td><td>${esc(ACCT(r.account).name)}</td><td>${st(r.status)}</td><td class="num">${r.lines}</td><td class="num">${fmt(r.moneyIn)}</td><td class="num">${fmt(r.moneyOut)}</td>
     <td class="num">${r.unallocated ? `<b>${r.unallocated}</b> · ${fmt(r.unallocatedAmount)}` : '<span class="muted">0</span>'}</td><td>${esc(r.preparer || '')}</td>
     <td>${r.id ? `<button class="btn sm" data-a="go" data-h="day/${r.id}">Open</button>` : acc() ? `<button class="btn sm primary" data-a="day-start" data-acct="${esc(r.account)}" data-date="${r.date}">Start</button>` : ''}</td></tr>`).join('') || '<tr><td colspan="9" class="muted">No statement lines in this period. Upload bank statements first.</td></tr>'}
   </tbody></table></div></div>`;
}

async function dayView(id) {
  const d = await api('GET', `/api/days/${id}`); UI.day = d;
  const day = d.day, a = d.account, open = day.status === 'Open', can = acc() && open, t = d.totals;
  const line = l => {
    const amt = l.moneyIn || -l.moneyOut;
    const al = l.allocations.map(x => `<div class="a">${pill(KIND[x.kind] || x.kind, x.kind === 'Excluded' ? 'p-draft' : 'p-closed')} ${esc(x.accountNo || '')} ${esc(x.name || '')} <b class="mono">${fmt(x.amount)}</b>
       ${x.applies.length ? `<span class="small muted">→ ${x.applies.map(p => `${esc(p.docNo)} ${fmt(p.amount)}`).join(', ')}</span>` : ''}${x.note ? ` <span class="small muted">${esc(x.note)}</span>` : ''}
       ${x.exported ? pill('exported', 'p-sub') : can ? ` <button class="lnk small" data-a="alloc-del" data-id="${x.id}">remove</button>` : ''}</div>`).join('');
    const s = l.suggestion;
    const sg = s && l.remaining > 0 ? `<div class="sugg">${s.kind ? `Suggested: <b>${esc(KIND[s.kind])}</b> ${esc(s.accountNo || '')} ${esc(s.name || '')}${s.applies.length ? ' → ' + s.applies.map(p => `${esc(p.docNo)} ${fmt(p.amount)}`).join(', ') : ''}${s.onAccount > 0 && s.kind !== 'Excluded' ? ` · on account ${fmt(s.onAccount)}` : ''}<br>` : ''}<span class="muted">${esc(s.note)}</span></div>` : '';
    return `<tr class="${l.remaining > 0 ? '' : 'done'}"><td class="mono small">${esc(l.docNo)}<br><span class="muted">${esc(l.channel)}</span></td>
     <td class="small">${esc(l.reference || '')}${l.payer ? `<br>${esc(l.payer)}` : ''}${l.phone ? `<br><span class="muted">${esc(l.phone)}</span>` : ''}</td>
     <td class="small">${esc(l.details)}</td><td class="num ${amt < 0 ? 'neg' : ''}">${fmt(amt)}</td><td class="num">${l.remaining > 0 ? `<b>${fmt(l.remaining)}</b>` : '<span class="muted">0.00</span>'}</td>
     <td><div class="alloc">${al}${sg}</div></td>
     <td class="nw">${can && l.remaining > 0 ? `${s?.kind ? `<button class="btn sm primary" data-a="sugg-ok" data-id="${l.id}">Accept</button>` : ''}<button class="btn sm" data-a="alloc-new" data-id="${l.id}">Allocate…</button>` : ''}</td></tr>`;
  };
  const sugg = d.lines.filter(l => l.remaining > 0 && l.suggestion?.kind).length;
  return `<div class="row between"><div><div class="eyebrow">${esc(a.name)} · ${esc(cur(a))}</div><h1>${esc(day.no)} · ${dshow(day.date)}</h1>
     <div class="small muted">${open ? pill('Open', 'p-rev') : pill('Finalised', 'p-closed')} Prepared by ${esc(day.preparer)}${day.finalisedAt ? ` · finalised ${dtshow(day.finalisedAt)} by ${esc(day.finalisedBy)}` : ''}</div></div>
    <div class="row">${can && sugg ? `<button class="btn" data-a="day-accept">Accept ${sugg} suggestion(s)</button>` : ''}${can ? '<button class="btn primary" data-a="day-final">Finalise day</button>' : ''}
     ${acc() && !open ? '<button class="btn" data-a="day-reopen">Reopen</button>' : ''}<button class="btn ghost" data-a="go" data-h="days">Back</button></div></div>
   <div class="grid g4"><div class="kpi"><span class="eyebrow">Money in</span><span class="v">${fmt(t.moneyIn)}</span></div><div class="kpi"><span class="eyebrow">Money out</span><span class="v">${fmt(t.moneyOut)}</span></div>
    <div class="kpi ${t.open ? 'alert' : ''}"><span class="eyebrow">Not allocated</span><span class="v">${fmt(t.unallocated)}</span><span class="sub">${t.open} line(s)</span></div>
    <div class="kpi"><span class="eyebrow">Allocated</span><span class="v">${fmt(t.allocated)}</span><span class="sub">${t.byKind.map(k => `${KIND[k.kind] || k.kind}: ${fmt0(k.amount)}`).join(' · ')}</span></div></div>
   ${a.currency ? `<div class="panel row end"><label class="f">Exchange rate (KES per 1 ${esc(a.currency)})<input id="dy-rate" type="number" step="0.0001" value="${day.exchangeRate ?? ''}" ${can ? '' : 'disabled'}></label>${can ? '<button class="btn sm" data-a="day-rate">Save rate</button>' : ''}<span class="small muted">Used for Amount (LCY) on the journals. Leave blank to let BC use its own exchange rate table.</span></div>` : ''}
   <div class="panel"><div class="tablewrap"><table><thead><tr><th>Doc no.</th><th>Reference / payer</th><th>Narration</th><th class="num">Amount</th><th class="num">Left</th><th>Allocation</th><th></th></tr></thead><tbody>
    ${d.lines.map(line).join('') || '<tr><td colspan="7" class="muted">No lines.</td></tr>'}</tbody></table></div></div>
   <div class="panel"><div class="row between"><h2>BC journals</h2></div>
    ${!open && acc() ? `<div class="row mt8">${t.toExport.map(x => `<button class="btn primary" data-a="exp-day" data-j="${x.journal}">${JNL[x.journal]} · ${x.n} · ${fmt0(x.amount)}</button>`).join('') || '<span class="muted small">Everything from this day has been exported.</span>'}</div>` : open ? '<p class="small muted">Finalise the day to export its journals.</p>' : ''}
    ${d.exports.length ? `<div class="tablewrap mt8"><table><thead><tr><th>Export</th><th>Journal</th><th class="num">Lines</th><th class="num">Total</th><th>By</th><th></th></tr></thead><tbody>${d.exports.map(expRow).join('')}</tbody></table></div>` : ''}</div>
   <div class="panel"><label class="f">Notes<textarea id="dy-notes" rows="2" ${can ? '' : 'disabled'}>${esc(day.notes || '')}</textarea></label>${can ? '<div class="row mt8"><button class="btn sm" data-a="day-notes">Save notes</button></div>' : ''}</div>`;
}
const expRow = e => `<tr class="${e.cancelled ? 'done' : ''}"><td class="small">${esc(e.fileName)}${e.cancelled ? `<br>${pill('cancelled', 'p-ret')} ${esc(e.cancelReason)}` : ''}</td><td>${JNL[e.journal]}</td><td class="num">${e.lines}</td><td class="num">${fmt(e.total)}</td><td class="small">${esc(e.by)}<br>${dtshow(e.at)}</td>
  <td class="nw">${e.cancelled ? '' : `<button class="btn sm" data-a="exp-dl" data-id="${e.id}">Download</button>${acc() ? ` <button class="btn sm danger" data-a="exp-cancel" data-id="${e.id}">Cancel</button>` : ''}`}</td></tr>`;

// Allocation dialog: what the line is, the party, and the invoices it pays.
async function allocModal(lineId, preset) {
  const l = UI.day.lines.find(x => x.id === lineId); const s = preset || l.suggestion || {};
  const inflow = l.moneyIn > 0;
  const kind = s.kind || (inflow ? 'Customer' : 'Vendor');
  UI.alloc = { line: l, kind, party: s.accountNo || '', docs: [], applies: Object.fromEntries((s.applies || []).map(a => [a.docNo, a.amount])) };
  modal(`<h2>Allocate ${esc(l.docNo)} · ${fmt(l.remaining)}</h2><p class="small muted">${esc(l.details)}</p>
   <div class="fields row end"><label class="f">This line is${sel('al-kind', Object.entries(KIND), kind, 'data-c="al-kind"')}</label>
    <label class="f">Amount<input id="al-amt" type="number" step="0.01" value="${l.remaining}"></label></div>
   <div id="al-body" class="mt8"></div>
   <label class="f mt8">Note<input id="al-note" maxlength="500" placeholder="Required when excluding a line"></label>
   <div id="al-err" class="err"></div><div class="row mt8"><button class="btn primary" data-a="alloc-save">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
  await allocBody();
}
async function allocBody() {
  const A = UI.alloc; const k = A.kind; const box = $('#al-body'); if (!box) return;
  if (k === 'Customer' || k === 'Vendor') {
    const pk = k === 'Customer' ? 'C' : 'V';
    if (A.party) A.docs = await api('GET', `/api/ledger/open?kind=${pk}&party=${encodeURIComponent(A.party)}`); else A.docs = [];
    const inv = A.docs.filter(d => Math.abs(d.left) > 0);
    box.innerHTML = `<label class="f">${k === 'Customer' ? 'Customer' : 'Vendor'}<input id="al-party" list="al-plist" value="${esc(A.party)}" placeholder="Type the number or name" data-c="al-party"></label>
     <datalist id="al-plist">${parties(pk).map(p => `<option value="${esc(p.no)}">${esc(p.name)}</option>`).join('')}</datalist>
     <div class="small muted mt4">${esc(pname(pk, A.party))}</div>
     ${A.party ? `<div class="tablewrap mt8 mh320 apps"><table><thead><tr><th>Document</th><th>Date</th><th>Due</th><th class="num">Open</th><th class="num">Apply</th></tr></thead><tbody>
      ${inv.map(d => `<tr><td>${esc(d.docType)} <b>${esc(d.docNo)}</b>${d.externalDocNo ? ` <span class="small muted">${esc(d.externalDocNo)}</span>` : ''}</td><td>${dshow(d.postingDate)}</td><td>${dshow(d.dueDate)}</td><td class="num">${fmt(Math.abs(d.left))} ${esc(d.currency || '')}</td>
       <td class="num"><input type="number" step="0.01" class="w8" data-c="al-app" data-doc="${esc(d.docNo)}" data-type="${esc(d.docType || 'Invoice')}" value="${A.applies[d.docNo] ?? ''}"></td></tr>`).join('') || '<tr><td colspan="5" class="muted">No open entries in the latest ledger upload. The amount goes on account.</td></tr>'}
      </tbody></table></div><div class="row mt4"><button class="btn sm" data-a="al-oldest">Apply oldest first</button><button class="btn sm ghost" data-a="al-clear">Clear</button><span class="small muted" id="al-sum"></span></div>` : ''}`;
    allocSum();
  } else if (k === 'GlAccount') {
    box.innerHTML = `<label class="f">G/L account no.<input id="al-gl" maxlength="20" placeholder="e.g. bank charges account"></label>`;
  } else if (k === 'PettyCashTopUp') {
    box.innerHTML = `<div class="note small">${UI.alloc.line.moneyOut > 0 ? 'Cash withdrawn to petty cash: the General Journal debits the petty cash account and credits the bank.' : 'Petty cash banked: the General Journal credits petty cash and debits the bank.'} Record the same movement in the petty cash book.</div>`;
  } else box.innerHTML = '<div class="note warn small">Excluded lines are not exported. Give the reason in the note (e.g. reversal pair, already posted in BC).</div>';
}
function allocSum() {
  const el = $('#al-sum'); if (!el) return;
  const t = Object.values(UI.alloc.applies).reduce((s, v) => s + (Number(v) || 0), 0);
  const amt = num('al-amt');
  el.textContent = `Applied ${fmt(t)} · on account ${fmt(Math.max(0, amt - t))}`;
}

// ---------- cheques ----------
async function chequesView() {
  const f = UI.cq;
  const rows = await api('GET', `/api/cheques?status=${encodeURIComponent(f.status)}`);
  const st = { Received: 'p-rev', Banked: 'p-sub', Cleared: 'p-closed', Bounced: 'p-ret', Returned: 'p-draft', Cancelled: 'p-draft' };
  const due = rows.filter(c => c.dueToBank);
  return `<div class="row between"><h1>Cheques</h1>${acc() ? '<button class="btn primary" data-a="cq-new">Record cheque</button>' : ''}</div>
   ${due.length ? `<div class="note warn">${due.length} cheque(s) are due for banking: ${due.map(c => `${esc(c.draweeBank)} ${esc(c.chequeNo)} (${dshow(c.chequeDate)})`).join(', ')}.</div>` : ''}
   <div class="filters"><label class="f">Show${sel('cq-status', [['Open', 'Open (held, banked, bounced)'], ['Received', 'Held'], ['Banked', 'Banked'], ['Cleared', 'Cleared'], ['Bounced', 'Bounced'], ['Returned', 'Returned'], ['Cancelled', 'Cancelled'], ['', 'All']], f.status, 'data-c="cq"')}</label></div>
   <div class="panel"><div class="tablewrap mh560"><table><thead><tr><th>Cheque date</th><th>Customer</th><th>Bank · cheque no.</th><th class="num">Amount</th><th>For</th><th>Status</th><th>Notes</th><th></th></tr></thead><tbody>
   ${rows.map(c => `<tr><td>${dshow(c.chequeDate)}${c.postDated ? ' ' + pill('post-dated', 'p-ref') : ''}<br><span class="small muted">received ${dshow(c.receivedOn)}</span></td>
     <td>${esc(c.customerNo)} ${esc(c.customer || '')}<br><span class="small muted">${esc(c.drawer)}</span></td><td>${esc(c.draweeBank)} <b class="mono">${esc(c.chequeNo)}</b></td><td class="num">${fmt(c.amount)}</td>
     <td class="small">${esc(c.forInvoices || '')}</td><td>${pill(c.status, st[c.status])}${c.bankedOn ? `<br><span class="small muted">banked ${dshow(c.bankedOn)} ${esc(ACCT(c.bankAccountId).name)}</span>` : ''}${c.clearedOn ? `<br><span class="small muted">cleared ${dshow(c.clearedOn)}</span>` : ''}</td>
     <td class="small">${esc(c.note || '')}</td><td class="nw">${acc() ? c.next.map(n => `<button class="btn sm" data-a="cq-status" data-id="${c.id}" data-to="${n}">${n === 'Received' ? 'Back to held' : n}</button>`).join(' ') : ''}</td></tr>`).join('') || '<tr><td colspan="8" class="muted">No cheques.</td></tr>'}
   </tbody></table></div></div>`;
}
function chequeModal() {
  modal(`<h2>Record a cheque received</h2><div class="grid g2">
   <label class="f">Customer<input id="cq-cust" list="cq-plist" placeholder="number or name"></label><datalist id="cq-plist">${parties('C').map(p => `<option value="${esc(p.no)}">${esc(p.name)}</option>`).join('')}</datalist>
   <label class="f">Drawer (name on the cheque)<input id="cq-drawer"></label>
   <label class="f">Drawn on bank<input id="cq-bank" placeholder="e.g. Equity"></label><label class="f">Cheque no.<input id="cq-no"></label>
   <label class="f">Date on the cheque<input type="date" id="cq-date" value="${today()}"></label><label class="f">Received on<input type="date" id="cq-recv" value="${today()}"></label>
   <label class="f">Amount<input type="number" step="0.01" id="cq-amt"></label><label class="f">Pays invoices (optional)<input id="cq-inv" placeholder="e.g. SI-1001, SI-1005"></label></div>
   <label class="f mt8">Note<input id="cq-note"></label><p class="small muted">A cheque dated later than today is post-dated: the bell reminds you to bank it on its date.</p>
   <div class="row"><button class="btn primary" data-a="cq-save">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
}
function chequeStatusModal(id, to) {
  const needAcct = to === 'Banked'; const needNote = ['Bounced', 'Returned', 'Cancelled'].includes(to);
  modal(`<h2>Mark cheque ${esc(to.toLowerCase())}</h2><div class="grid g2"><label class="f">Date<input type="date" id="cs-date" value="${today()}"></label>
   ${needAcct ? `<label class="f">Banked into${sel('cs-acct', S.lk.accounts.filter(a => a.isActive && a.purpose !== 'PAYMENTS').map(a => [a.id, a.name]), '')}</label>` : ''}</div>
   <label class="f mt8">${needNote ? 'Reason' : 'Note (optional)'}<input id="cs-note"></label>
   <div class="row mt8"><button class="btn primary" data-a="cs-save" data-id="${id}" data-to="${to}">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
}

// ---------- petty cash ----------
async function pettyView() {
  const f = UI.petty;
  const p = await api('GET', `/api/petty?from=${f.from}&to=${f.to}`);
  const low = p.float > 0 && p.balance < p.float * 0.25;
  return `<div class="row between"><h1>Petty cash</h1>${acc() ? `<div class="row"><button class="btn primary" data-a="pc-new" data-k="Payment">Payment voucher</button><button class="btn" data-a="pc-new" data-k="Receipt">Cash received</button>
     <button class="btn" data-a="pc-new" data-k="TopUp">Top-up</button><button class="btn" data-a="pc-new" data-k="Banking">Cash banked</button><button class="btn" data-a="pc-count">Cash count</button></div>` : ''}</div>
   ${!p.account.no ? '<div class="note warn">The petty cash account in BC is not set yet (Administration → Settings). Journals cannot be exported until it is.</div>' : ''}
   <div class="grid g4"><div class="kpi ${low ? 'alert' : ''}"><span class="eyebrow">Balance now</span><span class="v">${fmt(p.balance)}</span><span class="sub">float ${fmt0(p.float)}</span></div>
    <div class="kpi"><span class="eyebrow">Paid out (period)</span><span class="v">${fmt(p.totals.payments)}</span></div><div class="kpi"><span class="eyebrow">Received (period)</span><span class="v">${fmt(p.totals.receipts)}</span></div>
    <div class="kpi"><span class="eyebrow">Last cash count</span><span class="v">${p.lastCount ? fmt(p.lastCount.counted) : '–'}</span><span class="sub">${p.lastCount ? `${dshow(p.lastCount.date)} · diff ${fmt(p.lastCount.counted - p.lastCount.bookBalance)}` : 'none yet'}</span></div></div>
   <div class="filters"><label class="f">From<input type="date" id="pc-from" value="${f.from}" data-c="petty"></label><label class="f">To<input type="date" id="pc-to" value="${f.to}" data-c="petty"></label>
    <div class="grow"></div>${acc() ? p.waiting.map(w => `<button class="btn" data-a="pc-export" data-j="${w.journal}">Export ${JNL[w.journal]} · ${w.n} · ${fmt0(w.amount)}</button>`).join(' ') : ''}</div>
   <div class="panel"><div class="tablewrap mh560"><table><thead><tr><th>No.</th><th>Date</th><th>Type</th><th>Paid to / from</th><th>Account</th><th>Description</th><th class="num">In</th><th class="num">Out</th><th class="num">Balance</th><th></th></tr></thead><tbody>
    <tr><td colspan="8"><i>Opening balance ${dshow(p.from)}</i></td><td class="num">${fmt(p.opening)}</td><td></td></tr>
    ${p.entries.map(e => `<tr class="${e.voided ? 'done' : ''}"><td class="mono small">${esc(e.no)}</td><td>${dshow(e.date)}</td><td>${esc(PKIND[e.kind] || e.kind)}${e.voided ? ' ' + pill('void', 'p-ret') : ''}${e.exported ? ' ' + pill('exported', 'p-sub') : ''}</td>
      <td>${esc(e.party)}</td><td class="small">${esc(e.accountType)} ${esc(e.accountNo || '')}${e.expenseCategory ? `<br>${esc(e.expenseCategory)}` : ''}${e.applies.length ? `<br>→ ${e.applies.map(a => esc(a.docNo)).join(', ')}` : ''}</td>
      <td class="small">${esc(e.description)}${e.receiptNo ? `<br><span class="muted">receipt ${esc(e.receiptNo)}</span>` : ''}${e.voided ? `<br><span class="muted">void: ${esc(e.voidReason)}</span>` : ''}</td>
      <td class="num">${e.amount > 0 ? fmt(e.amount) : ''}</td><td class="num">${e.amount < 0 ? fmt(-e.amount) : ''}</td><td class="num">${fmt(e.balance)}</td>
      <td class="nw">${e.hasAttachment ? `<button class="btn sm" data-a="pc-att" data-id="${e.id}">Receipt</button>` : ''}${acc() && !e.voided ? `<button class="btn sm ghost" data-a="pc-attach" data-id="${e.id}">Attach</button>${!e.exported ? `<button class="btn sm ghost" data-a="pc-void" data-id="${e.id}">Void</button>` : ''}` : ''}</td></tr>`).join('')}
    <tr><td colspan="8"><b>Closing balance ${dshow(p.to)}</b></td><td class="num"><b>${fmt(p.closing)}</b></td><td></td></tr></tbody></table></div></div>
   <input type="file" id="pc-file" class="hidden" accept="image/*,application/pdf" data-c="pc-file">`;
}
function pettyModal(kind) {
  UI.pc = { kind, party: '', applies: {} };
  const cats = S.lk.categories.filter(c => c.isActive);
  const head = { Payment: 'Payment voucher', Receipt: 'Cash received from a customer', TopUp: 'Top-up from the bank', Banking: 'Cash banked' }[kind];
  let body = '';
  if (kind === 'Payment') body = `<div class="grid g2"><label class="f">Pay to${sel('pc-type', [['G/L Account', 'Sundry supplier / expense'], ['Vendor', 'BC vendor (offsets its invoices)']], 'G/L Account', 'data-c="pc-type"')}</label><label class="f">Date<input type="date" id="pc-date" value="${today()}"></label></div>
    <div id="pc-who" class="mt8"></div>
    <div class="grid g2 mt8"><label class="f">Amount paid<input type="number" step="0.01" id="pc-amt"></label><label class="f">Receipt / eTIMS no.<input id="pc-rcpt"></label>
    <label class="f">Description<input id="pc-desc" maxlength="300"></label><label class="f">Withholding tax (if any)<input type="number" step="0.01" id="pc-wht"></label></div>
    <label class="chk mt8"><input type="checkbox" id="pc-vat"> Amount includes VAT</label>`;
  else if (kind === 'Receipt') body = `<div class="grid g2"><label class="f">Customer<input id="pc-cust" list="pc-plist" data-c="pc-cust" placeholder="number or name"></label><label class="f">Date<input type="date" id="pc-date" value="${today()}"></label>
    <label class="f">Amount received<input type="number" step="0.01" id="pc-amt"></label><label class="f">Receipt no. issued<input id="pc-rcpt"></label></div><datalist id="pc-plist">${parties('C').map(p => `<option value="${esc(p.no)}">${esc(p.name)}</option>`).join('')}</datalist>
    <div id="pc-docs" class="mt8"></div><label class="f mt8">Description<input id="pc-desc" maxlength="300" placeholder="Cash received"></label>`;
  else body = `<div class="grid g2"><label class="f">Date<input type="date" id="pc-date" value="${today()}"></label><label class="f">Amount<input type="number" step="0.01" id="pc-amt"></label></div>
    <label class="f mt8">Description<input id="pc-desc" maxlength="300"></label><p class="small muted">The bank side is posted from the day statement: allocate the bank line as "Petty cash (top-up / banking)". This entry keeps the cash book right.</p>`;
  modal(`<h2>${head}</h2>${body}<div id="pc-err" class="err"></div><div class="row mt8"><button class="btn primary" data-a="pc-save">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
  if (kind === 'Payment') pettyWho(cats);
}
function pettyWho(cats) {
  cats = cats || S.lk.categories.filter(c => c.isActive);
  const box = $('#pc-who'); if (!box) return;
  box.innerHTML = val('pc-type') === 'Vendor'
    ? `<label class="f">Vendor<input id="pc-vend" list="pc-vlist" data-c="pc-vend" placeholder="number or name"></label><datalist id="pc-vlist">${parties('V').map(p => `<option value="${esc(p.no)}">${esc(p.name)}</option>`).join('')}</datalist><div id="pc-docs" class="mt8"></div>`
    : `<div class="grid g2"><label class="f">Paid to (name)<input id="pc-party" maxlength="200"></label><label class="f">Expense category${sel('pc-cat', [['', '— choose —'], ...cats.map(c => [c.code, `${c.name} (${c.glAccount})`])], '')}</label></div>`;
}
async function pettyDocs(kind, party) {
  const box = $('#pc-docs'); if (!box) return; UI.pc.party = party; UI.pc.applies = {};
  if (!party) { box.innerHTML = ''; return; }
  const docs = (await api('GET', `/api/ledger/open?kind=${kind}&party=${encodeURIComponent(party)}`)).filter(d => Math.abs(d.left) > 0);
  box.innerHTML = `<div class="small muted">${esc(pname(kind, party))}</div>${docs.length ? `<div class="tablewrap mh320 apps"><table><thead><tr><th>Document</th><th>Due</th><th class="num">Open</th><th class="num">Apply</th></tr></thead><tbody>
    ${docs.map(d => `<tr><td>${esc(d.docType)} <b>${esc(d.docNo)}</b></td><td>${dshow(d.dueDate)}</td><td class="num">${fmt(Math.abs(d.left))}</td><td class="num"><input type="number" step="0.01" class="w8" data-c="pc-app" data-doc="${esc(d.docNo)}" data-type="${esc(d.docType || 'Invoice')}"></td></tr>`).join('')}
    </tbody></table></div>` : '<div class="small muted">No open invoices in the latest ledger upload: the amount goes on account.</div>'}`;
}
function countModal() {
  const den = [1000, 500, 200, 100, 50, 40, 20, 10, 5, 1];
  modal(`<h2>Cash count</h2><p class="small muted">Count the notes and coins in the box. A difference from the book is posted to the count difference account with your reason.</p>
   <div class="grid g4">${den.map(d => `<label class="f">KES ${d}<input type="number" min="0" step="1" data-c="cc-den" data-d="${d}" id="cc-${d}"></label>`).join('')}</div>
   <div class="grid g2 mt8"><label class="f">Date<input type="date" id="cc-date" value="${today()}"></label><label class="f">Total counted<input type="number" step="0.01" id="cc-total"></label></div>
   <label class="f mt8">Reason for any difference<input id="cc-reason"></label>
   <div id="cc-err" class="err"></div><div class="row mt8"><button class="btn primary" data-a="cc-save">Save count</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
}

// ---------- exports ----------
async function exportsView() {
  const rows = await api('GET', '/api/exports');
  return `<h1>BC exports</h1><p class="small muted">Each file is an Edit-in-Excel layout for the journal page in Business Central (template and batch from Settings and your batch name). Every item is exported once. If an import failed and nothing was posted in BC, cancel the export to release its items.</p>
   <div class="panel"><div class="tablewrap mh560"><table><thead><tr><th>File</th><th>Journal</th><th class="num">Lines</th><th class="num">Total</th><th>By</th><th></th></tr></thead><tbody>
   ${rows.map(expRow).join('') || '<tr><td colspan="6" class="muted">No exports yet.</td></tr>'}</tbody></table></div></div>`;
}

// ---------- bank reconciliation ----------
async function bankrecView() {
  const f = UI.rec; if (!f.account) f.account = S.lk.accounts[0]?.id || '';
  const filters = `<div class="filters noprint"><label class="f">Account${sel('br-acct', S.lk.accounts.map(a => [a.id, a.name]), f.account, 'data-c="rec"')}</label>
   <label class="f">From<input type="date" id="br-from" value="${f.from}" data-c="rec"></label><label class="f">To<input type="date" id="br-to" value="${f.to}" data-c="rec"></label><div class="grow"></div><button class="btn" data-a="print">Print</button></div>`;
  if (!f.account) return `<h1>Bank reconciliation</h1><div class="note">Add a bank account first.</div>`;
  const r = await api('GET', `/api/reports/bankrec?account=${encodeURIComponent(f.account)}&from=${f.from}&to=${f.to}`);
  const t = r.totals; const c = cur(r.account);
  return `<h1>Bank reconciliation · ${esc(r.account.name)}</h1><div class="small muted">${dshow(r.from)} – ${dshow(r.to)} · ${esc(c)} · BC bank ${esc(r.account.bcBankCode)}</div>${filters}
   <div class="grid g4"><div class="kpi"><span class="eyebrow">Money in</span><span class="v">${fmt(t.moneyIn)}</span></div><div class="kpi"><span class="eyebrow">Money out</span><span class="v">${fmt(t.moneyOut)}</span></div>
    <div class="kpi ${t.unallocatedLines ? 'alert' : ''}"><span class="eyebrow">Not allocated</span><span class="v">${fmt(t.unallocated)}</span><span class="sub">${t.unallocatedLines} line(s)</span></div>
    <div class="kpi ${t.notExported ? 'alert' : ''}"><span class="eyebrow">Allocated, not exported</span><span class="v">${fmt(t.notExported)}</span><span class="sub">${t.daysNotStarted} day(s) not started · ${t.daysOpen} open</span></div></div>
   <div class="grid g2"><div class="panel"><h2>How the statement is accounted for</h2><div class="tablewrap mt8"><table><thead><tr><th>Direction</th><th>Allocated to</th><th class="num">Lines</th><th class="num">Amount</th><th class="num">Exported</th></tr></thead><tbody>
     ${r.byKind.map(k => `<tr><td>${k.direction === 'in' ? 'Money in' : 'Money out'}</td><td>${esc(KIND[k.kind] || k.kind)}</td><td class="num">${k.n}</td><td class="num">${fmt(k.amount)}</td><td class="num">${fmt(k.exported)}</td></tr>`).join('') || '<tr><td colspan="5" class="muted">Nothing allocated yet.</td></tr>'}
     <tr><td colspan="3"><b>Not allocated</b></td><td class="num"><b>${fmt(t.unallocated)}</b></td><td></td></tr></tbody></table></div></div>
    <div class="panel"><h2>Cheques</h2><p class="small muted">Banked but not cleared (deposits in transit) and held cheques not yet banked.</p>
     <div class="tablewrap mt8"><table><thead><tr><th>Cheque</th><th>Customer</th><th>Date</th><th class="num">Amount</th></tr></thead><tbody>
     ${r.depositsInTransit.map(x => `<tr><td>${pill('in transit', 'p-sub')} ${esc(x.draweeBank)} ${esc(x.chequeNo)}</td><td>${esc(x.customer || x.customerNo)}</td><td>banked ${dshow(x.bankedOn)}</td><td class="num">${fmt(x.amount)}</td></tr>`).join('')}
     ${r.chequesNotBanked.map(x => `<tr><td>${pill('held', 'p-rev')} ${esc(x.draweeBank)} ${esc(x.chequeNo)}</td><td>${esc(x.customer || x.customerNo)}</td><td>dated ${dshow(x.chequeDate)}</td><td class="num">${fmt(x.amount)}</td></tr>`).join('')}
     ${!r.depositsInTransit.length && !r.chequesNotBanked.length ? '<tr><td colspan="4" class="muted">None.</td></tr>' : ''}</tbody></table></div></div></div>
   <div class="panel"><h2>By day</h2><div class="tablewrap mt8"><table><thead><tr><th>Date</th><th>Day statement</th><th class="num">Lines</th><th class="num">In</th><th class="num">Out</th><th class="num">Not allocated</th><th class="num">Not exported</th></tr></thead><tbody>
    ${r.perDay.map(d => `<tr><td>${dshow(d.date)}</td><td>${d.day ? `<button class="lnk" data-a="go" data-h="days">${esc(d.day)}</button> ${esc(d.status)}` : '<span class="muted">not started</span>'}</td><td class="num">${d.lines}</td><td class="num">${fmt(d.moneyIn)}</td><td class="num">${fmt(d.moneyOut)}</td><td class="num">${d.unallocated ? `<b>${fmt(d.unallocated)}</b>` : '–'}</td><td class="num">${d.notExported ? fmt(d.notExported) : '–'}</td></tr>`).join('') || '<tr><td colspan="7" class="muted">No statement lines in this period.</td></tr>'}
   </tbody></table></div></div>
   ${r.unallocated.length ? `<div class="panel"><h2>Lines not allocated</h2><div class="tablewrap mt8 mh420"><table><thead><tr><th>Date</th><th>Doc no.</th><th>Reference / payer</th><th>Narration</th><th class="num">In</th><th class="num">Out</th><th class="num">Left</th></tr></thead><tbody>
    ${r.unallocated.map(l => `<tr><td>${dshow(l.txnDate)}</td><td class="mono small">${esc(l.docNo)}</td><td class="small">${esc(l.reference || '')} ${esc(l.payer || '')}</td><td class="small">${esc(l.details)}</td><td class="num">${l.moneyIn ? fmt(l.moneyIn) : ''}</td><td class="num">${l.moneyOut ? fmt(l.moneyOut) : ''}</td><td class="num">${fmt(l.remaining)}</td></tr>`).join('')}</tbody></table></div></div>` : ''}`;
}

// ---------- administration ----------
async function adminView(tab) {
  UI.admin = tab;
  const tabs = [['users', 'Users'], ['accounts', 'Bank accounts'], ['categories', 'Expense categories'], ['settings', 'Settings'], ['parties', 'Customers & vendors']];
  let body = '';
  if (tab === 'users') {
    const us = await api('GET', '/api/admin/users');
    body = `<div class="row between"><p class="small muted">Accountant: does the work (no approval step). Internal Auditor: reads everything and the audit log. System Admin: users and set-up; does not transact.</p><button class="btn primary" data-a="usr-edit" data-id="">Add user</button></div>
     <div class="tablewrap mt8"><table><thead><tr><th>Name</th><th>Role</th><th>Phone</th><th>Batch</th><th>Status</th><th></th></tr></thead><tbody>
     ${us.map(u => `<tr class="${u.isActive ? '' : 'done'}"><td><b>${esc(u.fullName)}</b><br><span class="small muted">${esc(u.email || '')}</span></td><td>${ROLE[u.role]}</td><td class="mono">${esc(u.phone || '—')}</td><td class="mono">${esc(u.batchName || '')}</td>
       <td>${u.isActive ? (u.locked ? pill('locked', 'p-ret') : u.hasPin ? (u.mustChangePin ? pill('temporary PIN', 'p-ref') : pill('active', 'p-closed')) : pill('no PIN', 'p-draft')) : pill('inactive', 'p-draft')}</td>
       <td class="nw"><button class="btn sm" data-a="usr-edit" data-id="${u.id}">Edit</button>${u.isActive ? ` <button class="btn sm" data-a="usr-pin" data-id="${u.id}" data-name="${esc(u.fullName)}">Issue PIN</button>` : ''}</td></tr>`).join('')}</tbody></table></div>`;
    UI.users = us;
  } else if (tab === 'accounts') {
    body = `<div class="row between"><p class="small muted">The accounts whose statements are uploaded. Purpose RECEIPTS = money in matched to customers; PAYMENTS = money out matched to vendors; BOTH.</p><button class="btn primary" data-a="acct-edit" data-id="">Add account</button></div>
     <div class="tablewrap mt8"><table><thead><tr><th>Code</th><th>Name</th><th>Bank</th><th>Number</th><th>Currency</th><th>Purpose</th><th>Paybill</th><th>BC bank no.</th><th></th></tr></thead><tbody>
     ${S.lk.accounts.map(a => `<tr class="${a.isActive ? '' : 'done'}"><td class="mono">${esc(a.id)}</td><td>${esc(a.name)}</td><td>${esc(a.bank)}</td><td class="mono">${esc(a.number)}</td><td>${esc(cur(a))}</td><td>${esc(a.purpose)}</td><td>${esc(a.paybill || '')}</td><td class="mono">${esc(a.bcBankCode)}</td><td><button class="btn sm" data-a="acct-edit" data-id="${esc(a.id)}">Edit</button></td></tr>`).join('') || '<tr><td colspan="9" class="muted">None yet.</td></tr>'}</tbody></table></div>`;
  } else if (tab === 'categories') {
    body = `<div class="row between"><p class="small muted">Petty cash payment vouchers pick a category; the category gives the BC G/L account.</p><button class="btn primary" data-a="cat-edit" data-id="">Add category</button></div>
     <div class="tablewrap mt8"><table><thead><tr><th>Code</th><th>Name</th><th>G/L account</th><th>Order</th><th></th></tr></thead><tbody>
     ${S.lk.categories.map(c => `<tr class="${c.isActive ? '' : 'done'}"><td class="mono">${esc(c.code)}</td><td>${esc(c.name)}</td><td class="mono">${c.glAccount === 'TBC' ? pill('TBC', 'p-ref') : esc(c.glAccount)}</td><td>${c.sortOrder}</td><td><button class="btn sm" data-a="cat-edit" data-id="${esc(c.code)}">Edit</button></td></tr>`).join('')}</tbody></table></div>`;
  } else if (tab === 'settings') {
    const s = S.lk.settings;
    const F = (k, l, hint, type = 'text') => `<label class="f">${l}<input id="st-${k}" type="${type}" value="${esc(s[k[0].toLowerCase() + k.slice(1)] ?? '')}">${hint ? `<span class="small muted">${hint}</span>` : ''}</label>`;
    body = `<div class="grid g3 mt8">${F('CompanyName', 'Company name')}${F('CashReceiptTemplate', 'Cash receipt journal template', 'BC Gen. Journal Template, e.g. CASHRCPT')}${F('PaymentTemplate', 'Payment journal template', 'e.g. PAYMENT')}
     ${F('GeneralTemplate', 'General journal template', 'e.g. GENERAL')}${F('DefaultBatch', 'Default batch name', "Used when a user has no batch of their own")}
     <label class="f">Petty cash in BC is a${sel('st-PettyCashAccountType', [['G/L Account', 'G/L account'], ['Bank Account', 'Bank account']], s.pettyCashAccountType)}</label>
     ${F('PettyCashAccountNo', 'Petty cash account no.')}${F('PettyCashFloat', 'Petty cash float (KES)', 'The bell warns below 25% of this', 'number')}${F('CountDifferenceGl', 'Cash count difference G/L account')}
     ${F('Dim1', 'Shortcut dimension 1 value (optional)')}${F('Dim2', 'Shortcut dimension 2 value (optional)')}${F('PdcReminderDays', 'Remind post-dated cheques (days before)', '', 'number')}</div>
     <div class="row mt8"><button class="btn primary" data-a="st-save">Save settings</button></div>`;
  } else if (tab === 'parties') {
    const q = (UI.pq || '').toLowerCase();
    const list = (S.lk.parties || []).filter(p => !q || `${p.no} ${p.name} ${p.phone || ''}`.toLowerCase().includes(q)).slice(0, 300);
    body = `<div class="row between"><p class="small muted">Customers and vendors come from the ledger and list uploads. Edit one here to add a payer phone number.</p><button class="btn primary" data-a="pty-edit" data-k="C" data-no="">Add</button></div>
     <div class="filters"><label class="f">Search<input type="search" id="pty-q" value="${esc(UI.pq || '')}" data-c="pty-q"></label></div>
     <div class="tablewrap mt8 mh560"><table><thead><tr><th>Type</th><th>No.</th><th>Name</th><th>Phone</th><th></th></tr></thead><tbody>
     ${list.map(p => `<tr class="${p.blocked ? 'done' : ''}"><td>${p.kind === 'V' ? 'Vendor' : 'Customer'}</td><td class="mono">${esc(p.no)}</td><td>${esc(p.name)}</td><td class="mono">${esc(p.phone || '')}</td><td><button class="btn sm" data-a="pty-edit" data-k="${p.kind}" data-no="${esc(p.no)}">Edit</button></td></tr>`).join('') || '<tr><td colspan="5" class="muted">None.</td></tr>'}</tbody></table></div>`;
  }
  return `<h1>Administration</h1><div class="tabs">${tabs.map(([k, l]) => `<button class="tab ${tab === k ? 'on' : ''}" data-a="go" data-h="admin/${k}">${l}</button>`).join('')}</div><div class="panel">${body}</div>`;
}

async function auditView() {
  const rows = await api('GET', '/api/admin/audit');
  return `<h1>Audit log</h1><div class="panel"><div class="tablewrap mh560"><table><thead><tr><th>When</th><th>By</th><th>Action</th><th>Item</th><th>Detail</th></tr></thead><tbody>
   ${rows.map(a => `<tr><td class="nw">${dtshow(a.at)}</td><td>${esc(a.by)}</td><td>${esc(a.action)}</td><td class="small">${esc(a.entity)} ${esc(a.entityId || '')}</td><td class="small">${esc(a.detail || '')}</td></tr>`).join('')}</tbody></table></div></div>`;
}

// ---------- actions ----------
const A = {
  go: el => go(el.dataset.h),
  'go-close': el => { modal(''); go(el.dataset.h); },
  close: () => modal(''),
  'modal-bg': (el, ev) => { if (ev.target === el) modal(''); },
  theme: () => { nextTheme(); render(); },
  notes: () => notesModal(),
  print: () => window.print(),
  logout: async () => { try { await api('POST', '/api/auth/logout'); } catch { } S.me = null; S.lk = null; go('home'); render(); },

  'stmt-preview': el => busy(el, async () => {
    const r = await api('POST', '/api/statements/upload', null, stmtForm(false)); const s = r.summary;
    $('#up-res').innerHTML = `<div class="note small"><b>${esc(s.file)}</b> · ${esc(s.account)} · ${dshow(s.from)} – ${dshow(s.to)}<br>${s.lines} lines, <b>${s.newLines} new</b> (${s.skipped} already uploaded). In ${fmt(s.moneyIn)} (${s.receipts}) · out ${fmt(s.moneyOut)} (${s.payments}) · ${s.reversals} reversal line(s).</div>
      ${s.newLines ? '<button class="btn primary mt8" data-a="stmt-confirm">Upload</button>' : ''}`;
  }),
  'stmt-confirm': el => busy(el, async () => { const r = await api('POST', '/api/statements/upload', null, stmtForm(true)); toast(`${r.summary.newLines} lines added`); render(); }),
  'ledger-preview': el => busy(el, async () => {
    const r = await api('POST', '/api/ledger/upload', null, ledgerForm(false)); const s = r.summary;
    $('#lg-res').innerHTML = `<div class="note small"><b>${esc(s.file)}</b> · ${esc(s.kind)} ledger<br>${s.open} open entries for ${s.parties} ${s.kind === 'Vendor' ? 'vendors' : 'customers'}, remaining ${fmt(s.remaining)} (${s.currencies.join(', ')}). ${s.skippedClosed} closed entries ignored.${s.warnings.length ? '<br>' + s.warnings.map(esc).join('<br>') : ''}</div>
      <button class="btn primary mt8" data-a="ledger-confirm">Replace open entries</button>`;
  }),
  'ledger-confirm': el => busy(el, async () => { const r = await api('POST', '/api/ledger/upload', null, ledgerForm(true)); toast(`${r.summary.open} open entries loaded`); await loadLookups(); render(); }),
  'parties-upload': el => busy(el, async () => {
    const f = $('#pt-file')?.files?.[0]; if (!f) throw new Error('Choose the exported list.');
    const fd = new FormData(); fd.append('file', f, f.name); fd.append('kind', val('pt-kind'));
    const r = await api('POST', '/api/admin/parties/upload', null, fd); toast(`${r.added} added, ${r.updated} updated`); await loadLookups(); render();
  }),

  'day-start': el => busy(el, async () => { const r = await api('POST', '/api/days', { accountId: el.dataset.acct, date: el.dataset.date }); go(`day/${r.id}`); }),
  'day-accept': el => busy(el, async () => { const r = await api('POST', `/api/days/${UI.day.day.id}/accept-suggestions`); toast(`${r.accepted} line(s) allocated`); render(); }),
  'day-final': el => busy(el, async () => { await api('POST', `/api/days/${UI.day.day.id}/finalise`); toast('Day finalised'); render(); }),
  'day-reopen': () => modal(`<h2>Reopen ${esc(UI.day.day.no)}</h2><label class="f">Reason<input id="ro-reason"></label><div class="row mt8"><button class="btn primary" data-a="day-reopen-ok">Reopen</button><button class="btn ghost" data-a="close">Cancel</button></div>`),
  'day-reopen-ok': el => busy(el, async () => { await api('POST', `/api/days/${UI.day.day.id}/reopen`, { reason: val('ro-reason') }); modal(''); render(); }),
  'day-rate': el => busy(el, async () => { await api('PUT', `/api/days/${UI.day.day.id}`, { exchangeRate: val('dy-rate') === '' ? 0 : num('dy-rate') }); toast('Rate saved'); render(); }),
  'day-notes': el => busy(el, async () => { await api('PUT', `/api/days/${UI.day.day.id}`, { exchangeRate: UI.day.day.exchangeRate, notes: val('dy-notes') }); toast('Notes saved'); }),
  'sugg-ok': el => busy(el, async () => {
    const l = UI.day.lines.find(x => x.id === +el.dataset.id); const s = l.suggestion;
    await api('POST', `/api/days/${UI.day.day.id}/allocations`, { lineId: l.id, kind: s.kind, accountNo: s.accountNo, amount: l.remaining, applies: s.applies, note: s.kind === 'Excluded' ? s.note : null, basis: s.basis });
    render();
  }),
  'alloc-new': el => allocModal(+el.dataset.id),
  'alloc-del': el => busy(el, async () => { await api('DELETE', `/api/days/${UI.day.day.id}/allocations/${el.dataset.id}`); render(); }),
  'al-oldest': () => {
    const amt = num('al-amt'); let left = amt; UI.alloc.applies = {};
    const docs = UI.alloc.docs.filter(d => Math.abs(d.left) > 0 && (!d.docType || d.docType === 'Invoice')).sort((a, b) => String(a.dueDate || a.postingDate).localeCompare(String(b.dueDate || b.postingDate)));
    for (const d of docs) { if (left <= 0) break; const t = Math.min(left, Math.abs(d.left)); UI.alloc.applies[d.docNo] = Math.round(t * 100) / 100; left -= t; }
    document.querySelectorAll('[data-c="al-app"]').forEach(i => { i.value = UI.alloc.applies[i.dataset.doc] ?? ''; }); allocSum();
  },
  'al-clear': () => { UI.alloc.applies = {}; document.querySelectorAll('[data-c="al-app"]').forEach(i => { i.value = ''; }); allocSum(); },
  'alloc-save': el => busy(el, async () => {
    const X = UI.alloc; const k = val('al-kind');
    const applies = [...document.querySelectorAll('[data-c="al-app"]')].filter(i => Number(i.value) > 0).map(i => ({ docType: i.dataset.type, docNo: i.dataset.doc, amount: Number(i.value) }));
    const body = { lineId: X.line.id, kind: k, amount: num('al-amt'), note: val('al-note') || null, applies, basis: X.line.suggestion?.accountNo && X.line.suggestion.accountNo === X.party ? X.line.suggestion.basis : 'Manual' };
    if (k === 'Customer' || k === 'Vendor') body.accountNo = val('al-party');
    if (k === 'GlAccount') body.accountNo = val('al-gl');
    try { await api('POST', `/api/days/${UI.day.day.id}/allocations`, body); } catch (e) { $('#al-err').textContent = e.message; return; }
    modal(''); render();
  }),
  'exp-day': el => busy(el, async () => { const r = await api('POST', '/api/exports', { source: 'day', dayId: UI.day.day.id, journal: el.dataset.j }); await download(`/api/exports/${r.id}/file`); toast(`${r.fileName}: ${r.lines} lines`); render(); }),
  'exp-dl': el => busy(el, () => download(`/api/exports/${el.dataset.id}/file`)),
  'exp-cancel': el => modal(`<h2>Cancel export</h2><p class="small">Only cancel if the file was <b>not</b> posted in BC (e.g. the import failed). Its lines become available to export again.</p><label class="f">Reason<input id="ex-reason"></label>
     <div class="row mt8"><button class="btn danger" data-a="exp-cancel-ok" data-id="${el.dataset.id}">Cancel export</button><button class="btn ghost" data-a="close">Keep</button></div>`),
  'exp-cancel-ok': el => busy(el, async () => { await api('POST', `/api/exports/${el.dataset.id}/cancel`, { reason: val('ex-reason') }); modal(''); render(); }),

  'cq-new': () => chequeModal(),
  'cq-save': el => busy(el, async () => {
    await api('POST', '/api/cheques', { customerNo: val('cq-cust'), drawer: val('cq-drawer'), draweeBank: val('cq-bank'), chequeNo: val('cq-no'), chequeDate: val('cq-date'), receivedOn: val('cq-recv'), amount: num('cq-amt'), forInvoices: val('cq-inv'), note: val('cq-note') });
    modal(''); toast('Cheque recorded'); render();
  }),
  'cq-status': el => chequeStatusModal(+el.dataset.id, el.dataset.to),
  'cs-save': el => busy(el, async () => { await api('POST', `/api/cheques/${el.dataset.id}/status`, { status: el.dataset.to, date: val('cs-date'), bankAccountId: val('cs-acct') || null, note: val('cs-note') }); modal(''); render(); }),

  'pc-new': el => pettyModal(el.dataset.k),
  'pc-save': el => busy(el, async () => {
    const k = UI.pc.kind; const type = k === 'Payment' ? val('pc-type') : k === 'Receipt' ? 'Customer' : 'Bank Account';
    const applies = [...document.querySelectorAll('[data-c="pc-app"]')].filter(i => Number(i.value) > 0).map(i => ({ docType: i.dataset.type, docNo: i.dataset.doc, amount: Number(i.value) }));
    const body = { date: val('pc-date'), kind: k, amount: num('pc-amt'), description: val('pc-desc'), receiptNo: val('pc-rcpt'), accountType: type, applies,
      party: val('pc-party'), category: val('pc-cat'), vatIncluded: !!val('pc-vat'), withholdingTax: val('pc-wht') ? num('pc-wht') : null,
      accountNo: k === 'Receipt' ? val('pc-cust') : type === 'Vendor' ? val('pc-vend') : null };
    let r; try { r = await api('POST', '/api/petty', body); } catch (e) { $('#pc-err').textContent = e.message; return; }
    modal(''); toast(`${r.no} saved · balance ${fmt(r.balance)}${r.warnLow ? ' · petty cash is low' : ''}`, r.warnLow); render();
  }),
  'pc-count': () => countModal(),
  'cc-save': el => busy(el, async () => {
    const den = {}; document.querySelectorAll('[data-c="cc-den"]').forEach(i => { if (Number(i.value) > 0) den[i.dataset.d] = Number(i.value); });
    let r; try { r = await api('POST', '/api/petty/count', { date: val('cc-date'), counted: num('cc-total'), denominations: den, reason: val('cc-reason') }); } catch (e) { $('#cc-err').textContent = e.message; return; }
    modal(''); toast(r.difference ? `Count saved: difference ${fmt(r.difference)}` : 'Count agrees with the book'); render();
  }),
  'pc-export': el => busy(el, async () => { const r = await api('POST', '/api/exports', { source: 'petty', to: UI.petty.to, journal: el.dataset.j }); await download(`/api/exports/${r.id}/file`); toast(`${r.fileName}: ${r.lines} lines`); render(); }),
  'pc-att': el => busy(el, () => download(`/api/petty/${el.dataset.id}/attachment`)),
  'pc-attach': el => { UI.pcAttach = +el.dataset.id; $('#pc-file').click(); },
  'pc-void': el => modal(`<h2>Void entry</h2><label class="f">Reason<input id="pv-reason"></label><div class="row mt8"><button class="btn danger" data-a="pc-void-ok" data-id="${el.dataset.id}">Void</button><button class="btn ghost" data-a="close">Keep</button></div>`),
  'pc-void-ok': el => busy(el, async () => { await api('POST', `/api/petty/${el.dataset.id}/void`, { reason: val('pv-reason') }); modal(''); render(); }),

  'usr-edit': el => {
    const u = (UI.users || []).find(x => String(x.id) === el.dataset.id) || { role: 'Accountant', isActive: true };
    modal(`<h2>${u.id ? 'Edit user' : 'Add user'}</h2><div class="grid g2"><label class="f">Full name<input id="us-name" value="${esc(u.fullName || '')}"></label>
     <label class="f">Role${sel('us-role', Object.entries(ROLE), u.role)}</label><label class="f">Journal batch name<input id="us-batch" maxlength="10" value="${esc(u.batchName || '')}"></label>
     <label class="f">Email<input id="us-email" value="${esc(u.email || '')}"></label></div>${u.id ? `<label class="chk mt8"><input type="checkbox" id="us-active" ${u.isActive ? 'checked' : ''}> Active</label>` : ''}
     <div class="row mt8"><button class="btn primary" data-a="usr-save" data-id="${u.id || ''}">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
  },
  'usr-save': el => busy(el, async () => {
    const body = { fullName: val('us-name'), role: val('us-role'), batchName: val('us-batch'), email: val('us-email') };
    if (el.dataset.id) await api('PUT', `/api/admin/users/${el.dataset.id}`, { ...body, active: !!val('us-active') }); else await api('POST', '/api/admin/users', body);
    modal(''); await loadLookups(); render();
  }),
  'usr-pin': el => modal(`<h2>Issue a PIN to ${esc(el.dataset.name)}</h2><label class="f">Phone number (leave blank to keep)<input id="up-phone" type="tel" placeholder="07xx xxx xxx"></label>
     <div class="row mt8"><button class="btn primary" data-a="usr-pin-ok" data-id="${el.dataset.id}">Issue PIN</button><button class="btn ghost" data-a="close">Cancel</button></div>`),
  'usr-pin-ok': el => busy(el, async () => { const r = await api('POST', `/api/admin/users/${el.dataset.id}/pin`, { phone: val('up-phone') });
    modal(`<h2>Temporary PIN</h2><p>Give this PIN to the user (phone ${esc(r.phone)}). They must choose their own PIN at first sign-in. It is not shown again.</p><p class="pinshow mono big">${esc(r.pin)}</p><div class="row"><button class="btn primary" data-a="close-render">Done</button></div>`); }),
  'close-render': () => { modal(''); render(); },
  'acct-edit': el => {
    const a = S.lk.accounts.find(x => x.id === el.dataset.id) || { bank: 'COOP', purpose: 'RECEIPTS', isActive: true, currency: '' };
    modal(`<h2>${a.id ? 'Edit bank account' : 'Add bank account'}</h2><div class="grid g2"><label class="f">Code<input id="ac-id" value="${esc(a.id || '')}" ${a.id ? 'disabled' : ''} placeholder="e.g. COOP-COLL"></label>
     <label class="f">Name<input id="ac-name" value="${esc(a.name || '')}" placeholder="Co-op collections"></label>
     <label class="f">Statement layout${sel('ac-bank', [['COOP', 'Co-op Bank'], ['KCB', 'KCB'], ['EQUITY', 'Equity'], ['IM', 'I&M']], a.bank)}</label><label class="f">Account number<input id="ac-num" value="${esc(a.number || '')}"></label>
     <label class="f">Currency${sel('ac-cur', [['', 'KES'], ['USD', 'USD'], ['EUR', 'EUR'], ['GBP', 'GBP']], a.currency)}</label>
     <label class="f">Used for${sel('ac-purpose', [['RECEIPTS', 'Receipts (customers)'], ['PAYMENTS', 'Payments (vendors)'], ['BOTH', 'Both']], a.purpose)}</label>
     <label class="f">Paybill<input id="ac-paybill" value="${esc(a.paybill || '')}"></label><label class="f">BC bank account no.<input id="ac-bc" value="${esc(a.bcBankCode || '')}"></label></div>
     <label class="chk mt8"><input type="checkbox" id="ac-active" ${a.isActive ? 'checked' : ''}> Active</label>
     <div class="row mt8"><button class="btn primary" data-a="acct-save">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
  },
  'acct-save': el => busy(el, async () => {
    await api('POST', '/api/admin/accounts', { id: val('ac-id'), name: val('ac-name'), bank: val('ac-bank'), number: val('ac-num'), currency: val('ac-cur'), purpose: val('ac-purpose'), paybill: val('ac-paybill'), bcBankCode: val('ac-bc'), active: !!val('ac-active') });
    modal(''); await loadLookups(); render();
  }),
  'cat-edit': el => {
    const c = S.lk.categories.find(x => x.code === el.dataset.id) || { isActive: true, sortOrder: 100 };
    modal(`<h2>${c.code ? 'Edit category' : 'Add category'}</h2><div class="grid g2"><label class="f">Code<input id="ct-code" value="${esc(c.code || '')}" ${c.code ? 'disabled' : ''}></label><label class="f">Name<input id="ct-name" value="${esc(c.name || '')}"></label>
     <label class="f">BC G/L account<input id="ct-gl" value="${esc(c.glAccount || '')}"></label><label class="f">Order<input id="ct-order" type="number" value="${c.sortOrder}"></label></div>
     <label class="chk mt8"><input type="checkbox" id="ct-active" ${c.isActive ? 'checked' : ''}> Active</label><div class="row mt8"><button class="btn primary" data-a="cat-save">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
  },
  'cat-save': el => busy(el, async () => { await api('POST', '/api/admin/categories', { code: val('ct-code'), name: val('ct-name'), glAccount: val('ct-gl'), sortOrder: num('ct-order'), active: !!val('ct-active') }); modal(''); await loadLookups(); render(); }),
  'st-save': el => busy(el, async () => {
    const keys = ['CompanyName', 'CashReceiptTemplate', 'PaymentTemplate', 'GeneralTemplate', 'DefaultBatch', 'PettyCashAccountType', 'PettyCashAccountNo', 'PettyCashFloat', 'CountDifferenceGl', 'Dim1', 'Dim2', 'PdcReminderDays'];
    await api('PUT', '/api/admin/settings', Object.fromEntries(keys.map(k => [k, val('st-' + k)]))); toast('Settings saved'); await loadLookups(); render();
  }),
  'pty-edit': el => {
    const p = (S.lk.parties || []).find(x => x.kind === el.dataset.k && x.no === el.dataset.no) || { kind: 'C' };
    modal(`<h2>${p.no ? 'Edit' : 'Add'} customer / vendor</h2><div class="grid g2"><label class="f">Type${sel('pt-k', [['C', 'Customer'], ['V', 'Vendor']], p.kind, p.no ? 'disabled' : '')}</label><label class="f">No.<input id="pt-no" value="${esc(p.no || '')}" ${p.no ? 'disabled' : ''}></label>
     <label class="f">Name<input id="pt-name" value="${esc(p.name || '')}"></label><label class="f">Payer phone<input id="pt-phone" value="${esc(p.phone || '')}"></label></div>
     <label class="chk mt8"><input type="checkbox" id="pt-blocked" ${p.blocked ? 'checked' : ''}> Blocked (not suggested)</label><div class="row mt8"><button class="btn primary" data-a="pty-save">Save</button><button class="btn ghost" data-a="close">Cancel</button></div>`);
  },
  'pty-save': el => busy(el, async () => { await api('POST', '/api/admin/parties', { kind: val('pt-k'), no: val('pt-no'), name: val('pt-name'), phone: val('pt-phone'), blocked: !!val('pt-blocked') }); modal(''); await loadLookups(); render(); })
};

document.addEventListener('click', ev => {
  const el = ev.target.closest('[data-a]'); if (!el) return;
  const fn = A[el.dataset.a]; if (!fn) return;
  if (el.tagName !== 'A' && el.tagName !== 'LABEL' && el.dataset.a !== 'modal-bg') ev.preventDefault();
  fn(el, ev);
});

let qTimer;
document.addEventListener('input', ev => {
  const el = ev.target; const c = el.dataset.c;
  if (c === 'al-app') { if (el.value === '') delete UI.alloc.applies[el.dataset.doc]; else UI.alloc.applies[el.dataset.doc] = Number(el.value); allocSum(); return; }
  if (el.id === 'al-amt') { allocSum(); return; }
  if (c === 'cc-den') { let t = 0; document.querySelectorAll('[data-c="cc-den"]').forEach(i => { t += (Number(i.value) || 0) * Number(i.dataset.d); }); $('#cc-total').value = t; return; }
  if (c === 'pty-q') { clearTimeout(qTimer); qTimer = setTimeout(async () => { UI.pq = el.value; await render(); const n = $('#pty-q'); if (n) { n.focus(); n.setSelectionRange(n.value.length, n.value.length); } }, 350); }
});
document.addEventListener('change', async ev => {
  const el = ev.target; const c = el.dataset.c; if (!c) return;
  try {
    if (c === 'mnav') go(el.value);
    else if (c === 'days') { Object.assign(UI.days, { account: val('dy-acct'), from: val('dy-from'), to: val('dy-to') }); await render(); }
    else if (c === 'cq') { UI.cq.status = val('cq-status'); await render(); }
    else if (c === 'petty') { Object.assign(UI.petty, { from: val('pc-from'), to: val('pc-to') }); await render(); }
    else if (c === 'rec') { Object.assign(UI.rec, { account: val('br-acct'), from: val('br-from'), to: val('br-to') }); await render(); }
    else if (c === 'al-kind') { UI.alloc.kind = el.value; await allocBody(); }
    else if (c === 'al-party') { UI.alloc.party = el.value.trim().toUpperCase(); UI.alloc.applies = {}; await allocBody(); }
    else if (c === 'pc-type') pettyWho();
    else if (c === 'pc-cust') await pettyDocs('C', el.value.trim().toUpperCase());
    else if (c === 'pc-vend') await pettyDocs('V', el.value.trim().toUpperCase());
    else if (c === 'pc-file') {
      const f = el.files?.[0]; if (!f || !UI.pcAttach) return;
      const fd = new FormData(); fd.append('file', f, f.name); await api('POST', `/api/petty/${UI.pcAttach}/attachment`, null, fd); el.value = ''; toast('Receipt attached'); await render();
    }
  } catch (e) { toast(e.message, true); }
});

document.addEventListener('submit', async ev => {
  ev.preventDefault(); const f = ev.target.dataset.f;
  if (f === 'login') {
    try { S.me = await api('POST', '/api/auth/login', { phone: val('lg-phone'), pin: val('lg-pin') }); if (!S.me.mustChangePin) await loadLookups(); render(); }
    catch (e) { $('#lg-err').textContent = e.message; }
  } else if (f === 'pin') {
    if (val('cp-new') !== val('cp-new2')) { $('#cp-err').textContent = 'The new PINs do not match.'; return; }
    try { S.me = await api('POST', '/api/auth/change-pin', { currentPin: val('cp-cur'), newPin: val('cp-new') }); await loadLookups(); toast('PIN saved'); if (location.hash.includes('pin')) go('home'); else render(); }
    catch (e) { $('#cp-err').textContent = e.message; }
  }
});

boot();
