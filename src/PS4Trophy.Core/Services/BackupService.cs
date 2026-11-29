namespace PS4Trophy.Core.Services;

/// <summary>
/// Gerencia backups automáticos (.bak) antes de sobrescrever TRPTITLE.DAT e TRPTRANS.DAT.
/// </summary>
public sealed class BackupService
{
    public void EnsureBackup(string filePath, string? backupRootDir = null, string? npwrId = null)
    {
        if (!File.Exists(filePath)) return;

        string bakPath = filePath + ".bak";
        if (!File.Exists(bakPath))
            File.Copy(filePath, bakPath, overwrite: false);

        if (!string.IsNullOrWhiteSpace(backupRootDir) && !string.IsNullOrWhiteSpace(npwrId))
        {
            string centralDir = Path.Combine(backupRootDir, npwrId);
            Directory.CreateDirectory(centralDir);
            string centralFile = Path.Combine(centralDir, Path.GetFileName(filePath) + ".orig.bak");
            if (!File.Exists(centralFile))
                File.Copy(filePath, centralFile, overwrite: false);
        }
    }
}
