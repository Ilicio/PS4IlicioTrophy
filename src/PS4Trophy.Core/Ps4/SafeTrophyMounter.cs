using System.Text;
using PS4TrophyMount.Core.Models;
using PS4TrophyMount.Core.Native;
using PS4TrophyMount.Core.Services;

namespace PS4Trophy.Core.Ps4;

/// <summary>
/// Implementação segura e fiel ao fluxo do aMounterOfTrophies.exe para inicializar o stub RPC,
/// listar usuários/pastas e montar/desmontar troféus no PS4 via ps4debug.
/// Corrige o falso positivo em clienthandler (correspondência exata "(NoName)clienthandler" +
/// validação da assinatura do rpcstub em memória + fallback automático para InstallRPC).
/// </summary>
public sealed class SafeTrophyMounter : ITrophyMounter, IDisposable
{
    private const int AllocSize = 16384;
    private const string ExactStubMapName = "(NoName)clienthandler";

    private readonly IPS4DbgClient _dbg;
    private readonly List<string> _mountedPaths = new();
    private readonly Dictionary<string, (int UserId, int Handle, DateTime MountedAt)> _mountedByFolder = new(StringComparer.OrdinalIgnoreCase);

    private int _shellcorePid;
    private ulong _shellcoreStub;
    private ulong _shellcoreCustom;
    private ulong _f1;
    private ulong _f2;
    private ulong _f3;
    private ulong _f4;
    private ulong _f5;
    private ulong _f6;

    public SafeTrophyMounter(IPS4DbgClient dbgClient)
    {
        _dbg = dbgClient ?? throw new ArgumentNullException(nameof(dbgClient));
    }

    public bool IsInitialized { get; private set; }
    public int ShellCorePid => _shellcorePid;

    public event Action<string>? OnLog;
    private void Log(string message) => OnLog?.Invoke(message);

    public async Task<OperationResult> InitializeAsync(string ip, int port = PS4DbgConstants.DefaultPort)
    {
        IsInitialized = false;
        _shellcorePid = 0;
        _shellcoreStub = 0;
        _shellcoreCustom = 0;
        _mountedByFolder.Clear();

        try
        {
            if (!_dbg.IsConnected)
            {
                bool connected = await _dbg.ConnectAsync(ip, port);
                if (!connected)
                    return new OperationResult(false, $"Falha ao conectar ao PS4DBG em {ip}:{port}.");
            }

            Log("[Mounter] Localizando processo SceShellCore...");
            var processes = await _dbg.GetProcessListAsync();
            var shellcore = processes.FirstOrDefault(p =>
                string.Equals(p.Name, "SceShellCore", StringComparison.OrdinalIgnoreCase));

            if (shellcore == null)
                return new OperationResult(false, "Processo SceShellCore não encontrado no PS4.");

            _shellcorePid = shellcore.Pid;
            Log($"[Mounter] SceShellCore encontrado! PID: {_shellcorePid}");

            Log("[Mounter] Verificando mapa de memória e stub RPC no SceShellCore...");
            var maps = await _dbg.GetProcessMapsAsync(_shellcorePid);
            LogRelevantMaps(maps);

            bool reusedStub = false;
            var verifiedCandidate = await FindVerifiedStubAsync(maps);
            if (verifiedCandidate != null)
            {
                _shellcoreStub = verifiedCandidate.Start;
                reusedStub = true;
                Log($"[Mounter] Stub RPC validado e reutilizado em 0x{_shellcoreStub:X} ({verifiedCandidate.Name}, prot=0x{verifiedCandidate.Prot:X}).");
            }
            else
            {
                Log("[Mounter] Instalando stub RPC no SceShellCore via InstallRPC...");
                _shellcoreStub = await _dbg.InstallRpcAsync(_shellcorePid);
                if (_shellcoreStub == 0)
                    return new OperationResult(false, "InstallRPC retornou endereço 0x0 no SceShellCore.");

                Log($"[Mounter] Novo stub RPC instalado em 0x{_shellcoreStub:X}.");
            }

            byte[] customShit = LoadCustomShitBytes();
            await InjectCustomShitAsync(customShit);

            Log($"[Mounter] Executando inicialização das bibliotecas Sony SPRX (stub=0x{_shellcoreStub:X}, f1=0x{_f1:X})...");
            try
            {
                ulong initRet = await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f1);
                Log($"[Mounter] Sony SPRX inicializadas com sucesso! (ret=0x{initRet:X})");
            }
            catch (TimeoutException) when (reusedStub)
            {
                Log($"[Mounter] Stub reutilizado 0x{_shellcoreStub:X} não respondeu; reconectando e instalando um stub novo...");
                if (!await _dbg.ConnectAsync(ip, port))
                    return new OperationResult(false, "Falha ao reconectar ao PS4DBG após timeout do stub reutilizado.");

                if (_shellcoreCustom != 0)
                {
                    try { await _dbg.FreeMemoryAsync(_shellcorePid, _shellcoreCustom, AllocSize); } catch { }
                    _shellcoreCustom = 0;
                }

                _shellcoreStub = await _dbg.InstallRpcAsync(_shellcorePid);
                if (_shellcoreStub == 0)
                    return new OperationResult(false, "InstallRPC de recuperação retornou 0x0.");

                Log($"[Mounter] Novo stub RPC instalado em 0x{_shellcoreStub:X}; reinjetando módulo nativo...");
                await InjectCustomShitAsync(customShit);

                ulong retryRet = await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f1);
                Log($"[Mounter] Sony SPRX inicializadas após recuperação! (ret=0x{retryRet:X})");
            }

            IsInitialized = true;
            return new OperationResult(true, "Inicializado com sucesso.");
        }
        catch (Exception ex)
        {
            Log($"[Mounter] Erro na inicialização: {ex.Message}");
            return new OperationResult(false, $"Erro na inicialização do mounter: {ex.Message}");
        }
    }

    public async Task<OperationResult<IReadOnlyList<Ps4User>>> GetUsersAsync()
    {
        if (!IsInitialized)
            return new OperationResult<IReadOnlyList<Ps4User>>(false, "Mounter não inicializado.", Array.Empty<Ps4User>());

        ulong mem = 0;
        try
        {
            mem = await _dbg.AllocateMemoryAsync(_shellcorePid, AllocSize);
            ulong arg2 = mem + 16;

            // Mesmo layout do aMounterOfTrophies.MainApp.getUsersButton
            byte[] pointers = new byte[32];
            BitConverter.GetBytes(arg2 + 64).CopyTo(pointers, 0);
            BitConverter.GetBytes(arg2 + 96).CopyTo(pointers, 8);
            BitConverter.GetBytes(arg2 + 128).CopyTo(pointers, 16);
            BitConverter.GetBytes(arg2 + 160).CopyTo(pointers, 24);
            await _dbg.WriteMemoryAsync(_shellcorePid, arg2, pointers);

            await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f2, mem, arg2);
            byte[] raw = await _dbg.ReadMemoryAsync(_shellcorePid, mem, 192);

            var users = new List<Ps4User>();
            for (int i = 0; i < 4; i++)
            {
                int uid = BitConverter.ToInt32(raw, i * 4);
                if (uid == -1 || uid == 0) continue;

                string name = ReadAsciiZ(raw, 80 + i * 32, 32);
                if (string.IsNullOrWhiteSpace(name))
                    name = $"User 0x{uid:x}";

                users.Add(new Ps4User
                {
                    Id = uid,
                    Name = name
                });
            }

            Log($"[Mounter] {users.Count} usuário(s) encontrado(s) no console.");
            return new OperationResult<IReadOnlyList<Ps4User>>(true, "Usuários obtidos com sucesso.", users);
        }
        catch (Exception ex)
        {
            Log($"[Mounter] Erro ao listar usuários: {ex.Message}");
            return new OperationResult<IReadOnlyList<Ps4User>>(false, ex.Message, Array.Empty<Ps4User>());
        }
        finally
        {
            if (mem != 0)
            {
                try { await _dbg.FreeMemoryAsync(_shellcorePid, mem, AllocSize); } catch { }
            }
        }
    }

    public async Task<OperationResult<IReadOnlyList<TrophyFolder>>> GetTrophyFoldersAsync(int userId)
    {
        if (!IsInitialized)
            return new OperationResult<IReadOnlyList<TrophyFolder>>(false, "Mounter não inicializado.", Array.Empty<TrophyFolder>());

        ulong buf = 0;
        int bufSize = AllocSize;
        try
        {
            ulong count = await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f3, userId, 0UL);
            if (count == 0)
                return new OperationResult<IReadOnlyList<TrophyFolder>>(true, "Nenhuma pasta de troféu encontrada.", Array.Empty<TrophyFolder>());
            if (count > 20_000)
                return new OperationResult<IReadOnlyList<TrophyFolder>>(false, $"Contagem de pastas inválida retornada pelo PS4: {count}.", Array.Empty<TrophyFolder>());

            int neededBytes = checked((int)count * 16);
            bufSize = Math.Max(AllocSize, neededBytes);
            buf = await _dbg.AllocateMemoryAsync(_shellcorePid, bufSize);

            ulong actualCount = await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f3, userId, buf);
            if (actualCount == 0)
                return new OperationResult<IReadOnlyList<TrophyFolder>>(true, "Nenhuma pasta de troféu encontrada.", Array.Empty<TrophyFolder>());

            byte[] raw = await _dbg.ReadMemoryAsync(_shellcorePid, buf, checked((int)actualCount * 16));
            var folders = new List<TrophyFolder>();
            for (int i = 0; i < (int)actualCount; i++)
            {
                string name = ReadAsciiZ(raw, i * 16, 16).Trim();
                if (string.IsNullOrEmpty(name) || !name.StartsWith("NPWR", StringComparison.OrdinalIgnoreCase))
                    continue;

                var folder = new TrophyFolder
                {
                    Name = name,
                    UserId = userId
                };

                if (_mountedByFolder.TryGetValue(name, out var mInfo))
                {
                    folder.IsMounted = true;
                    folder.MountHandle = mInfo.Handle;
                    folder.MountedAt = mInfo.MountedAt;
                }

                folders.Add(folder);
            }

            Log($"[Mounter] {folders.Count} pasta(s) NPWR encontrada(s) para usuário 0x{userId:x}.");
            return new OperationResult<IReadOnlyList<TrophyFolder>>(true, "Pastas carregadas com sucesso.", folders);
        }
        catch (Exception ex)
        {
            Log($"[Mounter] Erro ao listar pastas de troféus: {ex.Message}");
            return new OperationResult<IReadOnlyList<TrophyFolder>>(false, ex.Message, Array.Empty<TrophyFolder>());
        }
        finally
        {
            if (buf != 0)
            {
                try { await _dbg.FreeMemoryAsync(_shellcorePid, buf, bufSize); } catch { }
            }
        }
    }

    public async Task<OperationResult<int>> MountTrophyAsync(int userId, string folderName)
    {
        if (!IsInitialized)
            return new OperationResult<int>(false, "Mounter não inicializado.", -1);

        ulong mem = 0;
        try
        {
            mem = await _dbg.AllocateMemoryAsync(_shellcorePid, AllocSize);
            await _dbg.WriteMemoryAsync(_shellcorePid, mem, Encoding.ASCII.GetBytes(folderName + "\0"));

            ulong rawRet = await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f4, userId, mem);
            int handle = unchecked((int)rawRet);
            if (handle < 0)
            {
                Log($"[Mounter] Falha ao montar {folderName}: código 0x{rawRet:X}");
                return new OperationResult<int>(false, $"sceFsMountTrophyData falhou com código 0x{rawRet:X}.", handle);
            }

            string mountPath = BuildMountPath(folderName);
            _mountedPaths.Add(mountPath);
            _mountedByFolder[folderName] = (userId, handle, DateTime.Now);
            Log($"[Mounter] Montado {folderName} -> {mountPath} (handle={handle})");
            return new OperationResult<int>(true, $"Montado com handle {handle}.", handle);
        }
        catch (Exception ex)
        {
            Log($"[Mounter] Erro ao montar {folderName}: {ex.Message}");
            return new OperationResult<int>(false, ex.Message, -1);
        }
        finally
        {
            if (mem != 0)
            {
                try { await _dbg.FreeMemoryAsync(_shellcorePid, mem, AllocSize); } catch { }
            }
        }
    }

    public async Task<OperationResult> UnmountTrophyAsync(int mountHandle, string folderName)
    {
        if (!IsInitialized)
            return new OperationResult(false, "Mounter não inicializado.");

        ulong mem = 0;
        try
        {
            int effectiveHandle = mountHandle;
            if (effectiveHandle == 0 && _mountedByFolder.TryGetValue(folderName, out var tracked))
                effectiveHandle = tracked.Handle;

            string mountPath = BuildMountPath(folderName);
            mem = await _dbg.AllocateMemoryAsync(_shellcorePid, AllocSize);
            await _dbg.WriteMemoryAsync(_shellcorePid, mem, Encoding.ASCII.GetBytes(mountPath + "\0"));

            ulong rawRet = await _dbg.CallAsync(_shellcorePid, _shellcoreStub, _f5, effectiveHandle, mem);
            int code = unchecked((int)rawRet);
            _mountedPaths.Remove(mountPath);

            if (code < 0)
            {
                Log($"[Mounter] Aviso ao desmontar {folderName} (handle={effectiveHandle}): 0x{rawRet:X}");
                return new OperationResult(false, $"sceFsUmountTrophyData retornou 0x{rawRet:X}.");
            }

            _mountedByFolder.Remove(folderName);
            Log($"[Mounter] Desmontado {folderName} (handle={effectiveHandle}).");
            return new OperationResult(true, "Desmontado com sucesso.");
        }
        catch (Exception ex)
        {
            Log($"[Mounter] Erro ao desmontar {folderName}: {ex.Message}");
            return new OperationResult(false, ex.Message);
        }
        finally
        {
            if (mem != 0)
            {
                try { await _dbg.FreeMemoryAsync(_shellcorePid, mem, AllocSize); } catch { }
            }
        }
    }

    public async Task<OperationResult<IReadOnlyList<TrophyFolder>>> MountAllAsync(int userId, IReadOnlyList<TrophyFolder> folders)
    {
        var mounted = new List<TrophyFolder>();
        foreach (var folder in folders)
        {
            if (folder.IsMounted)
            {
                mounted.Add(folder);
                continue;
            }

            var res = await MountTrophyAsync(userId, folder.Name);
            if (!res.Success)
                return new OperationResult<IReadOnlyList<TrophyFolder>>(false, res.Message, mounted);

            folder.IsMounted = true;
            folder.MountHandle = res.Data;
            folder.MountedAt = DateTime.Now;
            mounted.Add(folder);
        }

        return new OperationResult<IReadOnlyList<TrophyFolder>>(true, $"{mounted.Count} pasta(s) montada(s).", mounted);
    }

    public async Task<OperationResult> UnmountAllAsync(IReadOnlyList<TrophyFolder> mountedFolders)
    {
        var errors = new List<string>();
        foreach (var folder in mountedFolders.Where(f => f.IsMounted || _mountedByFolder.ContainsKey(f.Name)))
        {
            var res = await UnmountTrophyAsync(folder.MountHandle, folder.Name);
            if (res.Success)
            {
                folder.IsMounted = false;
                folder.MountHandle = 0;
                folder.MountedAt = null;
            }
            else
            {
                errors.Add($"{folder.Name}: {res.Message}");
            }
        }

        return errors.Count == 0
            ? new OperationResult(true, "Todas as pastas foram desmontadas.")
            : new OperationResult(false, string.Join(" | ", errors));
    }

    public void ClearTrackedMount(string folderName) => _mountedByFolder.Remove(folderName);
    public void ClearAllTrackedMounts() => _mountedByFolder.Clear();

    private async Task<MemoryMapEntry?> FindVerifiedStubAsync(IReadOnlyList<MemoryMapEntry> maps)
    {
        // aMounterOfTrophies.exe usa busca exata por "(NoName)clienthandler" (contains = false).
        // Além disso, validamos proteção executável e presença da assinatura do stub ("RSTB"/"libkernel")
        // antes de reutilizar, para nunca chamar um endereço que seja outro clienthandler.
        foreach (var entry in maps)
        {
            if (!string.Equals(entry.Name, ExactStubMapName, StringComparison.Ordinal))
                continue;

            bool isExecutable = (entry.Prot & 0x4) != 0;
            bool hasPageSize = entry.End > entry.Start && (entry.End - entry.Start) >= AllocSize;
            if (!isExecutable || !hasPageSize)
            {
                Log($"[Mounter] Ignorando '{entry.Name}' em 0x{entry.Start:X}: prot=0x{entry.Prot:X}, size=0x{(entry.End - entry.Start):X}.");
                continue;
            }

            try
            {
                byte[] probe = await _dbg.ReadMemoryAsync(_shellcorePid, entry.Start, 256);
                string ascii = Encoding.ASCII.GetString(probe);
                bool looksLikeRpcStub = ascii.Contains("RSTB", StringComparison.Ordinal) ||
                                        ascii.Contains("libkernel", StringComparison.Ordinal);
                if (looksLikeRpcStub)
                    return entry;

                Log($"[Mounter] Entrada '{entry.Name}' em 0x{entry.Start:X} não contém assinatura de stub RPC; será ignorada.");
            }
            catch (Exception ex)
            {
                Log($"[Mounter] Não foi possível inspecionar '{entry.Name}' em 0x{entry.Start:X}: {ex.Message}");
            }
        }

        return null;
    }

    private async Task InjectCustomShitAsync(byte[] customShit)
    {
        Log("[Mounter] Alocando memória para o payload nativo de troféus (16 KB)...");
        _shellcoreCustom = await _dbg.AllocateMemoryAsync(_shellcorePid, AllocSize);
        Log($"[Mounter] Memória alocada em 0x{_shellcoreCustom:X}");

        Log("[Mounter] Injetando código de montagem de troféus (custom_shit)...");
        await _dbg.WriteMemoryAsync(_shellcorePid, _shellcoreCustom, customShit);

        Log("[Mounter] Resolvendo ponteiros de funções nativas...");
        byte[] offsets = await _dbg.ReadMemoryAsync(_shellcorePid, _shellcoreCustom, 48);
        if (offsets.Length < 48)
            throw new InvalidOperationException($"Leitura dos ponteiros custom_shit retornou {offsets.Length} bytes (esperado 48).");

        _f1 = _shellcoreCustom + BitConverter.ToUInt64(offsets, 0);
        _f2 = _shellcoreCustom + BitConverter.ToUInt64(offsets, 8);
        _f3 = _shellcoreCustom + BitConverter.ToUInt64(offsets, 16);
        _f4 = _shellcoreCustom + BitConverter.ToUInt64(offsets, 24);
        _f5 = _shellcoreCustom + BitConverter.ToUInt64(offsets, 32);
        _f6 = _shellcoreCustom + BitConverter.ToUInt64(offsets, 40);

        Log($"[Mounter] Funções mapeadas: f1(Init)=0x{_f1:X}, f2(Users)=0x{_f2:X}, f3(Dirs)=0x{_f3:X}, f4(Mount)=0x{_f4:X}, f5(Umount)=0x{_f5:X}");
    }

    private void LogRelevantMaps(IReadOnlyList<MemoryMapEntry> maps)
    {
        var relevant = maps
            .Where(m =>
                m.Name.Contains("clienthandler", StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains("rpc", StringComparison.OrdinalIgnoreCase) ||
                m.Start < 0x40000)
            .Take(8)
            .Select(m => $"{m.Name}[0x{m.Start:X}-0x{m.End:X},prot=0x{m.Prot:X}]")
            .ToArray();

        if (relevant.Length > 0)
            Log($"[Mounter] Mapas relevantes ({maps.Count} total): {string.Join("; ", relevant)}");
    }

    private static byte[] LoadCustomShitBytes()
    {
        var asm = typeof(TrophyMounter).Assembly;
        using var stream = asm.GetManifestResourceStream("PS4TrophyMount.Core.Resources.custom_shit.bin")
            ?? throw new InvalidOperationException("Recurso custom_shit.bin não encontrado em PS4TrophyMount.Core.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string BuildMountPath(string folderName)
    {
        if (folderName.StartsWith('/'))
            return folderName.EndsWith('/') ? folderName : folderName + "/";
        return $"/mnt/pfs/../{folderName}/";
    }

    private static string ReadAsciiZ(byte[] buffer, int offset, int maxLength)
    {
        int len = 0;
        while (len < maxLength && offset + len < buffer.Length && buffer[offset + len] != 0)
            len++;
        return Encoding.ASCII.GetString(buffer, offset, len);
    }

    public void Dispose()
    {
        IsInitialized = false;
        _mountedPaths.Clear();
        _mountedByFolder.Clear();
        GC.SuppressFinalize(this);
    }
}
