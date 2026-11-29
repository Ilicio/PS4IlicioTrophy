using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Services;
using PS4TrophyMount.Core.Models;
using PS4TrophyMount.Core.Native;
using PS4TrophyMount.Core.Services;

namespace PS4Trophy.Core.Ps4;

public sealed record Ps4ConnectionConfig(
    string Ip,
    int DbgPort = PS4DbgConstants.DefaultPort,
    int FtpPort = PS4DbgConstants.DefaultFtpPort,
    int BinLoaderPort = PS4DbgConstants.DefaultBinLoaderPort,
    string? FtpUsername = null,
    string? FtpPassword = null,
    bool SendPayloadFirst = false);

public sealed record Ps4UserInfo(
    int Id,
    string HexId,
    string Name,
    string? DetectedAccountIdHex);

/// <summary>
/// Orquestra conexão persistente com o PS4 via PS4TrophyMount.Core (PS4DBG + Mount/Unmount)
/// e FTP (cache de trophy_local.db, download/upload de .DATs e capas ICON0.PNG).
/// </summary>
public sealed class Ps4SessionManager : IDisposable
{
    private readonly TrophyWorkflowManager _workflow;
    private readonly IPS4DbgClient _dbgClient;
    private readonly ITrophyMounter _mounter;
    private readonly Ps4FtpBrowserService _ftpBrowser;
    private readonly TrophyLocalDbReader _dbReader;
    private readonly SemaphoreSlim _ps4Gate = new(1, 1);

    private readonly Dictionary<string, GameMetadataBundle> _cachedPs4Metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int UserId, int Handle, DateTime MountedAt)> _mountedByNpwr = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConnected { get; private set; }
    public Ps4ConnectionConfig? CurrentConfig { get; private set; }
    public IReadOnlyDictionary<string, GameMetadataBundle> CachedPs4Metadata => _cachedPs4Metadata;
    public Ps4FtpBrowserService FtpBrowser => _ftpBrowser;
    public TrophyLocalDbReader DbReader => _dbReader;

    public event Action<string>? OnLog;

    public Ps4SessionManager(
        Ps4FtpBrowserService? ftpBrowser = null,
        TrophyLocalDbReader? dbReader = null,
        IPS4DbgClient? dbgClient = null,
        ITrophyMounter? mounter = null)
    {
        _dbgClient = dbgClient ?? new SafePs4DbgClient();
        _mounter = mounter ?? new SafeTrophyMounter(_dbgClient);
        _workflow = new TrophyWorkflowManager(_mounter, new Ps4FtpClient());
        _ftpBrowser = ftpBrowser ?? new Ps4FtpBrowserService();
        _dbReader = dbReader ?? new TrophyLocalDbReader();

        _workflow.OnLog += msg => OnLog?.Invoke(msg);
        _ftpBrowser.OnLog += msg => OnLog?.Invoke(msg);
    }

    public async Task<OperationResult> SendPayloadAsync(string ip, int binLoaderPort = PS4DbgConstants.DefaultBinLoaderPort, CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            OnLog?.Invoke($"[BinLoader] Enviando payload ps4debug.bin para {ip}:{binLoaderPort}...");
            bool sent = await _dbgClient.SendPayloadAsync(ip.Trim(), binLoaderPort);
            return sent
                ? new OperationResult(true, "Payload ps4debug enviado! Aguarde 2 segundos e clique em Conectar.")
                : new OperationResult(false, $"Falha ao enviar payload para {ip}:{binLoaderPort}. Verifique se o GoldHEN BinLoader está ativo.");
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult> ConnectAsync(Ps4ConnectionConfig config, CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            if (config.SendPayloadFirst)
            {
                OnLog?.Invoke($"[BinLoader] Enviando payload ps4debug.bin para {config.Ip}:{config.BinLoaderPort}...");
                bool sent = await _dbgClient.SendPayloadAsync(config.Ip, config.BinLoaderPort);
                if (!sent)
                {
                    return new OperationResult(false, $"Falha ao enviar ps4debug.bin para {config.Ip}:{config.BinLoaderPort}.");
                }
                await Task.Delay(1000, ct);
            }

            var res = await _workflow.ConnectAndInitializeAsync(config.Ip, config.DbgPort, config.FtpPort);
            if (!res.Success)
            {
                _dbgClient.Disconnect();
                IsConnected = false;
                return res;
            }

            CurrentConfig = config;
            IsConnected = true;
            return res;
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public void Disconnect()
    {
        _dbgClient.Disconnect();
        IsConnected = false;
        CurrentConfig = null;
        _cachedPs4Metadata.Clear();
        _mountedByNpwr.Clear();
        (_mounter as SafeTrophyMounter)?.ClearAllTrackedMounts();
    }

    public async Task<OperationResult<IReadOnlyList<Ps4UserInfo>>> GetUsersAsync(CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            var res = await _workflow.GetUsersAsync();
            if (!res.Success || res.Data == null)
                return new OperationResult<IReadOnlyList<Ps4UserInfo>>(false, res.Message);

            var list = res.Data
                .Select(u => new Ps4UserInfo(u.Id, u.Id.ToString("x8"), u.Name, null))
                .ToList();

            return new OperationResult<IReadOnlyList<Ps4UserInfo>>(true, res.Message, list);
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult<IReadOnlyList<TrophyFolder>>> GetUserTrophyFoldersAsync(
        int userId,
        string sessionCacheDir,
        CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            var res = await _mounter.GetTrophyFoldersAsync(userId);
            if (!res.Success || res.Data == null)
                return res;

            var npwrOnly = res.Data
                .Where(f => f.Name.StartsWith("NPWR", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var (ftpOk, activeMnt) = await TryListMntActiveNpwrsAsync(ct);

            foreach (var folder in npwrOnly)
            {
                if (_cachedPs4Metadata.TryGetValue(folder.Name, out var meta))
                    folder.GameTitle = meta.GameTitle;

                if (ftpOk)
                {
                    if (activeMnt.Contains(folder.Name))
                    {
                        folder.IsMounted = true;
                        if (_mountedByNpwr.TryGetValue(folder.Name, out var tr))
                        {
                            folder.MountHandle = tr.Handle;
                            folder.MountedAt = tr.MountedAt;
                        }
                        else
                        {
                            folder.MountedAt ??= DateTime.Now;
                        }
                    }
                    else
                    {
                        folder.IsMounted = false;
                        folder.MountHandle = 0;
                        folder.MountedAt = null;
                        _mountedByNpwr.Remove(folder.Name);
                        (_mounter as SafeTrophyMounter)?.ClearTrackedMount(folder.Name);
                    }
                }
                else if (_mountedByNpwr.TryGetValue(folder.Name, out var tracked))
                {
                    folder.IsMounted = true;
                    folder.MountHandle = tracked.Handle;
                    folder.MountedAt = tracked.MountedAt;
                }
            }

            return new OperationResult<IReadOnlyList<TrophyFolder>>(true, res.Message, npwrOnly);
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    /// <summary>
    /// Carrega metadados do trophy_local.db, Account ID e capas/títulos faltantes via /user/trophy/conf/{NPWR}/TROPHY.TRP
    /// em 2º plano via FTP sem travar a conexão inicial.
    /// </summary>
    public async Task<(Dictionary<int, string> accountIdsByUser, Dictionary<string, string> gameTitlesByNpwr, Dictionary<string, string> coverUrlsByNpwr, List<GameMetadataBundle> discoveredBundles)> EnrichUserMetadataViaFtpAsync(
        IEnumerable<Ps4UserInfo> users,
        int activeUserId,
        string sessionCacheDir,
        IEnumerable<string>? targetNpwrs = null,
        string? coversDir = null,
        string? tempConfDir = null,
        string? masterDbPath = null,
        CancellationToken ct = default)
    {
        var accountIds = new Dictionary<int, string>();
        var gameTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var coverUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var discoveredBundles = new List<GameMetadataBundle>();
        if (CurrentConfig == null) return (accountIds, gameTitles, coverUrls, discoveredBundles);

        try
        {
            if (!string.IsNullOrWhiteSpace(masterDbPath) && File.Exists(masterDbPath))
            {
                foreach (var kv in _dbReader.ReadAllGamesFromDb(masterDbPath))
                {
                    _cachedPs4Metadata.TryAdd(kv.Key, kv.Value);
                    gameTitles.TryAdd(kv.Key, kv.Value.GameTitle);
                }
            }

            string activeHex = activeUserId.ToString("x8");
            string localDbCache = Path.Combine(sessionCacheDir, $"trophy_local_{activeHex}.db");
            bool gotDb = await _ftpBrowser.TryDownloadFileAsync(
                CurrentConfig.Ip,
                CurrentConfig.FtpPort,
                CurrentConfig.FtpUsername,
                CurrentConfig.FtpPassword,
                $"/user/home/{activeHex}/trophy/db/trophy_local.db",
                localDbCache,
                ct);

            if (gotDb)
            {
                var parsed = _dbReader.ReadAllGamesFromDb(localDbCache);
                foreach (var kv in parsed)
                {
                    _cachedPs4Metadata[kv.Key] = kv.Value;
                    gameTitles[kv.Key] = kv.Value.GameTitle;
                    discoveredBundles.Add(kv.Value);
                }
            }

            foreach (var u in users)
            {
                string? acc = await _ftpBrowser.TryReadPs4UserAccountIdHexAsync(
                    CurrentConfig.Ip,
                    CurrentConfig.FtpPort,
                    CurrentConfig.FtpUsername,
                    CurrentConfig.FtpPassword,
                    u.HexId,
                    ct);
                if (!string.IsNullOrWhiteSpace(acc))
                    accountIds[u.Id] = acc;
            }

            if (targetNpwrs != null && !string.IsNullOrWhiteSpace(coversDir) && !string.IsNullOrWhiteSpace(tempConfDir))
            {
                Directory.CreateDirectory(coversDir);
                foreach (string npwr in targetNpwrs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (ct.IsCancellationRequested) break;
                    string pngPath = Path.Combine(coversDir, $"{npwr}.png");
                    bool hasCover = File.Exists(pngPath) ||
                                    File.Exists(Path.Combine(coversDir, $"{npwr}.jpg")) ||
                                    File.Exists(Path.Combine(coversDir, $"{npwr}.jpeg"));
                    bool hasTitle = gameTitles.TryGetValue(npwr, out var known) &&
                                    !string.IsNullOrWhiteSpace(known) &&
                                    !known.Equals(npwr, StringComparison.OrdinalIgnoreCase);

                    if (!hasCover || !hasTitle)
                    {
                        var (coverPath, sfmMeta) = await TryFetchConfAssetsFromPs4Async(
                            activeUserId, npwr, coversDir, tempConfDir, ct);
                        if (!string.IsNullOrEmpty(coverPath) && File.Exists(coverPath))
                        {
                            coverUrls[npwr] = $"https://cover.ps4trophy.local/{Uri.EscapeDataString(npwr)}?v={DateTime.UtcNow.Ticks}";
                        }
                        if (sfmMeta != null)
                        {
                            gameTitles[npwr] = sfmMeta.GameTitle;
                            discoveredBundles.Add(sfmMeta);
                        }
                    }
                    else
                    {
                        coverUrls[npwr] = $"https://cover.ps4trophy.local/{Uri.EscapeDataString(npwr)}";
                    }
                }
            }
        }
        catch { }

        return (accountIds, gameTitles, coverUrls, discoveredBundles);
    }

    public async Task<OperationResult<int>> MountFolderAsync(int userId, string npwrId, CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            var res = await _mounter.MountTrophyAsync(userId, npwrId);
            if (res.Success)
                _mountedByNpwr[npwrId] = (userId, res.Data, DateTime.Now);
            return res;
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult> UnmountFolderAsync(int mountHandle, string npwrId, CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            int effectiveHandle = _mountedByNpwr.TryGetValue(npwrId, out var tr) ? tr.Handle : mountHandle;
            var res = await _mounter.UnmountTrophyAsync(effectiveHandle, npwrId);
            if (!res.Success)
            {
                // custom_shit f5 retorna resultado de rmdir (-1 se ainda houver Race/EPERM),
                // mesmo quando sceFsUmountTrophyData já desmontou a pasta. Conferimos /mnt via FTP.
                var (ftpOk, activeMnt) = await TryListMntActiveNpwrsAsync(ct);
                if (ftpOk && !activeMnt.Contains(npwrId))
                    res = new OperationResult(true, "Desmontado com sucesso (confirmado em /mnt).");
            }

            if (res.Success)
            {
                _mountedByNpwr.Remove(npwrId);
                (_mounter as SafeTrophyMounter)?.ClearTrackedMount(npwrId);
            }
            return res;
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult<TrophyEditSession>> PrepareTrophyForEditAsync(
        int userId,
        string npwrId,
        string localTargetDir,
        bool isAlreadyMounted = false,
        int existingHandle = 0,
        CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            if (CurrentConfig == null)
                return new OperationResult<TrophyEditSession>(false, "PS4 não conectado.");

            var (ftpOk, activeMnt) = await TryListMntActiveNpwrsAsync(ct);
            bool alreadyMounted = isAlreadyMounted ||
                                  _mountedByNpwr.ContainsKey(npwrId) ||
                                  (ftpOk && activeMnt.Contains(npwrId));

            int handle = _mountedByNpwr.TryGetValue(npwrId, out var tracked) ? tracked.Handle : existingHandle;
            if (!alreadyMounted)
            {
                var mountRes = await _mounter.MountTrophyAsync(userId, npwrId);
                if (!mountRes.Success)
                    return new OperationResult<TrophyEditSession>(false, mountRes.Message);

                handle = mountRes.Data;
                _mountedByNpwr[npwrId] = (userId, handle, DateTime.Now);
            }

            Directory.CreateDirectory(localTargetDir);
            string localTitle = Path.Combine(localTargetDir, "TRPTITLE.DAT");
            string localTrans = Path.Combine(localTargetDir, "TRPTRANS.DAT");

            await _ftpBrowser.DownloadFileAsync(
                CurrentConfig.Ip, CurrentConfig.FtpPort, CurrentConfig.FtpUsername, CurrentConfig.FtpPassword,
                $"/mnt/{npwrId}/TRPTITLE.DAT", localTitle, ct);
            await _ftpBrowser.DownloadFileAsync(
                CurrentConfig.Ip, CurrentConfig.FtpPort, CurrentConfig.FtpUsername, CurrentConfig.FtpPassword,
                $"/mnt/{npwrId}/TRPTRANS.DAT", localTrans, ct);

            var folder = new TrophyFolder
            {
                Name = npwrId,
                UserId = userId,
                IsMounted = true,
                MountHandle = handle,
                MountedAt = DateTime.Now
            };

            var session = new TrophyEditSession(
                folder,
                localTargetDir,
                new[] { localTitle, localTrans });

            return new OperationResult<TrophyEditSession>(true, "Arquivos baixados para edição.", session);
        }
        catch (Exception ex)
        {
            return new OperationResult<TrophyEditSession>(false, ex.Message);
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult> FinishTrophyEditAsync(
        TrophyFolder folder,
        string localSourceDir,
        CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            if (CurrentConfig == null)
                return new OperationResult(false, "PS4 não conectado.");

            string localTitle = Path.Combine(localSourceDir, "TRPTITLE.DAT");
            string localTrans = Path.Combine(localSourceDir, "TRPTRANS.DAT");

            await _ftpBrowser.UploadFileAsync(
                CurrentConfig.Ip, CurrentConfig.FtpPort, CurrentConfig.FtpUsername, CurrentConfig.FtpPassword,
                localTitle, $"/mnt/{folder.Name}/TRPTITLE.DAT", ct);
            await _ftpBrowser.UploadFileAsync(
                CurrentConfig.Ip, CurrentConfig.FtpPort, CurrentConfig.FtpUsername, CurrentConfig.FtpPassword,
                localTrans, $"/mnt/{folder.Name}/TRPTRANS.DAT", ct);

            int effectiveHandle = _mountedByNpwr.TryGetValue(folder.Name, out var tr) ? tr.Handle : folder.MountHandle;
            var umount = await _mounter.UnmountTrophyAsync(effectiveHandle, folder.Name);
            if (!umount.Success)
            {
                var (ftpOk, activeMnt) = await TryListMntActiveNpwrsAsync(ct);
                if (ftpOk && !activeMnt.Contains(folder.Name))
                    umount = new OperationResult(true, "Desmontado e re-criptografado com sucesso.");
            }

            if (umount.Success)
            {
                folder.IsMounted = false;
                folder.MountHandle = 0;
                folder.MountedAt = null;
                _mountedByNpwr.Remove(folder.Name);
                (_mounter as SafeTrophyMounter)?.ClearTrackedMount(folder.Name);
            }

            return umount;
        }
        catch (Exception ex)
        {
            return new OperationResult(false, ex.Message);
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult<IReadOnlyList<TrophyFolder>>> MountAllAsync(int userId, IReadOnlyList<TrophyFolder> folders, CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            var (ftpOk, activeMnt) = await TryListMntActiveNpwrsAsync(ct);
            var mounted = new List<TrophyFolder>();
            var errors = new List<string>();

            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                if (folder.IsMounted || (ftpOk && activeMnt.Contains(folder.Name)))
                {
                    folder.IsMounted = true;
                    if (_mountedByNpwr.TryGetValue(folder.Name, out var tr))
                    {
                        folder.MountHandle = tr.Handle;
                        folder.MountedAt = tr.MountedAt;
                    }
                    mounted.Add(folder);
                    continue;
                }

                var res = await _mounter.MountTrophyAsync(userId, folder.Name);
                if (res.Success)
                {
                    folder.IsMounted = true;
                    folder.MountHandle = res.Data;
                    folder.MountedAt = DateTime.Now;
                    _mountedByNpwr[folder.Name] = (userId, res.Data, folder.MountedAt.Value);
                    mounted.Add(folder);
                }
                else
                {
                    errors.Add($"{folder.Name}: {res.Message}");
                }
            }

            string msg = errors.Count == 0
                ? $"{mounted.Count} pasta(s) montada(s) em /mnt."
                : $"{mounted.Count} montada(s), {errors.Count} erro(s): {string.Join(" | ", errors.Take(3))}";
            return new OperationResult<IReadOnlyList<TrophyFolder>>(errors.Count == 0, msg, mounted);
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    public async Task<OperationResult> UnmountAllAsync(IReadOnlyList<TrophyFolder> folders, CancellationToken ct = default)
    {
        await _ps4Gate.WaitAsync(ct);
        try
        {
            var (ftpOk, activeMnt) = await TryListMntActiveNpwrsAsync(ct);
            var targets = new Dictionary<string, TrophyFolder>(StringComparer.OrdinalIgnoreCase);

            foreach (var f in folders)
            {
                if (f.IsMounted || _mountedByNpwr.ContainsKey(f.Name) || (ftpOk && activeMnt.Contains(f.Name)))
                    targets[f.Name] = f;
            }

            foreach (var kv in _mountedByNpwr)
            {
                targets.TryAdd(kv.Key, new TrophyFolder { Name = kv.Key, UserId = kv.Value.UserId, IsMounted = true, MountHandle = kv.Value.Handle });
            }

            if (ftpOk)
            {
                foreach (string mntName in activeMnt)
                    targets.TryAdd(mntName, new TrophyFolder { Name = mntName, IsMounted = true, MountHandle = 0 });
            }

            if (targets.Count == 0)
                return new OperationResult(true, "Nenhuma pasta montada encontrada no PS4.");

            int unmounted = 0;
            var pendingCheck = new List<TrophyFolder>();

            foreach (var folder in targets.Values)
            {
                ct.ThrowIfCancellationRequested();
                int effectiveHandle = _mountedByNpwr.TryGetValue(folder.Name, out var tracked)
                    ? tracked.Handle
                    : folder.MountHandle;

                var res = await _mounter.UnmountTrophyAsync(effectiveHandle, folder.Name);
                if (res.Success)
                {
                    folder.IsMounted = false;
                    folder.MountHandle = 0;
                    folder.MountedAt = null;
                    _mountedByNpwr.Remove(folder.Name);
                    (_mounter as SafeTrophyMounter)?.ClearTrackedMount(folder.Name);
                    unmounted++;
                }
                else
                {
                    pendingCheck.Add(folder);
                }
            }

            var errors = new List<string>();
            if (pendingCheck.Count > 0)
            {
                var (ftpAfterOk, afterMnt) = await TryListMntActiveNpwrsAsync(ct);
                foreach (var folder in pendingCheck)
                {
                    if (ftpAfterOk && !afterMnt.Contains(folder.Name))
                    {
                        folder.IsMounted = false;
                        folder.MountHandle = 0;
                        folder.MountedAt = null;
                        _mountedByNpwr.Remove(folder.Name);
                        (_mounter as SafeTrophyMounter)?.ClearTrackedMount(folder.Name);
                        unmounted++;
                    }
                    else
                    {
                        errors.Add(folder.Name);
                    }
                }
            }

            if (errors.Count == 0)
                return new OperationResult(true, $"{unmounted} pasta(s) desmontada(s) com sucesso.");

            return new OperationResult(false, $"{unmounted} desmontada(s); falha em {errors.Count} pasta(s): {string.Join(", ", errors.Take(5))}");
        }
        finally
        {
            _ps4Gate.Release();
        }
    }

    private async Task<(bool ftpOk, HashSet<string> activeNpwrs)> TryListMntActiveNpwrsAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (CurrentConfig == null) return (false, set);

        try
        {
            var items = await _ftpBrowser.ListDirectoryAsync(
                CurrentConfig.Ip,
                CurrentConfig.FtpPort,
                CurrentConfig.FtpUsername,
                CurrentConfig.FtpPassword,
                "/mnt",
                ct);

            foreach (var entry in items)
            {
                if (entry.Name.StartsWith("NPWR", StringComparison.OrdinalIgnoreCase))
                    set.Add(entry.Name);
            }

            return (true, set);
        }
        catch
        {
            return (false, set);
        }
    }

    /// <summary>
    /// Tenta obter capa (ICON0.PNG) e metadados (TROPHY.TRP / TROPCONF.SFM) do PS4:
    /// prioriza /user/trophy/conf/{npwr}/TROPHY.TRP e faz fallback para /user/home/{uid}/trophy/conf/{npwr}/.
    /// </summary>
    public async Task<(string? coverPath, GameMetadataBundle? sfmMeta)> TryFetchConfAssetsFromPs4Async(
        int userId,
        string npwrId,
        string coversDir,
        string tempConfDir,
        CancellationToken ct = default)
    {
        if (CurrentConfig == null) return (null, null);

        string userHex = userId.ToString("x8");
        string sharedConf = $"/user/trophy/conf/{npwrId}";
        string userConf = $"/user/home/{userHex}/trophy/conf/{npwrId}";
        string coverDest = Path.Combine(coversDir, $"{npwrId}.png");
        string localTempDir = Path.Combine(tempConfDir, npwrId);
        Directory.CreateDirectory(localTempDir);

        GameMetadataBundle? sfmMeta = null;
        string trpDest = Path.Combine(localTempDir, "TROPHY.TRP");

        if (await _ftpBrowser.TryDownloadFileAsync(
                CurrentConfig.Ip,
                CurrentConfig.FtpPort,
                CurrentConfig.FtpUsername,
                CurrentConfig.FtpPassword,
                $"{sharedConf}/TROPHY.TRP",
                trpDest,
                ct))
        {
            if (!File.Exists(coverDest))
            {
                byte[]? iconBytes = TrpArchiveReader.ExtractIconBytes(trpDest);
                if (iconBytes is { Length: > 0 })
                {
                    Directory.CreateDirectory(coversDir);
                    await File.WriteAllBytesAsync(coverDest, iconBytes, ct);
                }
            }

            sfmMeta = TrpArchiveReader.ExtractMetadata(trpDest, _dbReader, npwrId);
        }

        if (!File.Exists(coverDest))
        {
            foreach (string remoteDir in new[] { sharedConf, userConf })
            {
                if (await _ftpBrowser.TryDownloadFileAsync(
                        CurrentConfig.Ip,
                        CurrentConfig.FtpPort,
                        CurrentConfig.FtpUsername,
                        CurrentConfig.FtpPassword,
                        $"{remoteDir}/ICON0.PNG",
                        coverDest,
                        ct))
                    break;
            }
        }

        if (sfmMeta == null)
        {
            string sfmDest = Path.Combine(localTempDir, "TROPCONF.SFM");
            foreach (string remoteDir in new[] { sharedConf, userConf })
            {
                if (await _ftpBrowser.TryDownloadFileAsync(
                        CurrentConfig.Ip,
                        CurrentConfig.FtpPort,
                        CurrentConfig.FtpUsername,
                        CurrentConfig.FtpPassword,
                        $"{remoteDir}/TROPCONF.SFM",
                        sfmDest,
                        ct))
                {
                    sfmMeta = _dbReader.TryReadFromTropConfSfm(sfmDest, npwrId);
                    if (sfmMeta != null) break;
                }
            }
        }

        if (sfmMeta != null)
            _cachedPs4Metadata[npwrId] = sfmMeta;

        string? finalCover = File.Exists(coverDest) ? coverDest : null;
        return (finalCover, sfmMeta);
    }

    public static string? ExtractAccountIdFromLocalDat(string transDatPath)
    {
        if (!File.Exists(transDatPath)) return null;
        try
        {
            var doc = TrophyBinaryDocument.LoadFromBytes(
                CreateMinimalTitleStub() ?? File.ReadAllBytes(transDatPath),
                File.ReadAllBytes(transDatPath));
            return doc.AccountIdHex;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? CreateMinimalTitleStub() => null;

    public void Dispose()
    {
        (_mounter as IDisposable)?.Dispose();
        (_dbgClient as IDisposable)?.Dispose();
        _ps4Gate.Dispose();
        GC.SuppressFinalize(this);
    }
}
