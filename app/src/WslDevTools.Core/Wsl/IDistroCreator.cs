using System.Diagnostics;
using System.Text;
using WslDevTools.Core.Configs;

namespace WslDevTools.Core.Wsl;

public interface IDistroCreator
{
    /// <summary>
    /// New-DevDistro.ps1 を子プロセスで起動し、stdout / stderr の各行を
    /// <paramref name="onLine"/> に逐次転送する。失敗時 (ExitCode != 0) は例外。
    /// CancellationToken で kill 可能。
    /// </summary>
    Task CreateAsync(
        string distroName,
        Action<string> onLine,
        CancellationToken ct = default);

    /// <summary>
    /// Repair-DevDistro.ps1 を子プロセスで起動し、既存 distro に init-distro.sh を
    /// 再適用する (idempotent)。半端初期化の修復 / init スクリプト更新の行き渡らせに使う。
    /// </summary>
    Task RepairAsync(
        string distroName,
        Action<string> onLine,
        CancellationToken ct = default);
}

public sealed class DistroCreator : IDistroCreator
{
    private readonly IAppSettingsStore? _settingsStore;
    private readonly string? _scriptsDirOverride;
    private readonly string? _wslRootOverride;
    private readonly string _powerShellExePath;

    public DistroCreator(IAppSettingsStore settingsStore, string? powerShellExePath = null)
    {
        _settingsStore     = settingsStore;
        _powerShellExePath = powerShellExePath ?? "powershell.exe";
    }

    /// <summary>テスト用: scriptsDir / wslRoot を直接指定する。</summary>
    public DistroCreator(string scriptsDir, string wslRoot, string? powerShellExePath = null)
    {
        _scriptsDirOverride = scriptsDir;
        _wslRootOverride    = wslRoot;
        _powerShellExePath  = powerShellExePath ?? "powershell.exe";
    }

    private async Task<(string scriptsDir, string wslRoot, string rootfsCacheDir)> ResolvePathsAsync(CancellationToken ct)
    {
        if (_scriptsDirOverride is not null && _wslRootOverride is not null)
        {
            return (_scriptsDirOverride, _wslRootOverride, Path.Combine(_scriptsDirOverride, ".cache"));
        }
        if (_settingsStore is null)
        {
            return (@"C:\wsl\scripts", @"C:\wsl", @"C:\wsl\scripts\.cache");
        }
        var s = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return (
            AppSettingsPaths.ScriptsDir(s),
            AppSettingsPaths.ResolveWslRoot(s),
            AppSettingsPaths.RootfsCacheDir(s));
    }

    public async Task CreateAsync(
        string distroName,
        Action<string> onLine,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distroName))
            throw new ArgumentException("distroName は空にできません", nameof(distroName));
        if (onLine is null) throw new ArgumentNullException(nameof(onLine));

        var (scriptsDir, wslRoot, rootfsCacheDir) = await ResolvePathsAsync(ct);
        var scriptPath = Path.Combine(scriptsDir, "New-DevDistro.ps1");
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException($"New-DevDistro.ps1 が見つかりません: {scriptPath}", scriptPath);

        // PsRunner と同じ理由で、Microsoft.PowerShell.* モジュールを明示的に読み込ませる。
        // -File 起動だと auto-load が動くので問題ないことが多いが、念のため -Command で
        // prelude を仕込んでから スクリプトをドット呼び出しではなく、& で起動する。
        var args = $" -Name '{EscapeSingleQuotes(distroName)}'"
                 + $" -WslRoot '{EscapeSingleQuotes(wslRoot)}'"
                 + $" -RootfsCache '{EscapeSingleQuotes(rootfsCacheDir)}'";

        await RunPsScriptAsync(scriptPath, args, scriptsDir, onLine, ct);
    }

    public async Task RepairAsync(
        string distroName,
        Action<string> onLine,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distroName))
            throw new ArgumentException("distroName は空にできません", nameof(distroName));
        if (onLine is null) throw new ArgumentNullException(nameof(onLine));

        var (scriptsDir, _, _) = await ResolvePathsAsync(ct);
        var scriptPath = Path.Combine(scriptsDir, "Repair-DevDistro.ps1");
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException($"Repair-DevDistro.ps1 が見つかりません: {scriptPath}", scriptPath);

        // Repair は -Name のみ。WslRoot は内部で固定パスを使わず、init-distro.sh は
        // /mnt/c 経由で読み込むため scriptsDir からの相対パスのみで足りる。
        var args = $" -Name '{EscapeSingleQuotes(distroName)}'";

        await RunPsScriptAsync(scriptPath, args, scriptsDir, onLine, ct);
    }

    /// <summary>
    /// powershell.exe -Command で 1 本の PS スクリプトを起動し、stdout/stderr の各行を
    /// onLine に逐次転送する。CancellationToken で kill 可能。ExitCode != 0 で例外。
    /// </summary>
    private async Task RunPsScriptAsync(
        string scriptPath,
        string args,
        string workingDirectory,
        Action<string> onLine,
        CancellationToken ct)
    {
        // WSL_UTF8=1 は wsl.exe (recent WSL) に stderr/stdout を UTF-8 で出力させる
        // フラグ。これが無いと wsl.exe は既定で UTF-16 LE を吐き、PS->C# の経路で
        // UTF-8 として decode された結果、ログが文字化けする (例: `wsl: ...` 警告)。
        var prelude = string.Join(" ",
            "Import-Module Microsoft.PowerShell.Utility -Force;",
            "Import-Module Microsoft.PowerShell.Management -Force;",
            "$OutputEncoding = [Text.UTF8Encoding]::new();",
            "[Console]::OutputEncoding = [Text.UTF8Encoding]::new();",
            "$env:WSL_UTF8 = '1';",
            "$ErrorActionPreference = 'Stop';");
        var command = prelude + $" & '{EscapeSingleQuotes(scriptPath)}'" + args;

        var psi = new ProcessStartInfo(_powerShellExePath)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding  = Encoding.UTF8,
            WorkingDirectory       = workingDirectory,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-OutputFormat");
        psi.ArgumentList.Add("Text");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };

        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        p.ErrorDataReceived  += (_, e) => { if (e.Data is not null) onLine("[stderr] " + e.Data); };

        if (!p.Start())
            throw new InvalidOperationException($"Failed to start {_powerShellExePath}");

        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        await using var _ = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(true); } catch { /* best effort */ }
        });

        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (p.ExitCode != 0)
        {
            var scriptName = Path.GetFileName(scriptPath);
            throw new InvalidOperationException(
                $"{scriptName} が exit code {p.ExitCode} で終了しました。");
        }
    }

    private static string EscapeSingleQuotes(string s) => s.Replace("'", "''");
}
