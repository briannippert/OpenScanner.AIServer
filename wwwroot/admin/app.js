'use strict';

// ---- helpers -------------------------------------------------------------

const $ = (sel, root = document) => root.querySelector(sel);

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v === null || v === undefined || v === false) continue;
    if (k === 'class') node.className = v;
    else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
    else if (k in node && typeof v !== 'string') node[k] = v;
    else node.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat(Infinity)) {
    if (c === null || c === undefined || c === false) continue;
    node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return node;
}

async function api(path, options = {}) {
  const init = { ...options, headers: { ...(options.headers || {}) } };
  if (init.json !== undefined) {
    init.body = JSON.stringify(init.json);
    init.headers['Content-Type'] = 'application/json';
    delete init.json;
  }
  const res = await fetch('/admin/api' + path, init);
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) {
    const err = new Error((data && data.error) || `HTTP ${res.status}`);
    err.data = data;
    throw err;
  }
  return data;
}

function bytes(n) {
  if (n == null) return '';
  const units = ['B', 'KB', 'MB', 'GB'];
  let i = 0;
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
  return `${n.toFixed(i > 1 ? 1 : 0)} ${units[i]}`;
}

function duration(s) {
  const d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60);
  return d ? `${d}d ${h}h` : h ? `${h}h ${m}m` : `${m}m`;
}

function flash(target, text, cls = '') {
  target.textContent = text;
  target.className = cls;
}

// ---- tabs ------------------------------------------------------------------

const settingsGroups = new Set(['Transcription', 'LLM', 'Location']);
let currentTab = 'status';

function showTab(name) {
  currentTab = name;
  $('#page-title').textContent = $(`#tabs [data-tab="${name}"]`).title;
  for (const b of document.querySelectorAll('#tabs [data-tab]')) {
    b.classList.toggle('active', b.dataset.tab === name);
    if (b.dataset.tab === name) b.setAttribute('aria-current', 'page'); else b.removeAttribute('aria-current');
  }
  const section = settingsGroups.has(name) ? 'settings' : name;
  for (const s of document.querySelectorAll('.tab')) s.classList.toggle('active', s.id === 'tab-' + section);
  if (settingsGroups.has(name)) renderSettings();
  $('#towns-panel').hidden = name !== 'Location';
  if (name === 'Location') loadTowns();
  if (name === 'status') loadStatus();
  if (name === 'queue') loadQueue();
  if (name === 'models') loadModels();
  if (name === 'test') loadTestModels();
  if (name === 'logs') loadLogs(true);
  if (name === 'update') loadUpdate();
  history.replaceState(null, '', '#' + name);
}

for (const b of document.querySelectorAll('#tabs [data-tab]')) b.addEventListener('click', () => showTab(b.dataset.tab));

// The menu's width is remembered, as in OpenScanner.
function setMenu(expanded) {
  $('#tabs').classList.toggle('collapsed', !expanded);
  $('#nav-toggle').setAttribute('aria-expanded', expanded);
  $('#nav-toggle').setAttribute('aria-label', expanded ? 'Collapse menu' : 'Expand menu');
}
setMenu(localStorage.getItem('menuExpanded') !== 'false');
$('#nav-toggle').addEventListener('click', () => {
  const expanded = $('#tabs').classList.contains('collapsed');
  localStorage.setItem('menuExpanded', expanded);
  setMenu(expanded);
});

// ---- status ----------------------------------------------------------------

function showHeader(s) {
  $('#version').hidden = $('#engine-chip').hidden = false;
  $('#version').textContent = `v${(s.version || '').split('+')[0]} · up ${duration(s.uptimeSeconds)}`;
  flash($('#engine-chip'), s.transcription.ready ? 'ENGINE READY' : 'ENGINE NOT READY', 'pill ' + (s.transcription.ready ? 'ok' : 'bad'));
}

function showOffline() {
  $('#engine-chip').hidden = false;
  flash($('#engine-chip'), 'SERVER OFFLINE', 'pill bad');
}

async function loadStatus() {
  let s;
  try { s = await api('/status'); } catch (e) {
    showOffline();
    $('#status-cards').replaceChildren(el('div', { class: 'card bad' }, 'Could not load status: ' + e.message));
    return;
  }
  showHeader(s);
  const t = s.transcription;
  const state = (ok, yes, no) => el('span', { class: 'pill ' + (ok ? 'ok' : 'bad') }, ok ? yes : no);
  const gpu = s.gpuMemory;
  const ollama = s.ollama.status;

  $('#status-cards').replaceChildren(
    el('div', { class: 'card' },
      el('h3', {}, 'Transcription ', state(t.ready, 'ready', 'not ready')),
      el('dl', {},
        el('dt', {}, 'Default model'), el('dd', {}, `${t.defaultModel} (${t.defaultEngine})`,
          t.defaultModelFound ? '' : el('span', { class: 'bad' }, ' (not installed)')),
        el('dt', {}, 'Loaded'), el('dd', {}, t.loadedModels.length ? t.loadedModels.join(', ') : 'none'),
        el('dt', {}, 'whisper-server'), el('dd', {}, state(t.whisperBinaryFound, 'installed', 'missing')),
        el('dt', {}, 'parakeet-server'), el('dd', {}, state(t.parakeetBinaryFound, 'installed', 'missing')))),
    el('div', { class: 'card' },
      el('h3', {}, 'Hardware'),
      el('dl', {},
        el('dt', {}, 'CPU'), el('dd', {}, s.hardware.cpu),
        el('dt', {}, 'Acceleration'), el('dd', {}, s.hardware.acceleration),
        s.hardware.gpu && [el('dt', {}, 'GPU'), el('dd', {}, s.hardware.gpu)],
        gpu && [el('dt', {}, 'VRAM'), el('dd', {}, `${bytes(gpu.usedMb * 1048576)} of ${bytes(gpu.totalMb * 1048576)} · ${gpu.utilizationPercent}% busy`,
          el('div', { class: 'meter' }, el('div', { style: `width:${Math.round(100 * gpu.usedMb / gpu.totalMb)}%` })))])),
    el('div', { class: 'card' },
      el('h3', {}, 'Ollama ', state(!!ollama, 'reachable', 'unreachable')),
      el('dl', {},
        el('dt', {}, 'URL'), el('dd', {}, s.ollama.url),
        ollama && [
          el('dt', {}, 'Loaded'), el('dd', {}, ollama.loaded.length ? ollama.loaded.map(m => `${m.name} (${bytes(m.sizeBytes)} VRAM)`).join(', ') : 'none'),
          el('dt', {}, 'Installed'), el('dd', {}, ollama.installed.map(m => m.name).join(', ') || 'none')])),
    el('div', { class: 'card' },
      el('h3', {}, 'Street lists'),
      s.gazetteer.length
        ? el('dl', {}, s.gazetteer.map(g => [
            el('dt', {}, `${g.city}, ${g.state}`),
            el('dd', {}, `${g.streets} streets, ${g.places} places · ${new Date(g.fetchedAt).toLocaleDateString()}`)]))
        : el('p', { class: 'muted' }, 'None loaded yet.')));
}

// ---- queue -----------------------------------------------------------------

const jobNames = {
  transcription: 'Transcription', correction: 'Transcript correction', analysis: 'Call analysis',
  analysis_context: 'Call analysis with history', incident_summary: 'Incident summary', incident_summary_retry: 'Incident summary, second try',
  address: 'Address lookup', geocode_choice: 'Choosing a map match',
};
const outcomes = {
  ok: ['ok', 'done'], gave_up: ['bad', 'gave up waiting'], timeout: ['bad', 'timed out'], error: ['bad', 'failed'],
};
const seconds = ms => `${(ms / 1000).toFixed(1)} s`;

function queueTable(target, count, items) {
  const running = items.filter(i => i.running).length;
  $(count).textContent = `${running} running · ${items.length - running} waiting`;
  $(target).replaceChildren(
    el('tr', {}, ['Request', 'Model', 'State', 'Waited', 'Running'].map(h => el('th', {}, h))),
    ...(items.length ? items.map(i => el('tr', {},
      el('td', {}, jobNames[i.job] || i.job), el('td', { class: 'num' }, i.model || ''),
      el('td', {}, el('span', { class: 'pill ' + (i.running ? 'ok' : 'warn') }, i.running ? 'running' : 'waiting')),
      el('td', { class: 'num' }, seconds(i.waitMs)), el('td', { class: 'num' }, i.running ? seconds(i.runMs) : '')))
      : [el('tr', {}, el('td', { colspan: '5', class: 'muted' }, 'Nothing running or waiting.'))]));
}

let queueLoading = false;
async function loadQueue() {
  if (queueLoading) return;
  queueLoading = true;
  try {
    const q = await api('/queue');
    $('#queue-error').hidden = true;
    queueTable('#queue-transcription', '#queue-transcription-count', q.transcription);
    queueTable('#queue-llm', '#queue-llm-count', q.llm);
    const failed = q.recent.filter(r => r.outcome !== 'ok').length;
    $('#queue-recent-count').textContent = q.recent.length ? `${failed} of ${q.recent.length} did not finish` : '';
    $('#queue-recent').replaceChildren(
      el('tr', {}, ['Finished', 'Request', 'Model', 'Result', 'Waited', 'Ran'].map(h => el('th', {}, h))),
      ...(q.recent.length ? q.recent.map(r => {
        const [cls, label] = outcomes[r.outcome] || ['', r.outcome];
        return el('tr', {},
          el('td', { class: 'num' }, new Date(r.at).toLocaleTimeString()), el('td', {}, jobNames[r.job] || r.job),
          el('td', { class: 'num' }, r.model || ''), el('td', { class: cls }, label),
          el('td', { class: 'num' }, seconds(r.waitMs)), el('td', { class: 'num' }, seconds(r.runMs)));
      }) : [el('tr', {}, el('td', { colspan: '6', class: 'muted' }, 'No requests since the server started.'))]));
  } catch (e) {
    $('#queue-error').hidden = false;
    $('#queue-error').textContent = 'Could not load the queue: ' + e.message;
  } finally {
    queueLoading = false;
  }
}

// ---- settings ----------------------------------------------------------------

let settings = [];       // from the server
let settingsFile = '';
const edits = new Map(); // key -> edited value
let installedModels = [];
let ollamaModels = [];

async function loadSettings() {
  const [s, m] = await Promise.all([api('/settings'), api('/models')]);
  settings = s.settings;
  settingsFile = s.file;
  installedModels = m.installed;
  ollamaModels = m.ollama ? m.ollama.installed.map(x => x.name) : [];
  edits.clear();
}

function currentValue(def) { return edits.has(def.key) ? edits.get(def.key) : def.value; }

function setEdit(def, value) {
  if (JSON.stringify(value) === JSON.stringify(def.value)) edits.delete(def.key);
  else edits.set(def.key, value);
  $(`[data-key="${CSS.escape(def.key)}"]`)?.classList.toggle('changed', edits.has(def.key));
  $('#save-settings').disabled = edits.size === 0;
  $('#reset-settings').disabled = edits.size === 0;
}

function input(def) {
  const value = currentValue(def);
  const disabled = !def.editable;
  switch (def.type) {
    case 'bool':
      return el('input', { type: 'checkbox', checked: !!value, disabled, onchange: e => setEdit(def, e.target.checked) });
    case 'int':
      return el('input', { type: 'number', value: value ?? '', min: def.min, max: def.max, step: 1, disabled,
        oninput: e => setEdit(def, e.target.value === '' ? null : Number(e.target.value)) });
    case 'text':
      return el('textarea', { rows: 4, disabled, oninput: e => setEdit(def, e.target.value) }, value ?? '');
    case 'model':
      return el('select', { disabled, onchange: e => setEdit(def, e.target.value) },
        installedModels.map(m => el('option', { value: m.id, selected: m.id === value }, `${m.id} (${m.engine})`)),
        installedModels.some(m => m.id === value) ? null : el('option', { value, selected: true }, `${value} (not installed)`));
    case 'ollamaModel': {
      const id = 'list-' + def.key.replace(/\W/g, '');
      return [el('input', { value: value ?? '', list: id, disabled, oninput: e => setEdit(def, e.target.value) }),
        el('datalist', { id }, ollamaModels.map(n => el('option', { value: n })))];
    }
    case 'places':
      return tableEditor(def, value || [], placeColumns, { Name: '', Aliases: [], Address: '', City: '', State: '' }, 'Add place');
    case 'regions':
      return tableEditor(def, value || [], regionColumns, { Name: '', State: '', Towns: [], Center: '', Miles: 0, Exclude: [] }, 'Add region');
    case 'fixes':
      return fixesEditor(def, value || []);
    default:
      return el('input', { value: value ?? '', disabled, readOnly: def.type === 'path',
        oninput: e => setEdit(def, e.target.value) });
  }
}

const placeColumns = [['Name', 'Name'], ['Aliases', 'Aliases (comma-separated)'], ['Address', 'Street address'],
  ['City', 'City'], ['State', 'State'], ['PostalCode', 'ZIP']];
const regionColumns = [['Name', 'Name'], ['State', 'State'], ['Towns', 'Towns (comma-separated)'], ['Center', 'or center town'], ['Miles', 'Miles'],
  ['Exclude', 'Exclude (comma-separated)']];

/** Rows of text inputs; a list or number in the blank row is edited as one. */
function tableEditor(def, items, columns, blank, addLabel) {
  const rows = items.map(p => ({ ...p }));
  const commit = () => setEdit(def, rows.map(r => ({ ...r })));
  const body = el('tbody');
  const render = () => body.replaceChildren(...rows.map((row, i) => el('tr', {},
    columns.map(([field]) => el('td', {}, el('input', {
      type: typeof blank[field] === 'number' ? 'number' : 'text',
      value: Array.isArray(blank[field]) ? (row[field] || []).join(', ') : row[field] ?? '',
      disabled: !def.editable,
      oninput: e => {
        row[field] = Array.isArray(blank[field]) ? e.target.value.split(',').map(a => a.trim()).filter(Boolean)
          : typeof blank[field] === 'number' ? Number(e.target.value) : e.target.value;
        commit();
      },
    }))),
    el('td', {}, el('button', { type: 'button', class: 'danger', disabled: !def.editable,
      onclick: () => { rows.splice(i, 1); render(); commit(); } }, '✕')))));
  render();
  return el('div', {},
    el('table', { class: 'places' }, el('thead', {}, el('tr', {}, columns.map(([, h]) => el('th', {}, h)), el('th'))), body),
    el('button', { type: 'button', disabled: !def.editable, style: 'margin-top:6px',
      onclick: () => { rows.push({ ...blank }); render(); commit(); } }, addLabel));
}

function fixesEditor(def, fixes) {
  const rows = fixes.map(f => ({ ...f }));
  const commit = () => setEdit(def, rows.map(r => ({ ...r })));
  const body = el('tbody');
  const render = () => body.replaceChildren(...rows.map((row, i) => el('tr', {},
    [['From', 'File One'], ['To', 'Fire Alarm']].map(([field, placeholder]) => el('td', {}, el('input', {
      value: row[field] ?? '', placeholder, disabled: !def.editable,
      oninput: e => { row[field] = e.target.value; commit(); },
    }))),
    el('td', {}, el('button', { type: 'button', class: 'danger', disabled: !def.editable,
      onclick: () => { rows.splice(i, 1); render(); commit(); } }, '✕')))));
  render();
  return el('div', {},
    el('table', { class: 'places' }, el('thead', {}, el('tr', {}, el('th', {}, 'Heard'), el('th', {}, 'Replace with'), el('th'))), body),
    el('button', { type: 'button', disabled: !def.editable, style: 'margin-top:6px',
      onclick: () => { rows.push({ From: '', To: '' }); render(); commit(); } }, 'Add fix'));
}

// Editors that need the full width, below their label.
const wideTypes = new Set(['text', 'places', 'regions', 'fixes', 'path']);

function renderSettings(errors = {}) {
  const group = currentTab;
  $('#settings-file').textContent = settingsFile;
  $('#settings-fields').replaceChildren(...settings.filter(d => d.group === group).map(def =>
    el('div', { class: 'field' + (wideTypes.has(def.type) ? ' wide' : '') + (edits.has(def.key) ? ' changed' : ''), 'data-key': def.key },
      el('label', {}, def.label),
      el('div', { class: 'control' }, input(def)),
      def.help && el('div', { class: 'help' }, def.help),
      def.lockedBy && el('div', { class: 'locked' }, `Set by ${def.lockedBy}; change it there.`),
      !def.editable && !def.lockedBy && el('div', { class: 'help' }, 'Set by the installer; re-run it to change.'),
      errors[def.key] && el('div', { class: 'error' }, errors[def.key]))));
  $('#save-settings').disabled = edits.size === 0;
  $('#reset-settings').disabled = edits.size === 0;
}

$('#settings-form').addEventListener('submit', async e => {
  e.preventDefault();
  const msg = $('#settings-message');
  flash(msg, 'Saving…', 'muted');
  try {
    const result = await api('/settings', { method: 'PUT', json: { values: Object.fromEntries(edits) } });
    settings = result.settings;
    edits.clear();
    renderSettings();
    flash(msg, 'Saved.', 'ok');
  } catch (err) {
    const errors = err.data && err.data.errors || {};
    renderSettings(errors);
    const elsewhere = Object.keys(errors).filter(k => !settings.some(s => s.key === k && s.group === currentTab));
    flash(msg, err.message + (elsewhere.length ? ` (see ${[...new Set(elsewhere.map(k => k.split(':')[0]))].join(', ')})` : ''), 'bad');
  }
});

$('#reset-settings').addEventListener('click', () => { edits.clear(); renderSettings(); flash($('#settings-message'), ''); });

window.addEventListener('beforeunload', e => { if (edits.size) e.preventDefault(); });

// ---- street lists (Location) -------------------------------------------------

let townsTimer = null;
const townStates = { waiting: ['waiting', ''], loading: ['downloading…', 'warn'], ready: ['ready', 'ok'], notFound: ['not found', 'bad'], failed: ['failed', 'bad'] };

function renderTowns({ running, towns }) {
  $('#towns-refresh').disabled = running;
  const done = towns.filter(t => !['waiting', 'loading'].includes(t.status)).length;
  $('#towns-refresh span').textContent = running ? `Refreshing… ${done} of ${towns.length}` : 'Refresh from OpenScanner';
  $('#towns').replaceChildren(...(towns.length ? [
    el('tr', {}, ['Town', 'Streets', 'Businesses', 'Downloaded', 'State'].map(h => el('th', {}, h))),
    ...towns.map(t => el('tr', {},
      el('td', {}, `${t.city}, ${t.state}`), el('td', { class: 'num' }, t.streets), el('td', { class: 'num' }, t.places),
      el('td', {}, t.fetchedAt ? new Date(t.fetchedAt).toLocaleDateString() : ''),
      el('td', {}, el('span', { class: 'pill ' + townStates[t.status][1] }, townStates[t.status][0]),
        t.message && el('span', { class: 'muted small' }, ' ' + t.message))))]
    : [el('tr', {}, el('td', { class: 'muted' }, 'Not read from OpenScanner yet.'))]));
}

async function loadTowns() {
  clearTimeout(townsTimer);
  let running = true;
  try { const t = await api('/gazetteer'); renderTowns(t); running = t.running; } catch { /* retry */ }
  if (running && currentTab === 'Location') townsTimer = setTimeout(loadTowns, 2000);
}

$('#towns-refresh').addEventListener('click', async () => {
  const message = $('#towns-message');
  message.hidden = true;
  $('#towns-refresh').disabled = true;
  try { await api('/gazetteer/refresh', { method: 'POST' }); } catch (e) { message.textContent = e.message; message.hidden = false; }
  loadTowns();
});

// ---- models ----------------------------------------------------------------

let jobsTimer = null;

async function loadModels() {
  const m = await api('/models');
  installedModels = m.installed;
  ollamaModels = m.ollama ? m.ollama.installed.map(x => x.name) : [];

  $('#installed-models').replaceChildren(
    el('tr', {}, el('th', {}, 'Model'), el('th', {}, 'Engine'), el('th', {}, 'Size'), el('th', {}, 'State'), el('th')),
    ...m.installed.map(x => el('tr', {},
      el('td', {}, x.id), el('td', {}, x.engine), el('td', { class: 'num' }, bytes(x.sizeBytes)),
      el('td', {}, x.isDefault && el('span', { class: 'pill ok' }, 'default'), ' ', x.loaded && el('span', { class: 'pill' }, 'loaded')),
      el('td', {}, el('button', { class: 'danger', disabled: x.isDefault || x.loaded, title: x.isDefault ? 'Choose another default first' : '',
        onclick: () => deleteModel(x.id) }, 'Delete')))));

  const running = new Set(m.jobs.filter(j => j.state === 'running' && j.kind === 'download').map(j => j.model));
  $('#catalog-models').replaceChildren(
    el('tr', {}, el('th', {}, 'Model'), el('th', {}, 'Engine'), el('th', {}, 'Size'), el('th', {}, 'Notes'), el('th')),
    ...m.catalog.map(x => el('tr', {},
      el('td', {}, x.id), el('td', {}, x.engine), el('td', { class: 'num' }, `${x.sizeMb} MB`),
      el('td', { class: 'muted' }, x.note, x.serverAvailable ? '' : el('span', { class: 'warn' }, ` Needs ${x.engine}-server, which is not installed.`)),
      el('td', {}, x.installed ? el('span', { class: 'muted' }, 'installed')
        : el('button', { disabled: running.has(x.id), onclick: () => download(x.id) },
            running.has(x.id) ? (x.source === 'convert' ? 'Building…' : 'Downloading…') : (x.source === 'convert' ? 'Build' : 'Download'))))));

  $('#ollama-models').replaceChildren(m.ollama
    ? el('table', {}, el('tr', {}, el('th', {}, 'Model'), el('th', {}, 'Size'), el('th', {}, 'State')),
        m.ollama.installed.map(x => el('tr', {}, el('td', {}, x.name), el('td', { class: 'num' }, bytes(x.sizeBytes)),
          el('td', {}, m.ollama.loaded.some(l => l.name === x.name) && el('span', { class: 'pill' }, 'loaded')))))
    : el('p', { class: 'bad' }, 'Ollama is unreachable at the configured URL.'));

  renderJobs(m.jobs);
  clearTimeout(jobsTimer);
  if (m.jobs.some(j => j.state === 'running') && currentTab === 'models') jobsTimer = setTimeout(loadModels, 1000);
}

function renderJobs(jobs) {
  $('#jobs').replaceChildren(jobs.length ? el('table', {},
    el('tr', {}, el('th', {}, 'Job'), el('th', {}, 'Progress'), el('th', {}, 'State'), el('th')),
    jobs.map(j => {
      const pct = j.total ? Math.floor(100 * j.completed / j.total) : null;
      return el('tr', {},
        el('td', {}, `${j.kind === 'ollama' ? 'Ollama pull' : 'Install'}: ${j.model}`),
        el('td', {}, j.state === 'running'
          ? [`${j.status || ''} ${pct !== null ? `${pct}% (${bytes(j.completed)} of ${bytes(j.total)})` : ''}`,
             pct !== null && el('div', { class: 'meter' }, el('div', { style: `width:${pct}%` }))]
          : ''),
        el('td', { class: j.state === 'failed' ? 'bad' : j.state === 'done' ? 'ok' : '' }, j.error ? `failed: ${j.error}` : j.state),
        el('td', {}, j.state === 'running' && el('button', { onclick: () => api(`/jobs/${j.id}/cancel`, { method: 'POST' }).then(loadModels) }, 'Cancel')));
    })) : el('p', { class: 'muted' }, 'No downloads yet.'));
}

async function download(id) {
  try { await api('/models/download', { method: 'POST', json: { id } }); } catch (e) { alert(e.message); }
  loadModels();
}

async function deleteModel(id) {
  if (!confirm(`Delete ${id}?`)) return;
  try { await api(`/models/${encodeURIComponent(id)}`, { method: 'DELETE' }); } catch (e) { alert(e.message); }
  loadModels();
}

$('#ollama-pull').addEventListener('submit', async e => {
  e.preventDefault();
  try { await api('/ollama/pull', { method: 'POST', json: { id: $('#ollama-name').value } }); $('#ollama-name').value = ''; }
  catch (err) { alert(err.message); }
  loadModels();
});

// ---- test ------------------------------------------------------------------

async function loadTestModels() {
  const [m, s] = await Promise.all([api('/models'), api('/status')]);
  const options = sel => m.installed.map(x => el('option', { value: x.id, selected: x.id === sel }, `${x.id} (${x.engine})`));
  const a = $('#test-model-a'), b = $('#test-model-b');
  const keepA = a.value || s.transcription.defaultModel, keepB = b.value;
  a.replaceChildren(...options(keepA));
  b.replaceChildren(el('option', { value: '' }, '(none)'), ...options(keepB));
}

$('#test-file').addEventListener('change', e => {
  const audio = $('#test-audio');
  if (e.target.files[0]) { audio.src = URL.createObjectURL(e.target.files[0]); audio.hidden = false; }
});

$('#test-form').addEventListener('submit', async e => {
  e.preventDefault();
  const form = new FormData();
  form.append('file', $('#test-file').files[0]);
  for (const sel of ['#test-model-a', '#test-model-b']) if ($(sel).value) form.append('models', $(sel).value);
  if ($('#test-prompt').value.trim()) form.append('prompt', $('#test-prompt').value);
  const msg = $('#test-message');
  $('#test-run').disabled = true;
  flash(msg, 'Transcribing… (a model that is not loaded takes a moment to load)', 'muted');
  try {
    const { results } = await api('/test-transcribe', { method: 'POST', body: form });
    $('#test-results').replaceChildren(...results.map(r => el('div', { class: 'card' },
      el('h3', {}, `${r.model} `, el('span', { class: 'muted' }, `${r.engine} · ${(r.ms / 1000).toFixed(2)} s` +
        (r.correctionMs != null ? ` + ${(r.correctionMs / 1000).toFixed(2)} s correction` : ''))),
      r.error ? el('p', { class: 'bad' }, r.error) : el('p', { class: 'transcript' }, r.text || '(no speech)'),
      r.corrections?.length ? el('ul', { class: 'corrections' }, r.corrections.map(c =>
        el('li', {}, el('del', {}, c.from), ' → ', el('ins', {}, c.to), el('span', { class: 'muted' }, c.source === 'list' ? ' (known fix)' : c.source === 'time' ? ' (time)' : ' (LLM)')))) : null,
      r.correctionError ? el('p', { class: 'warn' }, r.correctionError) : null,
      r.rawText != null && r.rawText !== r.text ? el('details', {}, el('summary', { class: 'muted' }, 'As heard'),
        el('p', { class: 'transcript muted' }, r.rawText)) : null)));
    flash(msg, '');
  } catch (err) {
    flash(msg, err.message, 'bad');
  } finally {
    $('#test-run').disabled = false;
  }
});

// ---- logs ------------------------------------------------------------------

let lastLogId = 0;
let logTimer = null;

async function loadLogs(reset = false) {
  clearTimeout(logTimer);
  const view = $('#log-view');
  if (reset) { lastLogId = 0; view.replaceChildren(); }
  try {
    const level = $('#log-level').value;
    const { entries } = await api(`/logs?after=${lastLogId}&level=${level}&limit=1000`);
    const filter = $('#log-filter').value.toLowerCase();
    const atBottom = view.scrollTop + view.clientHeight >= view.scrollHeight - 20;
    for (const e of entries) {
      lastLogId = e.id;
      if (filter && !(e.message + ' ' + e.category).toLowerCase().includes(filter)) continue;
      view.append(el('div', { class: e.level },
        el('span', { class: 't' }, `${new Date(e.time).toLocaleTimeString()} ${e.level.slice(0, 4).toUpperCase()} ${e.category}: `), e.message));
    }
    while (view.childElementCount > 3000) view.firstChild.remove();
    if ($('#log-follow').checked && (atBottom || reset)) view.scrollTop = view.scrollHeight;
  } catch { /* retry on the next tick */ }
  if (currentTab === 'logs') logTimer = setTimeout(loadLogs, 2000);
}

$('#log-level').addEventListener('change', () => loadLogs(true));
$('#log-filter').addEventListener('input', () => loadLogs(true));

// ---- software update -------------------------------------------------------

let update = null;        // the last snapshot from the server
let updateTimer = null;
let restartingFrom = null; // the server instance that is about to exit

function since(iso) {
  if (!iso) return 'Not checked yet';
  const mins = Math.floor((Date.now() - new Date(iso)) / 60000);
  if (mins < 1) return 'Checked just now';
  const [n, unit] = mins < 60 ? [mins, 'minute'] : mins < 1440 ? [Math.floor(mins / 60), 'hour'] : [Math.floor(mins / 1440), 'day'];
  return `Checked ${n} ${unit}${n === 1 ? '' : 's'} ago`;
}

function renderUpdate() {
  const u = update;
  const waiting = restartingFrom !== null;
  const busy = waiting || u.state === 'updating' || u.state === 'restarting';
  const updatedTo = sessionStorage.getItem('updatedTo');

  $('#update-chip').hidden = !u.updateAvailable || busy;
  $('#tabs [data-tab="update"]').classList.toggle('badge', u.updateAvailable);
  $('#update-version').textContent = u.currentVersion;
  $('#update-commit').textContent = u.currentCommit || '—';
  $('#update-current').textContent = `current ${u.currentVersion}${u.currentCommit ? ` (${u.currentCommit.slice(0, 8)})` : ''}`;
  $('#update-arrow').hidden = $('#update-latest').hidden = !u.latestTag;
  $('#update-latest').textContent = `latest ${u.latestTag}`;
  $('#update-latest').classList.toggle('new', u.updateAvailable);
  $('#update-checked').textContent = since(u.lastCheckedUtc);
  $('#update-notes').hidden = !/^https?:/.test(u.releaseUrl || '');
  $('#update-notes').href = u.releaseUrl || '';

  const checking = u.state === 'checking';
  $('#update-check').disabled = busy || checking;
  $('#update-check span').textContent = checking ? 'Checking…' : 'Check now';
  $('#update-start').disabled = busy || !!u.unsupported || !u.updateAvailable;
  $('#update-start span').textContent = waiting || u.state === 'restarting' ? 'Restarting…'
    : u.state === 'updating' ? 'Updating…'
    : !u.updateAvailable ? (u.latestTag ? 'Up to date' : 'No update')
    : u.state === 'failed' ? 'Retry' : `Update to ${u.latestTag}`;

  const [text, tone] = waiting || u.state === 'restarting'
      ? ['Update downloaded and verified. The server is restarting; this page reconnects automatically.', 'info']
    : u.error ? [u.error, u.state === 'failed' ? 'bad' : 'warn']
    : u.unsupported ? [u.unsupported, 'info']
    : updatedTo ? [`Updated to ${updatedTo}.`, 'ok']
    : [null, ''];
  $('#update-alert').hidden = !text;
  flash($('#update-alert'), text || '', 'alert ' + tone);

  const log = $('#update-log');
  log.textContent = u.log.length ? u.log.join('\n') : 'No output yet.';
  log.classList.toggle('bad', u.state === 'failed');
  log.scrollTop = log.scrollHeight;
}

async function loadUpdate() {
  clearTimeout(updateTimer);
  let offline = false;
  try { update = await api('/update'); } catch { offline = true; }
  if (update) {
    if (!offline && update.state === 'restarting') restartingFrom = update.instance;
    if (!offline && restartingFrom !== null && update.instance !== restartingFrom) {
      // Load the new release's page. If it was rolled back, the server says so itself.
      if (update.state !== 'failed') sessionStorage.setItem('updatedTo', update.currentVersion);
      location.reload();
      return;
    }
    renderUpdate();
  }
  const active = restartingFrom !== null || update && ['updating', 'checking'].includes(update.state);
  updateTimer = setTimeout(loadUpdate, active ? 1000 : 60000);
}

$('#update-check').addEventListener('click', async () => {
  sessionStorage.removeItem('updatedTo');
  update = { ...update, state: 'checking' };
  renderUpdate();
  try { update = await api('/update/check', { method: 'POST' }); } catch (e) { update = { ...update, state: 'idle', error: e.message }; }
  renderUpdate();
});

$('#update-start').addEventListener('click', async () => {
  sessionStorage.removeItem('updatedTo');
  if (edits.size && !confirm('You have unsaved settings. Update and discard them?')) return;
  edits.clear();
  try { await api('/update/start', { method: 'POST' }); } catch (e) { alert(e.message); }
  loadUpdate();
});

$('#update-chip').addEventListener('click', () => showTab('update'));

// ---- start -----------------------------------------------------------------

setInterval(() => { if (currentTab === 'queue' && !document.hidden) loadQueue(); }, 1000);
setInterval(() => { if (currentTab === 'status' && !document.hidden) loadStatus(); }, 5000);
setInterval(() => { if (currentTab !== 'status' && !document.hidden) api('/status').then(showHeader, showOffline); }, 15000);

(async () => {
  try { await loadSettings(); } catch (e) { console.error(e); }
  api('/status').then(showHeader, showOffline);
  loadUpdate();
  const initial = location.hash.slice(1);
  showTab([...document.querySelectorAll('#tabs [data-tab]')].some(b => b.dataset.tab === initial) ? initial : 'status');
})();
