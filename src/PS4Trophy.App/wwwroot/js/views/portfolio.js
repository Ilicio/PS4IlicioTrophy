import { icon } from '../icons.js';
import { callBridge, emitStateEvent, esc, nowInputString, openModal, closeModal, state, toast } from '../state.js';

const PAGE_SIZE = 10;

export async function renderPortfolioView(root, navigate) {
  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>Portfólio Local <span class="muted num-tab" id="pf-total-lbl"></span></h1>
        <div class="muted" style="font-size:12px">Catálogo SQLite indexado na pasta original sem duplicação de arquivos (ordem alfabética).</div>
      </div>
      <div class="row">
        <button class="btn sm" id="pf-import-db">${icon('database')} Importar trophy_local.db</button>
        <button class="btn sm holo" id="pf-reindex">${icon('refresh')} Reindexar Pastas</button>
      </div>
    </div>

    <div class="banner" style="justify-content:space-between;flex-wrap:wrap">
      <div class="row">
        <div class="search" style="min-width:260px">
          ${icon('search')}
          <input type="text" id="pf-query" value="${esc(state.portfolioQuery)}" placeholder="Buscar por nome, NPWR ou CUSA..." />
        </div>
        <select id="pf-filter" style="padding:5px 8px">
          <option value="all" ${state.portfolioFilter === 'all' ? 'selected' : ''}>Todos os jogos</option>
          <option value="conf_data" ${state.portfolioFilter === 'conf_data' ? 'selected' : ''}>PS4 (conf + data)</option>
          <option value="editable_dat" ${state.portfolioFilter === 'editable_dat' ? 'selected' : ''}>Editáveis (.DAT)</option>
          <option value="with_psn" ${state.portfolioFilter === 'with_psn' ? 'selected' : ''}>Com perfil PSNProfiles</option>
          <option value="with_dlc" ${state.portfolioFilter === 'with_dlc' ? 'selected' : ''}>Com DLCs</option>
          <option value="missing_meta" ${state.portfolioFilter === 'missing_meta' ? 'selected' : ''}>Sem metadados/título</option>
        </select>
        <button class="btn sm" id="pf-toggle-mode">${state.portfolioMode === 'grid' ? 'Ver Lista' : 'Ver Cards'}</button>
      </div>
      <div class="row" id="pf-batch-bar">
        <label style="display:inline-flex;align-items:center;gap:5px;font-size:12px;color:var(--text);cursor:pointer">
          <input type="checkbox" id="pf-sel-page" /> Página (10)
        </label>
        <button class="btn sm" id="pf-sel-all">Sel. Todos (<span id="pf-all-total">0</span>)</button>
        <span class="muted num-tab" id="pf-sel-count">${state.portfolioSelected.size} selecionado(s)</span>
        <button class="btn sm" id="pf-batch-push">${icon('upload')} Enviar p/ PS4</button>
        <button class="btn sm" id="pf-batch-resign">${icon('user')} Resign Lote</button>
        <button class="btn sm" id="pf-clear-sel">Limpar</button>
      </div>
    </div>

    <div id="pf-content"></div>
    <div class="row between" style="margin-top:12px" id="pf-pager"></div>
  `;

  const loadPage = async () => {
    try {
      const data = await callBridge('portfolio:search', {
        query: state.portfolioQuery,
        filter: state.portfolioFilter,
        offset: state.portfolioPage * PAGE_SIZE,
        limit: PAGE_SIZE
      });
      state.portfolioData = data;
      state.stats.portfolioTotal = data.totalCount;
      drawResults(root, navigate, loadPage);
    } catch (err) { toast(err.message, 'error'); }
  };

  let timer = null;
  root.querySelector('#pf-query').oninput = (e) => {
    state.portfolioQuery = e.target.value;
    state.portfolioPage = 0;
    clearTimeout(timer);
    timer = setTimeout(loadPage, 180);
  };
  root.querySelector('#pf-filter').onchange = (e) => {
    state.portfolioFilter = e.target.value;
    state.portfolioPage = 0;
    loadPage();
  };
  root.querySelector('#pf-toggle-mode').onclick = () => {
    state.portfolioMode = state.portfolioMode === 'grid' ? 'list' : 'grid';
    root.querySelector('#pf-toggle-mode').textContent = state.portfolioMode === 'grid' ? 'Ver Lista' : 'Ver Cards';
    drawResults(root, navigate, loadPage);
  };
  root.querySelector('#pf-sel-page').onchange = (e) => {
    const items = state.portfolioData?.items || [];
    for (const g of items) {
      if (e.target.checked) state.portfolioSelected.add(g.npwrId);
      else state.portfolioSelected.delete(g.npwrId);
    }
    drawResults(root, navigate, loadPage);
  };
  root.querySelector('#pf-sel-all').onclick = async () => {
    try {
      const res = await callBridge('portfolio:selectAllIds', {
        query: state.portfolioQuery,
        filter: state.portfolioFilter
      });
      const ids = res.npwrIds || [];
      for (const id of ids) state.portfolioSelected.add(id);
      drawResults(root, navigate, loadPage);
      toast(`${ids.length.toLocaleString('pt-BR')} jogo(s) selecionados!`, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };
  root.querySelector('#pf-clear-sel').onclick = () => {
    state.portfolioSelected.clear();
    drawResults(root, navigate, loadPage);
  };

  root.querySelector('#pf-reindex').onclick = async () => {
    try {
      const res = await callBridge('portfolio:reindex');
      state.portfolioSelected.clear();
      state.portfolioPage = 0;
      await loadPage();
      const init = await callBridge('app:getInitState');
      state.stats = init.stats;
      emitStateEvent('chromeSync');
      toast(`Indexados ${res.indexedOrUpdated}/${res.totalScanned} jogos em ${(res.elapsedMs / 1000).toFixed(1)}s.`, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#pf-import-db').onclick = async () => {
    try {
      const dbPath = await callBridge('dialog:pickFile', { title: 'Selecione trophy_local.db', filter: 'SQLite DB (*.db)|*.db|Todos (*.*)|*.*' });
      if (!dbPath) return;
      const res = await callBridge('portfolio:importMasterDb', { dbPath });
      toast(`${res.updated} jogos enriquecidos com metadados do DB!`, 'ok');
      await loadPage();
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#pf-batch-push').onclick = () => pushSelectedToPs4(Array.from(state.portfolioSelected));
  root.querySelector('#pf-batch-resign').onclick = () => openBatchResignModal(loadPage);

  await loadPage();
}

async function pushSelectedToPs4(npwrIds) {
  if (!npwrIds || npwrIds.length === 0) return toast('Selecione ao menos um jogo conf+data.', 'error');
  if (!state.ps4.connected) return toast('Conecte-se ao PS4 na aba Console PS4 primeiro.', 'error');

  try {
    const res = await callBridge('portfolio:pushToPs4', { npwrIds, userId: state.ps4.selectedUserId });
    if (res.folders) state.ps4.folders = res.folders;
    const msg = `Enviado p/ PS4: ${res.pushedCount} enviado(s)` +
      (res.skippedCount ? `, ${res.skippedCount} sem conf/data` : '') +
      (res.errorCount ? `, ${res.errorCount} erro(s)` : '') + '. Vá em Console PS4 para montar.';
    toast(msg, res.pushedCount > 0 ? 'ok' : 'error');
  } catch (err) { toast(err.message, 'error'); }
}

async function openGameDetailsModal(npwrId) {
  try {
    const details = await callBridge('portfolio:getGameDetails', { npwrId });
    const g = details.game;
    const trophies = details.trophies || [];
    const gradeBadge = (gr) => gr === 1 ? 'Platina' : gr === 2 ? 'Ouro' : gr === 3 ? 'Prata' : 'Bronze';

    openModal(`
      <div class="row between" style="margin-bottom:10px">
        <div>
          <h2 style="font-size:16px;margin:0;color:#fff">${esc(g.title)}</h2>
          <div class="muted mono" style="font-size:11.5px">${esc(g.npwrId)} · ${trophies.length} troféu(s) · Origem: ${esc(g.metadataSource)}</div>
        </div>
        ${g.hasConfData
          ? `<button class="btn sm holo" id="mdl-push-ps4">${icon('upload')} Enviar conf+data p/ PS4</button>`
          : ''}
      </div>
      <div class="table-wrap" style="max-height:380px;overflow:auto">
        <table class="data-table">
          <thead><tr><th>ID</th><th>Tipo</th><th>Grupo</th><th>Troféu</th></tr></thead>
          <tbody>
            ${trophies.map(t => `
              <tr>
                <td class="mono">${t.trophyId}</td>
                <td>${gradeBadge(t.grade)}</td>
                <td>${t.groupId <= 0 ? 'Base' : `DLC ${t.groupId}`}</td>
                <td>
                  <div style="font-weight:600">${esc(t.name)}</div>
                  <div class="muted" style="font-size:11.5px">${esc(t.description)}</div>
                </td>
              </tr>
            `).join('') || '<tr><td colspan="4" class="muted">Nenhum troféu indexado.</td></tr>'}
          </tbody>
        </table>
      </div>
      <div class="row" style="justify-content:flex-end;margin-top:12px">
        <button class="btn" id="mdl-close-details">Fechar</button>
      </div>
    `, true);

    const pushBtn = document.getElementById('mdl-push-ps4');
    if (pushBtn) {
      pushBtn.onclick = async () => {
        closeModal();
        await pushSelectedToPs4([g.npwrId]);
      };
    }
    document.getElementById('mdl-close-details').onclick = closeModal;
  } catch (err) { toast(err.message, 'error'); }
}

function drawResults(root, navigate, reload) {
  const { totalCount, items } = state.portfolioData;
  root.querySelector('#pf-total-lbl').textContent = `(${totalCount.toLocaleString('pt-BR')})`;
  root.querySelector('#pf-all-total').textContent = totalCount.toLocaleString('pt-BR');
  root.querySelector('#pf-sel-count').textContent = `${state.portfolioSelected.size} selecionado(s)`;
  const selPageChk = root.querySelector('#pf-sel-page');
  if (selPageChk) {
    selPageChk.checked = !!(items && items.length > 0 && items.every(g => state.portfolioSelected.has(g.npwrId)));
  }

  const content = root.querySelector('#pf-content');
  if (!items || items.length === 0) {
    content.innerHTML = `<div class="empty">Nenhum jogo indexado encontrado. Configure a pasta das suas ~12 mil pastas em Configurações e clique em "Reindexar Pastas".</div>`;
  } else if (state.portfolioMode === 'grid') {
    content.innerHTML = `
      <div class="games-grid">
        ${items.map(g => {
          const isSel = state.portfolioSelected.has(g.npwrId);
          return `
            <div class="game-card ${isSel ? 'selected' : ''}" data-card="${esc(g.npwrId)}">
              <div class="cover-box">
                ${g.coverUrl ? `<img class="grid-cover" src="${esc(g.coverUrl)}" loading="lazy" alt="" />` : `<div class="no-cover" style="width:100%;height:100%">${icon('gamepad', 'ico')}</div>`}
                <span class="count-badge num-tab">${g.unlockedCount}/${g.totalTrophies}</span>
              </div>
              <div class="game-body">
                <div class="title" title="${esc(g.title)}">${esc(g.title)}</div>
                <div class="muted mono" style="font-size:11.5px">${esc(g.npwrId)}${g.cusaId ? ` · ${esc(g.cusaId)}` : ''}</div>
                <div class="chips-line">
                  <span>${g.baseCount} Base</span>
                  ${g.dlcGroupsCount > 0 ? `<span style="color:#c4b5fd">${g.dlcGroupsCount} DLCs</span>` : ''}
                  ${g.psnProfilesCount > 0 ? `<span style="color:#6be38a">${g.psnProfilesCount} PSN</span>` : ''}
                  ${g.hasConfData && !g.hasEditableDat ? `<span style="color:#7dd3fc">conf+data</span>` : ''}
                </div>
                <div class="row between" style="margin-top:8px">
                  <label style="font-size:11.5px;color:var(--muted);cursor:pointer"><input type="checkbox" class="pf-chk" data-npwr="${esc(g.npwrId)}" ${isSel ? 'checked' : ''} /> Selecionar</label>
                  <div class="row" style="gap:6px">
                    ${g.hasConfData && !g.hasEditableDat
                      ? `<button class="btn sm pf-view" data-npwr="${esc(g.npwrId)}">Troféus</button>
                         <button class="btn sm holo pf-push" data-npwr="${esc(g.npwrId)}">${icon('upload')} PS4</button>`
                      : `<button class="btn sm holo pf-edit" data-npwr="${esc(g.npwrId)}">Editar</button>`}
                  </div>
                </div>
              </div>
            </div>
          `;
        }).join('')}
      </div>
    `;
  } else {
    content.innerHTML = `
      <div class="list">
        ${items.map(g => {
          const isSel = state.portfolioSelected.has(g.npwrId);
          return `
            <div class="item ${isSel ? 'selected' : ''}">
              <input type="checkbox" class="pf-chk" data-npwr="${esc(g.npwrId)}" ${isSel ? 'checked' : ''} />
              ${g.coverUrl
                ? `<img class="mini-cover" src="${esc(g.coverUrl)}" loading="lazy" alt="" />`
                : `<div class="mini-cover no-cover">${icon('gamepad', 'ico')}</div>`}
              <div class="grow">
                <div class="title">
                  <span>${esc(g.title)}</span>
                </div>
                <div class="sub mono">${esc(g.npwrId)}${g.cusaId ? ` · ${esc(g.cusaId)}` : ''}${g.currentUserIdHex ? ` · User ID: ${esc(g.currentUserIdHex)}` : g.hasConfData && !g.hasEditableDat ? ' · conf + data (PS4)' : ''}</div>
              </div>
              <div class="end">
                ${g.hasEditableDat ? `<span class="tag edited">.DAT Editável</span>` : g.hasConfData ? `<span class="tag confdata">conf + data</span>` : ''}
                ${g.dlcGroupsCount > 0 ? `<span class="tag dlc-2">${g.dlcGroupsCount} DLC(s)</span>` : ''}
                ${g.psnProfilesCount > 0 ? `<span class="tag ok">${g.psnProfilesCount} perfil(is) PSN</span>` : ''}
                ${g.metadataSource === 'dat' || g.metadataSource === 'none' ? `<span class="tag warn">Sem DB</span>` : ''}
                <span class="num-tab">${g.unlockedCount}/${g.totalTrophies}</span>
                ${g.hasConfData && !g.hasEditableDat
                  ? `<button class="btn sm pf-view" data-npwr="${esc(g.npwrId)}">Ver Troféus</button>
                     <button class="btn sm holo pf-push" data-npwr="${esc(g.npwrId)}">${icon('upload')} Enviar p/ PS4</button>`
                  : `<button class="btn sm holo pf-edit" data-npwr="${esc(g.npwrId)}">${icon('spark')} Editar</button>`}
              </div>
            </div>
          `;
        }).join('')}
      </div>
    `;
  }

  content.querySelectorAll('.pf-chk').forEach(chk => {
    chk.onclick = (e) => e.stopPropagation();
    chk.onchange = () => {
      const id = chk.dataset.npwr;
      if (chk.checked) state.portfolioSelected.add(id);
      else state.portfolioSelected.delete(id);
      const card = chk.closest('.item, .game-card');
      if (card) card.classList.toggle('selected', chk.checked);
      root.querySelector('#pf-sel-count').textContent = `${state.portfolioSelected.size} selecionado(s)`;
      if (selPageChk) {
        selPageChk.checked = !!(items && items.length > 0 && items.every(g => state.portfolioSelected.has(g.npwrId)));
      }
    };
  });

  content.querySelectorAll('.pf-edit').forEach(btn => {
    btn.onclick = async (e) => {
      e.stopPropagation();
      try {
        const res = await callBridge('editor:loadFromPortfolio', { npwrId: btn.dataset.npwr });
        state.editor = res.editor;
        state.psnProfilesForEditor = res.psnProfiles || [];
        navigate('editor');
      } catch (err) { toast(err.message, 'error'); }
    };
  });

  content.querySelectorAll('.pf-view').forEach(btn => {
    btn.onclick = async (e) => {
      e.stopPropagation();
      await openGameDetailsModal(btn.dataset.npwr);
    };
  });

  content.querySelectorAll('.pf-push').forEach(btn => {
    btn.onclick = async (e) => {
      e.stopPropagation();
      await pushSelectedToPs4([btn.dataset.npwr]);
    };
  });

  const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));
  const pager = root.querySelector('#pf-pager');
  pager.innerHTML = `
    <span class="muted num-tab">Página ${state.portfolioPage + 1} de ${totalPages}</span>
    <div class="row">
      <button class="btn sm" id="pf-prev" ${state.portfolioPage === 0 ? 'disabled' : ''}>${icon('back')} Anterior</button>
      <button class="btn sm" id="pf-next" ${state.portfolioPage + 1 >= totalPages ? 'disabled' : ''}>Próxima</button>
    </div>
  `;
  pager.querySelector('#pf-prev').onclick = () => { state.portfolioPage--; reload(); };
  pager.querySelector('#pf-next').onclick = () => { state.portfolioPage++; reload(); };
}

function openBatchResignModal(reload) {
  const ids = Array.from(state.portfolioSelected);
  if (ids.length === 0) return toast('Selecione ao menos um jogo no portfólio.', 'error');
  const def = state.resignProfiles.find(r => r.isDefault) || state.resignProfiles[0];

  openModal(`
    <h2 style="font-size:16px;margin-bottom:8px;color:#fff">Resign em Lote (${ids.length} jogos)</h2>
    <div class="form-grid">
      ${state.resignProfiles.length ? `
        <div class="form-field full">
          <label>Perfil Salvo</label>
          <select id="br-preset">
            ${state.resignProfiles.map(r => `<option value="${esc(r.userIdHex)}" ${r.userIdHex === def?.userIdHex ? 'selected' : ''}>${esc(r.name)} (${esc(r.userIdHex)})</option>`).join('')}
          </select>
        </div>
      ` : ''}
      <div class="form-field full">
        <label>User ID Hex (16 caracteres)</label>
        <input type="text" id="br-hex" class="mono" maxlength="16" value="${esc(def?.userIdHex || '')}" />
      </div>
    </div>
    <div class="row" style="justify-content:flex-end;margin-top:14px">
      <button class="btn" id="br-cancel">Cancelar</button>
      <button class="btn holo" id="br-go">Aplicar Resign</button>
    </div>
  `, true);

  const sel = document.getElementById('br-preset');
  if (sel) sel.onchange = () => { document.getElementById('br-hex').value = sel.value; };
  document.getElementById('br-cancel').onclick = closeModal;
  document.getElementById('br-go').onclick = async () => {
    const hex = document.getElementById('br-hex').value.trim();
    closeModal();
    try {
      const res = await callBridge('portfolio:batchResign', { npwrIds: ids, accountIdHex: hex });
      toast(`Resign aplicado em ${res.processed} jogos!`, 'ok');
      reload();
    } catch (err) { toast(err.message, 'error'); }
  };
}
