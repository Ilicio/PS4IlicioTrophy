import { icon } from './icons.js';

const pending = new Map();
let seq = 1;
const listeners = new Set();

export const state = {
  view: 'ps4',
  settings: null,
  ftpServers: [],
  resignProfiles: [],
  stats: { portfolioTotal: 0, psnProfilesCount: 0 },
  ps4: {
    connected: false,
    ip: '',
    ftpPort: 2121,
    dbgPort: 744,
    users: [],
    selectedUserId: null,
    folders: []
  },
  editor: null,
  psnProfilesForEditor: [],
  activeJob: null,
  logs: [],
  portfolioQuery: '',
  portfolioFilter: 'all',
  portfolioMode: 'list',
  portfolioPage: 0,
  portfolioData: { totalCount: 0, items: [] },
  portfolioSelected: new Set(),
  ftpPath: '/user/home',
  ftpItems: []
};

export function onStateEvent(fn) {
  listeners.add(fn);
  return () => listeners.delete(fn);
}

export function emitStateEvent(type, detail) {
  for (const fn of listeners) fn(type, detail);
}

function emit(type, detail) {
  emitStateEvent(type, detail);
}

if (window.chrome && window.chrome.webview) {
  window.chrome.webview.addEventListener('message', (ev) => {
    const msg = typeof ev.data === 'string' ? JSON.parse(ev.data) : ev.data;
    if (!msg) return;

    if (msg.type === 'event') {
      if (msg.eventName === 'jobUpdate') {
        state.activeJob = msg.payload;
        emit('jobUpdate', msg.payload);
      } else if (msg.eventName === 'log') {
        state.logs.push(`[${new Date().toLocaleTimeString()}] ${msg.payload.message}`);
        if (state.logs.length > 300) state.logs.shift();
        emit('log', msg.payload);
      } else if (msg.eventName === 'ps4Enriched') {
        emit('ps4Enriched', msg.payload);
      } else if (msg.eventName === 'portfolioStats') {
        state.stats.portfolioTotal = msg.payload?.portfolioTotal ?? 0;
        emit('chromeSync', msg.payload);
      }
      return;
    }

    if (msg.id && pending.has(msg.id)) {
      const { resolve, reject } = pending.get(msg.id);
      pending.delete(msg.id);
      if (msg.ok) resolve(msg.data);
      else reject(new Error(msg.error || 'Erro desconhecido.'));
    }
  });
}

export function callBridge(action, payload = {}) {
  if (!window.chrome || !window.chrome.webview) {
    return Promise.reject(new Error('Bridge WebView2 indisponível fora do aplicativo.'));
  }
  const id = String(seq++);
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, action, payload });
  });
}

export function esc(str) {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

export function toast(message, kind = 'info') {
  const host = document.getElementById('toasts');
  if (!host) return;
  const el = document.createElement('div');
  el.className = `toast ${kind === 'error' ? 'error' : kind === 'ok' ? 'ok' : ''}`;
  el.textContent = message;
  host.appendChild(el);
  setTimeout(() => el.remove(), kind === 'error' ? 8000 : 4200);
}

export function openModal(html, size = false) {
  const root = document.getElementById('modal-root');
  const sizeClass = size === 'wide' ? 'wide' : size === 'portrait' ? 'portrait' : (size === true || size === 'narrow' ? 'narrow' : '');
  root.innerHTML = `
    <div class="modal-back" id="modal-backdrop">
      <div class="modal ${sizeClass}">${html}</div>
    </div>
  `;
  root.querySelector('#modal-backdrop').addEventListener('click', (e) => {
    if (e.target.id === 'modal-backdrop') closeModal();
  });
}

export function closeModal() {
  const root = document.getElementById('modal-root');
  if (root) root.innerHTML = '';
}

export function confirmDanger({ title, body, confirmText = 'Confirmar', onConfirm }) {
  openModal(`
    <div class="confirm-ico">${icon('alert', 'ico')}</div>
    <h2 style="font-size:16px;margin-bottom:6px;color:#fff">${esc(title)}</h2>
    <p class="muted" style="margin:0 0 16px">${esc(body)}</p>
    <div class="row" style="justify-content:flex-end">
      <button class="btn" id="m-cancel">Cancelar</button>
      <button class="btn holo danger-fill" id="m-ok">${esc(confirmText)}</button>
    </div>
  `, true);
  document.getElementById('m-cancel').onclick = closeModal;
  document.getElementById('m-ok').onclick = async () => {
    closeModal();
    await onConfirm();
  };
}

export function nowInputString(useLocal = true) {
  const d = new Date();
  const pad = (n) => String(n).padStart(2, '0');
  if (useLocal) {
    return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
  }
  return `${d.getUTCFullYear()}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())} ${pad(d.getUTCHours())}:${pad(d.getUTCMinutes())}:${pad(d.getUTCSeconds())}`;
}
