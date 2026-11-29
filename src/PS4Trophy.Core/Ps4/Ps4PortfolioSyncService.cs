using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Services;
using PS4TrophyMount.Core.Models;

namespace PS4Trophy.Core.Ps4;

public sealed record PortfolioImportItemResult(
    string NpwrId,
    string LocalFolderPath,
    string GameTitle,
    string? CoverPath,
    GameMetadataBundle? Metadata,
    TrophyBinaryDocument? Document,
    bool Imported,
    string StatusMessage,
    string ConfPath = "",
    string DataPath = "");

/// <summary>
/// Sincroniza conjuntos de troféus entre PS4 e o portfólio local no formato real do console:
/// conf (/user/trophy/conf/NPWR: TROPHY.TRP + TRPPARAM.INI) e data (/user/home/{uid}/trophy/data/NPWR: sealedkey + trophy.img).
/// </summary>
public sealed class Ps4PortfolioSyncService
{
    private readonly Ps4SessionManager _session;

    public Ps4PortfolioSyncService(Ps4SessionManager session)
    {
        _session = session;
    }

    public async Task<IReadOnlyList<PortfolioImportItemResult>> ImportNewGamesFromPs4Async(
        int userId,
        IReadOnlyList<TrophyFolder> ps4Folders,
        ISet<string> existingPortfolioNpwrIds,
        string portfolioRootDir,
        string coversDir,
        string tempConfDir,
        bool overwriteExisting = false,
        IProgress<(int done, int total, string currentNpwr)>? progress = null,
        CancellationToken ct = default)
    {
        var cfg = _session.CurrentConfig
            ?? throw new InvalidOperationException("Conecte-se ao PS4 antes de importar pastas do console.");

        string confRoot = Path.Combine(portfolioRootDir, "conf");
        string dataRoot = Path.Combine(portfolioRootDir, "data");
        Directory.CreateDirectory(confRoot);
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(coversDir);

        string userHex = userId.ToString("x8");
        var targets = ps4Folders
            .Where(f => overwriteExisting || !existingPortfolioNpwrIds.Contains(f.Name))
            .ToList();

        var results = new List<PortfolioImportItemResult>(targets.Count);
        int done = 0;

        foreach (var folder in targets)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((done, targets.Count, folder.Name));

            string localConfDir = Path.Combine(confRoot, folder.Name);
            string localDataDir = Path.Combine(dataRoot, folder.Name);

            try
            {
                string remoteSharedConf = $"/user/trophy/conf/{folder.Name}";
                string remoteUserConf = $"/user/home/{userHex}/trophy/conf/{folder.Name}";
                string remoteData = $"/user/home/{userHex}/trophy/data/{folder.Name}";

                int confFiles = await _session.FtpBrowser.DownloadDirectoryFilesAsync(
                    cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword,
                    remoteSharedConf, localConfDir, ct);

                if (confFiles == 0)
                {
                    confFiles = await _session.FtpBrowser.DownloadDirectoryFilesAsync(
                        cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword,
                        remoteUserConf, localConfDir, ct);
                }

                int dataFiles = await _session.FtpBrowser.DownloadDirectoryFilesAsync(
                    cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword,
                    remoteData, localDataDir, ct);

                if (confFiles == 0 && dataFiles == 0)
                {
                    results.Add(new PortfolioImportItemResult(
                        folder.Name,
                        localConfDir,
                        folder.GameTitle ?? folder.Name,
                        null,
                        null,
                        null,
                        false,
                        $"Nenhum arquivo encontrado em {remoteSharedConf} nem em {remoteData}."));
                    done++;
                    continue;
                }

                GameMetadataBundle? chosenMeta = null;
                string? coverPath = null;
                string coverFile = Path.Combine(coversDir, $"{folder.Name}.png");

                string trpPath = Path.Combine(localConfDir, "TROPHY.TRP");
                if (File.Exists(trpPath))
                {
                    chosenMeta = TrpArchiveReader.ExtractMetadata(trpPath, _session.DbReader, folder.Name);
                    if (!File.Exists(coverFile))
                    {
                        byte[]? iconBytes = TrpArchiveReader.ExtractIconBytes(trpPath);
                        if (iconBytes is { Length: > 0 })
                        {
                            await File.WriteAllBytesAsync(coverFile, iconBytes, ct);
                        }
                    }
                    if (File.Exists(coverFile))
                        coverPath = coverFile;
                    else if (TrpArchiveReader.ExtractIconBytes(trpPath) != null)
                        coverPath = $"trp://{trpPath}";
                }

                if (chosenMeta == null)
                {
                    string sfmPath = Path.Combine(localConfDir, "TROPCONF.SFM");
                    if (File.Exists(sfmPath))
                        chosenMeta = _session.DbReader.TryReadFromTropConfSfm(sfmPath, folder.Name);
                }

                if (chosenMeta == null && _session.CachedPs4Metadata.TryGetValue(folder.Name, out var dbMeta))
                    chosenMeta = dbMeta;

                if (coverPath == null && File.Exists(coverFile))
                    coverPath = coverFile;
                else if (coverPath == null && File.Exists(Path.Combine(localConfDir, "ICON0.PNG")))
                    coverPath = Path.Combine(localConfDir, "ICON0.PNG");

                results.Add(new PortfolioImportItemResult(
                    folder.Name,
                    Directory.Exists(localConfDir) ? localConfDir : localDataDir,
                    chosenMeta?.GameTitle ?? folder.GameTitle ?? folder.Name,
                    coverPath,
                    chosenMeta,
                    null,
                    true,
                    $"Importado ({confFiles} arquivo(s) conf + {dataFiles} arquivo(s) data)",
                    Directory.Exists(localConfDir) ? localConfDir : string.Empty,
                    Directory.Exists(localDataDir) ? localDataDir : string.Empty));
            }
            catch (Exception ex)
            {
                results.Add(new PortfolioImportItemResult(
                    folder.Name, localConfDir, folder.GameTitle ?? folder.Name, null, null, null, false, ex.Message));
            }

            done++;
            progress?.Report((done, targets.Count, folder.Name));
        }

        return results;
    }

    public async Task<(bool success, string message, int uploadedFiles)> PushConfDataToPs4Async(
        int userId,
        string npwrId,
        string? confDir,
        string? dataDir,
        CancellationToken ct = default)
    {
        var cfg = _session.CurrentConfig
            ?? throw new InvalidOperationException("Conecte-se ao PS4 antes de enviar pastas conf/data.");

        string userHex = userId.ToString("x8");
        int totalFiles = 0;

        if (!string.IsNullOrWhiteSpace(confDir) && Directory.Exists(confDir))
        {
            totalFiles += await _session.FtpBrowser.UploadDirectoryFilesAsync(
                cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword,
                confDir, $"/user/trophy/conf/{npwrId}", ct);
        }

        if (!string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(dataDir))
        {
            totalFiles += await _session.FtpBrowser.UploadDirectoryFilesAsync(
                cfg.Ip, cfg.FtpPort, cfg.FtpUsername, cfg.FtpPassword,
                dataDir, $"/user/home/{userHex}/trophy/data/{npwrId}", ct);
        }

        if (totalFiles == 0)
            return (false, $"Nenhum arquivo encontrado em conf/data para {npwrId}.", 0);

        return (true, $"{npwrId} enviado ao PS4 ({totalFiles} arquivo(s) conf+data).", totalFiles);
    }
}
