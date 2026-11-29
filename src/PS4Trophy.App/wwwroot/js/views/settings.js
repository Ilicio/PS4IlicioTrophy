import { icon } from '../icons.js';
import { callBridge, emitStateEvent, esc, openModal, closeModal, state, toast } from '../state.js';

export function renderSettingsView(root) {
  const s = state.settings || {};

  root.innerHTML = `
    <div class="page-head">
      <h1>Configurações</h1>
      <button class="btn holo" id="cfg-save">${icon('check')} Salvar Preferências</button>
    </div>

    <div class="panel">
      <h2 style="margin-bottom:10px">Caminhos do Portfólio &amp; Backups</h2>
      <div class="ed-options">
        <div class="opt">
          <label>Pasta Raiz do Portfólio (~12 mil pastas conf/ + data/ ou NPWR)</label>
          <input type="text" id="cfg-portfolio" value="${esc(s.portfolioRootDir || '')}" style="width:360px" />
          <button class="btn sm" data-pick="cfg-portfolio">${icon('folder')}</button>
        </div>
        <div class="opt">
          <label>Pasta de Capas (NPWRxxxxx_00.png / .jpg)</label>
          <input type="text" id="cfg-covers" value="${esc(s.coversDir || '')}" style="width:360px" />
          <button class="btn sm" data-pick="cfg-covers">${icon('folder')}</button>
        </div>
        <div class="opt">
          <label>Pasta Central de Backups</label>
          <input type="text" id="cfg-backups" value="${esc(s.backupsDir || '')}" style="width:360px" />
          <button class="btn sm" data-pick="cfg-backups">${icon('folder')}</button>
        </div>
        <div class="opt">
          <label>Pasta de Logs (Operações PS4 / FTP)</label>
          <input type="text" id="cfg-logs" value="${esc(s.logsDir || '')}" style="width:360px" />
          <button class="btn sm" data-pick="cfg-logs">${icon('folder')}</button>
        </div>
        <div class="opt">
          <input type="checkbox" id="cfg-localtime" ${s.displayLocalTime !== false ? 'checked' : ''} />
          <label for="cfg-localtime">Exibir e editar datas em Horário Local (conversão automática para UTC nos .DATs)</label>
        </div>
        <div class="opt">
          <input type="checkbox" id="cfg-autobak" ${s.autoBackupBeforeEdit !== false ? 'checked' : ''} />
          <label for="cfg-autobak">Gerar backup automático (.bak) antes de qualquer alteração em disco</label>
        </div>
      </div>
    </div>

    <div class="panel">
      <div class="section-title" style="margin-top:0">
        <div>
          <h2>Banco de Metadados (trophy_local.db)</h2>
          <div class="muted" id="cfg-db-stats" style="font-size:12px">
            ${state.masterDbStats
              ? `${state.masterDbStats.gamesCount.toLocaleString('pt-BR')} jogo(s) · ${state.masterDbStats.trophiesCount.toLocaleString('pt-BR')} troféu(s) catalogados`
              : 'Local padrão centralizado para nomes de jogos, troféus e descrições.'}
          </div>
        </div>
        <div class="row">
          <button class="btn sm" id="cfg-db-default">Usar Local Padrão</button>
          <button class="btn sm" id="cfg-db-open">${icon('folder')} Abrir Pasta</button>
        </div>
      </div>
      <div class="ed-options">
        <div class="opt">
          <label>Caminho do trophy_local.db</label>
          <input type="text" id="cfg-masterdb" value="${esc(s.masterDbPath || state.defaultMasterDbPath || '')}" style="width:420px" />
          <button class="btn sm" id="cfg-pick-db">${icon('file')}</button>
        </div>
        <div class="row" style="justify-content:flex-end;gap:8px;margin-top:4px">
          <button class="btn sm" id="cfg-db-merge">${icon('database')} Mesclar outro trophy_local.db...</button>
          <button class="btn sm holo" id="cfg-db-enrich">${icon('spark')} Enriquecer via Portfólio (TROPHY.TRP / SFM)</button>
        </div>
      </div>
    </div>

    <div class="panel">
      <div class="section-title">
        <h2>Perfis de User ID para Resign (${state.resignProfiles.length})</h2>
        <div class="row">
          <button class="btn sm" id="cfg-cap-uid">${icon('folder')} Capturar de Pasta NPWR</button>
          <button class="btn sm holo" id="cfg-new-uid">${icon('user')} Novo Perfil User ID</button>
        </div>
      </div>
      <div class="list" id="cfg-resign-list"></div>
    </div>

    <div class="panel">
      <div class="section-title">
        <h2>Servidores PS4 / FTP Salvos (${state.ftpServers.length})</h2>
        <div class="row">
          <button class="btn sm" id="cfg-imp-ftp">${icon('file')} Importar ftp_profiles_tree.json</button>
          <button class="btn sm holo" id="cfg-new-ftp">${icon('console')} Novo Servidor</button>
        </div>
      </div>
      <div class="list" id="cfg-ftp-list"></div>
    </div>
  `;

  root.querySelectorAll('[data-pick]').forEach(btn => {
    btn.onclick = async () => {
      const folder = await callBridge('dialog:pickFolder', { title: 'Selecionar pasta' });
      if (folder) root.querySelector(`#${btn.dataset.pick}`).value = folder;
    };
  });

  root.querySelector('#cfg-pick-db').onclick = async () => {
    const file = await callBridge('dialog:pickFile', { title: 'Selecionar trophy_local.db', filter: 'SQLite DB (*.db)|*.db|Todos (*.*)|*.*' });
    if (file) root.querySelector('#cfg-masterdb').value = file;
  };

  const refreshDbStatsLabel = (st) => {
    state.masterDbStats = st;
    const lbl = root.querySelector('#cfg-db-stats');
    if (lbl && st) {
      lbl.textContent = `${st.gamesCount.toLocaleString('pt-BR')} jogo(s) · ${st.trophiesCount.toLocaleString('pt-BR')} troféu(s) catalogados (${Math.round((st.fileSizeBytes || 0) / 1024)} KB)`;
    }
  };

  root.querySelector('#cfg-db-default').onclick = () => {
    if (state.defaultMasterDbPath) {
      root.querySelector('#cfg-masterdb').value = state.defaultMasterDbPath;
      toast('Caminho padrão restaurado. Clique em Salvar Preferências ou Enriquecer.', 'ok');
    }
  };

  root.querySelector('#cfg-db-open').onclick = async () => {
    const p = root.querySelector('#cfg-masterdb').value.trim() || state.defaultMasterDbPath;
    if (p) await callBridge('dialog:openContainingFolder', { path: p });
  };

  root.querySelector('#cfg-db-enrich').onclick = async () => {
    try {
      const dbPath = root.querySelector('#cfg-masterdb').value.trim();
      const res = await callBridge('masterdb:enrichFromPortfolio', { masterDbPath: dbPath });
      refreshDbStatsLabel(res.stats);
      toast(`trophy_local.db enriquecido: ${res.gamesUpserted} jogo(s) e ${res.trophiesUpserted} troféu(s) gravados!`, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#cfg-db-merge').onclick = async () => {
    try {
      const sourceDbPath = await callBridge('dialog:pickFile', { title: 'Selecione outro trophy_local.db para mesclar', filter: 'SQLite DB (*.db)|*.db|Todos (*.*)|*.*' });
      if (!sourceDbPath) return;
      const masterDbPath = root.querySelector('#cfg-masterdb').value.trim();
      const res = await callBridge('masterdb:mergeExternal', { masterDbPath, sourceDbPath, overwrite: false });
      refreshDbStatsLabel(res.stats);
      toast(`Mesclagem concluída: +${res.gamesUpserted} jogo(s) e +${res.trophiesUpserted} troféu(s)!`, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  callBridge('masterdb:getStats').then(info => {
    if (info?.stats) refreshDbStatsLabel(info.stats);
  }).catch(() => {});

  root.querySelector('#cfg-save').onclick = async () => {
    try {
      state.settings = await callBridge('config:saveSettings', {
        portfolioRootDir: root.querySelector('#cfg-portfolio').value.trim(),
        masterDbPath: root.querySelector('#cfg-masterdb').value.trim(),
        coversDir: root.querySelector('#cfg-covers').value.trim(),
        backupsDir: root.querySelector('#cfg-backups').value.trim(),
        logsDir: root.querySelector('#cfg-logs').value.trim(),
        displayLocalTime: root.querySelector('#cfg-localtime').checked,
        autoBackupBeforeEdit: root.querySelector('#cfg-autobak').checked,
        autoDirectApplyToPs4: true
      });
      toast('Preferências salvas!', 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };

  drawResignProfiles(root);
  drawFtpServers(root);

  root.querySelector('#cfg-new-uid').onclick = () => openResignModal(null, () => renderSettingsView(root));
  root.querySelector('#cfg-cap-uid').onclick = async () => {
    try {
      const folder = await callBridge('dialog:pickFolder', { title: 'Selecione uma pasta NPWR para extrair o User ID' });
      if (!folder) return;
      const cap = await callBridge('config:captureUserIdFromFolder', { folderPath: folder });
      openResignModal({ name: `Perfil ${cap.npwrId}`, userIdHex: cap.userIdHex, ps4UserName: '', notes: '', isDefault: state.resignProfiles.length === 0 }, () => renderSettingsView(root));
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#cfg-new-ftp').onclick = () => openFtpModal(null, () => renderSettingsView(root));
  root.querySelector('#cfg-imp-ftp').onclick = async () => {
    try {
      const jsonPath = await callBridge('dialog:pickFile', { title: 'Selecione ftp_profiles_tree.json', filter: 'JSON (*.json)|*.json' });
      if (!jsonPath) return;
      const res = await callBridge('config:importLegacyFtp', { jsonPath });
      state.ftpServers = res.servers;
      toast(`${res.imported} servidor(es) importado(s)!`, 'ok');
      renderSettingsView(root);
    } catch (err) { toast(err.message, 'error'); }
  };
}

function drawResignProfiles(root) {
  const el = root.querySelector('#cfg-resign-list');
  if (!state.resignProfiles.length) {
    el.innerHTML = `<div class="empty">Nenhum perfil de User ID salvo. Adicione manualmente ou capture de um jogo do PS4/PC.</div>`;
    return;
  }
  el.innerHTML = state.resignProfiles.map(r => {
    const initials = (r.name || 'PS4').slice(0, 2).toUpperCase();
    return `
      <div class="item static">
        <div class="acc-avatar" style="width:36px;height:36px;border-radius:50%;flex:none;overflow:hidden;display:grid;place-items:center;background:var(--accent-soft);color:#fff;font-weight:700;font-size:12px;border:1px solid rgba(10,132,255,.45)">
          ${r.avatarUrl ? `<img src="${esc(r.avatarUrl)}" style="width:100%;height:100%;object-fit:cover;display:block" alt="" />` : esc(initials)}
        </div>
        <div class="grow">
          <div class="title">
            <span>${esc(r.name)}</span>
            <span class="tag edited mono">${esc(r.userIdHex)}</span>
            ${r.isDefault ? `<span class="tag ok">Padrão</span>` : ''}
          </div>
          <div class="sub">${esc(r.ps4UserName || '—')} ${r.notes ? '· ' + esc(r.notes) : ''}</div>
        </div>
        <div class="end">
          <button class="btn sm" data-edit-uid="${r.id}">Editar</button>
          <button class="btn sm danger" data-del-uid="${r.id}">${icon('trash')}</button>
        </div>
      </div>
    `;
  }).join('');

  el.querySelectorAll('[data-edit-uid]').forEach(b => {
    b.onclick = () => {
      const row = state.resignProfiles.find(x => String(x.id) === b.dataset.editUid);
      openResignModal(row, () => renderSettingsView(root));
    };
  });
  el.querySelectorAll('[data-del-uid]').forEach(b => {
    b.onclick = async () => {
      state.resignProfiles = await callBridge('config:deleteResignProfile', { id: Number(b.dataset.delUid) });
      emitStateEvent('chromeSync');
      renderSettingsView(root);
    };
  });
}

function drawFtpServers(root) {
  const el = root.querySelector('#cfg-ftp-list');
  if (!state.ftpServers.length) {
    el.innerHTML = `<div class="empty">Nenhum servidor PS4 salvo. Clique em "Novo Servidor" para cadastrar.</div>`;
    return;
  }
  el.innerHTML = state.ftpServers.map(s => `
    <div class="item static">
      <div class="grow">
        <div class="title">
          <span>${esc(s.name)}</span>
          <span class="tag mono">${esc(s.ip)}:${s.ftpPort}</span>
          ${s.isDefault ? `<span class="tag ok">Padrão</span>` : ''}
        </div>
        <div class="sub">${esc(s.folder)} · PS4DBG: ${s.dbgPort} · BinLoader: ${s.binLoaderPort}</div>
      </div>
      <div class="end">
        <button class="btn sm" data-edit-srv="${s.id}">Editar</button>
        <button class="btn sm danger" data-del-srv="${s.id}">${icon('trash')}</button>
      </div>
    </div>
  `).join('');

  el.querySelectorAll('[data-edit-srv]').forEach(b => {
    b.onclick = () => {
      const row = state.ftpServers.find(x => String(x.id) === b.dataset.editSrv);
      openFtpModal(row, () => renderSettingsView(root));
    };
  });
  el.querySelectorAll('[data-del-srv]').forEach(b => {
    b.onclick = async () => {
      state.ftpServers = await callBridge('config:deleteFtpServer', { id: Number(b.dataset.delSrv) });
      renderSettingsView(root);
    };
  });
}

function openResignModal(item, done) {
  const r = item || { id: 0, name: '', userIdHex: '', ps4UserName: '', notes: '', isDefault: state.resignProfiles.length === 0, avatarPath: '', avatarUrl: null };
  let draftAvatarPath = r.avatarPath || '';
  let draftAvatarUrl = r.avatarUrl || null;
  const initials = (r.name || 'PS4').slice(0, 2).toUpperCase();

  openModal(`
    <h2 style="font-size:16px;margin-bottom:12px;color:#fff">${r.id ? 'Editar Perfil User ID' : 'Novo Perfil User ID'}</h2>
    <div class="row" style="gap:12px;margin-bottom:12px;padding:10px 12px;border-radius:8px;background:rgba(255,255,255,.03);border:1px solid var(--line)">
      <div id="ru-avatar-prev" style="width:56px;height:56px;border-radius:50%;overflow:hidden;display:grid;place-items:center;background:var(--accent-soft);color:#fff;font-weight:700;font-size:16px;border:1.5px solid rgba(10,132,255,.55);flex:none">
        ${draftAvatarUrl ? `<img src="${esc(draftAvatarUrl)}" style="width:100%;height:100%;object-fit:cover;display:block" alt="" />` : esc(initials)}
      </div>
      <div style="flex:1;min-width:0">
        <div style="font-weight:600;font-size:12.5px;color:#fff">Avatar do Perfil</div>
        <div class="muted" style="font-size:11.5px;margin-bottom:6px">Exibido na lista de perfis e no canto inferior esquerdo.</div>
        <div class="row" style="gap:6px">
          <button class="btn sm" id="ru-pick-avatar">${icon('folder')} Escolher Imagem...</button>
          <button class="btn sm ${draftAvatarUrl ? '' : 'hidden'}" id="ru-clear-avatar">${icon('trash')} Remover</button>
        </div>
      </div>
    </div>
    <div class="form-grid">
      <div class="form-field"><label>Nome do Perfil</label><input id="ru-name" value="${esc(r.name)}" placeholder="Ex: Minha Conta Principal" /></div>
      <div class="form-field"><label>User ID Hex (16 caracteres)</label><input id="ru-hex" class="mono" maxlength="16" value="${esc(r.userIdHex)}" /></div>
      <div class="form-field"><label>Usuário PS4</label><input id="ru-ps4" value="${esc(r.ps4UserName)}" /></div>
      <div class="form-field"><label>Observações</label><input id="ru-notes" value="${esc(r.notes)}" /></div>
    </div>
    <div class="opt" style="margin-top:10px">
      <input type="checkbox" id="ru-def" ${r.isDefault ? 'checked' : ''} />
      <label for="ru-def">Usar como padrão para Auto-Resign</label>
    </div>
    <div class="row" style="justify-content:flex-end;margin-top:14px">
      <button class="btn" id="ru-cancel">Cancelar</button>
      <button class="btn holo" id="ru-save">Salvar</button>
    </div>
  `, true);

  const prevEl = document.getElementById('ru-avatar-prev');
  const clearBtn = document.getElementById('ru-clear-avatar');
  const syncAvatarPreview = () => {
    const curInitials = (document.getElementById('ru-name').value.trim() || 'PS4').slice(0, 2).toUpperCase();
    prevEl.innerHTML = draftAvatarUrl
      ? `<img src="${esc(draftAvatarUrl)}" style="width:100%;height:100%;object-fit:cover;display:block" alt="" />`
      : esc(curInitials);
    clearBtn.classList.toggle('hidden', !draftAvatarUrl);
  };

  document.getElementById('ru-pick-avatar').onclick = async () => {
    try {
      const picked = await callBridge('config:pickAvatarImage');
      if (!picked || !picked.avatarPath) return;
      draftAvatarPath = picked.avatarPath;
      draftAvatarUrl = picked.avatarUrl;
      syncAvatarPreview();
    } catch (err) { toast(err.message, 'error'); }
  };

  clearBtn.onclick = () => {
    draftAvatarPath = '';
    draftAvatarUrl = null;
    syncAvatarPreview();
  };

  document.getElementById('ru-cancel').onclick = closeModal;
  document.getElementById('ru-save').onclick = async () => {
    try {
      state.resignProfiles = await callBridge('config:saveResignProfile', {
        id: r.id || 0,
        name: document.getElementById('ru-name').value.trim(),
        userIdHex: document.getElementById('ru-hex').value.trim(),
        ps4UserName: document.getElementById('ru-ps4').value.trim(),
        notes: document.getElementById('ru-notes').value.trim(),
        isDefault: document.getElementById('ru-def').checked,
        avatarPath: draftAvatarPath
      });
      emitStateEvent('chromeSync');
      closeModal();
      done();
    } catch (err) { toast(err.message, 'error'); }
  };
}

function openFtpModal(item, done) {
  const s = item || { id: 0, name: 'PS4 Principal', folder: 'Meus Consoles', ip: '192.168.1.103', ftpPort: 1337, dbgPort: 744, binLoaderPort: 9020, isDefault: state.ftpServers.length === 0 };
  openModal(`
    <h2 style="font-size:16px;margin-bottom:12px;color:#fff">${s.id ? 'Editar Servidor PS4' : 'Novo Servidor PS4'}</h2>
    <div class="form-grid">
      <div class="form-field"><label>Nome</label><input id="fs-name" value="${esc(s.name)}" /></div>
      <div class="form-field"><label>Grupo/Pasta</label><input id="fs-folder" value="${esc(s.folder)}" /></div>
      <div class="form-field"><label>IP do PS4</label><input id="fs-ip" value="${esc(s.ip)}" /></div>
      <div class="form-field"><label>Porta FTP</label><input type="number" id="fs-ftp" value="${s.ftpPort}" /></div>
      <div class="form-field"><label>Porta PS4DBG</label><input type="number" id="fs-dbg" value="${s.dbgPort}" /></div>
      <div class="form-field"><label>Porta BinLoader</label><input type="number" id="fs-bin" value="${s.binLoaderPort}" /></div>
    </div>
    <div class="opt" style="margin-top:10px">
      <input type="checkbox" id="fs-def" ${s.isDefault ? 'checked' : ''} />
      <label for="fs-def">Definir como servidor padrão</label>
    </div>
    <div class="row" style="justify-content:flex-end;margin-top:14px">
      <button class="btn" id="fs-cancel">Cancelar</button>
      <button class="btn holo" id="fs-save">Salvar</button>
    </div>
  `, true);

  document.getElementById('fs-cancel').onclick = closeModal;
  document.getElementById('fs-save').onclick = async () => {
    try {
      state.ftpServers = await callBridge('config:saveFtpServer', {
        id: s.id || 0,
        name: document.getElementById('fs-name').value.trim(),
        folder: document.getElementById('fs-folder').value.trim(),
        ip: document.getElementById('fs-ip').value.trim(),
        ftpPort: Number(document.getElementById('fs-ftp').value) || 2121,
        dbgPort: Number(document.getElementById('fs-dbg').value) || 744,
        binLoaderPort: Number(document.getElementById('fs-bin').value) || 9020,
        logonType: 'Anonymous',
        username: '',
        password: '',
        isDefault: document.getElementById('fs-def').checked
      });
      closeModal();
      done();
    } catch (err) { toast(err.message, 'error'); }
  };
}
