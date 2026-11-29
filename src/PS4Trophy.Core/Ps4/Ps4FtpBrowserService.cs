using System.Globalization;
using FluentFTP;
using PS4TrophyMount.Core.Services;

namespace PS4Trophy.Core.Ps4;

public sealed record FtpEntryItem(
    string Name,
    string FullPath,
    bool IsDirectory,
    long Size,
    DateTime? ModifiedUtc);

public sealed record QuickCleanResult(
    bool Success,
    int DeletedFiles,
    int DeletedDirectories,
    IReadOnlyList<string> CleanedPaths,
    IReadOnlyList<string> Errors);

/// <summary>
/// Cliente FTP completo sobre FluentFTP para navegar pastas do PS4, transferir arquivos de troféus,
/// detectar Account ID e executar limpezas seguras.
/// </summary>
public sealed class Ps4FtpBrowserService
{
    public event Action<string>? OnLog;

    private void Log(string msg) => OnLog?.Invoke(msg);

    private static AsyncFtpClient CreateClient(string ip, int port, string? username, string? password)
    {
        string user = string.IsNullOrWhiteSpace(username) ? "anonymous" : username.Trim();
        string pass = string.IsNullOrWhiteSpace(password) ? "anonymous" : password;

        var client = new AsyncFtpClient(ip.Trim(), user, pass, port);
        client.Config.ConnectTimeout = 10000;
        client.Config.ReadTimeout = 15000;
        client.Config.DataConnectionConnectTimeout = 10000;
        client.Config.DataConnectionType = FtpDataConnectionType.PASV;
        return client;
    }

    public async Task<bool> TestConnectionAsync(
        string ip,
        int port,
        string? username = null,
        string? password = null,
        CancellationToken ct = default)
    {
        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);
        return ftp.IsConnected;
    }

    public async Task<IReadOnlyList<FtpEntryItem>> ListDirectoryAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string remotePath,
        CancellationToken ct = default)
    {
        string normalized = NormalizeRemotePath(remotePath);
        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);

        var items = await ftp.GetListing(normalized, FtpListOption.ForceList, ct);
        return items
            .Where(i => i.Name != "." && i.Name != "..")
            .Select(i => new FtpEntryItem(
                i.Name,
                i.FullName,
                i.Type == FtpObjectType.Directory,
                i.Size,
                i.Modified == DateTime.MinValue ? null : i.Modified.ToUniversalTime()))
            .OrderByDescending(i => i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task DownloadFileAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string remoteFilePath,
        string localDestinationPath,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localDestinationPath))!);
        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);

        var status = await ftp.DownloadFile(localDestinationPath, remoteFilePath, FtpLocalExists.Overwrite, FtpVerify.None, null, ct);
        if (status != FtpStatus.Success)
            throw new IOException($"Falha ao baixar '{remoteFilePath}' via FTP (status: {status}).");
        Log($"[FTP] Baixado: {remoteFilePath} -> {localDestinationPath}");
    }

    public async Task<bool> TryDownloadFileAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string remoteFilePath,
        string localDestinationPath,
        CancellationToken ct = default)
    {
        try
        {
            await using var ftp = CreateClient(ip, port, username, password);
            await ftp.Connect(ct);
            if (!await ftp.FileExists(remoteFilePath, ct))
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localDestinationPath))!);
            var status = await ftp.DownloadFile(localDestinationPath, remoteFilePath, FtpLocalExists.Overwrite, FtpVerify.None, null, ct);
            return status == FtpStatus.Success && File.Exists(localDestinationPath) && new FileInfo(localDestinationPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task UploadFileAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string localSourcePath,
        string remoteFilePath,
        CancellationToken ct = default)
    {
        if (!File.Exists(localSourcePath))
            throw new FileNotFoundException("Arquivo local não encontrado para envio FTP.", localSourcePath);

        string normalized = NormalizeRemotePath(remoteFilePath);
        bool isMntPath = normalized.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase);

        try
        {
            await using var ftp = CreateClient(ip, port, username, password);
            await ftp.Connect(ct);

            // Em /mnt (PFS montado pelo PS4) não devemos chamar MKD/SIZE/MDTM nem verificar existência antes do STOR.
            var existsMode = isMntPath ? FtpRemoteExists.NoCheck : FtpRemoteExists.Overwrite;
            var status = await ftp.UploadFile(localSourcePath, normalized, existsMode, !isMntPath, FtpVerify.None, null, ct);
            if (status != FtpStatus.Success)
                throw new IOException($"Falha ao enviar '{localSourcePath}' para '{normalized}' (status: {status}).");

            Log($"[FTP] Enviado: {localSourcePath} -> {normalized}");
        }
        catch (Exception ex) when (isMntPath && string.IsNullOrWhiteSpace(username))
        {
            // Fallback para cliente FTP cru (STOR direto idêntico ao PS4-Mount) caso o GoldHEN rejeite pré-comandos em /mnt
            Log($"[FTP] Fallback STOR direto para {normalized} após aviso: {ex.InnerException?.Message ?? ex.Message}");
            var rawClient = new Ps4FtpClient();
            rawClient.OnLog += msg => Log(msg);
            var rawRes = await rawClient.UploadFileAsync(ip, port, localSourcePath, normalized);
            if (!rawRes.Success)
                throw new IOException($"Falha ao enviar '{normalized}' para /mnt no PS4: {rawRes.Message}", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string inner = ex.InnerException?.Message ?? ex.Message;
            throw new IOException($"Falha ao enviar '{Path.GetFileName(localSourcePath)}' para '{normalized}': {inner}", ex);
        }
    }

    public async Task<int> DownloadDirectoryFilesAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string remoteDirPath,
        string localDestDir,
        CancellationToken ct = default)
    {
        string normalized = NormalizeRemotePath(remoteDirPath);
        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);

        if (!await ftp.DirectoryExists(normalized, ct))
            return 0;

        var items = await ftp.GetListing(normalized, FtpListOption.ForceList, ct);
        var files = items.Where(i => i.Type == FtpObjectType.File).ToList();
        if (files.Count == 0)
            return 0;

        Directory.CreateDirectory(localDestDir);
        int downloaded = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string localPath = Path.Combine(localDestDir, file.Name);
            var status = await ftp.DownloadFile(localPath, file.FullName, FtpLocalExists.Overwrite, FtpVerify.None, null, ct);
            if (status != FtpStatus.Success)
                throw new IOException($"Falha ao baixar '{file.FullName}' via FTP (status: {status}).");
            downloaded++;
        }

        Log($"[FTP] Pasta baixada: {normalized} -> {localDestDir} ({downloaded} arquivo(s))");
        return downloaded;
    }

    public async Task<int> UploadDirectoryFilesAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string localSourceDir,
        string remoteDirPath,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(localSourceDir))
            throw new DirectoryNotFoundException($"Pasta local não encontrada: {localSourceDir}");

        string[] files = Directory.GetFiles(localSourceDir, "*", SearchOption.TopDirectoryOnly);
        if (files.Length == 0)
            return 0;

        string normalized = NormalizeRemotePath(remoteDirPath);
        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);

        await ftp.CreateDirectory(normalized, true, ct);
        int uploaded = 0;
        foreach (string localFile in files)
        {
            ct.ThrowIfCancellationRequested();
            string remoteFile = $"{normalized}/{Path.GetFileName(localFile)}";
            var status = await ftp.UploadFile(localFile, remoteFile, FtpRemoteExists.Overwrite, true, FtpVerify.None, null, ct);
            if (status != FtpStatus.Success)
                throw new IOException($"Falha ao enviar '{localFile}' para '{remoteFile}' (status: {status}).");
            uploaded++;
        }

        Log($"[FTP] Pasta enviada: {localSourceDir} -> {normalized} ({uploaded} arquivo(s))");
        return uploaded;
    }

    public async Task<(int files, int dirs)> DeleteEntryAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string remotePath,
        bool isDirectory,
        CancellationToken ct = default)
    {
        string normalized = NormalizeRemotePath(remotePath);
        if (normalized == "/" || normalized == "/user" || normalized == "/user/home")
            throw new InvalidOperationException($"Exclusão bloqueada por segurança no caminho raiz '{normalized}'.");

        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);

        if (!isDirectory)
        {
            await ftp.DeleteFile(normalized, ct);
            Log($"[FTP] Arquivo deletado: {normalized}");
            return (1, 0);
        }

        return await DeleteDirectoryRecursiveInternalAsync(ftp, normalized, ct);
    }

    public async Task<QuickCleanResult> QuickCleanUserTrophyCacheAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string userFolderHex,
        bool cleanDb,
        bool cleanSceTrop,
        string? specificNpwr = null,
        CancellationToken ct = default)
    {
        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(specificNpwr))
        {
            targets.Add($"/user/home/{userFolderHex}/trophy/data/{specificNpwr.Trim()}");
            targets.Add($"/user/home/{userFolderHex}/trophy/conf/{specificNpwr.Trim()}");
        }
        else
        {
            if (cleanDb) targets.Add($"/user/home/{userFolderHex}/trophy/db");
            if (cleanSceTrop) targets.Add($"/user/home/{userFolderHex}/trophy/data/sce_trop");
        }

        int totalFiles = 0;
        int totalDirs = 0;
        var cleaned = new List<string>();
        var errors = new List<string>();

        await using var ftp = CreateClient(ip, port, username, password);
        await ftp.Connect(ct);

        foreach (var target in targets)
        {
            try
            {
                if (!await ftp.DirectoryExists(target, ct))
                    continue;

                var (f, d) = await DeleteDirectoryRecursiveInternalAsync(ftp, target, ct);
                totalFiles += f;
                totalDirs += d;
                cleaned.Add(target);
                Log($"[FTP] Pasta limpa: {target} ({f} arquivos, {d} subpastas)");
            }
            catch (Exception ex)
            {
                errors.Add($"{target}: {ex.Message}");
                Log($"[FTP] Erro ao limpar {target}: {ex.Message}");
            }
        }

        return new QuickCleanResult(errors.Count == 0, totalFiles, totalDirs, cleaned, errors);
    }

    /// <summary>
    /// Tenta descobrir o Account ID hexadecimal (8 bytes) de um usuário do PS4 via /user/home/{uid}/np/account_id.dat.
    /// </summary>
    public async Task<string?> TryReadPs4UserAccountIdHexAsync(
        string ip,
        int port,
        string? username,
        string? password,
        string userFolderHex,
        CancellationToken ct = default)
    {
        try
        {
            await using var ftp = CreateClient(ip, port, username, password);
            await ftp.Connect(ct);
            string accFile = $"/user/home/{userFolderHex}/np/account_id.dat";
            if (!await ftp.FileExists(accFile, ct))
                return null;

            byte[] bytes = await ftp.DownloadBytes(accFile, ct);
            if (bytes is { Length: >= 8 })
            {
                // account_id.dat armazena 8 bytes little-endian no PS4 ou ASCII hex dependendo do firmware;
                // se os 8 bytes formam ASCII hex não, convertemos respeitando ordem padrão de arquivo.
                if (bytes.Length >= 16 && bytes.Take(16).All(b => Uri.IsHexDigit((char)b)))
                {
                    return System.Text.Encoding.ASCII.GetString(bytes, 0, 16).ToLowerInvariant();
                }

                // No account_id.dat binário (8 bytes), o valor é armazenado em little-endian enquanto TRPTITLE/TRPTRANS usam big-endian
                byte[] copy = bytes.Take(8).Reverse().ToArray();
                string hex = Convert.ToHexString(copy).ToLowerInvariant();
                if (ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong val) && val != 0)
                    return hex;
            }
        }
        catch
        {
            // Silencioso: fallback será extrair de qualquer TRPTRANS.DAT montado
        }
        return null;
    }

    private static async Task<(int files, int dirs)> DeleteDirectoryRecursiveInternalAsync(
        AsyncFtpClient ftp,
        string path,
        CancellationToken ct)
    {
        int files = 0;
        int dirs = 0;
        var items = await ftp.GetListing(path, FtpListOption.ForceList, ct);

        foreach (var item in items)
        {
            if (item.Name == "." || item.Name == "..") continue;
            if (item.Type == FtpObjectType.Directory)
            {
                var sub = await DeleteDirectoryRecursiveInternalAsync(ftp, item.FullName, ct);
                files += sub.files;
                dirs += sub.dirs;
            }
            else if (item.Type == FtpObjectType.File)
            {
                await ftp.DeleteFile(item.FullName, ct);
                files++;
            }
        }

        await ftp.DeleteDirectory(path, ct);
        dirs++;
        return (files, dirs);
    }

    private static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        string clean = path.Replace('\\', '/').Trim();
        if (!clean.StartsWith('/')) clean = "/" + clean;
        return clean.Length > 1 ? clean.TrimEnd('/') : clean;
    }
}
