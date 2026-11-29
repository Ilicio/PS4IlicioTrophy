import { icon } from './icons.js';
import { callBridge, esc, onStateEvent, openModal, closeModal, state, toast } from './state.js';
import { renderPs4View } from './views/ps4.js';
import { renderEditorView } from './views/editor.js';
import { renderPortfolioView } from './views/portfolio.js';
import { renderPsnProfilesView } from './views/psnp.js';
import { renderFtpView } from './views/ftp.js';
import { renderSettingsView } from './views/settings.js';

const NAV_META = {
  ps4: { label: 'Console PS4', ico: 'console' },
  editor: { label: 'Editor de Troféus', ico: 'spark' },
  portfolio: { label: 'Portfólio Local', ico: 'database' },
  psnp: { label: 'PSNProfiles', ico: 'globe' },
  ftp: { label: 'Explorador FTP', ico: 'folder' },
  settings: { label: 'Configurações', ico: 'gear' }
};

function updateChrome() {
  document.querySelectorAll('.nav-item[data-view]').forEach(btn => {
    const view = btn.dataset.view;
    const meta = NAV_META[view];
    btn.classList.toggle('active', state.view === view);
    let badge = '';
    if (view === 'portfolio' && state.stats.portfolioTotal > 0)
      badge = `<span class="badge">${state.stats.portfolioTotal.toLocaleString('pt-BR')}</span>`;
    else if (view === 'psnp' && state.stats.psnProfilesCount > 0)
      badge = `<span class="badge">${state.stats.psnProfilesCount}</span>`;
    else if (view === 'ps4' && state.ps4.connected)
      badge = `<span class="badge" style="color:var(--ok)">ON</span>`;

    btn.innerHTML = `${icon(meta.ico)}<span>${esc(meta.label)}</span>${badge}`;
  });

  document.getElementById('tb-title').textContent = NAV_META[state.view]?.label || 'PS4 Ilicio Trophy';
  const tbStatus = document.getElementById('tb-status');
  const tbRight = document.getElementById('tb-right');

  if (state.ps4.connected) {
    tbStatus.className = 'tb-status live';
    tbStatus.textContent = `PS4 ${state.ps4.ip}`;
    tbRight.innerHTML = `<button class="btn end-session" id="tb-disconnect">${icon('power')} Desconectar</button>`;
    document.getElementById('tb-disconnect').onclick = async () => {
      await callBridge('ps4:disconnect');
      state.ps4.connected = false;
      state.ps4.users = [];
      state.ps4.folders = [];
      toast('Sessão PS4 encerrada.', 'info');
      navigate(state.view);
    };
  } else {
    tbStatus.className = 'tb-status';
    tbStatus.textContent = 'Modo Local';
    tbRight.innerHTML = '';
  }

  const accBox = document.getElementById('sidebar-account');
  const defResign = state.resignProfiles.find(r => r.isDefault) || state.resignProfiles[0];
  const initials = (defResign?.name || 'PS4').slice(0, 2).toUpperCase();
  const avatarHtml = defResign?.avatarUrl
    ? `<img src="${esc(defResign.avatarUrl)}" alt="${esc(defResign.name)}" />`
    : esc(initials);
  accBox.innerHTML = `
    <div class="acc-row">
      <div class="acc-avatar">${avatarHtml}</div>
      <div style="min-width:0">
        <div class="acc-name">${esc(defResign ? defResign.name : 'Sem Perfil Resign')}</div>
        <div class="acc-mode mono">${esc(defResign ? defResign.userIdHex : 'Configure em Opções')}</div>
      </div>
    </div>
    <a id="acc-manage">Gerenciar Perfis</a>
  `;
  document.getElementById('acc-manage').onclick = () => navigate('settings');
}

function renderGlobalJob(job) {
  const slot = document.getElementById('global-job-slot');
  if (!slot) return;
  if (!job || job.status === 'completed' || job.status === 'cancelled') {
    slot.innerHTML = '';
    return;
  }
  const isErr = job.status === 'error';
  slot.innerHTML = `
    <div class="job-panel global ${isErr ? 'error' : ''}">
      ${!isErr ? `<div class="loader"><span></span></div>` : icon('alert', 'ico')}
      <div style="flex:1;min-width:0">
        <div style="font-weight:600;color:${isErr ? '#ff8a82' : '#fff'}">${esc(job.title)}</div>
        <div class="muted" style="font-size:12px">${esc(job.detail)} ${job.total > 0 ? `(${job.done}/${job.total})` : ''}</div>
        ${!isErr && job.total > 0 ? `<div class="progress"><div style="width:${job.percent}%"></div></div>` : ''}
      </div>
      ${!isErr ? `<button class="btn sm" id="job-cancel-btn">Cancelar</button>` : `<button class="btn sm" id="job-dismiss-btn">Fechar</button>`}
    </div>
  `;
  const cancelBtn = document.getElementById('job-cancel-btn');
  if (cancelBtn) cancelBtn.onclick = () => callBridge('job:cancel', { jobId: job.id });
  const dismissBtn = document.getElementById('job-dismiss-btn');
  if (dismissBtn) dismissBtn.onclick = () => { state.activeJob = null; slot.innerHTML = ''; };
}

function navigate(view) {
  state.view = view;
  updateChrome();
  const root = document.getElementById('page-root');
  switch (view) {
    case 'ps4': renderPs4View(root, navigate); break;
    case 'editor': renderEditorView(root, navigate); break;
    case 'portfolio': renderPortfolioView(root, navigate); break;
    case 'psnp': renderPsnProfilesView(root, navigate); break;
    case 'ftp': renderFtpView(root); break;
    case 'settings': renderSettingsView(root); break;
  }
}

document.querySelectorAll('.nav-item[data-view]').forEach(btn => {
  btn.onclick = () => navigate(btn.dataset.view);
});

document.getElementById('btn-open-logs').onclick = () => {
  openModal(`
    <h2 style="font-size:16px;margin-bottom:10px;color:#fff">Logs em Segundo Plano (${state.logs.length})</h2>
    <textarea readonly class="mono" style="width:100%;height:340px;resize:vertical">${esc(state.logs.slice().reverse().join('\n'))}</textarea>
    <div class="row" style="justify-content:flex-end;margin-top:12px">
      <button class="btn" id="m-close-logs">Fechar</button>
    </div>
  `);
  document.getElementById('m-close-logs').onclick = closeModal;
};

document.getElementById('btn-open-about').onclick = () => {
  const techBadges = [
    { name: '.NET 8 / C# 12', color: '#a855f7', bg: 'rgba(168,85,247,.14)', border: 'rgba(168,85,247,.4)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><rect x="2" y="2" width="20" height="20" rx="5" fill="#512bd4"/><text x="12" y="15.5" text-anchor="middle" fill="#fff" font-size="9.5" font-weight="800" font-family="system-ui">C#</text></svg>' },
    { name: 'Windows Forms', color: '#38bdf8', bg: 'rgba(56,189,248,.13)', border: 'rgba(56,189,248,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><rect x="3" y="4" width="18" height="16" rx="2.5" fill="none" stroke="#38bdf8" stroke-width="2"/><path d="M3 9h18" stroke="#38bdf8" stroke-width="2"/><circle cx="6.5" cy="6.5" r="1" fill="#38bdf8"/><circle cx="9.5" cy="6.5" r="1" fill="#38bdf8"/></svg>' },
    { name: 'Edge WebView2', color: '#22d3ee', bg: 'rgba(34,211,238,.13)', border: 'rgba(34,211,238,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><circle cx="12" cy="12" r="9" fill="#0ea5e9"/><path d="M7 13c1.5-3.5 6-5 10-3-2 4-5.5 6-10 3z" fill="#22d3ee"/></svg>' },
    { name: 'JavaScript ES6', color: '#facc15', bg: 'rgba(250,204,21,.13)', border: 'rgba(250,204,21,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><rect x="2" y="2" width="20" height="20" rx="3" fill="#f7df1e"/><text x="16" y="18" text-anchor="middle" fill="#111" font-size="10" font-weight="900" font-family="system-ui">JS</text></svg>' },
    { name: 'HTML5', color: '#fb923c', bg: 'rgba(251,146,60,.13)', border: 'rgba(251,146,60,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><path d="M4 3h16l-1.5 16L12 21l-6.5-2L4 3z" fill="#e34f26"/><path d="M12 5v14l4.8-1.4L17.8 5H12z" fill="#ef652a"/></svg>' },
    { name: 'CSS3', color: '#60a5fa', bg: 'rgba(96,165,250,.13)', border: 'rgba(96,165,250,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><path d="M4 3h16l-1.5 16L12 21l-6.5-2L4 3z" fill="#1572b6"/><path d="M12 5v14l4.8-1.4L17.8 5H12z" fill="#33a9dc"/></svg>' },
    { name: 'SQLite', color: '#2dd4bf', bg: 'rgba(45,212,191,.13)', border: 'rgba(45,212,191,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><ellipse cx="12" cy="6" rx="8" ry="3" fill="#0f80cc"/><path d="M4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6" fill="none" stroke="#38bdf8" stroke-width="2"/><path d="M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3" fill="none" stroke="#38bdf8" stroke-width="1.6"/></svg>' },
    { name: 'AngleSharp', color: '#f472b6', bg: 'rgba(244,114,182,.13)', border: 'rgba(244,114,182,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><polygon points="12,3 21,19 3,19" fill="#ec4899"/><circle cx="12" cy="14" r="2.5" fill="#fff"/></svg>' },
    { name: 'FluentFTP', color: '#34d399', bg: 'rgba(52,211,153,.13)', border: 'rgba(52,211,153,.38)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><path d="M7 18h10a4 4 0 0 0 .8-7.9A5.5 5.5 0 0 0 7.2 8.5 3.5 3.5 0 0 0 7 18z" fill="#10b981"/><path d="M12 10v6m0-6l-2.5 2.5M12 10l2.5 2.5" stroke="#fff" stroke-width="1.8" stroke-linecap="round"/></svg>' },
    { name: 'PS4Debug / SPRX', color: '#3b82f6', bg: 'rgba(37,99,235,.16)', border: 'rgba(59,130,246,.42)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><rect x="2" y="5" width="20" height="14" rx="3" fill="#1d4ed8"/><text x="12" y="15" text-anchor="middle" fill="#fff" font-size="8" font-weight="800" font-family="system-ui">PS4</text></svg>' },
    { name: 'Rust (unlocker)', color: '#fb923c', bg: 'rgba(234,88,12,.15)', border: 'rgba(251,146,60,.4)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><circle cx="12" cy="12" r="8.5" fill="none" stroke="#f97316" stroke-width="2.5" stroke-dasharray="3 1.5"/><text x="12" y="15.5" text-anchor="middle" fill="#fb923c" font-size="10" font-weight="900" font-family="system-ui">R</text></svg>' },
    { name: 'Google Gemini', color: '#93c5fd', bg: 'rgba(96,165,250,.14)', border: 'rgba(147,197,253,.4)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><defs><linearGradient id="gemG" x1="0" y1="0" x2="1" y2="1"><stop offset="0%" stop-color="#3b82f6"/><stop offset="100%" stop-color="#c084fc"/></linearGradient></defs><path d="M12 2c.6 5.2 4.8 9.4 10 10-5.2.6-9.4 4.8-10 10-.6-5.2-4.8-9.4-10-10 5.2-.6 9.4-4.8 10-10z" fill="url(#gemG)"/></svg>' },
    { name: 'Anthropic Claude', color: '#fbbf24', bg: 'rgba(217,119,6,.15)', border: 'rgba(251,191,36,.4)', svg: '<svg viewBox="0 0 24 24" width="18" height="18"><circle cx="12" cy="12" r="9.5" fill="#d97706"/><path d="M12 6.5l4.2 11h-2.1l-.9-2.5H10.8l-.9 2.5H7.8L12 6.5zm0 3.2l-1.1 3.4h2.2L12 9.7z" fill="#fff"/></svg>' }
  ];

  openModal(`
    <div style="display:flex;align-items:center;gap:12px;margin-bottom:14px">
      <img src="assets/logo.png" style="width:42px;height:42px;object-fit:contain;flex:none" alt="PS4 Ilicio Trophy" />
      <div style="flex:1;min-width:0">
        <div class="row" style="gap:8px;align-items:center">
          <h2 style="font-size:17px;color:#fff;margin:0">PS4 Ilicio Trophy</h2>
          <span class="tag ok mono">Versão 1.0.0</span>
        </div>
        <div class="muted" style="font-size:12px;margin-top:2px">Editor, Desbloqueador, Resign, Portfólio &amp; Mounter</div>
      </div>
    </div>

    <div style="display:flex;flex-direction:column;align-items:center;text-align:center;gap:10px;padding:16px 14px;border-radius:12px;background:rgba(255,255,255,.04);border:1px solid var(--line);margin-bottom:14px">
      <img src="assets/ilicio-elfo.png" style="width:142px;height:142px;border-radius:20px;object-fit:cover;border:2px solid rgba(10,132,255,.65);box-shadow:0 8px 24px rgba(0,0,0,.45)" alt="Ilício Júnior" />
      <div>
        <div style="font-size:11px;text-transform:uppercase;letter-spacing:.07em;color:var(--accent);font-weight:700">Autor do Projeto</div>
        <div style="font-size:17px;font-weight:700;color:#fff;margin-top:2px">Ilício Júnior</div>
        <div class="muted" style="font-size:12px;margin-top:4px;line-height:1.45">Arquitetura híbrida .NET 8 + WebView2, parser binário PS4 por seções, mounter RPC SPRX, automação Rust &amp; banco SQLite.</div>
      </div>
    </div>

    <div style="font-size:11px;font-weight:700;text-transform:uppercase;letter-spacing:.05em;color:var(--muted);margin-bottom:8px">Tecnologias, Frameworks &amp; Modelos de IA</div>
    <div style="display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:7px;margin-bottom:16px">
      ${techBadges.map(t => `
        <div style="display:flex;align-items:center;gap:7px;padding:6px 9px;border-radius:8px;background:${t.bg};border:1px solid ${t.border}">
          <span style="display:flex;flex:none">${t.svg}</span>
          <span style="font-size:11.5px;font-weight:600;color:${t.color};overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${t.name}</span>
        </div>
      `).join('')}
    </div>

    <div class="row" style="justify-content:flex-end">
      <button class="btn holo" id="m-close-about">Fechar</button>
    </div>
  `, 'portrait');
  document.getElementById('m-close-about').onclick = closeModal;
};

onStateEvent((type, payload) => {
  if (type === 'jobUpdate') {
    renderGlobalJob(payload);
    if (payload.status === 'completed') updateChrome();
  } else if (type === 'chromeSync') {
    updateChrome();
  }
});

(async function boot() {
  updateChrome();
  try {
    const init = await callBridge('app:getInitState');
    state.settings = init.settings;
    state.masterDbStats = init.masterDbStats || null;
    state.defaultMasterDbPath = init.defaultMasterDbPath || '';
    state.ftpServers = init.ftpServers || [];
    state.resignProfiles = init.resignProfiles || [];
    state.stats = init.stats || state.stats;
    if (init.editor) state.editor = init.editor;
    if (init.ps4?.connected) {
      state.ps4.connected = true;
      state.ps4.ip = init.ps4.ip;
    }
  } catch (err) {
    toast(err.message, 'error');
  }
  navigate('ps4');
})();
