import { icon, USER_COLORS } from '../icons.js';
import { callBridge, closeModal, emitStateEvent, esc, nowInputString, onStateEvent, openModal, state, toast } from '../state.js';
import { openPs4CleanupModal } from './editor.js';

let ps4StatusMsg = 'Desconectado. Insira o IP do PS4 ou selecione um servidor salvo.';
let ps4StatusKind = '';
let ps4Busy = false;
let ps4FilterMode = 'all';
let ps4SearchQuery = '';
let ps4MntSelected = new Set();
let unsubEnrich = null;

function notifyChromeSync() {
  // Atualiza toolbar e sidebar em app.js via evento reativo ou navega quando necessário
  const tbStatus = document.getElementById('tb-status');
  if (tbStatus) {
    if (state.ps4.connected) {
      tbStatus.className = 'tb-status live';
      tbStatus.textContent = `PS4 ${state.ps4.ip}`;
    } else {
      tbStatus.className = 'tb-status';
      tbStatus.textContent = 'Modo Local';
    }
  }
}

export function renderPs4View(root, navigate) {
  if (unsubEnrich) { unsubEnrich(); unsubEnrich = null; }

  if (!state.ps4.connected) {
    const def = state.ftpServers.find(s => s.isDefault) || state.ftpServers[0] || null;
    const initialIp = state.settings?.lastPs4Ip || def?.ip || '192.168.1.100';
    const initialFtp = state.settings?.lastPs4FtpPort || def?.ftpPort || 1337;
    const initialDbg = state.settings?.lastPs4DbgPort || def?.dbgPort || 744;
    const initialBin = state.settings?.lastPs4BinPort || def?.binLoaderPort || 9020;

    root.innerHTML = `
      <div class="page-head">
        <h1>Console PS4</h1>
        <button class="btn sm" id="btn-go-settings">${icon('gear')} Gerenciar Servidores</button>
      </div>

      <div class="steps">
        <div class="step active"><div class="num">1</div><div><b>Conectar</b><small>Mesma rede do PS4</small></div></div>
        <div class="step"><div class="num">2</div><div><b>Escolher Troféu</b><small>Conta e pasta NPWR</small></div></div>
        <div class="step"><div class="num">3</div><div><b>Editar e Enviar</b><small>Descriptografar e gravar</small></div></div>
        <div class="step" data-ps4step="cleanup" style="cursor:pointer" title="Atalhos de Limpeza PS4 (db &amp; sce_trop)"><div class="num">4</div><div><b>Limpeza PS4</b><small>Limpar db &amp; sce_trop</small></div></div>
      </div>

      <div class="banner ${ps4StatusKind}" id="ps4-status-banner">
        ${ps4Busy ? `<div class="loader" style="width:20px;height:20px;padding:2px"><span></span></div>` : icon('console')}
        <span id="ps4-status-text">${esc(ps4StatusMsg)}</span>
      </div>

      <div class="hero">
        <div class="hero-consoles"><img src="assets/console-ps4.png" alt="PlayStation 4" /></div>
        <h2>Escolha o seu PS4</h2>
        <p>Insira o IP do console para montar e descriptografar troféus. Caso o ps4debug ainda não esteja ativo, clique primeiro em Enviar Payload.</p>
      </div>

      <div class="panel">
        <div class="section-title">
          <h2>Parâmetros de Conexão</h2>
          ${state.ftpServers.length ? `
            <select id="ps4-preset" style="width:240px">
              ${state.ftpServers.map(s => `<option value="${s.id}" ${s.ip === initialIp ? 'selected' : ''}>${esc(s.name)} (${esc(s.ip)}:${s.ftpPort})</option>`).join('')}
            </select>
          ` : ''}
        </div>
        <div class="form-grid">
          <div class="form-field">
            <label>IP do PS4</label>
            <input type="text" id="ps4-ip" value="${esc(initialIp)}" placeholder="192.168.1.103" />
          </div>
          <div class="form-field">
            <label>Porta PS4DBG</label>
            <input type="number" id="ps4-dbg-port" value="${initialDbg}" />
          </div>
          <div class="form-field">
            <label>Porta FTP (GoldHEN 1337 / 2121)</label>
            <input type="number" id="ps4-ftp-port" value="${initialFtp}" />
          </div>
          <div class="form-field">
            <label>Porta BinLoader (ps4debug)</label>
            <input type="number" id="ps4-bin-port" value="${initialBin}" />
          </div>
        </div>
        <div class="row" style="justify-content:flex-end;margin-top:14px">
          <button class="btn" id="btn-ps4-payload" ${ps4Busy ? 'disabled' : ''}>${icon('spark')} Enviar Payload (9020)</button>
          <button class="btn holo" id="btn-ps4-connect" ${ps4Busy ? 'disabled' : ''}>${icon('plug')} ${ps4Busy ? 'Conectando...' : 'Conectar ao PS4'}</button>
        </div>
      </div>
    `;

    root.querySelector('#btn-go-settings').onclick = () => navigate('settings');
    root.querySelectorAll('[data-ps4step="cleanup"]').forEach(el => {
      el.onclick = () => openPs4CleanupModal('');
    });
    const presetSel = root.querySelector('#ps4-preset');
    if (presetSel) {
      presetSel.onchange = () => {
        const srv = state.ftpServers.find(s => String(s.id) === presetSel.value);
        if (!srv) return;
        root.querySelector('#ps4-ip').value = srv.ip;
        root.querySelector('#ps4-ftp-port').value = srv.ftpPort;
        root.querySelector('#ps4-dbg-port').value = srv.dbgPort;
        root.querySelector('#ps4-bin-port').value = srv.binLoaderPort;
      };
    }

    const readConnInputs = () => ({
      ip: root.querySelector('#ps4-ip').value.trim(),
      ftpPort: Number(root.querySelector('#ps4-ftp-port').value) || 1337,
      dbgPort: Number(root.querySelector('#ps4-dbg-port').value) || 744,
      binLoaderPort: Number(root.querySelector('#ps4-bin-port').value) || 9020
    });

    const setBusyUi = (busy, msg, kind = '') => {
      ps4Busy = busy;
      ps4StatusMsg = msg;
      ps4StatusKind = kind;
      const bCon = root.querySelector('#btn-ps4-connect');
      const bPay = root.querySelector('#btn-ps4-payload');
      const banner = root.querySelector('#ps4-status-banner');
      const txt = root.querySelector('#ps4-status-text');
      if (bCon) {
        bCon.disabled = busy;
        bCon.innerHTML = `${icon('plug')} ${busy ? 'Conectando...' : 'Conectar ao PS4'}`;
      }
      if (bPay) bPay.disabled = busy;
      if (banner) banner.className = `banner ${kind}`;
      if (txt) txt.textContent = msg;
    };

    root.querySelector('#btn-ps4-payload').onclick = async () => {
      const cfg = readConnInputs();
      if (!cfg.ip) return toast('Preencha o IP do PS4.', 'error');
      setBusyUi(true, `Enviando payload ps4debug.bin para ${cfg.ip}:${cfg.binLoaderPort}...`, 'action');
      try {
        const res = await callBridge('ps4:sendPayload', cfg);
        setBusyUi(false, res.message, 'ok');
        toast(res.message, 'ok');
      } catch (err) {
        setBusyUi(false, err.message, 'error');
        toast(err.message, 'error');
      }
    };

    root.querySelector('#btn-ps4-connect').onclick = async () => {
      const cfg = readConnInputs();
      if (!cfg.ip) return toast('Preencha o IP do PS4.', 'error');
      setBusyUi(true, `Conectando ao PS4 (${cfg.ip}:${cfg.dbgPort})...`, 'action');
      try {
        const res = await callBridge('ps4:connect', { ...cfg, sendPayloadFirst: false });
        ps4Busy = false;
        ps4StatusMsg = 'Conectado ao SceShellCore com sucesso!';
        ps4StatusKind = 'ok';

        state.ps4.connected = true;
        state.ps4.ip = cfg.ip;
        state.ps4.ftpPort = cfg.ftpPort;
        state.ps4.dbgPort = cfg.dbgPort;
        state.ps4.users = res.users || [];
        state.ps4.selectedUserId = res.selectedUserId ?? state.ps4.users[0]?.id ?? null;
        state.ps4.folders = res.folders || [];
        if (state.settings) {
          state.settings.lastPs4Ip = cfg.ip;
          state.settings.lastPs4DbgPort = cfg.dbgPort;
          state.settings.lastPs4FtpPort = cfg.ftpPort;
          state.settings.lastPs4BinPort = cfg.binLoaderPort;
        }

        notifyChromeSync();
        toast(`Conectado ao PS4 em ${cfg.ip}!`, 'ok');
        navigate('ps4');
      } catch (err) {
        setBusyUi(false, err.message, 'error');
        toast(err.message, 'error');
      }
    };
    return;
  }

  // Conectado ao PS4
  const users = state.ps4.users;
  const activeIdx = Math.max(0, users.findIndex(u => u.id === state.ps4.selectedUserId));
  const activeUser = users[activeIdx];
  const activeColor = USER_COLORS[activeIdx % USER_COLORS.length];

  const folders = state.ps4.folders || [];
  const mountedCount = folders.filter(f => f.isMounted).length;
  const unmountedCount = folders.length - mountedCount;
  const newForPortfolioCount = folders.filter(f => !f.inPortfolio).length;

  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>Console PS4 (${esc(state.ps4.ip)})</h1>
        <div class="muted" style="font-size:12px">SceShellCore ativo · ${mountedCount} montada(s) em <span class="mono">/mnt</span> · ${unmountedCount} desmontada(s).</div>
      </div>
      <div class="search">
        ${icon('search')}
        <input type="text" id="ps4-search" value="${esc(ps4SearchQuery)}" placeholder="Filtrar jogo ou NPWR..." />
      </div>
    </div>

    <div class="steps">
      <div class="step done"><div class="num">1</div><div><b>Conectado</b><small>${esc(state.ps4.ip)}</small></div></div>
      <div class="step active"><div class="num">2</div><div><b>Escolher Troféu</b><small>${folders.length} pasta(s) · ${mountedCount} montada(s)</small></div></div>
      <div class="step" data-ps4step="editor" style="cursor:pointer" title="Ir para Editor de Troféus"><div class="num">3</div><div><b>Editar e Enviar</b><small>Montar, editar e gravar</small></div></div>
      <div class="step" data-ps4step="cleanup" style="cursor:pointer" title="Atalhos de Limpeza PS4 (db &amp; sce_trop)"><div class="num">4</div><div><b>Limpeza PS4</b><small>Limpar db &amp; sce_trop</small></div></div>
    </div>

    <div class="user-tabs">
      ${users.map((u, idx) => {
        const color = USER_COLORS[idx % USER_COLORS.length];
        const isActive = u.id === state.ps4.selectedUserId;
        return `
          <button class="user-tab ${isActive ? 'active' : ''}" data-uid="${u.id}" style="--uc:${color}">
            <span class="dot"></span>
            <span class="name">${esc(u.name)}</span>
            <span class="count mono">${esc(u.hexId)}</span>
          </button>
        `;
      }).join('')}
    </div>

    ${activeUser ? `
      <div class="banner" style="justify-content:space-between;flex-wrap:wrap">
        <div>
          <strong>${esc(activeUser.name)}</strong> · Pasta PS4: <span class="mono">${esc(activeUser.hexId)}</span>
          ${activeUser.detectedAccountIdHex
            ? ` · Account ID: <span class="mono" style="color:var(--ok)">${esc(activeUser.detectedAccountIdHex)}</span>`
            : ' · <span class="muted">Consultando Account ID via FTP...</span>'}
        </div>
        <div class="row">
          ${activeUser.detectedAccountIdHex ? `<button class="btn sm" id="btn-save-detected-uid">${icon('user')} Salvar User ID p/ Resign</button>` : ''}
          <button class="btn sm" id="btn-ps4-refresh">${icon('refresh')} Atualizar</button>
          <button class="btn sm" id="btn-ps4-mount-all" ${unmountedCount === 0 ? 'disabled' : ''}>${icon('unlock')} Montar Todos (${unmountedCount})</button>
          <button class="btn sm" id="btn-ps4-unmount-all" ${mountedCount === 0 ? 'disabled' : ''}>${icon('lock')} Desmontar Todos (${mountedCount})</button>
          <button class="btn sm holo" id="btn-ps4-batch-autopop" ${mountedCount === 0 ? 'disabled' : ''} title="Executa Autopop em lote nas pastas montadas em /mnt">${icon('spark')} Autopop Lote (/mnt)</button>
          <button class="btn sm holo" id="btn-ps4-import-new" title="Copia conf (/user/trophy/conf) e data (/user/home/${esc(activeUser.hexId)}/trophy/data) para o portfólio">${icon('download')} Importar Novos conf+data (${newForPortfolioCount})</button>
        </div>
      </div>
    ` : ''}

    <div class="row between" style="margin:6px 0 8px">
      <div class="filter-pills" id="ps4-filter-pills">
        <button class="pill-btn ${ps4FilterMode === 'all' ? 'active' : ''}" data-ps4-filter="all">Todas (${folders.length})</button>
        <button class="pill-btn ok ${ps4FilterMode === 'mounted' ? 'active' : ''}" data-ps4-filter="mounted">Montadas (${mountedCount})</button>
        <button class="pill-btn ${ps4FilterMode === 'unmounted' ? 'active' : ''}" data-ps4-filter="unmounted">Desmontadas (${unmountedCount})</button>
        <button class="pill-btn ${ps4FilterMode === 'new_portfolio' ? 'active' : ''}" data-ps4-filter="new_portfolio">Novos p/ Portfólio (${newForPortfolioCount})</button>
      </div>
    </div>

    <div class="list tabbed" id="ps4-folders-list" style="--uc:${activeColor}"></div>
  `;

  unsubEnrich = onStateEvent((type, payload) => {
    if (type !== 'ps4Enriched' || !payload) return;
    let changed = false;
    if (payload.accountIds) {
      for (const u of state.ps4.users) {
        if (payload.accountIds[u.id] && !u.detectedAccountIdHex) {
          u.detectedAccountIdHex = payload.accountIds[u.id];
          changed = true;
        }
      }
    }
    if (payload.gameTitles) {
      for (const f of state.ps4.folders) {
        if (payload.gameTitles[f.name] && (!f.gameTitle || f.gameTitle === f.name)) {
          f.gameTitle = payload.gameTitles[f.name];
          changed = true;
        }
      }
    }
    if (payload.coverUrls) {
      for (const f of state.ps4.folders) {
        if (payload.coverUrls[f.name] && f.coverUrl !== payload.coverUrls[f.name]) {
          f.coverUrl = payload.coverUrls[f.name];
          changed = true;
        }
      }
    }
    if (changed && state.view === 'ps4') renderPs4View(root, navigate);
  });

  if (activeUser?.detectedAccountIdHex) {
    const saveUidBtn = root.querySelector('#btn-save-detected-uid');
    if (saveUidBtn) {
      saveUidBtn.onclick = async () => {
        try {
          state.resignProfiles = await callBridge('config:saveResignProfile', {
            name: `PS4 - ${activeUser.name}`,
            userIdHex: activeUser.detectedAccountIdHex,
            ps4UserName: activeUser.name,
            notes: `Capturado do PS4 ${state.ps4.ip}`,
            isDefault: state.resignProfiles.length === 0
          });
          toast(`User ID ${activeUser.detectedAccountIdHex} salvo nos perfis de Resign!`, 'ok');
        } catch (err) { toast(err.message, 'error'); }
      };
    }
  }

  root.querySelectorAll('.user-tab').forEach(btn => {
    btn.onclick = async () => {
      const uid = Number(btn.dataset.uid);
      state.ps4.selectedUserId = uid;
      try {
        state.ps4.folders = await callBridge('ps4:selectUser', { userId: uid });
        renderPs4View(root, navigate);
      } catch (err) { toast(err.message, 'error'); }
    };
  });

  root.querySelectorAll('[data-ps4step="editor"]').forEach(el => {
    el.onclick = () => navigate('editor');
  });
  root.querySelectorAll('[data-ps4step="cleanup"]').forEach(el => {
    el.onclick = () => openPs4CleanupModal('');
  });

  root.querySelector('#btn-ps4-refresh').onclick = async () => {
    try {
      state.ps4.folders = await callBridge('ps4:selectUser', { userId: state.ps4.selectedUserId });
      const init = await callBridge('app:getInitState');
      state.stats = init.stats;
      emitStateEvent('chromeSync');
      renderPs4View(root, navigate);
      toast('Lista do PS4 atualizada.', 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelectorAll('[data-ps4-filter]').forEach(btn => {
    btn.onclick = () => {
      ps4FilterMode = btn.dataset.ps4Filter;
      root.querySelectorAll('[data-ps4-filter]').forEach(b => b.classList.toggle('active', b === btn));
      drawFolders();
    };
  });

  root.querySelector('#btn-ps4-mount-all').onclick = async () => {
    try {
      const res = await callBridge('ps4:mountAll', { userId: state.ps4.selectedUserId });
      if (res.folders) state.ps4.folders = res.folders;
      renderPs4View(root, navigate);
      toast(res.message, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#btn-ps4-unmount-all').onclick = async () => {
    try {
      const res = await callBridge('ps4:unmountAll');
      if (res.folders) state.ps4.folders = res.folders;
      renderPs4View(root, navigate);
      toast(res.message, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#btn-ps4-batch-autopop').onclick = () => openPs4BatchAutopopModal(folders, root, navigate);

  root.querySelector('#btn-ps4-import-new').onclick = async () => {
    try {
      const res = await callBridge('ps4:importNewToPortfolio', { userId: state.ps4.selectedUserId, overwrite: false });
      toast(`Importação conf+data concluída: ${res.importedCount} novo(s), ${res.failedCount} falha(s).`, 'ok');
      state.ps4.folders = await callBridge('ps4:selectUser', { userId: state.ps4.selectedUserId });
      const init = await callBridge('app:getInitState');
      state.stats = init.stats;
      emitStateEvent('chromeSync');
      renderPs4View(root, navigate);
    } catch (err) { toast(err.message, 'error'); }
  };

  const listEl = root.querySelector('#ps4-folders-list');
  const searchEl = root.querySelector('#ps4-search');

  const mountedSet = new Set(folders.filter(f => f.isMounted).map(f => f.name));
  for (const id of Array.from(ps4MntSelected)) {
    if (!mountedSet.has(id)) ps4MntSelected.delete(id);
  }

  const drawFolders = () => {
    const q = (searchEl.value || '').trim().toLowerCase();
    const filtered = state.ps4.folders.filter(f => {
      const matchesQ = !q || f.name.toLowerCase().includes(q) || (f.gameTitle || '').toLowerCase().includes(q);
      if (!matchesQ) return false;
      if (ps4FilterMode === 'mounted') return !!f.isMounted;
      if (ps4FilterMode === 'unmounted') return !f.isMounted;
      if (ps4FilterMode === 'new_portfolio') return !f.inPortfolio;
      return true;
    });

    if (filtered.length === 0) {
      listEl.innerHTML = `<div class="empty">Nenhuma pasta de troféus encontrada para este filtro.</div>`;
      return;
    }

    listEl.innerHTML = filtered.map(f => `
      <div class="item static user-card ${f.isMounted ? 'mounted' : 'unmounted'}">
        <input type="checkbox" class="ps4-mnt-chk" data-npwr="${esc(f.name)}" ${f.isMounted ? '' : 'disabled title="Disponível para lote após montar em /mnt"'} ${f.isMounted && ps4MntSelected.has(f.name) ? 'checked' : ''} style="margin-right:2px;flex:none" />
        ${f.coverUrl
          ? `<img class="mini-cover" src="${esc(f.coverUrl)}" loading="lazy" alt="" />`
          : `<div class="mini-cover no-cover">${icon('gamepad', 'ico')}</div>`}
        <div class="grow">
          <div class="title">
            <span>${esc(f.gameTitle || f.name)}</span>
          </div>
          <div class="sub mono">${esc(f.name)} · ${f.isMounted ? `/mnt/${esc(f.name)} (Decriptografado)` : 'Somente conf/data no console'}</div>
        </div>
        <div class="end">
          ${f.isMounted
            ? `<span class="tag ok">MONTADO · Handle ${f.mountHandle}</span>`
            : `<span class="tag muted-lock">DESMONTADO · Criptografado</span>`}
          ${f.inPortfolio ? `<span class="tag edited">No Portfólio</span>` : `<span class="tag warn">Novo p/ Portfólio</span>`}
          ${f.isMounted
            ? `<button class="btn sm" data-unmount="${esc(f.name)}" data-handle="${f.mountHandle}">${icon('lock')} Desmontar</button>`
            : `<button class="btn sm" data-mount="${esc(f.name)}">${icon('unlock')} Montar</button>`}
          <button class="btn sm holo" data-edit="${esc(f.name)}">${icon('spark')} Editar</button>
        </div>
      </div>
    `).join('');

    listEl.querySelectorAll('.ps4-mnt-chk').forEach(c => {
      c.onchange = () => {
        if (c.checked) ps4MntSelected.add(c.dataset.npwr);
        else ps4MntSelected.delete(c.dataset.npwr);
      };
    });

    listEl.querySelectorAll('[data-mount]').forEach(b => {
      b.onclick = async () => {
        try {
          const res = await callBridge('ps4:mountFolder', { userId: state.ps4.selectedUserId, npwrId: b.dataset.mount });
          if (res.folders) state.ps4.folders = res.folders;
          renderPs4View(root, navigate);
          toast(`${b.dataset.mount} montada no PS4 (Handle ${res.handle}).`, 'ok');
        } catch (err) { toast(err.message, 'error'); }
      };
    });

    listEl.querySelectorAll('[data-unmount]').forEach(b => {
      b.onclick = async () => {
        try {
          const res = await callBridge('ps4:unmountFolder', { npwrId: b.dataset.unmount, mountHandle: Number(b.dataset.handle) });
          if (res.folders) state.ps4.folders = res.folders;
          renderPs4View(root, navigate);
          toast(`${b.dataset.unmount} desmontada e re-criptografada.`, 'ok');
        } catch (err) { toast(err.message, 'error'); }
      };
    });

    listEl.querySelectorAll('[data-edit]').forEach(b => {
      b.onclick = async () => {
        try {
          const res = await callBridge('editor:loadFromPs4', { userId: state.ps4.selectedUserId, npwrId: b.dataset.edit });
          state.editor = res.editor;
          state.psnProfilesForEditor = res.psnProfiles || [];
          navigate('editor');
        } catch (err) { toast(err.message, 'error'); }
      };
    });
  };

  searchEl.oninput = () => {
    ps4SearchQuery = searchEl.value || '';
    drawFolders();
  };
  drawFolders();
}

function openPs4BatchAutopopModal(folders, root, navigate) {
  const mounted = folders.filter(f => f.isMounted);
  if (mounted.length === 0) return toast('Monte ao menos uma pasta em /mnt antes de executar o Autopop em lote.', 'error');

  const selectedMounted = Array.from(ps4MntSelected).filter(id => mounted.some(f => f.name === id));
  const targetIds = selectedMounted.length > 0 ? selectedMounted : mounted.map(f => f.name);
  const scopeLabel = selectedMounted.length > 0
    ? `${targetIds.length} pasta(s) marcada(s) em /mnt`
    : `Todas as ${targetIds.length} pasta(s) montadas em /mnt`;

  const defaultResign = state.resignProfiles.find(r => r.isDefault) || state.resignProfiles[0];

  openModal(`
    <h2 style="font-size:16px;margin-bottom:8px;color:#fff">Autopop em Lote (/mnt · ${esc(scopeLabel)})</h2>
    <p class="muted" style="margin:0 0 12px">Executa unlocker + aplicação de timestamps diretamente sobre os arquivos decriptografados de <span class="mono">/mnt/NPWR*</span> no PS4.</p>
    <div class="ed-options">
      <div class="opt">
        <label>Data Base (${state.settings?.displayLocalTime ? 'Local' : 'UTC'})</label>
        <input type="text" id="ps4-ba-date" value="${esc(nowInputString(state.settings?.displayLocalTime ?? true))}" />
      </div>
      <div class="opt">
        <label>Escopo</label>
        <select id="ps4-ba-scope">
          <option value="0">Todos os troféus (Base + DLCs)</option>
          <option value="1">Somente Jogo Base</option>
        </select>
      </div>
      <div class="opt">
        <label>Intervalo entre troféus (segundos)</label>
        <input type="number" id="ps4-ba-step" value="0" min="0" />
      </div>
      <div class="opt">
        <input type="checkbox" id="ps4-ba-resign" ${defaultResign ? 'checked' : ''} />
        <label for="ps4-ba-resign">Auto-Resign (${esc(defaultResign ? defaultResign.name : 'nenhum perfil padrão')})</label>
      </div>
      <div class="opt">
        <input type="checkbox" id="ps4-ba-unmount" checked />
        <label for="ps4-ba-unmount">Desmontar e re-criptografar pastas no PS4 após enviar</label>
      </div>
    </div>
    <div class="row" style="justify-content:flex-end;margin-top:14px">
      <button class="btn" id="ps4-ba-cancel">Cancelar</button>
      <button class="btn holo" id="ps4-ba-go">${icon('spark')} Executar Autopop (/mnt)</button>
    </div>
  `, true);

  document.getElementById('ps4-ba-cancel').onclick = closeModal;
  document.getElementById('ps4-ba-go').onclick = async () => {
    const baseDateTime = document.getElementById('ps4-ba-date').value.trim();
    const scope = Number(document.getElementById('ps4-ba-scope').value);
    const intervalSeconds = Number(document.getElementById('ps4-ba-step').value) || 0;
    const doResign = document.getElementById('ps4-ba-resign').checked;
    const unmountAfter = document.getElementById('ps4-ba-unmount').checked;
    closeModal();
    try {
      const res = await callBridge('ps4:batchAutopopMnt', {
        userId: state.ps4.selectedUserId,
        npwrIds: targetIds,
        baseDateTime,
        scope,
        intervalSeconds,
        platinumLast: true,
        preserveUnlocked: false,
        resignAccountIdHex: doResign && defaultResign ? defaultResign.userIdHex : null,
        unmountAfter
      });
      if (res.folders) state.ps4.folders = res.folders;
      ps4MntSelected.clear();
      const errNote = res.errorCount ? ` (${res.errorCount} falha(s))` : '';
      toast(`Autopop em /mnt concluído em ${res.processed} pasta(s)!${errNote}`, res.errorCount ? 'info' : 'ok');
      renderPs4View(root, navigate);
    } catch (err) { toast(err.message, 'error'); }
  };
}
