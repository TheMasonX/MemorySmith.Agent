// Activity and Help tabs. Loaded before the dashboard script, which supplies escapeHtml and addChatMsg.

const ACTIVITY_POLL_MS = 2000;
const ACTIVITY_PAGE_SIZE = 200;
const ACTIVITY_MAX_ROWS = 500;
const CHAT_HISTORY_SIZE = 30;
const CONNECTION_POLL_MS = 5000;

let activityPollInterval = null;
let activityLastId = null;
let activityGeneration = 0;
let activityBusy = false;

// ── Activity ─────────────────────────────────────────────────────────────────

function activityUrl(limit, includeData) {
  const params = new URLSearchParams({ limit });
  const kind = document.getElementById('activityKind').value;
  const text = document.getElementById('activitySearch').value.trim();
  if (kind && kind !== 'main') params.set('kind', kind);
  if (text) params.set('q', text);
  if (includeData) params.set('includeData', 'true');
  return '/api/activity?' + params;
}

function resetActivity() {
  activityGeneration++;
  activityBusy = false;
  activityLastId = null;
  document.getElementById('activityList').innerHTML = '<div class="tl-empty">No matching activity yet.</div>';
  document.getElementById('activityExport').href = activityUrl(ACTIVITY_MAX_ROWS, true);
  fetchActivity();
}

async function fetchActivity() {
  if (activityBusy) return;
  activityBusy = true;
  const generation = activityGeneration;
  try {
    let url = activityUrl(ACTIVITY_PAGE_SIZE, false);
    if (activityLastId !== null) url += '&after=' + activityLastId;
    const res = await fetch(url);
    if (generation !== activityGeneration) return;
    if (!res.ok) {
      document.getElementById('activityCount').textContent = `Request failed (${res.status})`;
      return;
    }
    const data = await res.json();
    if (generation === activityGeneration) appendActivity(data.entries);
  } catch (e) {
    console.warn('fetchActivity failed', e);
  } finally {
    if (generation === activityGeneration) activityBusy = false;
  }
}

function appendActivity(entries) {
  const list = document.getElementById('activityList');
  const hideJournal = document.getElementById('activityKind').value === 'main';
  if (entries.length) {
    const atBottom = list.scrollHeight - list.scrollTop - list.clientHeight < 8;
    const firstLoad = activityLastId === null;
    list.querySelector('.tl-empty')?.remove();
    entries.filter(e => !hideJournal || e.kind !== 'journal')
      .forEach(e => list.appendChild(activityRow(e)));
    while (list.children.length > ACTIVITY_MAX_ROWS) list.firstElementChild.remove();
    activityLastId = entries[entries.length - 1].id;
    if (firstLoad || atBottom) list.scrollTop = list.scrollHeight;
  } else {
    activityLastId ??= 0;
  }
  const shown = list.querySelectorAll('.act-row').length;
  document.getElementById('activityCount').textContent = shown + ' shown';
}

function activityRow(entry) {
  const row = document.createElement('details');
  row.className = 'act-row act-' + entry.kind.split('.')[0];
  row.innerHTML = `<summary>
      <span class="act-time">${new Date(entry.timestampUtc).toLocaleTimeString()}</span>
      <span class="act-kind">${escapeHtml(entry.kind)}</span>
      <span class="act-summary">${escapeHtml(entry.summary)}</span>
    </summary><div class="act-detail"></div>`;
  row.addEventListener('toggle', () => loadActivityDetail(row, entry.id));
  return row;
}

async function loadActivityDetail(row, id) {
  const box = row.querySelector('.act-detail');
  if (!row.open || box.dataset.loaded) return;
  box.dataset.loaded = 'true';
  box.textContent = 'Loading…';
  try {
    const res = await fetch('/api/activity/' + id);
    if (!res.ok) throw new Error(res.status === 404 ? 'No longer held in memory.' : `HTTP ${res.status}`);
    renderActivityDetail(box, await res.json());
  } catch (e) {
    delete box.dataset.loaded;
    box.textContent = e.message;
  }
}

function renderActivityDetail(box, entry) {
  box.textContent = '';
  const fields = { summary: entry.summary, ...(entry.data ?? {}) };
  for (const [name, value] of Object.entries(fields)) {
    if (value === null || value === '') continue;
    const label = document.createElement('div');
    label.className = 'act-label';
    label.textContent = name;
    const body = document.createElement('pre');
    body.textContent = typeof value === 'object' ? JSON.stringify(value, null, 2) : String(value);
    box.append(label, body);
  }
}

function startActivityPolling() {
  stopActivityPolling();
  resetActivity();
  activityPollInterval = setInterval(fetchActivity, ACTIVITY_POLL_MS);
}

function stopActivityPolling() {
  if (activityPollInterval) { clearInterval(activityPollInterval); activityPollInterval = null; }
}

async function loadChatHistory() {
  try {
    const res = await fetch(`/api/activity?kind=chat&limit=${CHAT_HISTORY_SIZE}&includeData=true`);
    if (!res.ok) return;
    const data = await res.json();
    data.entries.forEach(e => {
      if (e.data) addChatMsg(e.kind === 'chat.out' ? 'bot' : 'player', e.data.username, e.data.message);
    });
  } catch (e) { console.warn('loadChatHistory failed', e); }
}

// ── Minecraft connection ─────────────────────────────────────────────────────

async function refreshConnection() {
  const el = document.getElementById('minecraftStatus');
  let text = 'Unknown';
  let color = 'var(--dim)';
  try {
    const res = await fetch('/api/agent/status');
    if (res.ok) {
      const status = await res.json();
      text = status.connected ? 'Connected' : 'Not connected';
      color = status.connected ? 'var(--green)' : 'var(--red)';
    }
  } catch (e) { console.warn('refreshConnection failed', e); }
  el.textContent = text;
  el.style.color = color;
}

function startConnectionPolling() {
  refreshConnection();
  setInterval(refreshConnection, CONNECTION_POLL_MS);
}

// ── Help ─────────────────────────────────────────────────────────────────────

async function loadHelp() {
  document.getElementById('mcpUrl').textContent = location.origin + '/mcp';
  try {
    const res = await fetch('/api/agent/capabilities');
    if (!res.ok) return;
    const c = await res.json();
    const setup = [
      ['Bot name', c.botName ?? '—'],
      ['Minecraft server', c.minecraft ? `${c.minecraft.host}:${c.minecraft.port}` : '—'],
      ['Language model', c.llm?.enabled ? `${c.llm.model} (${c.llm.provider})` : 'Off'],
    ];
    document.getElementById('helpSetup').innerHTML = setup
      .map(([k, v]) => `<tr><th>${escapeHtml(k)}</th><td>${escapeHtml(v)}</td></tr>`).join('');
    document.getElementById('helpExamples').innerHTML = c.chatExamples
      .map(x => `<code>${escapeHtml(x)}</code>`).join(' ');
    document.getElementById('helpGoals').innerHTML = c.goals
      .map(g => `<code>${escapeHtml(g)}</code>`).join(' ') || 'None (agent disabled).';
    document.getElementById('helpTools').innerHTML = c.tools
      .map(t => `<details class="act-row"><summary><span class="act-kind">${escapeHtml(t.name)}</span>
        <span class="act-summary">${escapeHtml(t.description)}</span></summary>
        <div class="act-detail"><pre>${escapeHtml(JSON.stringify(t.inputSchema, null, 2))}</pre></div></details>`)
      .join('') || '<div class="tl-empty">No tools (agent disabled).</div>';
  } catch (e) { console.warn('loadHelp failed', e); }
}
