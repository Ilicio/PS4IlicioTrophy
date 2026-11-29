using System.Text.Json;
using System.Text.Json.Serialization;
using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Models;
using PS4Trophy.Core.Ps4;
using PS4Trophy.Core.Services;
using PS4Trophy.Data;
using PS4Trophy.Web;
using PS4TrophyMount.Core.Models;

namespace PS4Trophy.App.Bridge;

/// <summary>
/// Ponte JSON centralizada entre a interface HTML/JS no WebView2 e os serviços de domínio, banco e PS4.
/// </summary>
public sealed class WebBridge : IDisposable
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _appDataRoot;
    private readonly AppDbContext _db;
    private readonly PortfolioRepository _portfolioRepo;
    private readonly PsnProfileRepository _psnRepo;
    private readonly ConfigRepositories _configRepo;
    private readonly MasterDbService _masterDb;
    private readonly TrophyEditorService _editorService;
    private readonly TrophyMatchingService _matchingService;
    private readonly TrophyLocalDbReader _localDbReader;
    private readonly BackupService _backupService;
    private readonly Ps4FtpBrowserService _ftpService;
    private readonly Ps4SessionManager _ps4Session;
    private readonly Ps4PortfolioSyncService _ps4Sync;
    private readonly PsnProfilesClient _psnClient;
    private readonly BackgroundJobQueue _jobQueue;

    private Form? _uiOwner;
    private Action<string, object>? _pushEvent;
    private Func<string, Task<(string? html, string finalUrl)>>? _interactiveBrowser;

    // Sessão ativa do Editor
    private TrophyBinaryDocument? _activeDoc;
    private string _activeSourceMode = "none"; // "portfolio", "ps4", "folder"
    private string _activeLocalDir = string.Empty;
    private string _activeGameTitle = string.Empty;
    private string? _activeCoverPath;
    private TrophyFolder? _activePs4Folder;
    private int _activePs4UserId;
    private IReadOnlyList<TrophyFolder> _lastPs4Folders = Array.Empty<TrophyFolder>();
    private readonly object _logFileLock = new();

    public WebBridge(string appDataRoot)
    {
        _appDataRoot = appDataRoot;
        _db = new AppDbContext(Path.Combine(appDataRoot, "ps4_trophy_studio.db"));
        _db.InitializeSchema();

        _localDbReader = new TrophyLocalDbReader();
        _portfolioRepo = new PortfolioRepository(_db, _localDbReader);
        _psnRepo = new PsnProfileRepository(_db);
        _configRepo = new ConfigRepositories(_db);
        _masterDb = new MasterDbService(_localDbReader);
        _matchingService = new TrophyMatchingService();
        _editorService = new TrophyEditorService(_matchingService);
        _backupService = new BackupService();
        _ftpService = new Ps4FtpBrowserService();
        _ps4Session = new Ps4SessionManager(_ftpService, _localDbReader);
        _ps4Sync = new Ps4PortfolioSyncService(_ps4Session);
        _psnClient = new PsnProfilesClient();
        _jobQueue = new BackgroundJobQueue();

        _ps4Session.OnLog += EmitAndPersistLog;
        _ftpService.OnLog += EmitAndPersistLog;
        _jobQueue.OnJobUpdated += snap => _pushEvent?.Invoke("jobUpdate", snap);
    }

    private void EmitAndPersistLog(string message)
    {
        _pushEvent?.Invoke("log", new { message });
        try
        {
            var settings = _configRepo.GetSettings(_appDataRoot);
            string logsDir = string.IsNullOrWhiteSpace(settings.LogsDir)
                ? Path.Combine(_appDataRoot, "logs")
                : settings.LogsDir;
            Directory.CreateDirectory(logsDir);
            string logFile = Path.Combine(logsDir, $"ps4trophy_{DateTime.Now:yyyy-MM-dd}.log");
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
            lock (_logFileLock)
            {
                File.AppendAllText(logFile, line);
            }
        }
        catch { }
    }

    public void AttachUiContext(
        Form owner,
        Action<string, object> pushEvent,
        Func<string, Task<(string? html, string finalUrl)>> interactiveBrowser)
    {
        _uiOwner = owner;
        _pushEvent = pushEvent;
        _interactiveBrowser = interactiveBrowser;
    }

    public string? ResolveCoverFilePath(string npwrId)
    {
        if (string.IsNullOrWhiteSpace(npwrId)) return null;
        if (_activeDoc != null &&
            _activeDoc.NpwrId.Equals(npwrId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(_activeCoverPath))
        {
            if (_activeCoverPath.StartsWith("trp://", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(_activeCoverPath[6..])) return _activeCoverPath;
            }
            else if (File.Exists(_activeCoverPath))
            {
                return _activeCoverPath;
            }
        }

        var settings = _configRepo.GetSettings(_appDataRoot);
        var candidates = new List<string>(4);

        if (!string.IsNullOrWhiteSpace(settings.CoversDir) && Directory.Exists(settings.CoversDir))
        {
            foreach (string ext in new[] { ".png", ".jpg", ".jpeg" })
            {
                string p = Path.Combine(settings.CoversDir, npwrId + ext);
                if (File.Exists(p)) candidates.Add(p);
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.PortfolioRootDir))
        {
            foreach (string subDir in new[]
            {
                Path.Combine(settings.PortfolioRootDir, npwrId),
                Path.Combine(settings.PortfolioRootDir, "conf", npwrId)
            })
            {
                if (!Directory.Exists(subDir)) continue;
                foreach (string fileName in new[] { "ICON0.PNG", "ICON0.JPG", "ICON0.JPEG", "cover.png", "cover.jpg" })
                {
                    string p = Path.Combine(subDir, fileName);
                    if (File.Exists(p))
                    {
                        candidates.Add(p);
                        break;
                    }
                }
            }

            if (candidates.Count > 0)
                return candidates.OrderByDescending(File.GetLastWriteTimeUtc).First();

            string trpConf = Path.Combine(settings.PortfolioRootDir, "conf", npwrId, "TROPHY.TRP");
            if (File.Exists(trpConf)) return $"trp://{trpConf}";
        }
        else if (candidates.Count > 0)
        {
            return candidates.OrderByDescending(File.GetLastWriteTimeUtc).First();
        }

        return null;
    }

    public (Stream? stream, string mime) OpenCoverStream(string npwrId)
    {
        if (npwrId.StartsWith("avatar__", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(npwrId[8..]);
            if (string.IsNullOrWhiteSpace(fileName))
                return (null, "image/png");
            string avatarFile = Path.Combine(_appDataRoot, "avatars", fileName);
            if (!File.Exists(avatarFile))
                return (null, "image/png");
            return (File.OpenRead(avatarFile), ResolveImageMime(avatarFile));
        }

        string? resolved = ResolveCoverFilePath(npwrId);
        if (string.IsNullOrEmpty(resolved))
            return (null, "image/png");

        if (resolved.StartsWith("trp://", StringComparison.OrdinalIgnoreCase) ||
            resolved.EndsWith(".trp", StringComparison.OrdinalIgnoreCase))
        {
            string trpPath = resolved.StartsWith("trp://", StringComparison.OrdinalIgnoreCase)
                ? resolved[6..]
                : resolved;
            byte[]? iconBytes = TrpArchiveReader.ExtractIconBytes(trpPath);
            if (iconBytes is { Length: > 0 })
                return (new MemoryStream(iconBytes), "image/png");
            return (null, "image/png");
        }

        if (!File.Exists(resolved))
            return (null, "image/png");

        return (File.OpenRead(resolved), ResolveImageMime(resolved));
    }

    private static string ResolveImageMime(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/png"
        };
    }

    public void OnAppClosing()
    {
        _jobQueue.CancelAll();
        _ps4Session.Disconnect();
    }

    public async Task<string> HandleMessageAsync(string rawJson)
    {
        string id = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            string action = root.GetProperty("action").GetString() ?? "";
            JsonElement payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

            object? result = await DispatchAsync(action, payload);
            return JsonSerializer.Serialize(new { id, ok = true, data = result }, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { id, ok = false, error = ex.Message }, JsonOptions);
        }
    }

    private async Task<object?> DispatchAsync(string action, JsonElement p)
    {
        switch (action)
        {
            case "app:getInitState":
                return await GetInitStateAsync();

            case "ps4:sendPayload":
                return await Ps4SendPayloadAsync(p);

            case "ps4:connect":
                return await Ps4ConnectAsync(p);

            case "ps4:disconnect":
                _ps4Session.Disconnect();
                _lastPs4Folders = Array.Empty<TrophyFolder>();
                return new { connected = false };

            case "ps4:selectUser":
                return await Ps4SelectUserAsync(p);

            case "ps4:mountFolder":
                return await Ps4MountOneAsync(p);

            case "ps4:unmountFolder":
                return await Ps4UnmountOneAsync(p);

            case "ps4:mountAll":
                return await Ps4MountAllAsync(p);

            case "ps4:unmountAll":
                return await Ps4UnmountAllAsync();

            case "ps4:importNewToPortfolio":
                return await Ps4ImportNewToPortfolioAsync(p);

            case "ps4:batchAutopopMnt":
                return await Ps4BatchAutopopMntAsync(p);

            case "editor:loadFromPortfolio":
                return await LoadEditorFromPortfolioAsync(p.GetProperty("npwrId").GetString()!);

            case "editor:loadFromPs4":
                return await LoadEditorFromPs4Async(p.GetProperty("userId").GetInt32(), p.GetProperty("npwrId").GetString()!);

            case "editor:loadFromFolder":
                return await LoadEditorFromFolderAsync(p.GetProperty("folderPath").GetString()!);

            case "editor:autopop":
                return ApplyEditorAutopop(p);

            case "editor:setSingleDate":
                return ApplyEditorSingleDate(p);

            case "editor:previewCustomTimestamps":
                return await PreviewEditorCustomTimestampsAsync(p);

            case "editor:applyCustomTimestamps":
                return await ApplyEditorCustomTimestampsAsync(p);

            case "editor:lockTrophies":
                return ApplyEditorLock(p);

            case "editor:resign":
                return ApplyEditorResign(p);

            case "editor:commitChanges":
                return await CommitEditorChangesAsync(p);

            case "portfolio:search":
                return await SearchPortfolioAsync(p);

            case "portfolio:selectAllIds":
                return await SelectAllPortfolioIdsAsync(p);

            case "portfolio:reindex":
                return await ReindexPortfolioAsync();

            case "portfolio:importMasterDb":
                return await ImportMasterDbAsync(p.GetProperty("dbPath").GetString()!);

            case "portfolio:batchAutopop":
                return await BatchAutopopPortfolioAsync(p);

            case "portfolio:batchResign":
                return await BatchResignPortfolioAsync(p);

            case "portfolio:getGameDetails":
                return await GetPortfolioGameDetailsAsync(p.GetProperty("npwrId").GetString()!);

            case "portfolio:pushToPs4":
                return await PushPortfolioGamesToPs4Async(p);

            case "psn:captureUrl":
                return await CapturePsnProfilesAsync(p);

            case "psn:search":
                return await _psnRepo.SearchProfilesAsync(GetOptStr(p, "query"));

            case "psn:getTrophies":
                return await _psnRepo.GetProfileTrophiesAsync(p.GetProperty("profileId").GetInt64());

            case "psn:delete":
                await _psnRepo.DeleteProfileAsync(p.GetProperty("profileId").GetInt64());
                return new { deleted = true };

            case "psn:importLegacyJson":
                int importedJson = await _psnRepo.ImportLegacyJsonDirectoryAsync(p.GetProperty("dirPath").GetString()!);
                return new { imported = importedJson };

            case "ftp:list":
                return await FtpListAsync(p);

            case "ftp:delete":
                return await FtpDeleteAsync(p);

            case "ftp:download":
                return await FtpDownloadAsync(p);

            case "ftp:upload":
                return await FtpUploadAsync(p);

            case "ftp:quickClean":
                return await FtpQuickCleanAsync(p);

            case "config:saveSettings":
                return SaveSettings(p);

            case "config:saveFtpServer":
                return SaveFtpServer(p);

            case "config:deleteFtpServer":
                _configRepo.DeleteFtpServer(p.GetProperty("id").GetInt64());
                return _configRepo.GetFtpServers();

            case "config:saveResignProfile":
                return SaveResignProfile(p);

            case "config:deleteResignProfile":
                _configRepo.DeleteResignProfile(p.GetProperty("id").GetInt64());
                return MapResignProfilesDto(_configRepo.GetResignProfiles());

            case "config:pickAvatarImage":
                return await PickAvatarImageAsync();

            case "config:captureUserIdFromFolder":
                return CaptureUserIdFromFolder(p.GetProperty("folderPath").GetString()!);

            case "config:importLegacyFtp":
                int srvCount = _configRepo.ImportLegacyFtpTreeJson(p.GetProperty("jsonPath").GetString()!);
                return new { imported = srvCount, servers = _configRepo.GetFtpServers() };

            case "dialog:pickFolder":
                return await PickFolderOnUiAsync(GetOptStr(p, "title") ?? "Selecione uma pasta");

            case "dialog:pickFile":
                return await PickFileOnUiAsync(GetOptStr(p, "title") ?? "Selecione um arquivo", GetOptStr(p, "filter") ?? "Todos (*.*)|*.*");

            case "dialog:saveFile":
                return await PickSaveFileOnUiAsync(GetOptStr(p, "defaultName") ?? "arquivo.bin");

            case "dialog:openContainingFolder":
                OpenContainingFolderOnUi(GetOptStr(p, "path") ?? _appDataRoot);
                return new { opened = true };

            case "masterdb:getStats":
                return GetMasterDbInfo();

            case "masterdb:enrichFromPortfolio":
                return await EnrichMasterDbFromPortfolioAsync(p);

            case "masterdb:mergeExternal":
                return await MergeExternalMasterDbAsync(p);

            case "job:cancel":
                return new { cancelled = _jobQueue.Cancel(p.GetProperty("jobId").GetString()!) };

            default:
                throw new InvalidOperationException($"Ação desconhecida: '{action}'.");
        }
    }

    private async Task<object> GetInitStateAsync()
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        MasterDbService.EnsureSchema(settings.MasterDbPath);
        var servers = _configRepo.GetFtpServers();
        var resigns = _configRepo.GetResignProfiles();
        var (portfolioTotal, _) = await _portfolioRepo.SearchGamesAsync(null, "all", 0, 1);
        var psnCount = (await _psnRepo.SearchProfilesAsync(null)).Count;

        return new
        {
            settings,
            masterDbStats = _masterDb.GetStats(settings.MasterDbPath),
            defaultMasterDbPath = Path.Combine(_appDataRoot, "db", "trophy_local.db"),
            ftpServers = servers,
            resignProfiles = MapResignProfilesDto(resigns),
            stats = new { portfolioTotal, psnProfilesCount = psnCount },
            ps4 = new
            {
                connected = _ps4Session.IsConnected,
                ip = _ps4Session.CurrentConfig?.Ip
            },
            editor = BuildEditorDto()
        };
    }

    private async Task<object> Ps4SendPayloadAsync(JsonElement p)
    {
        string ip = p.GetProperty("ip").GetString()!.Trim();
        int binPort = GetOptInt(p, "binLoaderPort", 9020);
        SaveLastPs4ConnectionSettings(ip, GetOptInt(p, "dbgPort", 744), GetOptInt(p, "ftpPort", 1337), binPort);

        var res = await _jobQueue.EnqueueAsync($"Enviando payload ps4debug ({ip}:{binPort})", async (prog, ct) =>
        {
            prog.Report((0, 1, $"Conectando à porta BinLoader {binPort}..."));
            return await _ps4Session.SendPayloadAsync(ip, binPort, ct);
        });

        if (!res.Success)
            throw new InvalidOperationException(res.Message);

        return new { sent = true, message = res.Message };
    }

    private async Task<object> Ps4ConnectAsync(JsonElement p)
    {
        var cfg = new Ps4ConnectionConfig(
            Ip: p.GetProperty("ip").GetString()!.Trim(),
            DbgPort: GetOptInt(p, "dbgPort", 744),
            FtpPort: GetOptInt(p, "ftpPort", 1337),
            BinLoaderPort: GetOptInt(p, "binLoaderPort", 9020),
            FtpUsername: GetOptStr(p, "username"),
            FtpPassword: GetOptStr(p, "password"),
            SendPayloadFirst: GetOptBool(p, "sendPayloadFirst", false));

        SaveLastPs4ConnectionSettings(cfg.Ip, cfg.DbgPort, cfg.FtpPort, cfg.BinLoaderPort);

        var result = await _jobQueue.EnqueueAsync($"Conectando ao PS4 ({cfg.Ip}:{cfg.DbgPort})", async (prog, ct) =>
        {
            prog.Report((0, 3, $"Inicializando SceShellCore em {cfg.Ip}..."));
            var connRes = await _ps4Session.ConnectAsync(cfg, ct);
            if (!connRes.Success)
                throw new InvalidOperationException(connRes.Message);

            prog.Report((1, 3, "Carregando perfis de usuários do console..."));
            var usersRes = await _ps4Session.GetUsersAsync(ct);
            if (!usersRes.Success || usersRes.Data == null)
                throw new InvalidOperationException(usersRes.Message);

            IReadOnlyList<TrophyFolder> folders = Array.Empty<TrophyFolder>();
            int activeUserId = usersRes.Data.FirstOrDefault()?.Id ?? 0;

            if (usersRes.Data.Count > 0)
            {
                prog.Report((2, 3, $"Listando troféus de {usersRes.Data[0].Name}..."));
                string cacheDir = Path.Combine(_appDataRoot, "ps4_cache");
                Directory.CreateDirectory(cacheDir);
                var foldersRes = await _ps4Session.GetUserTrophyFoldersAsync(activeUserId, cacheDir, ct);
                if (foldersRes.Success && foldersRes.Data != null)
                {
                    folders = foldersRes.Data;
                    _lastPs4Folders = folders;
                    _activePs4UserId = activeUserId;
                }
            }

            return (usersRes.Data, activeUserId, folders);
        });

        await PopulatePs4TitlesLocallyAsync(result.folders);
        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(result.folders);
        var mappedFolders = MapPs4FoldersDto(result.folders, existingNpwrs);

        // Enriquece títulos, Account ID, capas (TROPHY.TRP) e alimenta trophy_local.db em 2º plano sem travar a UI
        if (result.Data.Count > 0)
        {
            string cacheDir = Path.Combine(_appDataRoot, "ps4_cache");
            string tempConf = Path.Combine(_appDataRoot, "temp_conf");
            var settings = _configRepo.GetSettings(_appDataRoot);
            var targetNpwrs = result.folders.Select(f => f.Name).ToArray();
            _ = Task.Run(async () =>
            {
                var (accountIds, gameTitles, coverUrls, discovered) = await _ps4Session.EnrichUserMetadataViaFtpAsync(
                    result.Data,
                    result.activeUserId,
                    cacheDir,
                    targetNpwrs,
                    settings.CoversDir,
                    tempConf,
                    settings.MasterDbPath);

                if (discovered.Count > 0 && !string.IsNullOrWhiteSpace(settings.MasterDbPath))
                    _masterDb.UpsertBundles(settings.MasterDbPath, discovered, overwriteExisting: false);

                if (accountIds.Count > 0 || gameTitles.Count > 0 || coverUrls.Count > 0)
                    _pushEvent?.Invoke("ps4Enriched", new { accountIds, gameTitles, coverUrls });
            });
        }

        return new
        {
            connected = true,
            config = cfg,
            users = result.Data,
            selectedUserId = result.activeUserId,
            folders = mappedFolders
        };
    }

    private async Task PopulatePs4TitlesLocallyAsync(IReadOnlyList<TrophyFolder> folders)
    {
        if (folders.Count == 0) return;
        var settings = _configRepo.GetSettings(_appDataRoot);
        var npwrs = folders.Select(f => f.Name).ToArray();
        var portfolioTitles = await _portfolioRepo.LookupTitlesAsync(npwrs);
        var masterTitles = _masterDb.LookupGameTitles(settings.MasterDbPath, npwrs);

        foreach (var f in folders)
        {
            if (!string.IsNullOrWhiteSpace(f.GameTitle) && !f.GameTitle.Equals(f.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (_ps4Session.CachedPs4Metadata.TryGetValue(f.Name, out var cached) && !string.IsNullOrWhiteSpace(cached.GameTitle))
                f.GameTitle = cached.GameTitle;
            else if (portfolioTitles.TryGetValue(f.Name, out var pfTitle) && !string.IsNullOrWhiteSpace(pfTitle))
                f.GameTitle = pfTitle;
            else if (masterTitles.TryGetValue(f.Name, out var dbTitle) && !string.IsNullOrWhiteSpace(dbTitle))
                f.GameTitle = dbTitle;
        }
    }

    private async Task<HashSet<string>> GetLivePortfolioNpwrIdsForPs4Async(
        IReadOnlyList<TrophyFolder> folders,
        CancellationToken ct = default)
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        var (liveIds, pruned) = await _portfolioRepo.ReconcilePs4PortfolioStatusAsync(
            settings.PortfolioRootDir,
            folders.Select(f => f.Name),
            ct);

        if (pruned > 0)
        {
            var (portfolioTotal, _) = await _portfolioRepo.SearchGamesAsync(null, "all", 0, 1, ct);
            _pushEvent?.Invoke("portfolioStats", new { portfolioTotal });
        }

        return liveIds;
    }

    private List<object> MapPs4FoldersDto(IReadOnlyList<TrophyFolder> folders, HashSet<string> existingNpwrs)
    {
        return folders.Select(f =>
        {
            bool hasCover = ResolveCoverFilePath(f.Name) != null;
            return (object)new
            {
                f.Name,
                f.UserId,
                f.GameTitle,
                f.IsMounted,
                f.MountHandle,
                inPortfolio = existingNpwrs.Contains(f.Name),
                coverUrl = hasCover ? $"https://cover.ps4trophy.local/{Uri.EscapeDataString(f.Name)}" : null
            };
        }).ToList();
    }

    private void SaveLastPs4ConnectionSettings(string ip, int dbgPort, int ftpPort, int binPort)
    {
        try
        {
            var settings = _configRepo.GetSettings(_appDataRoot);
            settings.LastPs4Ip = ip;
            settings.LastPs4DbgPort = dbgPort;
            settings.LastPs4FtpPort = ftpPort;
            settings.LastPs4BinPort = binPort;
            _configRepo.SaveSettings(settings);
        }
        catch { }
    }

    private async Task<object> Ps4SelectUserAsync(JsonElement p)
    {
        int userId = p.GetProperty("userId").GetInt32();
        string cacheDir = Path.Combine(_appDataRoot, "ps4_cache");
        Directory.CreateDirectory(cacheDir);

        var foldersRes = await _ps4Session.GetUserTrophyFoldersAsync(userId, cacheDir);
        if (!foldersRes.Success || foldersRes.Data == null)
            throw new InvalidOperationException(foldersRes.Message);

        _lastPs4Folders = foldersRes.Data;
        _activePs4UserId = userId;
        await PopulatePs4TitlesLocallyAsync(foldersRes.Data);
        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(foldersRes.Data);

        string tempConf = Path.Combine(_appDataRoot, "temp_conf");
        var settings = _configRepo.GetSettings(_appDataRoot);
        var targetNpwrs = foldersRes.Data.Select(f => f.Name).ToArray();
        _ = Task.Run(async () =>
        {
            var (accountIds, gameTitles, coverUrls, discovered) = await _ps4Session.EnrichUserMetadataViaFtpAsync(
                Array.Empty<Ps4UserInfo>(),
                userId,
                cacheDir,
                targetNpwrs,
                settings.CoversDir,
                tempConf,
                settings.MasterDbPath);

            if (discovered.Count > 0 && !string.IsNullOrWhiteSpace(settings.MasterDbPath))
                _masterDb.UpsertBundles(settings.MasterDbPath, discovered, overwriteExisting: false);

            if (accountIds.Count > 0 || gameTitles.Count > 0 || coverUrls.Count > 0)
                _pushEvent?.Invoke("ps4Enriched", new { accountIds, gameTitles, coverUrls });
        });

        return MapPs4FoldersDto(foldersRes.Data, existingNpwrs);
    }

    private async Task<object> Ps4MountOneAsync(JsonElement p)
    {
        int userId = p.GetProperty("userId").GetInt32();
        string npwr = p.GetProperty("npwrId").GetString()!;
        var res = await _ps4Session.MountFolderAsync(userId, npwr);
        if (!res.Success) throw new InvalidOperationException(res.Message);

        var folder = _lastPs4Folders.FirstOrDefault(f => f.Name.Equals(npwr, StringComparison.OrdinalIgnoreCase));
        if (folder != null)
        {
            folder.IsMounted = true;
            folder.MountHandle = res.Data;
            folder.MountedAt = DateTime.Now;
        }
        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
        return new { npwrId = npwr, handle = res.Data, folders = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs) };
    }

    private async Task<object> Ps4UnmountOneAsync(JsonElement p)
    {
        string npwr = p.GetProperty("npwrId").GetString()!;
        int handle = p.GetProperty("mountHandle").GetInt32();
        var res = await _ps4Session.UnmountFolderAsync(handle, npwr);
        if (!res.Success) throw new InvalidOperationException(res.Message);

        var folder = _lastPs4Folders.FirstOrDefault(f => f.Name.Equals(npwr, StringComparison.OrdinalIgnoreCase));
        if (folder != null)
        {
            folder.IsMounted = false;
            folder.MountHandle = 0;
            folder.MountedAt = null;
        }
        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
        return new { npwrId = npwr, unmounted = true, folders = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs) };
    }

    private async Task<object> Ps4MountAllAsync(JsonElement p)
    {
        int userId = p.GetProperty("userId").GetInt32();
        var res = await _jobQueue.EnqueueAsync("Montando pastas no PS4", async (_, ct) =>
            await _ps4Session.MountAllAsync(userId, _lastPs4Folders, ct));
        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
        return new
        {
            message = res.Message,
            mountedCount = res.Data?.Count ?? 0,
            folders = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs)
        };
    }

    private async Task<object> Ps4UnmountAllAsync()
    {
        var res = await _jobQueue.EnqueueAsync("Desmontando pastas no PS4", async (_, ct) =>
            await _ps4Session.UnmountAllAsync(_lastPs4Folders, ct));
        if (!res.Success)
            throw new InvalidOperationException(res.Message);
        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
        return new
        {
            message = res.Message,
            folders = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs)
        };
    }

    private async Task<object> Ps4ImportNewToPortfolioAsync(JsonElement p)
    {
        int userId = p.GetProperty("userId").GetInt32();
        bool overwrite = GetOptBool(p, "overwrite", false);
        var settings = _configRepo.GetSettings(_appDataRoot);
        Directory.CreateDirectory(settings.PortfolioRootDir);
        Directory.CreateDirectory(settings.CoversDir);
        string tempConf = Path.Combine(_appDataRoot, "temp_conf");

        IReadOnlyList<TrophyFolder> selection = _lastPs4Folders;
        if (p.TryGetProperty("npwrIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var chosen = arr.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            selection = _lastPs4Folders.Where(f => chosen.Contains(f.Name)).ToList();
        }

        var importedResults = await _jobQueue.EnqueueAsync("Importando jogos do PS4 para o Portfólio", async (progress, ct) =>
        {
            var existing = await GetLivePortfolioNpwrIdsForPs4Async(selection, ct);
            var list = await _ps4Sync.ImportNewGamesFromPs4Async(
                userId,
                selection,
                existing,
                settings.PortfolioRootDir,
                settings.CoversDir,
                tempConf,
                overwrite,
                progress,
                ct);

            foreach (var item in list.Where(r => r.Imported))
            {
                await _portfolioRepo.UpsertSingleGameAsync(
                    item.NpwrId,
                    item.LocalFolderPath,
                    item.GameTitle,
                    item.CoverPath,
                    item.Document,
                    item.Metadata,
                    ct,
                    confPath: item.ConfPath,
                    dataPath: item.DataPath);
            }

            return list;
        });

        return new
        {
            importedCount = importedResults.Count(r => r.Imported),
            failedCount = importedResults.Count(r => !r.Imported),
            items = importedResults.Select(r => new { r.NpwrId, r.GameTitle, r.Imported, r.StatusMessage })
        };
    }

    private async Task<object?> LoadEditorFromPortfolioAsync(string npwrId)
    {
        _activeGameTitle = string.Empty;
        _activeCoverPath = null;

        var row = await _portfolioRepo.GetGameByNpwrAsync(npwrId)
            ?? throw new InvalidOperationException($"Jogo '{npwrId}' não encontrado no portfólio.");

        string titlePath = Path.Combine(row.FolderPath, "TRPTITLE.DAT");
        string transPath = Path.Combine(row.FolderPath, "TRPTRANS.DAT");
        if (!File.Exists(titlePath) || !File.Exists(transPath))
            throw new FileNotFoundException($"Arquivos TRPTITLE.DAT / TRPTRANS.DAT ausentes em {row.FolderPath}.");

        var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
        var meta = await _portfolioRepo.GetStoredTrophyMetadataAsync(npwrId);
        if (meta.Count > 0) doc.ApplyMetadata(meta, row.Title);

        _activeDoc = doc;
        _activeSourceMode = "portfolio";
        _activeLocalDir = row.FolderPath;
        _activeGameTitle = row.Title;
        _activeCoverPath = row.CoverPath ?? ResolveCoverFilePath(npwrId);
        _activePs4Folder = null;

        return await BuildEditorResponseWithPsnAsync();
    }

    private async Task<object?> LoadEditorFromPs4Async(int userId, string npwrId)
    {
        if (!_ps4Session.IsConnected)
            throw new InvalidOperationException("Conecte-se ao PS4 antes de carregar um jogo do console.");

        // Limpa estado do jogo anterior para nunca manter título ou capa antigos
        _activeGameTitle = string.Empty;
        _activeCoverPath = null;

        string workDir = Path.Combine(_appDataRoot, "work_ps4", npwrId);
        var folder = _lastPs4Folders.FirstOrDefault(f => f.Name.Equals(npwrId, StringComparison.OrdinalIgnoreCase));

        var session = await _jobQueue.EnqueueAsync($"Carregando {npwrId} do PS4", async (prog, ct) =>
        {
            prog.Report((0, 2, $"Montando e baixando {npwrId} via FTP..."));
            var prep = await _ps4Session.PrepareTrophyForEditAsync(
                userId,
                npwrId,
                workDir,
                isAlreadyMounted: folder?.IsMounted ?? false,
                existingHandle: folder?.MountHandle ?? 0,
                ct: ct);

            if (!prep.Success || prep.Data == null)
                throw new InvalidOperationException(prep.Message);

            var settings = _configRepo.GetSettings(_appDataRoot);
            Directory.CreateDirectory(settings.CoversDir);
            var (cover, sfmMeta) = await _ps4Session.TryFetchConfAssetsFromPs4Async(
                userId, npwrId, settings.CoversDir, Path.Combine(_appDataRoot, "temp_conf"), ct);

            return (prep.Data, cover, sfmMeta);
        });

        if (folder != null)
        {
            folder.IsMounted = true;
            folder.MountHandle = session.Data.Folder.MountHandle;
        }

        string titlePath = Path.Combine(workDir, "TRPTITLE.DAT");
        string transPath = Path.Combine(workDir, "TRPTRANS.DAT");
        var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);

        GameMetadataBundle? metaBundle = session.sfmMeta;
        if (metaBundle == null && _ps4Session.CachedPs4Metadata.TryGetValue(npwrId, out var dbMeta))
            metaBundle = dbMeta;

        if (metaBundle != null)
        {
            doc.ApplyMetadata(metaBundle.Trophies, metaBundle.GameTitle);
            _activeGameTitle = metaBundle.GameTitle;
        }
        else
        {
            var stored = await _portfolioRepo.GetStoredTrophyMetadataAsync(npwrId);
            if (stored.Count > 0)
            {
                doc.ApplyMetadata(stored);
            }
            else
            {
                var settings = _configRepo.GetSettings(_appDataRoot);
                if (!string.IsNullOrWhiteSpace(settings.MasterDbPath) &&
                    _localDbReader.ReadAllGamesFromDb(settings.MasterDbPath).TryGetValue(npwrId, out var masterMeta))
                {
                    doc.ApplyMetadata(masterMeta.Trophies, masterMeta.GameTitle);
                    _activeGameTitle = masterMeta.GameTitle;
                }
            }

            if (string.IsNullOrWhiteSpace(_activeGameTitle) || _activeGameTitle == npwrId)
            {
                var pGame = await _portfolioRepo.GetGameByNpwrAsync(npwrId);
                _activeGameTitle = pGame?.Title ?? folder?.GameTitle ?? npwrId;
            }
        }

        _activeDoc = doc;
        _activeSourceMode = "ps4";
        _activeLocalDir = workDir;
        _activeCoverPath = session.cover ?? ResolveCoverFilePath(npwrId);
        _activePs4Folder = session.Data.Folder;
        _activePs4UserId = userId;

        return await BuildEditorResponseWithPsnAsync();
    }

    private async Task<object?> LoadEditorFromFolderAsync(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            throw new DirectoryNotFoundException($"Pasta não encontrada: {folderPath}");

        _activeGameTitle = string.Empty;
        _activeCoverPath = null;

        string titlePath = Path.Combine(folderPath, "TRPTITLE.DAT");
        string transPath = Path.Combine(folderPath, "TRPTRANS.DAT");
        if (!File.Exists(titlePath) || !File.Exists(transPath))
            throw new FileNotFoundException("A pasta selecionada precisa conter TRPTITLE.DAT e TRPTRANS.DAT.");

        var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
        string title = doc.NpwrId;

        string sfmPath = Path.Combine(folderPath, "TROPCONF.SFM");
        var sfmMeta = _localDbReader.TryReadFromTropConfSfm(sfmPath, doc.NpwrId);
        if (sfmMeta != null)
        {
            doc.ApplyMetadata(sfmMeta.Trophies, sfmMeta.GameTitle);
            title = sfmMeta.GameTitle;
        }
        else
        {
            var stored = await _portfolioRepo.GetStoredTrophyMetadataAsync(doc.NpwrId);
            if (stored.Count > 0)
            {
                doc.ApplyMetadata(stored);
            }
            else
            {
                var settings = _configRepo.GetSettings(_appDataRoot);
                if (!string.IsNullOrWhiteSpace(settings.MasterDbPath) &&
                    _localDbReader.ReadAllGamesFromDb(settings.MasterDbPath).TryGetValue(doc.NpwrId, out var masterMeta))
                {
                    doc.ApplyMetadata(masterMeta.Trophies, masterMeta.GameTitle);
                    title = masterMeta.GameTitle;
                }
            }

            var pGame = await _portfolioRepo.GetGameByNpwrAsync(doc.NpwrId);
            if (pGame != null && !string.IsNullOrWhiteSpace(pGame.Title) && pGame.Title != doc.NpwrId)
                title = pGame.Title;
        }

        _activeDoc = doc;
        _activeSourceMode = "folder";
        _activeLocalDir = folderPath;
        _activeGameTitle = title;
        _activeCoverPath = ResolveCoverFilePath(doc.NpwrId);
        _activePs4Folder = null;

        return await BuildEditorResponseWithPsnAsync();
    }

    private async Task<object?> BuildEditorResponseWithPsnAsync()
    {
        if (_activeDoc == null) return null;
        var psnProfiles = await _psnRepo.GetProfilesForGameAsync(_activeDoc.NpwrId);
        return new
        {
            editor = BuildEditorDto(),
            psnProfiles
        };
    }

    private object? BuildEditorDto()
    {
        if (_activeDoc == null) return null;
        var settings = _configRepo.GetSettings(_appDataRoot);
        var summary = _activeDoc.BuildSummary(_activeGameTitle);

        return new
        {
            sourceMode = _activeSourceMode,
            localDir = _activeLocalDir,
            hasPs4Session = _activePs4Folder != null && _ps4Session.IsConnected,
            npwrId = summary.NpwrId,
            cusaId = summary.CusaId,
            gameTitle = summary.GameTitle,
            accountIdHex = summary.AccountIdHex,
            totalCount = summary.TotalCount,
            unlockedCount = summary.UnlockedCount,
            baseCount = summary.BaseCount,
            dlcGroupCount = summary.DlcGroupCount,
            availableGroups = summary.AvailableGroups,
            coverUrl = _activeCoverPath != null ? $"https://cover.ps4trophy.local/{Uri.EscapeDataString(summary.NpwrId)}?v={DateTime.UtcNow.Ticks}" : null,
            displayLocalTime = settings.DisplayLocalTime,
            trophies = summary.Trophies.Select(t => new
            {
                t.Id,
                grade = (int)t.Grade,
                t.GradeLabel,
                t.IsHidden,
                t.GroupId,
                t.GroupLabel,
                t.Name,
                t.Description,
                t.IsUnlocked,
                unlockedAtUtc = t.UnlockedAtUtc?.ToString("O"),
                displayTime = SonyTimeCodec.FormatDisplay(t.UnlockedAtUtc, settings.DisplayLocalTime)
            })
        };
    }

    private TrophyBinaryDocument RequireActiveDoc()
        => _activeDoc ?? throw new InvalidOperationException("Nenhum conjunto de troféus carregado no Editor.");

    private object? ApplyEditorAutopop(JsonElement p)
    {
        var doc = RequireActiveDoc();
        var settings = _configRepo.GetSettings(_appDataRoot);

        string dateStr = GetOptStr(p, "baseDateTime") ?? string.Empty;
        DateTime baseUtc;
        if (string.IsNullOrWhiteSpace(dateStr) || dateStr.Equals("now", StringComparison.OrdinalIgnoreCase))
            baseUtc = DateTime.UtcNow;
        else if (!SonyTimeCodec.TryParseInputToUtc(dateStr, settings.DisplayLocalTime, out baseUtc))
            throw new ArgumentException("Data/hora inválida para Autopop. Use o formato YYYY-MM-DD HH:mm:ss.");

        var scope = (TrophyScopeMode)GetOptInt(p, "scope", 0);
        int interval = GetOptInt(p, "intervalSeconds", 0);
        bool platLast = GetOptBool(p, "platinumLast", true);
        bool preserve = GetOptBool(p, "preserveUnlocked", false);
        string? resignHex = GetOptStr(p, "resignAccountIdHex");
        var groupIds = ParseIntArray(p, "groupIds");
        var trophyIds = ParseIntArray(p, "trophyIds");

        if (scope == TrophyScopeMode.All &&
            !preserve &&
            !string.IsNullOrWhiteSpace(_activeLocalDir))
        {
            string titlePath = Path.Combine(_activeLocalDir, "TRPTITLE.DAT");
            string transPath = Path.Combine(_activeLocalDir, "TRPTRANS.DAT");
            if (File.Exists(titlePath) && File.Exists(transPath))
            {
                var preservedMeta = doc.Trophies.ToDictionary(
                    t => t.Id,
                    t => new TrophyMetadataItem(t.Id, t.Name, t.Description, t.Grade, t.GroupId, t.IsHidden));
                string preservedTitle = _activeGameTitle;

                if (settings.AutoBackupBeforeEdit)
                {
                    _backupService.EnsureBackup(titlePath, settings.BackupsDir, doc.NpwrId);
                    _backupService.EnsureBackup(transPath, settings.BackupsDir, doc.NpwrId);
                }

                doc.SaveToFiles(titlePath, transPath);
                if (UnlockerToolRunner.TryRunInPlace(titlePath, transPath, out _))
                {
                    doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
                    doc.ApplyMetadata(preservedMeta, preservedTitle);
                    _activeDoc = doc;
                }
            }
        }

        int changed = _editorService.ApplyAutopop(doc, new AutopopOptions(
            baseUtc, scope, groupIds, trophyIds, interval, platLast, preserve, resignHex));

        return new { changed, editor = BuildEditorDto() };
    }

    private object? ApplyEditorSingleDate(JsonElement p)
    {
        var doc = RequireActiveDoc();
        var settings = _configRepo.GetSettings(_appDataRoot);
        int trophyId = p.GetProperty("trophyId").GetInt32();
        string dateStr = p.GetProperty("dateTime").GetString() ?? "";

        if (!SonyTimeCodec.TryParseInputToUtc(dateStr, settings.DisplayLocalTime, out var utc))
            throw new ArgumentException("Data/hora inválida. Use YYYY-MM-DD HH:mm:ss.");

        doc.UnlockTrophy(trophyId, utc, utc);
        return new { trophyId, editor = BuildEditorDto() };
    }

    private async Task<object> PreviewEditorCustomTimestampsAsync(JsonElement p)
    {
        var doc = RequireActiveDoc();
        var settings = _configRepo.GetSettings(_appDataRoot);
        long profileId = p.GetProperty("profileId").GetInt64();
        var remote = await _psnRepo.GetProfileTrophiesAsync(profileId);

        var opts = ParseCustomTimestampOptions(p, settings.DisplayLocalTime);
        var plan = _editorService.PreviewCustomTimestamps(doc, remote, opts);

        return plan.Select(item => new
        {
            item.TrophyId,
            item.LocalName,
            item.MatchedRemoteName,
            originalDisplay = SonyTimeCodec.FormatDisplay(item.OriginalRemoteUtc, settings.DisplayLocalTime),
            plannedDisplay = SonyTimeCodec.FormatDisplay(item.PlannedNewUtc, settings.DisplayLocalTime),
            strategy = item.MatchStrategy,
            item.Confidence
        });
    }

    private async Task<object> ApplyEditorCustomTimestampsAsync(JsonElement p)
    {
        var doc = RequireActiveDoc();
        var settings = _configRepo.GetSettings(_appDataRoot);
        long profileId = p.GetProperty("profileId").GetInt64();
        var remote = await _psnRepo.GetProfileTrophiesAsync(profileId);

        var opts = ParseCustomTimestampOptions(p, settings.DisplayLocalTime);
        int applied = _editorService.ApplyCustomTimestamps(doc, remote, opts);
        return new { applied, editor = BuildEditorDto() };
    }

    private static CustomTimestampOptions ParseCustomTimestampOptions(JsonElement p, bool displayLocal)
    {
        string lastStr = p.GetProperty("newLastDateTime").GetString() ?? "";
        if (!SonyTimeCodec.TryParseInputToUtc(lastStr, displayLocal, out var lastUtc))
            throw new ArgumentException("Data do último troféu inválida. Use YYYY-MM-DD HH:mm:ss.");

        DateTime? firstUtc = null;
        string? firstStr = GetOptStr(p, "newFirstDateTime");
        if (!string.IsNullOrWhiteSpace(firstStr))
        {
            if (!SonyTimeCodec.TryParseInputToUtc(firstStr, displayLocal, out var parsedFirst))
                throw new ArgumentException("Data do primeiro troféu inválida. Use YYYY-MM-DD HH:mm:ss.");
            firstUtc = parsedFirst;
        }

        return new CustomTimestampOptions(
            NewLastTrophyUtc: lastUtc,
            NewFirstTrophyUtc: firstUtc,
            Scope: (TrophyScopeMode)GetOptInt(p, "scope", 0),
            TargetGroupIds: ParseIntArray(p, "groupIds"),
            TargetTrophyIds: ParseIntArray(p, "trophyIds"),
            UnlockMissingMatches: GetOptBool(p, "unlockMissing", true),
            ResignAccountIdHex: GetOptStr(p, "resignAccountIdHex"));
    }

    private object? ApplyEditorLock(JsonElement p)
    {
        var doc = RequireActiveDoc();
        var scope = (TrophyScopeMode)GetOptInt(p, "scope", 3);
        int count = _editorService.LockTrophies(doc, scope, ParseIntArray(p, "groupIds"), ParseIntArray(p, "trophyIds"));
        return new { locked = count, editor = BuildEditorDto() };
    }

    private object? ApplyEditorResign(JsonElement p)
    {
        var doc = RequireActiveDoc();
        string hex = p.GetProperty("accountIdHex").GetString()!;
        doc.SetAccountId(hex);
        return new { accountIdHex = doc.AccountIdHex, editor = BuildEditorDto() };
    }

    private async Task<object> CommitEditorChangesAsync(JsonElement p)
    {
        var doc = RequireActiveDoc();
        var settings = _configRepo.GetSettings(_appDataRoot);
        string mode = GetOptStr(p, "mode") ?? "save_local"; // "save_local", "export_folder", "push_ps4"
        string? targetFolder = GetOptStr(p, "targetFolder");

        string destDir = mode switch
        {
            "export_folder" when !string.IsNullOrWhiteSpace(targetFolder) => targetFolder,
            "push_ps4" => _activeLocalDir,
            _ => _activeLocalDir
        };

        string titleOut = Path.Combine(destDir, "TRPTITLE.DAT");
        string transOut = Path.Combine(destDir, "TRPTRANS.DAT");

        if (settings.AutoBackupBeforeEdit)
        {
            _backupService.EnsureBackup(titleOut, settings.BackupsDir, doc.NpwrId);
            _backupService.EnsureBackup(transOut, settings.BackupsDir, doc.NpwrId);
        }

        doc.SaveToFiles(titleOut, transOut);

        if (_activeSourceMode == "portfolio")
        {
            await _portfolioRepo.UpsertSingleGameAsync(doc.NpwrId, destDir, _activeGameTitle, _activeCoverPath, doc, null);
        }

        if (mode == "push_ps4")
        {
            if (!_ps4Session.IsConnected)
                throw new InvalidOperationException("Conecte-se ao PS4 antes de enviar e re-criptografar.");

            int userId = GetOptInt(p, "ps4UserId", _activePs4UserId);
            bool unmountAfter = GetOptBool(p, "unmountAfter", true);

            await _jobQueue.EnqueueAsync($"Enviando {doc.NpwrId} para o PS4", async (prog, ct) =>
            {
                var folder = _activePs4Folder;
                if (folder == null || !folder.IsMounted)
                {
                    prog.Report((0, 3, $"Montando {doc.NpwrId} no PS4..."));
                    var mountRes = await _ps4Session.MountFolderAsync(userId, doc.NpwrId, ct);
                    if (!mountRes.Success) throw new InvalidOperationException(mountRes.Message);
                    folder = new TrophyFolder
                    {
                        Name = doc.NpwrId,
                        UserId = userId,
                        IsMounted = true,
                        MountHandle = mountRes.Data
                    };
                    _activePs4Folder = folder;
                }

                prog.Report((1, 3, "Enviando TRPTITLE.DAT e TRPTRANS.DAT para /mnt via FTP..."));
                if (unmountAfter)
                {
                    var fin = await _ps4Session.FinishTrophyEditAsync(folder, destDir, ct);
                    if (!fin.Success) throw new InvalidOperationException(fin.Message);

                    var listFolder = _lastPs4Folders.FirstOrDefault(f => f.Name.Equals(doc.NpwrId, StringComparison.OrdinalIgnoreCase));
                    if (listFolder != null)
                    {
                        listFolder.IsMounted = false;
                        listFolder.MountHandle = 0;
                        listFolder.MountedAt = null;
                    }
                    _activePs4Folder = null;
                }
                else
                {
                    var cfg = _ps4Session.CurrentConfig!;
                    await _ftpService.UploadFileAsync(cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword, titleOut, $"/mnt/{doc.NpwrId}/TRPTITLE.DAT", ct);
                    await _ftpService.UploadFileAsync(cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword, transOut, $"/mnt/{doc.NpwrId}/TRPTRANS.DAT", ct);
                }

                prog.Report((3, 3, unmountAfter ? "Enviado e re-criptografado no PS4!" : "Arquivos enviados para /mnt no PS4!"));
                return true;
            });
        }

        List<object>? ps4FoldersDto = null;
        if (mode == "push_ps4" && _lastPs4Folders.Count > 0)
        {
            var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
            ps4FoldersDto = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs);
        }

        return new
        {
            saved = true,
            mode,
            destDir,
            editor = BuildEditorDto(),
            ps4Folders = ps4FoldersDto
        };
    }

    private async Task<object> SearchPortfolioAsync(JsonElement p)
    {
        string? query = GetOptStr(p, "query");
        string filter = GetOptStr(p, "filter") ?? "all";
        int offset = GetOptInt(p, "offset", 0);
        int limit = GetOptInt(p, "limit", 10);

        var (total, items) = await _portfolioRepo.SearchGamesAsync(query, filter, offset, limit);
        return new
        {
            totalCount = total,
            items = items.Select(g => new
            {
                g.NpwrId,
                g.CusaId,
                g.Title,
                g.FolderPath,
                g.ConfPath,
                g.DataPath,
                hasEditableDat = g.HasTitleDat && g.HasTransDat,
                hasConfData = !string.IsNullOrEmpty(g.ConfPath) || !string.IsNullOrEmpty(g.DataPath),
                g.TotalTrophies,
                g.UnlockedCount,
                g.BaseCount,
                g.DlcGroupsCount,
                g.MetadataSource,
                g.CurrentUserIdHex,
                g.PsnProfilesCount,
                coverUrl = g.CoverPath != null ? $"https://cover.ps4trophy.local/{Uri.EscapeDataString(g.NpwrId)}?v={Uri.EscapeDataString(g.LastIndexedAt)}" : null
            })
        };
    }

    private async Task<object> SelectAllPortfolioIdsAsync(JsonElement p)
    {
        string? query = GetOptStr(p, "query");
        string filter = GetOptStr(p, "filter") ?? "all";
        var ids = await _portfolioRepo.GetAllMatchingNpwrIdsAsync(query, filter);
        return new { npwrIds = ids };
    }

    private async Task<object> GetPortfolioGameDetailsAsync(string npwrId)
    {
        var row = await _portfolioRepo.GetGameByNpwrAsync(npwrId)
            ?? throw new InvalidOperationException($"Jogo '{npwrId}' não encontrado no portfólio.");

        var trophies = await _portfolioRepo.GetStoredTrophyMetadataAsync(npwrId);
        if (trophies.Count == 0 && !string.IsNullOrEmpty(row.ConfPath))
        {
            string trpPath = Path.Combine(row.ConfPath, "TROPHY.TRP");
            var bundle = TrpArchiveReader.ExtractMetadata(trpPath, _localDbReader, npwrId);
            if (bundle != null)
            {
                trophies = new Dictionary<int, TrophyMetadataItem>(bundle.Trophies);
            }
        }

        var psnProfiles = await _psnRepo.GetProfilesForGameAsync(npwrId);
        return new
        {
            game = new
            {
                row.NpwrId,
                row.CusaId,
                row.Title,
                row.FolderPath,
                row.ConfPath,
                row.DataPath,
                hasEditableDat = row.HasTitleDat && row.HasTransDat,
                hasConfData = !string.IsNullOrEmpty(row.ConfPath) || !string.IsNullOrEmpty(row.DataPath),
                row.TotalTrophies,
                row.UnlockedCount,
                row.BaseCount,
                row.DlcGroupsCount,
                row.MetadataSource,
                coverUrl = row.CoverPath != null ? $"https://cover.ps4trophy.local/{Uri.EscapeDataString(row.NpwrId)}?v={Uri.EscapeDataString(row.LastIndexedAt)}" : null
            },
            trophies = trophies.Values.OrderBy(t => t.TrophyId).Select(t => new
            {
                t.TrophyId,
                t.Name,
                t.Description,
                grade = (int)t.Grade,
                t.GroupId,
                t.IsHidden
            }),
            psnProfiles
        };
    }

    private async Task<object> PushPortfolioGamesToPs4Async(JsonElement p)
    {
        if (!_ps4Session.IsConnected)
            throw new InvalidOperationException("Conecte-se ao PS4 na aba Console PS4 antes de enviar pastas conf/data.");

        int userId = GetOptInt(p, "userId", _activePs4UserId);
        if (userId == 0)
            throw new InvalidOperationException("Nenhum usuário PS4 ativo selecionado.");

        var npwrs = new List<string>();
        if (p.TryGetProperty("npwrIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                string? s = e.GetString();
                if (!string.IsNullOrWhiteSpace(s)) npwrs.Add(s.Trim());
            }
        }
        else if (p.TryGetProperty("npwrId", out var singleEl) && singleEl.ValueKind == JsonValueKind.String)
        {
            npwrs.Add(singleEl.GetString()!.Trim());
        }

        if (npwrs.Count == 0)
            throw new ArgumentException("Nenhum jogo selecionado para envio.");

        var settings = _configRepo.GetSettings(_appDataRoot);

        var (pushed, skipped, errors) = await _jobQueue.EnqueueAsync(
            $"Enviando {npwrs.Count} jogo(s) conf+data para PS4",
            async (prog, ct) =>
            {
                int ok = 0;
                int skip = 0;
                var errList = new List<string>();

                for (int i = 0; i < npwrs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string npwr = npwrs[i];
                    prog.Report((i, npwrs.Count, npwr));

                    try
                    {
                        var row = await _portfolioRepo.GetGameByNpwrAsync(npwr, ct);
                        string? confDir = !string.IsNullOrWhiteSpace(row?.ConfPath)
                            ? row!.ConfPath
                            : Path.Combine(settings.PortfolioRootDir, "conf", npwr);
                        string? dataDir = !string.IsNullOrWhiteSpace(row?.DataPath)
                            ? row!.DataPath
                            : Path.Combine(settings.PortfolioRootDir, "data", npwr);

                        if (!Directory.Exists(confDir)) confDir = null;
                        if (!Directory.Exists(dataDir)) dataDir = null;

                        if (confDir == null && dataDir == null)
                        {
                            skip++;
                            continue;
                        }

                        var (success, msg, _) = await _ps4Sync.PushConfDataToPs4Async(userId, npwr, confDir, dataDir, ct);
                        if (success) ok++;
                        else errList.Add($"{npwr}: {msg}");
                    }
                    catch (Exception ex)
                    {
                        errList.Add($"{npwr}: {ex.Message}");
                    }
                }

                return (ok, skip, errList);
            });

        // Atualiza a lista do PS4 caso o usuário mude para a aba Console PS4 para montar em /mnt
        string cacheDir = Path.Combine(_appDataRoot, "ps4_cache");
        var foldersRes = await _ps4Session.GetUserTrophyFoldersAsync(userId, cacheDir);
        if (foldersRes.Success && foldersRes.Data != null)
            _lastPs4Folders = foldersRes.Data;

        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
        return new
        {
            pushedCount = pushed,
            skippedCount = skipped,
            errorCount = errors.Count,
            errors = errors.Take(10),
            folders = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs)
        };
    }

    private async Task<object> ReindexPortfolioAsync()
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        if (string.IsNullOrWhiteSpace(settings.PortfolioRootDir) || !Directory.Exists(settings.PortfolioRootDir))
            throw new DirectoryNotFoundException($"Pasta do portfólio não encontrada: '{settings.PortfolioRootDir}'. Configure em Configurações.");

        var summary = await _jobQueue.EnqueueAsync("Indexando portfólio local", async (prog, ct) =>
            await _portfolioRepo.IndexPortfolioDirectoryAsync(settings.PortfolioRootDir, settings.MasterDbPath, settings.CoversDir, prog, ct));

        return new
        {
            summary.TotalScanned,
            summary.IndexedOrUpdated,
            summary.Errors,
            elapsedMs = (long)summary.Elapsed.TotalMilliseconds
        };
    }

    private async Task<object> ImportMasterDbAsync(string dbPath)
    {
        int updated = await _jobQueue.EnqueueAsync("Importando metadados de trophy_local.db", async (_, ct) =>
            await _portfolioRepo.ImportMasterMetadataDbAsync(dbPath, ct));
        return new { updated };
    }

    private async Task<object> BatchAutopopPortfolioAsync(JsonElement p)
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        var npwrs = p.GetProperty("npwrIds").EnumerateArray().Select(e => e.GetString()!).ToList();
        string dateStr = GetOptStr(p, "baseDateTime") ?? "now";
        DateTime baseUtc = dateStr.Equals("now", StringComparison.OrdinalIgnoreCase)
            ? DateTime.UtcNow
            : SonyTimeCodec.TryParseInputToUtc(dateStr, settings.DisplayLocalTime, out var parsed)
                ? parsed
                : throw new ArgumentException("Data/hora inválida.");

        var opts = new AutopopOptions(
            baseUtc,
            (TrophyScopeMode)GetOptInt(p, "scope", 0),
            null,
            null,
            GetOptInt(p, "intervalSeconds", 0),
            GetOptBool(p, "platinumLast", true),
            GetOptBool(p, "preserveUnlocked", false),
            GetOptStr(p, "resignAccountIdHex"));

        var (okCount, skippedConfData) = await _jobQueue.EnqueueAsync($"Autopop em lote ({npwrs.Count} jogos)", async (prog, ct) =>
        {
            int ok = 0;
            int confOnly = 0;
            for (int i = 0; i < npwrs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                prog.Report((i, npwrs.Count, npwrs[i]));
                var row = await _portfolioRepo.GetGameByNpwrAsync(npwrs[i], ct);
                if (row == null) continue;
                string titlePath = Path.Combine(row.FolderPath, "TRPTITLE.DAT");
                string transPath = Path.Combine(row.FolderPath, "TRPTRANS.DAT");
                if (!File.Exists(titlePath) || !File.Exists(transPath))
                {
                    if (!string.IsNullOrEmpty(row.ConfPath) || !string.IsNullOrEmpty(row.DataPath))
                        confOnly++;
                    continue;
                }

                if (settings.AutoBackupBeforeEdit)
                {
                    _backupService.EnsureBackup(titlePath, settings.BackupsDir, row.NpwrId);
                    _backupService.EnsureBackup(transPath, settings.BackupsDir, row.NpwrId);
                }

                if (opts.Scope == TrophyScopeMode.All && !opts.PreserveAlreadyUnlocked)
                {
                    UnlockerToolRunner.TryRunInPlace(titlePath, transPath, out _);
                }

                var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
                var storedMeta = await _portfolioRepo.GetStoredTrophyMetadataAsync(row.NpwrId, ct);
                if (storedMeta.Count > 0)
                    doc.ApplyMetadata(storedMeta, row.Title);

                _editorService.ApplyAutopop(doc, opts);
                doc.SaveToFiles(titlePath, transPath);
                await _portfolioRepo.UpsertSingleGameAsync(
                    row.NpwrId,
                    row.FolderPath,
                    row.Title,
                    row.CoverPath,
                    doc,
                    null,
                    ct,
                    confPath: row.ConfPath,
                    dataPath: row.DataPath);
                ok++;
            }
            return (ok, confOnly);
        });

        if (okCount == 0 && skippedConfData > 0)
        {
            throw new InvalidOperationException(
                $"Os {skippedConfData} jogo(s) selecionado(s) estão no formato criptografado (conf + data). " +
                "Envie para o PS4 e monte em /mnt na aba Console PS4 para editar os arquivos .DAT descriptografados.");
        }

        return new { processed = okCount, skippedConfData };
    }

    private async Task<object> BatchResignPortfolioAsync(JsonElement p)
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        var npwrs = p.GetProperty("npwrIds").EnumerateArray().Select(e => e.GetString()!).ToList();
        string hex = TrophyBinaryDocument.NormalizeAccountHex(p.GetProperty("accountIdHex").GetString()!);

        int okCount = await _jobQueue.EnqueueAsync($"Resign em lote ({npwrs.Count} jogos)", async (prog, ct) =>
        {
            int ok = 0;
            for (int i = 0; i < npwrs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                prog.Report((i, npwrs.Count, npwrs[i]));
                var row = await _portfolioRepo.GetGameByNpwrAsync(npwrs[i], ct);
                if (row == null) continue;
                string titlePath = Path.Combine(row.FolderPath, "TRPTITLE.DAT");
                string transPath = Path.Combine(row.FolderPath, "TRPTRANS.DAT");
                if (!File.Exists(titlePath) || !File.Exists(transPath)) continue;

                if (settings.AutoBackupBeforeEdit)
                {
                    _backupService.EnsureBackup(titlePath, settings.BackupsDir, row.NpwrId);
                    _backupService.EnsureBackup(transPath, settings.BackupsDir, row.NpwrId);
                }

                var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
                doc.SetAccountId(hex);
                doc.SaveToFiles(titlePath, transPath);
                await _portfolioRepo.UpsertSingleGameAsync(row.NpwrId, row.FolderPath, row.Title, row.CoverPath, doc, null, ct);
                ok++;
            }
            return ok;
        });

        return new { processed = okCount };
    }

    private async Task<object> CapturePsnProfilesAsync(JsonElement p)
    {
        string url = p.GetProperty("url").GetString()!.Trim();
        string npwrId = p.GetProperty("npwrId").GetString()!.Trim().ToUpperInvariant();
        if (!npwrId.StartsWith("NPWR", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Informe um NPWR válido (ex: NPWR12514_00).");

        var res = await _psnClient.FetchAndParseAsync(url);
        if (!res.Success && res.RequiresInteractiveBrowser && _interactiveBrowser != null)
        {
            var (html, finalUrl) = await _interactiveBrowser(url);
            if (string.IsNullOrWhiteSpace(html))
                throw new OperationCanceledException("Captura interativa cancelada.");
            url = finalUrl;
            res = await _psnClient.ParseBrowserHtmlAsync(html, url);
        }

        if (!res.Success)
            throw new InvalidOperationException(res.ErrorMessage ?? "Não foi possível extrair troféus da URL informada.");

        long profileId = await _psnRepo.SaveProfileAsync(
            npwrId,
            res.PlayerName,
            url,
            res.GameTitle,
            res.CompletionPct,
            res.Trophies);

        return new
        {
            profileId,
            npwrId,
            res.PlayerName,
            res.GameTitle,
            res.CompletionPct,
            capturedCount = res.Trophies.Count(t => t.UnlockedAtUtc.HasValue),
            totalRows = res.Trophies.Count
        };
    }

    private async Task<object> FtpListAsync(JsonElement p)
    {
        var (ip, port, user, pass) = ResolveFtpEndpoint(p);
        string path = GetOptStr(p, "path") ?? "/";
        var items = await _ftpService.ListDirectoryAsync(ip, port, user, pass, path);
        return new { path, items };
    }

    private async Task<object> FtpDeleteAsync(JsonElement p)
    {
        var (ip, port, user, pass) = ResolveFtpEndpoint(p);
        string path = p.GetProperty("path").GetString()!;
        bool isDir = p.GetProperty("isDirectory").GetBoolean();
        var (files, dirs) = await _ftpService.DeleteEntryAsync(ip, port, user, pass, path, isDir);
        return new { deletedFiles = files, deletedDirs = dirs };
    }

    private async Task<object> FtpDownloadAsync(JsonElement p)
    {
        var (ip, port, user, pass) = ResolveFtpEndpoint(p);
        string remotePath = p.GetProperty("remotePath").GetString()!;
        string localPath = p.GetProperty("localPath").GetString()!;
        await _ftpService.DownloadFileAsync(ip, port, user, pass, remotePath, localPath);
        return new { downloaded = true, localPath };
    }

    private async Task<object> FtpUploadAsync(JsonElement p)
    {
        var (ip, port, user, pass) = ResolveFtpEndpoint(p);
        string localPath = p.GetProperty("localPath").GetString()!;
        string remotePath = p.GetProperty("remotePath").GetString()!;
        await _ftpService.UploadFileAsync(ip, port, user, pass, localPath, remotePath);
        return new { uploaded = true, remotePath };
    }

    private async Task<object> FtpQuickCleanAsync(JsonElement p)
    {
        var (ip, port, user, pass) = ResolveFtpEndpoint(p);
        string userHex = p.GetProperty("userHex").GetString()!;
        bool cleanDb = GetOptBool(p, "cleanDb", true);
        bool cleanSce = GetOptBool(p, "cleanSceTrop", true);
        string? npwr = GetOptStr(p, "npwrId");

        return await _ftpService.QuickCleanUserTrophyCacheAsync(ip, port, user, pass, userHex, cleanDb, cleanSce, npwr);
    }

    private (string ip, int port, string? user, string? pass) ResolveFtpEndpoint(JsonElement p)
    {
        string? ip = GetOptStr(p, "ip");
        int port = GetOptInt(p, "ftpPort", 0);
        if (string.IsNullOrWhiteSpace(ip) && _ps4Session.CurrentConfig != null)
        {
            ip = _ps4Session.CurrentConfig.Ip;
            if (port <= 0) port = _ps4Session.CurrentConfig.FtpPort;
            return (ip, port, _ps4Session.CurrentConfig.FtpUsername, _ps4Session.CurrentConfig.FtpPassword);
        }

        if (string.IsNullOrWhiteSpace(ip))
            throw new InvalidOperationException("Informe o IP/Porta FTP ou conecte-se ao PS4.");

        return (ip, port > 0 ? port : 2121, GetOptStr(p, "username"), GetOptStr(p, "password"));
    }

    private async Task<object> Ps4BatchAutopopMntAsync(JsonElement p)
    {
        if (!_ps4Session.IsConnected)
            throw new InvalidOperationException("Conecte-se ao PS4 antes de executar Autopop em lote em /mnt.");

        int userId = GetOptInt(p, "userId", _activePs4UserId);
        if (userId == 0)
            throw new InvalidOperationException("Selecione um perfil de usuário PS4.");

        var settings = _configRepo.GetSettings(_appDataRoot);
        string dateStr = GetOptStr(p, "baseDateTime") ?? "now";
        DateTime baseUtc = dateStr.Equals("now", StringComparison.OrdinalIgnoreCase)
            ? DateTime.UtcNow
            : SonyTimeCodec.TryParseInputToUtc(dateStr, settings.DisplayLocalTime, out var parsed)
                ? parsed
                : throw new ArgumentException("Data/hora inválida para Autopop.");

        var opts = new AutopopOptions(
            baseUtc,
            (TrophyScopeMode)GetOptInt(p, "scope", 0),
            null,
            null,
            GetOptInt(p, "intervalSeconds", 0),
            GetOptBool(p, "platinumLast", true),
            GetOptBool(p, "preserveUnlocked", false),
            GetOptStr(p, "resignAccountIdHex"));
        bool unmountAfter = GetOptBool(p, "unmountAfter", true);

        var requestedIds = ParseStringArray(p, "npwrIds");
        var targets = (requestedIds is { Count: > 0 }
            ? _lastPs4Folders.Where(f => requestedIds.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            : _lastPs4Folders.Where(f => f.IsMounted))
            .ToList();

        if (targets.Count == 0)
            throw new InvalidOperationException("Nenhuma pasta montada em /mnt encontrada para Autopop em lote.");

        var (okCount, errors) = await _jobQueue.EnqueueAsync($"Autopop em lote (/mnt · {targets.Count} jogos)", async (prog, ct) =>
        {
            int ok = 0;
            var errList = new List<string>();
            var masterAll = !string.IsNullOrWhiteSpace(settings.MasterDbPath)
                ? _localDbReader.ReadAllGamesFromDb(settings.MasterDbPath)
                : new Dictionary<string, GameMetadataBundle>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var folder = targets[i];
                prog.Report((i, targets.Count, folder.Name));

                try
                {
                    string workDir = Path.Combine(_appDataRoot, "work_ps4", folder.Name);
                    var prep = await _ps4Session.PrepareTrophyForEditAsync(
                        userId,
                        folder.Name,
                        workDir,
                        isAlreadyMounted: folder.IsMounted,
                        existingHandle: folder.MountHandle,
                        ct: ct);

                    if (!prep.Success || prep.Data == null)
                    {
                        errList.Add($"{folder.Name}: {prep.Message}");
                        continue;
                    }

                    folder.IsMounted = true;
                    folder.MountHandle = prep.Data.Folder.MountHandle;

                    string titlePath = Path.Combine(workDir, "TRPTITLE.DAT");
                    string transPath = Path.Combine(workDir, "TRPTRANS.DAT");

                    if (settings.AutoBackupBeforeEdit)
                    {
                        _backupService.EnsureBackup(titlePath, settings.BackupsDir, folder.Name);
                        _backupService.EnsureBackup(transPath, settings.BackupsDir, folder.Name);
                    }

                    if (opts.Scope == TrophyScopeMode.All && !opts.PreserveAlreadyUnlocked)
                        UnlockerToolRunner.TryRunInPlace(titlePath, transPath, out _);

                    var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
                    if (_ps4Session.CachedPs4Metadata.TryGetValue(folder.Name, out var cachedMeta))
                        doc.ApplyMetadata(cachedMeta.Trophies, cachedMeta.GameTitle);
                    else if (masterAll.TryGetValue(folder.Name, out var mMeta))
                        doc.ApplyMetadata(mMeta.Trophies, mMeta.GameTitle);
                    else
                    {
                        var stored = await _portfolioRepo.GetStoredTrophyMetadataAsync(folder.Name, ct);
                        if (stored.Count > 0) doc.ApplyMetadata(stored);
                    }

                    _editorService.ApplyAutopop(doc, opts);
                    doc.SaveToFiles(titlePath, transPath);

                    if (unmountAfter)
                    {
                        var fin = await _ps4Session.FinishTrophyEditAsync(prep.Data.Folder, workDir, ct);
                        if (!fin.Success)
                        {
                            errList.Add($"{folder.Name}: {fin.Message}");
                            continue;
                        }
                        folder.IsMounted = false;
                        folder.MountHandle = 0;
                        folder.MountedAt = null;
                    }
                    else
                    {
                        var cfg = _ps4Session.CurrentConfig!;
                        await _ftpService.UploadFileAsync(cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword, titlePath, $"/mnt/{folder.Name}/TRPTITLE.DAT", ct);
                        await _ftpService.UploadFileAsync(cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword, transPath, $"/mnt/{folder.Name}/TRPTRANS.DAT", ct);
                    }

                    ok++;
                }
                catch (Exception ex)
                {
                    errList.Add($"{folder.Name}: {ex.Message}");
                }
            }

            return (ok, errList);
        });

        var existingNpwrs = await GetLivePortfolioNpwrIdsForPs4Async(_lastPs4Folders);
        return new
        {
            processed = okCount,
            errorCount = errors.Count,
            errors = errors.Take(10),
            folders = MapPs4FoldersDto(_lastPs4Folders, existingNpwrs)
        };
    }

    private static IReadOnlyList<string>? ParseStringArray(JsonElement p, string prop)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return null;
        return el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
    }

    private object GetMasterDbInfo()
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        MasterDbService.EnsureSchema(settings.MasterDbPath);
        return new
        {
            path = settings.MasterDbPath,
            defaultPath = Path.Combine(_appDataRoot, "db", "trophy_local.db"),
            stats = _masterDb.GetStats(settings.MasterDbPath)
        };
    }

    private async Task<object> EnrichMasterDbFromPortfolioAsync(JsonElement p)
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        string? masterPath = GetOptStr(p, "masterDbPath");
        if (string.IsNullOrWhiteSpace(masterPath))
            masterPath = settings.MasterDbPath;

        if (string.IsNullOrWhiteSpace(settings.PortfolioRootDir) || !Directory.Exists(settings.PortfolioRootDir))
            throw new DirectoryNotFoundException($"Pasta do portfólio não encontrada: '{settings.PortfolioRootDir}'.");

        var summary = await _jobQueue.EnqueueAsync("Enriquecendo trophy_local.db a partir do portfólio", async (prog, ct) =>
            await _masterDb.EnrichFromPortfolioAsync(masterPath, settings.PortfolioRootDir, prog, ct));

        return new
        {
            summary.TotalScanned,
            summary.GamesUpserted,
            summary.TrophiesUpserted,
            elapsedMs = (long)summary.Elapsed.TotalMilliseconds,
            stats = _masterDb.GetStats(masterPath)
        };
    }

    private async Task<object> MergeExternalMasterDbAsync(JsonElement p)
    {
        var settings = _configRepo.GetSettings(_appDataRoot);
        string? masterPath = GetOptStr(p, "masterDbPath");
        if (string.IsNullOrWhiteSpace(masterPath))
            masterPath = settings.MasterDbPath;

        string sourceDb = p.GetProperty("sourceDbPath").GetString()!;
        bool overwrite = GetOptBool(p, "overwrite", false);

        var summary = await _jobQueue.EnqueueAsync("Mesclando trophy_local.db externo", async (_, ct) =>
            await _masterDb.MergeExternalDbAsync(masterPath, sourceDb, overwrite, ct));

        return new
        {
            summary.TotalScanned,
            summary.GamesUpserted,
            summary.TrophiesUpserted,
            stats = _masterDb.GetStats(masterPath)
        };
    }

    private void OpenContainingFolderOnUi(string targetPath)
    {
        try
        {
            string full = Path.GetFullPath(targetPath);
            if (File.Exists(full))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{full}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                string dir = Directory.Exists(full) ? full : (Path.GetDirectoryName(full) ?? _appDataRoot);
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    private AppSettingsModel SaveSettings(JsonElement p)
    {
        var model = new AppSettingsModel
        {
            PortfolioRootDir = GetOptStr(p, "portfolioRootDir") ?? string.Empty,
            MasterDbPath = GetOptStr(p, "masterDbPath") ?? string.Empty,
            CoversDir = GetOptStr(p, "coversDir") ?? string.Empty,
            BackupsDir = GetOptStr(p, "backupsDir") ?? string.Empty,
            LogsDir = GetOptStr(p, "logsDir") ?? string.Empty,
            DisplayLocalTime = GetOptBool(p, "displayLocalTime", true),
            AutoBackupBeforeEdit = GetOptBool(p, "autoBackupBeforeEdit", true),
            AutoDirectApplyToPs4 = GetOptBool(p, "autoDirectApplyToPs4", true)
        };
        _configRepo.SaveSettings(model);
        return model;
    }

    private IReadOnlyList<FtpServerRow> SaveFtpServer(JsonElement p)
    {
        var row = new FtpServerRow(
            Id: GetOptLong(p, "id", 0),
            Name: p.GetProperty("name").GetString()!,
            Folder: GetOptStr(p, "folder") ?? "Meus Consoles",
            Ip: p.GetProperty("ip").GetString()!,
            FtpPort: GetOptInt(p, "ftpPort", 2121),
            DbgPort: GetOptInt(p, "dbgPort", 744),
            BinLoaderPort: GetOptInt(p, "binLoaderPort", 9020),
            LogonType: GetOptStr(p, "logonType") ?? "Anonymous",
            Username: GetOptStr(p, "username") ?? "",
            Password: GetOptStr(p, "password") ?? "",
            IsDefault: GetOptBool(p, "isDefault", false));

        _configRepo.SaveFtpServer(row);
        return _configRepo.GetFtpServers();
    }

    private object SaveResignProfile(JsonElement p)
    {
        string? avatarPath = p.TryGetProperty("avatarPath", out var avEl) && avEl.ValueKind == JsonValueKind.String
            ? avEl.GetString()
            : null;

        if (!string.IsNullOrWhiteSpace(avatarPath) && File.Exists(avatarPath))
        {
            string avatarsDir = Path.Combine(_appDataRoot, "avatars");
            Directory.CreateDirectory(avatarsDir);
            string fullAv = Path.GetFullPath(avatarPath);
            string fullDir = Path.GetFullPath(avatarsDir);
            if (!fullAv.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
            {
                string ext = Path.GetExtension(fullAv);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                string dest = Path.Combine(avatarsDir, $"avatar_{Guid.NewGuid():N}{ext.ToLowerInvariant()}");
                File.Copy(fullAv, dest, overwrite: true);
                avatarPath = dest;
            }
        }

        _configRepo.SaveResignProfile(
            GetOptLong(p, "id", 0),
            p.GetProperty("name").GetString()!,
            p.GetProperty("userIdHex").GetString()!,
            GetOptStr(p, "ps4UserName") ?? "",
            GetOptStr(p, "notes") ?? "",
            GetOptBool(p, "isDefault", false),
            avatarPath);
        return MapResignProfilesDto(_configRepo.GetResignProfiles());
    }

    private async Task<object?> PickAvatarImageAsync()
    {
        string? file = await PickFileOnUiAsync(
            "Escolha a imagem de avatar",
            "Imagens (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|Todos (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return null;

        string avatarsDir = Path.Combine(_appDataRoot, "avatars");
        Directory.CreateDirectory(avatarsDir);
        string ext = Path.GetExtension(file);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
        string dest = Path.Combine(avatarsDir, $"avatar_{Guid.NewGuid():N}{ext.ToLowerInvariant()}");
        File.Copy(file, dest, overwrite: true);

        return new
        {
            avatarPath = dest,
            avatarUrl = $"https://cover.ps4trophy.local/avatar__{Uri.EscapeDataString(Path.GetFileName(dest))}"
        };
    }

    private static IReadOnlyList<object> MapResignProfilesDto(IReadOnlyList<ResignProfileRow> rows)
    {
        return rows.Select(r => new
        {
            id = r.Id,
            name = r.Name,
            userIdHex = r.UserIdHex,
            ps4UserName = r.Ps4UserName,
            notes = r.Notes,
            isDefault = r.IsDefault,
            avatarPath = r.AvatarPath,
            avatarUrl = !string.IsNullOrWhiteSpace(r.AvatarPath) && File.Exists(r.AvatarPath)
                ? $"https://cover.ps4trophy.local/avatar__{Uri.EscapeDataString(Path.GetFileName(r.AvatarPath))}"
                : null
        }).Cast<object>().ToList();
    }

    private object CaptureUserIdFromFolder(string folderPath)
    {
        string titlePath = Path.Combine(folderPath, "TRPTITLE.DAT");
        string transPath = Path.Combine(folderPath, "TRPTRANS.DAT");
        if (!File.Exists(titlePath) || !File.Exists(transPath))
            throw new FileNotFoundException("Selecione uma pasta NPWR contendo TRPTITLE.DAT e TRPTRANS.DAT.");

        var doc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
        return new { userIdHex = doc.AccountIdHex, npwrId = doc.NpwrId };
    }

    private Task<string?> PickFolderOnUiAsync(string title)
    {
        var tcs = new TaskCompletionSource<string?>();
        void Run()
        {
            using var dlg = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
            tcs.TrySetResult(dlg.ShowDialog(_uiOwner) == DialogResult.OK ? dlg.SelectedPath : null);
        }
        if (_uiOwner?.InvokeRequired == true) _uiOwner.BeginInvoke(Run); else Run();
        return tcs.Task;
    }

    private Task<string?> PickFileOnUiAsync(string title, string filter)
    {
        var tcs = new TaskCompletionSource<string?>();
        void Run()
        {
            using var dlg = new OpenFileDialog { Title = title, Filter = filter };
            tcs.TrySetResult(dlg.ShowDialog(_uiOwner) == DialogResult.OK ? dlg.FileName : null);
        }
        if (_uiOwner?.InvokeRequired == true) _uiOwner.BeginInvoke(Run); else Run();
        return tcs.Task;
    }

    private Task<string?> PickSaveFileOnUiAsync(string defaultName)
    {
        var tcs = new TaskCompletionSource<string?>();
        void Run()
        {
            using var dlg = new SaveFileDialog { FileName = defaultName };
            tcs.TrySetResult(dlg.ShowDialog(_uiOwner) == DialogResult.OK ? dlg.FileName : null);
        }
        if (_uiOwner?.InvokeRequired == true) _uiOwner.BeginInvoke(Run); else Run();
        return tcs.Task;
    }

    private static string? GetOptStr(JsonElement p, string prop)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int GetOptInt(JsonElement p, string prop, int fallback)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(prop, out var el) && el.TryGetInt32(out int v)
            ? v
            : fallback;

    private static long GetOptLong(JsonElement p, string prop, long fallback)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(prop, out var el) && el.TryGetInt64(out long v)
            ? v
            : fallback;

    private static bool GetOptBool(JsonElement p, string prop, bool fallback)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(prop, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static IReadOnlyCollection<int>? ParseIntArray(JsonElement p, string prop)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return null;
        return el.EnumerateArray().Select(x => x.GetInt32()).ToList();
    }

    public void Dispose()
    {
        _jobQueue.Dispose();
        _ps4Session.Dispose();
        _psnClient.Dispose();
    }
}
