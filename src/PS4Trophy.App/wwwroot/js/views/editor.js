import { icon, trophyAsset } from '../icons.js';
import { callBridge, confirmDanger, esc, nowInputString, openModal, closeModal, state, toast } from '../state.js';

let editorMode = 'autopop';
let editorSaved = false;
let lastEditorKey = '';
let selectedTrophyIds = new Set();
let groupFilter = 'all';
let statusFilter = 'all';
let trophySearch = '';

export function renderEditorView(root, navigate) {
  const ed = state.editor;
  if (!ed) {
    root.innerHTML = `
      <div class="page-head">
        <h1>Editor de Troféus</h1>
      </div>
      <div class="steps">
        <div class="step active"><div class="num">1</div><div><b>Carregar Jogo</b><small>PS4, Portfólio ou Pasta</small></div></div>
        <div class="step"><div class="num">2</div><div><b>Editar &amp; Resign</b><small>Autopop, Perfil ou Manual</small></div></div>
        <div class="step"><div class="num">3</div><div><b>Aplicar &amp; Gravar</b><small>Local ou Re-criptografar PS4</small></div></div>
        <div class="step" data-edstep-empty="cleanup" style="cursor:pointer" title="Abrir Atalhos de Limpeza PS4 (db &amp; sce_trop)"><div class="num">4</div><div><b>Limpeza PS4</b><small>Limpar db &amp; sce_trop</small></div></div>
      </div>
      <div class="hero">
        <div class="medal"><img src="assets/logo.png" alt="PS4 Ilicio Trophy" /></div>
        <h2>Nenhum conjunto de troféus carregado</h2>
        <p>Abra um jogo diretamente do Console PS4, escolha um título do seu Portfólio Local ou carregue qualquer pasta NPWR com TRPTITLE.DAT e TRPTRANS.DAT.</p>
        <div class="row" style="justify-content:center">
          <button class="btn holo" id="ed-from-ps4">${icon('console')} Abrir do PS4</button>
          <button class="btn" id="ed-from-portfolio">${icon('database')} Escolher no Portfólio</button>
          <button class="btn" id="ed-from-folder">${icon('folder')} Abrir Pasta NPWR...</button>
        </div>
      </div>
    `;
    root.querySelector('#ed-from-ps4').onclick = () => navigate('ps4');
    root.querySelector('#ed-from-portfolio').onclick = () => navigate('portfolio');
    root.querySelector('[data-edstep-empty="cleanup"]').onclick = () => openPs4CleanupModal();
    root.querySelector('#ed-from-folder').onclick = async () => {
      try {
        const folder = await callBridge('dialog:pickFolder', { title: 'Selecione uma pasta NPWR contendo TRPTITLE.DAT e TRPTRANS.DAT' });
        if (!folder) return;
        const res = await callBridge('editor:loadFromFolder', { folderPath: folder });
        state.editor = res.editor;
        state.psnProfilesForEditor = res.psnProfiles || [];
        selectedTrophyIds.clear();
        renderEditorView(root, navigate);
      } catch (err) { toast(err.message, 'error'); }
    };
    return;
  }

  const editorKey = `${ed.npwrId}|${ed.localDir}|${ed.sourceMode}`;
  if (editorKey !== lastEditorKey) {
    lastEditorKey = editorKey;
    editorSaved = false;
  }

  const dlcGroups = ed.availableGroups.filter(g => g > 0);
  const defaultResign = state.resignProfiles.find(r => r.isDefault) || state.resignProfiles[0];
  const psnList = state.psnProfilesForEditor || [];
  const step2Cls = (editorMode === 'commit' || editorMode === 'cleanup') ? 'step done' : 'step active';
  const step3Cls = editorSaved ? 'step done' : (editorMode === 'commit' ? 'step active' : (editorMode === 'cleanup' ? 'step done' : 'step'));
  const step4Cls = editorMode === 'cleanup' ? 'step active' : 'step';

  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>${esc(ed.gameTitle)}</h1>
        <div class="muted" style="font-size:12px">
          Origem: <strong>${esc(ed.sourceMode.toUpperCase())}</strong> · <span class="mono">${esc(ed.localDir)}</span>
        </div>
      </div>
      <div class="row">
        <button class="btn sm" id="ed-open-folder">${icon('folder')} Trocar Pasta</button>
        ${editorMode !== 'commit' && editorMode !== 'cleanup'
          ? `<button class="btn sm holo" id="ed-goto-commit">${icon('send')} Avançar: Gravar / Enviar</button>`
          : ''}
      </div>
    </div>

    <div class="steps">
      <div class="step done"><div class="num">1</div><div><b>Conjunto Carregado</b><small>${esc(ed.npwrId)}</small></div></div>
      <div class="${step2Cls}" data-edstep="edit" style="cursor:pointer" title="Voltar para edição"><div class="num">2</div><div><b>Editar &amp; Resign</b><small>${ed.unlockedCount}/${ed.totalCount} desbloqueados</small></div></div>
      <div class="${step3Cls}" data-edstep="commit" style="cursor:pointer" title="Ir para gravação e envio"><div class="num">3</div><div><b>Gravar / Enviar</b><small>${editorSaved ? 'Alterações gravadas' : (ed.hasPs4Session ? 'Re-criptografar no PS4' : 'Salvar .DATs locais')}</small></div></div>
      <div class="${step4Cls}" data-edstep="cleanup" style="cursor:pointer" title="Atalhos de Limpeza PS4 (db &amp; sce_trop)"><div class="num">4</div><div><b>Limpeza PS4</b><small>Limpar db &amp; sce_trop</small></div></div>
    </div>

    <div class="editor-body">
      <div class="ed-summary">
        <div style="display:flex;gap:12px;align-items:center;margin-bottom:10px">
          ${ed.coverUrl
            ? `<img class="big-cover" style="width:74px;height:74px" src="${esc(ed.coverUrl)}" alt="Capa" />`
            : `<div class="big-cover no-cover" style="width:74px;height:74px">${icon('gamepad', 'ico')}</div>`}
          <div style="min-width:0">
            <div style="font-weight:700;color:#fff;overflow:hidden;text-overflow:ellipsis">${esc(ed.gameTitle)}</div>
            <div class="mono muted">${esc(ed.npwrId)}</div>
            <div class="mono muted">${esc(ed.cusaId)}</div>
          </div>
        </div>
        <div class="kv"><b>Desbloqueados</b><span class="num-tab">${ed.unlockedCount} / ${ed.totalCount}</span></div>
        <div class="kv"><b>Jogo Base</b><span class="num-tab">${ed.baseCount} troféus</span></div>
        <div class="kv"><b>Grupos DLC</b><span class="num-tab">${ed.dlcGroupCount}</span></div>
        <div class="kv"><b>Fuso Editor</b><span>${ed.displayLocalTime ? 'Horário Local → UTC' : 'UTC Direto'}</span></div>
        <div class="kv"><b>User ID Atual</b><span class="mono">${esc(ed.accountIdHex || 'N/D')}</span></div>

        <div style="margin-top:10px;padding-top:10px;border-top:1px dashed var(--line)">
          <label style="font-size:11.5px;color:var(--muted);display:block;margin-bottom:4px">Resign (Alterar User ID)</label>
          ${state.resignProfiles.length ? `
            <select id="ed-resign-preset" style="width:100%;margin-bottom:6px">
              <option value="">-- Selecionar perfil salvo --</option>
              ${state.resignProfiles.map(r => `<option value="${esc(r.userIdHex)}" ${r.userIdHex === defaultResign?.userIdHex ? 'selected' : ''}>${esc(r.name)} (${esc(r.userIdHex)})</option>`).join('')}
            </select>
          ` : ''}
          <div class="row" style="gap:6px">
            <input type="text" id="ed-resign-hex" class="mono" style="flex:1;min-width:0" maxlength="16" value="${esc(defaultResign?.userIdHex || ed.accountIdHex || '')}" placeholder="16 dígitos hex" />
            <button class="btn sm" id="ed-apply-resign">${icon('user')} Resign</button>
          </div>
        </div>
      </div>

      <div class="panel" style="margin-bottom:0">
        <div class="user-tabs" style="margin-top:0;margin-bottom:12px">
          <button class="user-tab ${editorMode === 'autopop' ? 'active' : ''}" data-edmode="autopop" style="--uc:#0a84ff"><span class="dot"></span><span class="name">Autopop</span></button>
          <button class="user-tab ${editorMode === 'custom' ? 'active' : ''}" data-edmode="custom" style="--uc:#10b981"><span class="dot"></span><span class="name">Custom Timestamps</span><span class="count">${psnList.length}</span></button>
          <button class="user-tab ${editorMode === 'commit' ? 'active' : ''}" data-edmode="commit" style="--uc:#f59e0b"><span class="dot"></span><span class="name">Salvar &amp; Enviar</span></button>
          <button class="user-tab ${editorMode === 'cleanup' ? 'active' : ''}" data-edmode="cleanup" style="--uc:#ff453a"><span class="dot"></span><span class="name">Limpeza PS4</span></button>
        </div>

        <div id="ed-mode-body"></div>
      </div>
    </div>

    <div class="panel">
      <div class="section-title" style="flex-wrap:wrap">
        <div class="row">
          <h2>Troféus (${ed.trophies.length})</h2>
          <select id="ed-filter-group" style="padding:5px 8px">
            <option value="all" ${groupFilter === 'all' ? 'selected' : ''}>Todos os grupos</option>
            <option value="base" ${groupFilter === 'base' ? 'selected' : ''}>Somente Jogo Base</option>
            ${dlcGroups.map(g => `<option value="${g}" ${groupFilter === String(g) ? 'selected' : ''}>DLC ${g}</option>`).join('')}
          </select>
          <select id="ed-filter-status" style="padding:5px 8px">
            <option value="all" ${statusFilter === 'all' ? 'selected' : ''}>Todos os estados</option>
            <option value="unlocked" ${statusFilter === 'unlocked' ? 'selected' : ''}>Desbloqueados</option>
            <option value="locked" ${statusFilter === 'locked' ? 'selected' : ''}>Bloqueados</option>
          </select>
        </div>
        <div class="row">
          <div class="search" style="min-width:200px">
            ${icon('search')}
            <input type="text" id="ed-trophy-search" value="${esc(trophySearch)}" placeholder="Filtrar troféu..." />
          </div>
          <button class="btn sm" id="ed-unlock-sel">${icon('unlock')} Desbloquear Sel.</button>
          <button class="btn sm danger" id="ed-lock-sel">${icon('lock')} Bloquear Sel.</button>
        </div>
      </div>

      <div class="table-wrap" style="max-height:430px;overflow:auto">
        <table class="data-table">
          <thead>
            <tr>
              <th style="width:32px"><input type="checkbox" id="ed-check-all" /></th>
              <th style="width:42px">Tipo</th>
              <th style="width:48px">ID</th>
              <th style="width:92px">Grupo</th>
              <th>Troféu</th>
              <th style="width:230px">Data &amp; Horário (${ed.displayLocalTime ? 'Local' : 'UTC'})</th>
              <th style="width:128px">Ações</th>
            </tr>
          </thead>
          <tbody id="ed-trophy-tbody"></tbody>
        </table>
      </div>
    </div>
  `;

  root.querySelector('#ed-open-folder').onclick = async () => {
    try {
      const folder = await callBridge('dialog:pickFolder', { title: 'Selecione uma pasta NPWR' });
      if (!folder) return;
      const res = await callBridge('editor:loadFromFolder', { folderPath: folder });
      state.editor = res.editor;
      state.psnProfilesForEditor = res.psnProfiles || [];
      selectedTrophyIds.clear();
      renderEditorView(root, navigate);
    } catch (err) { toast(err.message, 'error'); }
  };

  const gotoCommitBtn = root.querySelector('#ed-goto-commit');
  if (gotoCommitBtn) {
    gotoCommitBtn.onclick = () => {
      editorMode = 'commit';
      renderEditorView(root, navigate);
    };
  }

  root.querySelectorAll('[data-edstep]').forEach(el => {
    el.onclick = () => {
      const target = el.dataset.edstep;
      if (target === 'commit') editorMode = 'commit';
      else if (target === 'cleanup') editorMode = 'cleanup';
      else if (editorMode === 'commit' || editorMode === 'cleanup') editorMode = 'autopop';
      renderEditorView(root, navigate);
    };
  });

  const resignPreset = root.querySelector('#ed-resign-preset');
  if (resignPreset) {
    resignPreset.onchange = () => {
      if (resignPreset.value) root.querySelector('#ed-resign-hex').value = resignPreset.value;
    };
  }
  root.querySelector('#ed-apply-resign').onclick = async () => {
    try {
      const hex = root.querySelector('#ed-resign-hex').value.trim();
      const res = await callBridge('editor:resign', { accountIdHex: hex });
      state.editor = res.editor;
      editorSaved = false;
      toast(`User ID alterado na memória para ${res.accountIdHex}.`, 'ok');
      renderEditorView(root, navigate);
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelectorAll('[data-edmode]').forEach(b => {
    b.onclick = () => {
      editorMode = b.dataset.edmode;
      renderEditorView(root, navigate);
    };
  });

  renderModePanel(root.querySelector('#ed-mode-body'), ed, psnList, dlcGroups, defaultResign, () => renderEditorView(root, navigate));
  bindTrophyTable(root, ed, () => renderEditorView(root, navigate));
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

function renderModePanel(container, ed, psnList, dlcGroups, defaultResign, refreshAll) {
  if (editorMode === 'autopop') {
    const nowStr = nowInputString(ed.displayLocalTime);
    container.innerHTML = `
      <div class="ed-options">
        <div class="opt">
          <label>Data e Horário Base</label>
          <input type="text" id="ap-date" value="${esc(nowStr)}" placeholder="YYYY-MM-DD HH:mm:ss" />
          <button class="btn sm" id="ap-now">${icon('clock')} Agora</button>
        </div>
        <div class="opt">
          <label>Escopo de Troféus</label>
          <select id="ap-scope">
            <option value="0">Todos (${ed.totalCount} troféus)</option>
            <option value="1">Somente Jogo Base (${ed.baseCount})</option>
            ${dlcGroups.length ? `<option value="2">DLCs Selecionadas...</option>` : ''}
            ${selectedTrophyIds.size > 0 ? `<option value="3">Somente Marcados na Tabela (${selectedTrophyIds.size})</option>` : ''}
          </select>
        </div>
        ${dlcGroups.length ? `
          <div class="opt hidden" id="ap-dlc-row">
            <label>Grupos DLC</label>
            <div class="row">${dlcGroups.map(g => `<label style="font-weight:400;flex:none"><input type="checkbox" class="ap-dlc-chk" value="${g}" checked /> DLC ${g}</label>`).join('')}</div>
          </div>
        ` : ''}
        <div class="opt">
          <label>Intervalo entre troféus (segundos — 0 = mesma hora exata)</label>
          <input type="number" id="ap-step" value="0" min="0" max="3600" style="width:110px" />
        </div>
        <div class="opt">
          <input type="checkbox" id="ap-plat-last" checked />
          <label for="ap-plat-last">Garantir Platina por último quando houver intervalo &gt; 0</label>
        </div>
        <div class="opt">
          <input type="checkbox" id="ap-preserve" />
          <label for="ap-preserve">Preservar datas de troféus já desbloqueados</label>
        </div>
        <div class="opt">
          <input type="checkbox" id="ap-resign" ${defaultResign ? 'checked' : ''} />
          <label for="ap-resign">Aplicar Resign automático (${esc(defaultResign ? defaultResign.name : 'nenhum perfil padrão')})</label>
        </div>
        <div class="row" style="justify-content:flex-end;margin-top:4px">
          <button class="btn holo" id="ap-run">${icon('spark')} Aplicar Autopop</button>
        </div>
      </div>
    `;
    container.querySelector('#ap-now').onclick = () => {
      container.querySelector('#ap-date').value = nowInputString(ed.displayLocalTime);
    };
    const scopeSel = container.querySelector('#ap-scope');
    const dlcRow = container.querySelector('#ap-dlc-row');
    if (dlcRow) {
      scopeSel.onchange = () => dlcRow.classList.toggle('hidden', scopeSel.value !== '2');
    }
    container.querySelector('#ap-run').onclick = async () => {
      try {
        const scope = Number(scopeSel.value);
        const groupIds = scope === 2
          ? Array.from(container.querySelectorAll('.ap-dlc-chk:checked')).map(c => Number(c.value))
          : null;
        const trophyIds = scope === 3 ? Array.from(selectedTrophyIds) : null;
        const useResign = container.querySelector('#ap-resign').checked && defaultResign;

        const res = await callBridge('editor:autopop', {
          baseDateTime: container.querySelector('#ap-date').value.trim(),
          scope,
          groupIds,
          trophyIds,
          intervalSeconds: Number(container.querySelector('#ap-step').value) || 0,
          platinumLast: container.querySelector('#ap-plat-last').checked,
          preserveUnlocked: container.querySelector('#ap-preserve').checked,
          resignAccountIdHex: useResign ? defaultResign.userIdHex : null
        });
        state.editor = res.editor;
        editorSaved = false;
        toast(`Autopop aplicado em ${res.changed} troféu(s)!`, 'ok');
        refreshAll();
      } catch (err) { toast(err.message, 'error'); }
    };
    return;
  }

  if (editorMode === 'custom') {
    const nowStr = nowInputString(ed.displayLocalTime);
    const hasProfiles = psnList.length > 0;
    container.innerHTML = `
      <div class="ed-options">
        <div class="opt">
          <label>Perfil Legítimo (${psnList.length} disponível)</label>
          <div class="row" style="gap:6px">
            <select id="ct-profile" style="width:280px" ${hasProfiles ? '' : 'disabled'}>
              ${hasProfiles
                ? psnList.map(p => `<option value="${p.id}">${esc(p.playerName)} · ${p.totalCaptured} troféus · ${formatPlatinumDays(p)}${p.hasPlatinum ? ' ★' : ''}</option>`).join('')
                : `<option value="">-- Nenhum perfil selecionado --</option>`}
            </select>
            <button class="btn sm" id="ct-pick-bank" title="Selecionar perfil de ${esc(ed.gameTitle)} no banco">${icon('database')} Selecionar do Banco...</button>
          </div>
        </div>
        <div class="row" style="gap:8px;padding:8px 10px;border:1px dashed var(--line);border-radius:6px;background:rgba(255,255,255,.02)">
          <input type="text" id="ct-quick-url" style="flex:1" placeholder="Capturar novo link do PSNProfiles para ${esc(ed.npwrId)} (https://psnprofiles.com/trophies/...)" />
          <button class="btn sm" id="ct-quick-cap">${icon('globe')} Capturar Agora</button>
        </div>
        <div class="opt">
          <label>Nova Data do Último Troféu (ajusta proporções/intervalos do perfil)</label>
          <div class="row" style="gap:6px">
            <input type="text" id="ct-last-date" value="${esc(nowStr)}" placeholder="YYYY-MM-DD HH:mm:ss" />
            <button class="btn sm" id="ct-last-now">${icon('clock')} Agora</button>
          </div>
        </div>
        <div class="opt">
          <label>Nova Data do 1º Troféu (opcional — escala proporcional)</label>
          <input type="text" id="ct-first-date" value="" placeholder="Vazio = preserva intervalos exatos" />
        </div>
        <div class="opt">
          <label>Escopo de Aplicação</label>
          <select id="ct-scope">
            <option value="0">Todos os Troféus Correspondentes</option>
            <option value="1">Somente Jogo Base</option>
            ${dlcGroups.length ? `<option value="2">DLCs Selecionadas...</option>` : ''}
          </select>
        </div>
        ${dlcGroups.length ? `
          <div class="opt hidden" id="ct-dlc-row">
            <label>Grupos DLC</label>
            <div class="row">${dlcGroups.map(g => `<label style="font-weight:400;flex:none"><input type="checkbox" class="ct-dlc-chk" value="${g}" checked /> DLC ${g}</label>`).join('')}</div>
          </div>
        ` : ''}
        <div class="opt">
          <input type="checkbox" id="ct-resign" ${defaultResign ? 'checked' : ''} />
          <label for="ct-resign">Aplicar Resign automático (${esc(defaultResign ? defaultResign.name : 'nenhum perfil')})</label>
        </div>
        <div class="row" style="justify-content:flex-end;margin-top:4px">
          <button class="btn" id="ct-preview" ${hasProfiles ? '' : 'disabled'}>${icon('search')} Pré-visualizar Pareamento</button>
          <button class="btn holo" id="ct-apply" ${hasProfiles ? '' : 'disabled'}>${icon('check')} Aplicar Custom Timestamps</button>
        </div>
      </div>
    `;

    container.querySelector('#ct-last-now').onclick = () => {
      container.querySelector('#ct-last-date').value = nowInputString(ed.displayLocalTime);
    };

    const bankBtn = container.querySelector('#ct-pick-bank');
    if (bankBtn) {
      bankBtn.onclick = () => openPsnProfilePickerModal(ed, (picked) => {
        if (!state.psnProfilesForEditor.some(x => x.id === picked.id)) {
          state.psnProfilesForEditor = [picked, ...state.psnProfilesForEditor];
        } else {
          state.psnProfilesForEditor = [picked, ...state.psnProfilesForEditor.filter(x => x.id !== picked.id)];
        }
        refreshAll();
      });
    }

    const quickCap = container.querySelector('#ct-quick-cap');
    if (quickCap) {
      quickCap.onclick = async () => {
        try {
          const url = container.querySelector('#ct-quick-url').value.trim();
          const cap = await callBridge('psn:captureUrl', { url, npwrId: ed.npwrId });
          state.psnProfilesForEditor = await callBridge('psn:search', { query: ed.npwrId });
          toast(`Capturado ${cap.capturedCount} troféus de ${cap.playerName}!`, 'ok');
          refreshAll();
        } catch (err) { toast(err.message, 'error'); }
      };
    }

    const scopeSel = container.querySelector('#ct-scope');
    const dlcRow = container.querySelector('#ct-dlc-row');
    if (dlcRow) scopeSel.onchange = () => dlcRow.classList.toggle('hidden', scopeSel.value !== '2');

    const buildPayload = () => {
      const pid = Number(container.querySelector('#ct-profile').value);
      if (!pid) throw new Error('Selecione ou capture um perfil PSNProfiles antes de continuar.');
      const scope = Number(scopeSel.value);
      const groupIds = scope === 2
        ? Array.from(container.querySelectorAll('.ct-dlc-chk:checked')).map(c => Number(c.value))
        : null;
      const useResign = container.querySelector('#ct-resign').checked && defaultResign;
      return {
        profileId: pid,
        newLastDateTime: container.querySelector('#ct-last-date').value.trim(),
        newFirstDateTime: container.querySelector('#ct-first-date').value.trim() || null,
        scope,
        groupIds,
        unlockMissing: true,
        resignAccountIdHex: useResign ? defaultResign.userIdHex : null
      };
    };

    container.querySelector('#ct-preview').onclick = async () => {
      try {
        const plan = await callBridge('editor:previewCustomTimestamps', buildPayload());
        const fmtStackedDate = (val) => {
          if (!val) return '<span class="muted">Não alterado</span>';
          const parts = String(val).trim().split(/\s+/);
          if (parts.length >= 2) {
            return `<div>${esc(parts[0])}</div><div class="muted">${esc(parts[1])}</div>`;
          }
          return esc(val);
        };

        openModal(`
          <h2 style="font-size:16px;margin-bottom:10px;color:#fff">Prévia do Pareamento (${plan.length} troféus)</h2>
          <div class="table-wrap" style="max-height:520px;overflow:auto">
            <table class="data-table">
              <thead>
                <tr>
                  <th style="width:32%">Local</th>
                  <th style="width:32%">PSNProfiles</th>
                  <th style="width:170px">Estratégia</th>
                  <th style="width:118px">Nova Data</th>
                </tr>
              </thead>
              <tbody>
                ${plan.map(x => `
                  <tr>
                    <td>${esc(x.localName)}</td>
                    <td class="muted">${esc(x.matchedRemoteName || '—')}</td>
                    <td><span class="tag ${x.plannedDisplay ? 'ok' : ''}">${esc(x.strategy)}</span></td>
                    <td class="mono" style="white-space:nowrap;line-height:1.35">${fmtStackedDate(x.plannedDisplay)}</td>
                  </tr>
                `).join('')}
              </tbody>
            </table>
          </div>
          <div class="row" style="justify-content:flex-end;margin-top:12px">
            <button class="btn" id="m-close-prev">Fechar</button>
          </div>
        `, 'wide');
        document.getElementById('m-close-prev').onclick = closeModal;
      } catch (err) { toast(err.message, 'error'); }
    };

    container.querySelector('#ct-apply').onclick = async () => {
      try {
        const res = await callBridge('editor:applyCustomTimestamps', buildPayload());
        state.editor = res.editor;
        editorSaved = false;
        toast(`${res.applied} troféus atualizados com Custom Timestamps!`, 'ok');
        refreshAll();
      } catch (err) { toast(err.message, 'error'); }
    };
    return;
  }

  if (editorMode === 'cleanup') {
    renderCleanupUi(container);
    return;
  }

  // Modo commit
  container.innerHTML = `
    <div class="ed-options">
      <div class="banner ${ed.hasPs4Session ? 'ok' : ''}">
        <span>${ed.hasPs4Session
          ? 'Sessão ativa no PS4: grave nos .DATs ou envie diretamente via FTP para /mnt e escolha se deseja desmontar/re-criptografar.'
          : 'Modo local: grave na pasta de origem (com backup .bak automático) ou exporte para uma nova pasta.'}</span>
      </div>
      <div class="row" style="gap:10px">
        ${ed.hasPs4Session ? `<button class="btn holo" id="cm-push-ps4">${icon('send')} Enviar &amp; Re-criptografar no PS4</button>` : ''}
        <button class="btn ${ed.hasPs4Session ? '' : 'holo'}" id="cm-save-local">${icon('check')} Salvar na Pasta Atual</button>
        <button class="btn" id="cm-export-dir">${icon('folder')} Exportar para Outra Pasta...</button>
      </div>
    </div>
  `;

  const pushBtn = container.querySelector('#cm-push-ps4');
  if (pushBtn) {
    pushBtn.onclick = () => openPushToPs4Modal(ed, refreshAll);
  }
  container.querySelector('#cm-save-local').onclick = async () => {
    try {
      await callBridge('editor:commitChanges', { mode: 'save_local' });
      editorSaved = true;
      toast('Alterações gravadas localmente!', 'ok');
      refreshAll();
    } catch (err) { toast(err.message, 'error'); }
  };
  container.querySelector('#cm-export-dir').onclick = async () => {
    try {
      const folder = await callBridge('dialog:pickFolder', { title: 'Escolha a pasta de destino para exportar os arquivos .DAT' });
      if (!folder) return;
      await callBridge('editor:commitChanges', { mode: 'export_folder', targetFolder: folder });
      editorSaved = true;
      toast(`Arquivos exportados para ${folder}`, 'ok');
      refreshAll();
    } catch (err) { toast(err.message, 'error'); }
  };
}

function openPushToPs4Modal(ed, refreshAll) {
  openModal(`
    <h2 style="font-size:16px;margin-bottom:8px;color:#fff">Enviar ${esc(ed.npwrId)} para o PS4</h2>
    <p class="muted" style="margin:0 0 14px">
      Os arquivos editados (<span class="mono">TRPTITLE.DAT</span> e <span class="mono">TRPTRANS.DAT</span>) serão gravados dentro de
      <span class="mono">/mnt/${esc(ed.npwrId)}/</span> no console. Deseja desmontar a pasta após o envio para concluir e atualizar o Console PS4?
    </p>
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-top:12px">
      <button class="btn" id="push-only" style="width:100%;min-height:38px">${icon('upload')} Somente Enviar (Manter Montada)</button>
      <button class="btn holo" id="push-unmount" style="width:100%;min-height:38px">${icon('lock')} Enviar e Desmontar ${esc(ed.npwrId)}</button>
    </div>
    <div class="row" style="justify-content:flex-end;margin-top:10px">
      <button class="btn sm" id="push-cancel">Cancelar</button>
    </div>
  `);

  const runPush = async (unmountAfter) => {
    closeModal();
    try {
      const res = await callBridge('editor:commitChanges', { mode: 'push_ps4', unmountAfter });
      if (res.editor) state.editor = res.editor;
      if (res.ps4Folders) state.ps4.folders = res.ps4Folders;
      editorSaved = true;
      toast(
        unmountAfter
          ? `${ed.npwrId} enviado, desmontado e re-criptografado no PS4!`
          : `${ed.npwrId} enviado para /mnt/${ed.npwrId}/ (mantido montado).`,
        'ok'
      );
      refreshAll();
    } catch (err) { toast(err.message, 'error'); }
  };

  document.getElementById('push-cancel').onclick = closeModal;
  document.getElementById('push-only').onclick = () => runPush(false);
  document.getElementById('push-unmount').onclick = () => runPush(true);
}

function bindTrophyTable(root, ed, refreshAll) {
  const tbody = root.querySelector('#ed-trophy-tbody');
  const gSel = root.querySelector('#ed-filter-group');
  const sSel = root.querySelector('#ed-filter-status');
  const qInp = root.querySelector('#ed-trophy-search');
  const chkAll = root.querySelector('#ed-check-all');

  const drawRows = () => {
    const q = (trophySearch || '').trim().toLowerCase();
    const list = ed.trophies.filter(t => {
      if (groupFilter === 'base' && t.groupId > 0) return false;
      if (groupFilter !== 'all' && groupFilter !== 'base' && String(t.groupId) !== groupFilter) return false;
      if (statusFilter === 'unlocked' && !t.isUnlocked) return false;
      if (statusFilter === 'locked' && t.isUnlocked) return false;
      if (q && !t.name.toLowerCase().includes(q) && !t.description.toLowerCase().includes(q) && String(t.id) !== q) return false;
      return true;
    });

    if (list.length === 0) {
      tbody.innerHTML = `<tr><td colspan="7"><div class="empty">Nenhum troféu encontrado para este filtro.</div></td></tr>`;
      return;
    }

    tbody.innerHTML = list.map(t => {
      const isSel = selectedTrophyIds.has(t.id);
      const groupTagClass = t.groupId > 0 ? `dlc-${((t.groupId - 1) % 8) + 1}` : '';
      return `
        <tr class="${isSel ? 'row-sel' : ''}">
          <td><input type="checkbox" class="t-chk" data-tid="${t.id}" ${isSel ? 'checked' : ''} /></td>
          <td><img class="trophy-ico" src="${trophyAsset(t.grade)}" title="${esc(t.gradeLabel)}" alt="${esc(t.gradeLabel)}" /></td>
          <td class="mono">${t.id}</td>
          <td><span class="tag ${groupTagClass}">${esc(t.groupLabel)}</span></td>
          <td>
            <div style="font-weight:600">${esc(t.name)} ${t.isHidden ? '<span class="tag soon">Oculto</span>' : ''}</div>
            ${t.description ? `<div class="muted" style="font-size:11.5px">${esc(t.description)}</div>` : ''}
          </td>
          <td>
            <input type="text" class="mono t-date-inp" data-tid="${t.id}" value="${esc(t.displayTime || '')}" placeholder="Bloqueado (YYYY-MM-DD HH:mm:ss)" style="width:100%;padding:4px 7px" />
          </td>
          <td>
            <div class="row" style="gap:5px;flex-wrap:nowrap">
              <button class="btn sm t-apply" data-tid="${t.id}" title="Aplicar data digitada">${icon('check')}</button>
              ${t.isUnlocked
                ? `<button class="btn sm danger t-lock" data-tid="${t.id}" title="Bloquear / Zerar troféu">${icon('lock')}</button>`
                : `<button class="btn sm t-now" data-tid="${t.id}" title="Desbloquear agora">${icon('unlock')}</button>`}
            </div>
          </td>
        </tr>
      `;
    }).join('');

    tbody.querySelectorAll('.t-chk').forEach(c => {
      c.onchange = () => {
        const tid = Number(c.dataset.tid);
        if (c.checked) selectedTrophyIds.add(tid);
        else selectedTrophyIds.delete(tid);
        c.closest('tr').classList.toggle('row-sel', c.checked);
      };
    });

    tbody.querySelectorAll('.t-apply').forEach(b => {
      b.onclick = async () => {
        const tid = Number(b.dataset.tid);
        const inp = tbody.querySelector(`.t-date-inp[data-tid="${tid}"]`);
        try {
          const res = await callBridge('editor:setSingleDate', { trophyId: tid, dateTime: inp.value.trim() });
          state.editor = res.editor;
          editorSaved = false;
          toast(`Troféu #${tid} atualizado!`, 'ok');
          refreshAll();
        } catch (err) { toast(err.message, 'error'); }
      };
    });

    tbody.querySelectorAll('.t-now').forEach(b => {
      b.onclick = async () => {
        const tid = Number(b.dataset.tid);
        try {
          const res = await callBridge('editor:setSingleDate', { trophyId: tid, dateTime: nowInputString(ed.displayLocalTime) });
          state.editor = res.editor;
          editorSaved = false;
          toast(`Troféu #${tid} desbloqueado!`, 'ok');
          refreshAll();
        } catch (err) { toast(err.message, 'error'); }
      };
    });

    tbody.querySelectorAll('.t-lock').forEach(b => {
      b.onclick = async () => {
        const tid = Number(b.dataset.tid);
        try {
          const res = await callBridge('editor:lockTrophies', { scope: 3, trophyIds: [tid] });
          state.editor = res.editor;
          editorSaved = false;
          toast(`Troféu #${tid} bloqueado/zerado.`, 'ok');
          refreshAll();
        } catch (err) { toast(err.message, 'error'); }
      };
    });
  };

  gSel.onchange = () => { groupFilter = gSel.value; drawRows(); };
  sSel.onchange = () => { statusFilter = sSel.value; drawRows(); };
  qInp.oninput = () => { trophySearch = qInp.value; drawRows(); };
  chkAll.onchange = () => {
    tbody.querySelectorAll('.t-chk').forEach(c => {
      c.checked = chkAll.checked;
      const tid = Number(c.dataset.tid);
      if (chkAll.checked) selectedTrophyIds.add(tid);
      else selectedTrophyIds.delete(tid);
      c.closest('tr').classList.toggle('row-sel', chkAll.checked);
    });
  };

  root.querySelector('#ed-unlock-sel').onclick = async () => {
    if (selectedTrophyIds.size === 0) return toast('Marque ao menos um troféu na tabela.', 'error');
    try {
      const res = await callBridge('editor:autopop', {
        baseDateTime: nowInputString(ed.displayLocalTime),
        scope: 3,
        trophyIds: Array.from(selectedTrophyIds),
        intervalSeconds: 0
      });
      state.editor = res.editor;
      editorSaved = false;
      toast(`${res.changed} troféus selecionados desbloqueados!`, 'ok');
      refreshAll();
    } catch (err) { toast(err.message, 'error'); }
  };

  root.querySelector('#ed-lock-sel').onclick = async () => {
    if (selectedTrophyIds.size === 0) return toast('Marque ao menos um troféu na tabela.', 'error');
    try {
      const res = await callBridge('editor:lockTrophies', { scope: 3, trophyIds: Array.from(selectedTrophyIds) });
      state.editor = res.editor;
      editorSaved = false;
      toast(`${res.locked} troféus bloqueados/zerados.`, 'ok');
      refreshAll();
    } catch (err) { toast(err.message, 'error'); }
  };

  drawRows();
}

async function openPsnProfilePickerModal(ed, onPicked) {
  openModal(`
    <div class="row between" style="margin-bottom:10px">
      <div>
        <h2 style="font-size:16px;margin:0;color:#fff">Selecionar Perfil PSNProfiles</h2>
        <div class="muted" style="font-size:12px">Mostrando apenas perfis compatíveis com <strong>${esc(ed.gameTitle)}</strong> (<span class="mono">${esc(ed.npwrId)}</span>).</div>
      </div>
      <button class="btn sm" id="m-pp-close">Fechar</button>
    </div>
    <div id="m-pp-body" class="muted">Carregando perfis...</div>
  `, 'wide');
  document.getElementById('m-pp-close').onclick = closeModal;

  let allProfiles = [];
  try {
    allProfiles = await callBridge('psn:search', { query: '' });
  } catch (err) {
    document.getElementById('m-pp-body').innerHTML = `<div class="banner error"><span>${esc(err.message)}</span></div>`;
    return;
  }

  const cleanTitle = (raw, player, npwr) => {
    let t = String(raw || '').trim();
    if (t.includes('›')) {
      const after = t.split('›').slice(1).join('›').trim();
      if (after) t = after;
    }
    if (t && player && player !== 'Platinador') {
      const escaped = player.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
      t = t.replace(new RegExp(`^${escaped}\\s*(?:['’]s|['’]|›|»|>)?\\s*`, 'i'), '').trim();
    }
    t = t.replace(/\s+Trophies\s*$/i, '').trim();
    return t || npwr;
  };

  const norm = (s) => String(s || '')
    .normalize('NFD').replace(/[\u0300-\u036f]/g, '')
    .replace(/[™®©]/g, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, ' ')
    .trim();

  const targetNpwr = (ed.npwrId || '').toUpperCase();
  const targetTitleNorm = norm(ed.gameTitle);
  const hasRealTitle = targetTitleNorm && targetTitleNorm !== norm(ed.npwrId);

  const matchingProfiles = allProfiles.filter(p => {
    if ((p.npwrId || '').toUpperCase() === targetNpwr) return true;
    if (!hasRealTitle) return false;
    const pTitle = norm(cleanTitle(p.gameTitleWeb, p.playerName, p.npwrId));
    if (!pTitle || pTitle === norm(p.npwrId)) return false;
    if (pTitle === targetTitleNorm) return true;
    return pTitle.length >= 5 && targetTitleNorm.length >= 5 && (pTitle.startsWith(targetTitleNorm) || targetTitleNorm.startsWith(pTitle));
  });

  const body = document.getElementById('m-pp-body');
  if (matchingProfiles.length === 0) {
    body.innerHTML = `<div class="empty">Nenhum perfil PSNProfiles encontrado para <strong>${esc(ed.gameTitle)}</strong> (${esc(ed.npwrId)}). Capture um link desse jogo na tela anterior para utilizá-lo.</div>`;
    return;
  }

  body.innerHTML = `
    <div class="table-wrap" style="max-height:400px;overflow:auto">
      <table class="data-table">
        <thead>
          <tr>
            <th>Jogo</th>
            <th style="width:125px">NPWR</th>
            <th style="width:135px">Perfil</th>
            <th style="width:90px">Troféus</th>
            <th style="width:125px">Tempo de platina</th>
            <th style="width:105px">Ação</th>
          </tr>
        </thead>
        <tbody>
          ${matchingProfiles.map(p => `
            <tr>
              <td style="font-weight:600">${esc(cleanTitle(p.gameTitleWeb, p.playerName, p.npwrId))}</td>
              <td class="mono muted">${esc(p.npwrId)}</td>
              <td style="color:var(--accent);font-weight:600">${esc(p.playerName)}</td>
              <td class="num-tab">${p.totalCaptured} ${p.hasPlatinum ? '<span class="tag ok">★</span>' : ''}</td>
              <td class="num-tab">${esc(formatPlatinumDays(p))}</td>
              <td><button class="btn sm holo m-pp-use" data-pid="${p.id}">Selecionar</button></td>
            </tr>
          `).join('')}
        </tbody>
      </table>
    </div>
  `;

  body.querySelectorAll('.m-pp-use').forEach(btn => {
    btn.onclick = () => {
      const picked = matchingProfiles.find(p => p.id === Number(btn.dataset.pid));
      closeModal();
      if (picked && onPicked) onPicked(picked);
    };
  });
}

function getDefaultCleanupConn() {
  const defSrv = state.ftpServers.find(s => s.isDefault) || state.ftpServers[0] || null;
  const activeUser = state.ps4.users.find(x => x.id === state.ps4.selectedUserId) || state.ps4.users[0] || null;
  return {
    ip: state.ps4.connected ? state.ps4.ip : (state.settings?.lastPs4Ip || defSrv?.ip || '192.168.1.103'),
    ftpPort: state.ps4.connected ? state.ps4.ftpPort : (state.settings?.lastPs4FtpPort || defSrv?.ftpPort || 1337),
    userHex: activeUser?.hexId || '10000000'
  };
}

function renderCleanupUi(container) {
  const { ip, ftpPort, userHex } = getDefaultCleanupConn();
  container.innerHTML = `
    <div class="ed-options">
      <div class="banner action">
        <span>Atalhos de Limpeza PS4 via FTP: remove cache <span class="mono">trophy/db</span> e <span class="mono">data/sce_trop</span> do usuário no console.</span>
      </div>
      <div class="form-grid">
        <div class="form-field">
          <label>IP do PS4</label>
          <input type="text" id="cln-ip" value="${esc(ip)}" placeholder="192.168.1.103" />
        </div>
        <div class="form-field">
          <label>Porta FTP (GoldHEN 1337 / 2121)</label>
          <input type="number" id="cln-port" value="${ftpPort}" />
        </div>
        <div class="form-field full">
          <label>ID Pasta do Usuário (ex: 10000000)</label>
          <input type="text" id="cln-uid" class="mono" value="${esc(userHex)}" placeholder="10000000" />
        </div>
      </div>
      <div class="row" style="justify-content:flex-end;margin-top:8px">
        <button class="btn holo danger-fill" id="cln-run">${icon('trash')} Limpar db &amp; sce_trop</button>
      </div>
    </div>
  `;

  container.querySelector('#cln-run').onclick = () => {
    const targetIp = container.querySelector('#cln-ip').value.trim();
    const targetPort = Number(container.querySelector('#cln-port').value) || 1337;
    const targetUid = container.querySelector('#cln-uid').value.trim();
    if (!targetIp) return toast('Informe o IP do PS4.', 'error');
    if (!targetUid) return toast('Informe o ID hexadecimal da pasta do usuário (ex: 10000000).', 'error');

    confirmDanger({
      title: `Limpar pastas db e sce_trop do usuário ${targetUid}?`,
      body: `ATENÇÃO: Isso deletará /user/home/${targetUid}/trophy/db e /user/home/${targetUid}/trophy/data/sce_trop no PS4 (${targetIp}:${targetPort}).`,
      confirmText: 'Executar Limpeza',
      onConfirm: async () => {
        const res = await callBridge('ftp:quickClean', {
          ip: targetIp,
          ftpPort: targetPort,
          userHex: targetUid,
          cleanDb: true,
          cleanSceTrop: true,
          npwrId: null
        });
        if (res.errors && res.errors.length) toast(`Limpeza com avisos: ${res.errors.join('; ')}`, 'error');
        else toast(`Limpeza concluída: ${res.deletedFiles} arquivo(s) e ${res.deletedDirectories} pasta(s) removidos.`, 'ok');
      }
    });
  };
}

export function openPs4CleanupModal() {
  openModal(`
    <div class="row between" style="margin-bottom:10px">
      <h2 style="font-size:16px;margin:0;color:#fff">Atalhos de Limpeza PS4 (Passo 4)</h2>
      <button class="btn sm" id="m-cln-close">Fechar</button>
    </div>
    <div id="m-cln-body"></div>
  `);
  document.getElementById('m-cln-close').onclick = closeModal;
  renderCleanupUi(document.getElementById('m-cln-body'));
}
