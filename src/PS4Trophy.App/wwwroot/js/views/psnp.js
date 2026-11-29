import { icon, trophyAsset } from '../icons.js';
import { callBridge, confirmDanger, esc, openModal, closeModal, state, toast } from '../state.js';

const PSNP_PAGE_SIZE = 10;
let psnpPage = 0;

export async function renderPsnProfilesView(root, navigate) {
  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>Banco de Perfis PSNProfiles</h1>
        <div class="muted" style="font-size:12px">Capture perfis legítimos por link (HTTP leve com fallback no navegador WebView2) e armazene vários platinadores por NPWR.</div>
      </div>
      <button class="btn sm" id="psn-import-legacy">${icon('folder')} Importar JSONs Legados</button>
    </div>

    <div class="panel">
      <h2 style="margin-bottom:10px">Capturar Novo Perfil do PSNProfiles</h2>
      <div class="form-grid">
        <div class="form-field">
          <label>NPWR do Jogo (ex: NPWR12514_00)</label>
          <input type="text" id="psn-npwr" class="mono" value="${esc(state.editor?.npwrId || '')}" placeholder="NPWR00000_00" />
        </div>
        <div class="form-field">
          <label>Link da Lista de Troféus do Jogador no PSNProfiles</label>
          <input type="text" id="psn-url" placeholder="https://psnprofiles.com/trophies/3671-batman-arkham-knight/Jogador" />
        </div>
      </div>
      <div class="row" style="justify-content:flex-end;margin-top:12px">
        <button class="btn holo" id="psn-capture-btn">${icon('globe')} Capturar &amp; Salvar no Banco</button>
      </div>
    </div>

    <div class="section-title">
      <h2>Perfis Armazenados (<span id="psn-count">0</span>)</h2>
      <div class="search">
        ${icon('search')}
        <input type="text" id="psn-search" placeholder="Filtrar por NPWR, jogo ou jogador..." />
      </div>
    </div>

    <div class="list" id="psn-list"></div>
    <div class="row between" style="margin-top:12px" id="psn-pager"></div>
  `;

  const loadProfiles = async () => {
    try {
      const q = root.querySelector('#psn-search').value.trim();
      const rawProfiles = await callBridge('psn:search', { query: q });
      const sorted = (rawProfiles || []).slice().sort((a, b) => {
        const ta = cleanPsnpGameTitle(a.gameTitleWeb, a.playerName, a.npwrId);
        const tb = cleanPsnpGameTitle(b.gameTitleWeb, b.playerName, b.npwrId);
        const cmp = ta.localeCompare(tb, 'pt-BR', { sensitivity: 'base' });
        return cmp !== 0 ? cmp : (a.playerName || '').localeCompare(b.playerName || '', 'pt-BR', { sensitivity: 'base' });
      });
      state.stats.psnProfilesCount = sorted.length;
      root.querySelector('#psn-count').textContent = sorted.length;
      drawList(root, sorted, loadProfiles, navigate);
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#psn-capture-btn').onclick = async () => {
    const btn = root.querySelector('#psn-capture-btn');
    btn.disabled = true;
    try {
      const npwrId = root.querySelector('#psn-npwr').value.trim();
      const url = root.querySelector('#psn-url').value.trim();
      const res = await callBridge('psn:captureUrl', { npwrId, url });
      toast(`Perfil de ${res.playerName} salvo (${res.capturedCount} troféus)!`, 'ok');
      await loadProfiles();
    } catch (err) {
      toast(err.message, 'error');
    } finally {
      btn.disabled = false;
    }
  };

  root.querySelector('#psn-import-legacy').onclick = async () => {
    try {
      const dirPath = await callBridge('dialog:pickFolder', { title: 'Selecione a pasta repositorio_trofeus com os .json antigos' });
      if (!dirPath) return;
      const res = await callBridge('psn:importLegacyJson', { dirPath });
      toast(`${res.imported} perfis JSON importados para o SQLite!`, 'ok');
      await loadProfiles();
    } catch (err) { toast(err.message, 'error'); }
  };

  let t = null;
  root.querySelector('#psn-search').oninput = () => {
    psnpPage = 0;
    clearTimeout(t);
    t = setTimeout(loadProfiles, 180);
  };

  await loadProfiles();
}

function cleanPsnpGameTitle(rawTitle, playerName, npwrId) {
  let t = String(rawTitle || '').trim();
  if (t.includes('›')) {
    const afterSep = t.split('›').slice(1).join('›').trim();
    if (afterSep) t = afterSep;
  }
  if (t && playerName && playerName !== 'Platinador') {
    const escaped = playerName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    t = t.replace(new RegExp(`^${escaped}\\s*(?:['’]s|['’]|›|»|>)?\\s*`, 'i'), '').trim();
  }
  t = t.replace(/\s+Trophies\s*$/i, '').trim();
  return t || npwrId;
}

function formatPlatinumDays(p) {
  if (!p || !p.firstTrophyUtc || !p.lastTrophyUtc) return 'N/D';
  const start = Date.parse(p.firstTrophyUtc);
  const end = Date.parse(p.lastTrophyUtc);
  if (Number.isNaN(start) || Number.isNaN(end) || end < start) return 'N/D';
  const diffDays = (end - start) / 86400000;
  if (diffDays < 1) {
    const hours = Math.round(diffDays * 24);
    if (hours <= 0) return '0 dias';
    return `< 1 dia (${hours}h)`;
  }
  const rounded = Math.round(diffDays);
  return rounded === 1 ? '1 dia' : `${rounded} dias`;
}

function drawList(root, profiles, reload, navigate) {
  const container = root.querySelector('#psn-list');
  const pager = root.querySelector('#psn-pager');

  if (!profiles || profiles.length === 0) {
    container.innerHTML = `<div class="empty">Nenhum perfil armazenado ainda. Cole uma URL do PSNProfiles acima ou importe seus JSONs antigos.</div>`;
    pager.innerHTML = '';
    return;
  }

  const totalPages = Math.max(1, Math.ceil(profiles.length / PSNP_PAGE_SIZE));
  if (psnpPage >= totalPages) psnpPage = totalPages - 1;
  if (psnpPage < 0) psnpPage = 0;

  const pageItems = profiles.slice(psnpPage * PSNP_PAGE_SIZE, (psnpPage + 1) * PSNP_PAGE_SIZE);

  container.innerHTML = pageItems.map(p => `
    <div class="item static">
      <div class="mini-cover no-cover">${icon('globe', 'ico')}</div>
      <div class="grow">
        <div class="title">
          <span>${esc(cleanPsnpGameTitle(p.gameTitleWeb, p.playerName, p.npwrId))}</span>
        </div>
        <div class="sub">${p.totalCaptured} troféu(s) capturado(s)</div>
        <div class="sub" style="margin-top:2px;font-weight:600;color:var(--accent)">${esc(p.playerName)}</div>
      </div>
      <div class="end">
        ${p.dlcGroupsCount > 0 ? `<span class="tag dlc-2">${p.dlcGroupsCount} DLC(s)</span>` : ''}
        <span class="tag dlc-3">${esc(formatPlatinumDays(p))}</span>
        <span class="tag edited mono">${esc(p.npwrId)}</span>
        ${p.hasPlatinum ? `<span class="tag ok">Platinado</span>` : ''}
        <button class="btn sm" data-view-pid="${p.id}">${icon('search')} Ver Troféus</button>
        <button class="btn sm holo" data-open-npwr="${esc(p.npwrId)}">${icon('spark')} Abrir Jogo</button>
        <button class="btn sm danger" data-del-pid="${p.id}" data-gtitle="${esc(cleanPsnpGameTitle(p.gameTitleWeb, p.playerName, p.npwrId))}">${icon('trash')}</button>
      </div>
    </div>
  `).join('');

  pager.innerHTML = `
    <span class="muted num-tab">Página ${psnpPage + 1} de ${totalPages} · ${profiles.length} perfil(is)</span>
    <div class="row">
      <button class="btn sm" id="psn-prev" ${psnpPage === 0 ? 'disabled' : ''}>${icon('back')} Anterior</button>
      <button class="btn sm" id="psn-next" ${psnpPage + 1 >= totalPages ? 'disabled' : ''}>Próxima</button>
    </div>
  `;
  pager.querySelector('#psn-prev').onclick = () => { psnpPage--; drawList(root, profiles, reload, navigate); };
  pager.querySelector('#psn-next').onclick = () => { psnpPage++; drawList(root, profiles, reload, navigate); };

  container.querySelectorAll('[data-view-pid]').forEach(b => {
    b.onclick = async () => {
      try {
        const items = await callBridge('psn:getTrophies', { profileId: Number(b.dataset.viewPid) });
        openModal(`
          <h2 style="font-size:16px;margin-bottom:10px;color:#fff">Troféus Capturados (${items.length})</h2>
          <div class="table-wrap" style="max-height:460px;overflow:auto">
            <table class="data-table">
              <thead>
                <tr>
                  <th style="width:44px">#</th>
                  <th style="width:44px">Tipo</th>
                  <th style="min-width:150px;white-space:nowrap">Grupo</th>
                  <th>Troféu</th>
                  <th style="width:155px">Data UTC</th>
                </tr>
              </thead>
              <tbody>
                ${items.map(t => `
                  <tr>
                    <td class="mono">${t.seqIndex}</td>
                    <td>${t.grade ? `<img class="trophy-ico" src="${trophyAsset(t.grade)}" />` : '—'}</td>
                    <td style="white-space:nowrap"><span class="tag">${esc(t.groupLabel)}</span></td>
                    <td>${esc(t.title)}</td>
                    <td class="mono">${t.unlockedAtUtc ? esc(t.unlockedAtUtc.replace('T', ' ').slice(0, 19)) : 'Bloqueado'}</td>
                  </tr>
                `).join('')}
              </tbody>
            </table>
          </div>
          <div class="row" style="justify-content:flex-end;margin-top:12px">
            <button class="btn" id="m-close-psn">Fechar</button>
          </div>
        `, 'wide');
        document.getElementById('m-close-psn').onclick = closeModal;
      } catch (err) { toast(err.message, 'error'); }
    };
  });

  container.querySelectorAll('[data-open-npwr]').forEach(b => {
    b.onclick = async () => {
      try {
        const res = await callBridge('editor:loadFromPortfolio', { npwrId: b.dataset.openNpwr });
        state.editor = res.editor;
        state.psnProfilesForEditor = res.psnProfiles || [];
        navigate('editor');
      } catch (err) { toast(err.message, 'error'); }
    };
  });

  container.querySelectorAll('[data-del-pid]').forEach(b => {
    b.onclick = () => {
      confirmDanger({
        title: 'Excluir perfil salvo?',
        body: `Deseja remover "${b.dataset.gtitle}" do banco de dados local?`,
        confirmText: 'Excluir',
        onConfirm: async () => {
          await callBridge('psn:delete', { profileId: Number(b.dataset.delPid) });
          toast('Perfil removido.', 'ok');
          reload();
        }
      });
    };
  });
}
