import { icon } from '../icons.js';
import { callBridge, confirmDanger, esc, state, toast } from '../state.js';

export async function renderFtpView(root) {
  const def = state.ftpServers.find(s => s.isDefault) || state.ftpServers[0] || { ip: '192.168.1.103', ftpPort: 1337, username: '', password: '' };
  const activeIp = state.ps4.connected ? state.ps4.ip : def.ip;
  const activePort = state.ps4.connected ? state.ps4.ftpPort : def.ftpPort;

  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>Explorador FTP &amp; Limpeza</h1>
        <div class="muted" style="font-size:12px">Navegue pelas pastas do PS4, baixe ou envie arquivos e delete pastas/registros com segurança.</div>
      </div>
    </div>

    <div class="panel">
      <div class="row" style="margin-bottom:10px">
        <input type="text" id="ftp-ip" value="${esc(activeIp)}" placeholder="IP do PS4" style="width:160px" />
        <input type="number" id="ftp-port" value="${activePort}" placeholder="Porta" style="width:95px" />
        <input type="text" id="ftp-path" class="mono" value="${esc(state.ftpPath || '/user/home')}" style="flex:1" />
        <button class="btn sm" id="ftp-up">${icon('back')} Subir</button>
        <button class="btn sm holo" id="ftp-go">${icon('refresh')} Listar</button>
        <button class="btn sm" id="ftp-upload">${icon('upload')} Enviar Arquivo</button>
      </div>

      <div class="table-wrap" style="max-height:460px;overflow:auto">
        <table class="data-table">
          <thead>
            <tr>
              <th>Nome</th>
              <th style="width:110px">Tamanho</th>
              <th style="width:170px">Modificado</th>
              <th style="width:160px">Ações</th>
            </tr>
          </thead>
          <tbody id="ftp-tbody">
            <tr><td colspan="4"><div class="empty">Clique em "Listar" para carregar o diretório do PS4.</div></td></tr>
          </tbody>
        </table>
      </div>
    </div>
  `;

  const getConn = () => ({
    ip: root.querySelector('#ftp-ip').value.trim(),
    ftpPort: Number(root.querySelector('#ftp-port').value) || 2121
  });

  const loadDir = async (path) => {
    try {
      const { ip, ftpPort } = getConn();
      const res = await callBridge('ftp:list', { ip, ftpPort, path });
      state.ftpPath = res.path;
      state.ftpItems = res.items || [];
      root.querySelector('#ftp-path').value = state.ftpPath;
      drawFtpRows();
    } catch (err) { toast(err.message, 'error'); }
  };

  const drawFtpRows = () => {
    const tbody = root.querySelector('#ftp-tbody');
    if (!state.ftpItems.length) {
      tbody.innerHTML = `<tr><td colspan="4"><div class="empty">Diretório vazio.</div></td></tr>`;
      return;
    }

    tbody.innerHTML = state.ftpItems.map(item => `
      <tr>
        <td>
          <div class="row" style="gap:8px;cursor:${item.isDirectory ? 'pointer' : 'default'}" ${item.isDirectory ? `data-cd="${esc(item.fullPath)}"` : ''}>
            ${icon(item.isDirectory ? 'folder' : 'file')}
            <span style="font-weight:${item.isDirectory ? '600' : '400'};color:${item.isDirectory ? '#fff' : 'var(--text)'}">${esc(item.name)}</span>
          </div>
        </td>
        <td class="mono muted">${item.isDirectory ? 'Pasta' : formatBytes(item.size)}</td>
        <td class="mono muted">${item.modifiedUtc ? esc(item.modifiedUtc.replace('T', ' ').slice(0, 19)) : '—'}</td>
        <td>
          <div class="row" style="gap:6px">
            ${!item.isDirectory ? `<button class="btn sm" data-dl="${esc(item.fullPath)}" data-name="${esc(item.name)}">${icon('download')}</button>` : ''}
            <button class="btn sm danger" data-del="${esc(item.fullPath)}" data-dir="${item.isDirectory}" data-name="${esc(item.name)}">${icon('trash')}</button>
          </div>
        </td>
      </tr>
    `).join('');

    tbody.querySelectorAll('[data-cd]').forEach(el => {
      el.onclick = () => loadDir(el.dataset.cd);
    });

    tbody.querySelectorAll('[data-dl]').forEach(b => {
      b.onclick = async () => {
        try {
          const localPath = await callBridge('dialog:saveFile', { defaultName: b.dataset.name });
          if (!localPath) return;
          const { ip, ftpPort } = getConn();
          await callBridge('ftp:download', { ip, ftpPort, remotePath: b.dataset.dl, localPath });
          toast(`Arquivo salvo em ${localPath}`, 'ok');
        } catch (err) { toast(err.message, 'error'); }
      };
    });

    tbody.querySelectorAll('[data-del]').forEach(b => {
      b.onclick = () => {
        const isDir = b.dataset.dir === 'true';
        confirmDanger({
          title: `Deletar ${isDir ? 'pasta' : 'arquivo'} do PS4?`,
          body: `Esta ação removerá permanentemente "${b.dataset.del}" do console via FTP.`,
          confirmText: 'Deletar do PS4',
          onConfirm: async () => {
            const { ip, ftpPort } = getConn();
            const res = await callBridge('ftp:delete', { ip, ftpPort, path: b.dataset.del, isDirectory: isDir });
            toast(`Removido (${res.deletedFiles} arquivo(s), ${res.deletedDirs} pasta(s)).`, 'ok');
            await loadDir(state.ftpPath);
          }
        });
      };
    });
  };

  root.querySelector('#ftp-go').onclick = () => loadDir(root.querySelector('#ftp-path').value.trim());
  root.querySelector('#ftp-up').onclick = () => {
    const cur = (state.ftpPath || '/').replace(/\/+$/, '');
    const parent = cur.includes('/') ? cur.slice(0, cur.lastIndexOf('/')) || '/' : '/';
    loadDir(parent);
  };

  root.querySelector('#ftp-upload').onclick = async () => {
    try {
      const localPath = await callBridge('dialog:pickFile', { title: 'Escolha o arquivo local para enviar via FTP' });
      if (!localPath) return;
      const fileName = localPath.split(/[/\\]/).pop();
      const base = (state.ftpPath || '/').replace(/\/+$/, '');
      const { ip, ftpPort } = getConn();
      await callBridge('ftp:upload', { ip, ftpPort, localPath, remotePath: `${base}/${fileName}` });
      toast(`Enviado para ${base}/${fileName}`, 'ok');
      await loadDir(state.ftpPath);
    } catch (err) { toast(err.message, 'error'); }
  };

  if (state.ftpItems.length) drawFtpRows();
}

function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) { val /= 1024; idx++; }
  return `${val.toFixed(idx === 0 ? 0 : 1)} ${units[idx]}`;
}
