using System.Diagnostics;

namespace PS4Trophy.Core.Services;

/// <summary>
/// Executa o binário auxiliar tools\unlocker.exe em segundo plano (sem janela) para inicializar/desbloquear
/// todos os registros de troféus possíveis em TRPTITLE.DAT + TRPTRANS.DAT antes da aplicação de timestamps.
/// </summary>
public static class UnlockerToolRunner
{
    public static string? FindExecutablePath()
    {
        string[] directCandidates =
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "unlocker.exe"),
            Path.Combine(AppContext.BaseDirectory, "unlocker.exe")
        };

        foreach (string c in directCandidates)
        {
            if (File.Exists(c)) return c;
        }

        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            string probe = Path.Combine(dir, "tools", "unlocker.exe");
            if (File.Exists(probe)) return probe;
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    public static bool TryRunInPlace(string titleDatPath, string transDatPath, out string details)
    {
        details = string.Empty;
        string? exe = FindExecutablePath();
        if (string.IsNullOrEmpty(exe))
        {
            details = "tools\\unlocker.exe não localizado; usando motor nativo C#.";
            return false;
        }

        if (!File.Exists(titleDatPath) || !File.Exists(transDatPath))
        {
            details = "Arquivos TRPTITLE.DAT / TRPTRANS.DAT não encontrados para unlocker.exe.";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--title");
            psi.ArgumentList.Add(titleDatPath);
            psi.ArgumentList.Add("--trns");
            psi.ArgumentList.Add(transDatPath);
            psi.ArgumentList.Add("--in-place");

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                details = "Falha ao iniciar processo unlocker.exe.";
                return false;
            }

            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(30_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                details = "Timeout ao aguardar unlocker.exe.";
                return false;
            }

            details = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            details = ex.Message;
            return false;
        }
    }
}
