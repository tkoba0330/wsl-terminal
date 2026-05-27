using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace WslDevTools.Core.Wsl;

public sealed class WslCli : IWslCli
{
    private static readonly Regex Ipv4Regex =
        new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);

    public async Task<IReadOnlyList<DistroInfo>> ListDistrosAsync(CancellationToken ct = default)
    {
        var allNames     = await RunWslUtf16Async(["-l", "-q"], allowNonZeroExit: false, ct);
        var runningNames = await RunWslUtf16Async(["-l", "-q", "--running"], allowNonZeroExit: true, ct);
        var runningSet   = new HashSet<string>(runningNames, StringComparer.OrdinalIgnoreCase);

        return allNames
            .Select(n => new DistroInfo(n, runningSet.Contains(n)))
            .ToList();
    }

    public async Task StartAsync(string distroName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distroName))
            throw new ArgumentException("distroName is required", nameof(distroName));

        // `wsl -d <name> -- true` で distro を起動 (true は即終了するが distro VM は残る)。
        var (_, stderr, exitCode) = await RunProcessAsync(
            "wsl.exe", ["-d", distroName, "--", "true"], Encoding.UTF8, ct);
        if (exitCode != 0)
            throw new InvalidOperationException(
                $"wsl --start ({distroName}) failed with exit {exitCode}. stderr: {stderr.Trim()}");
    }

    public async Task StopAsync(string distroName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distroName))
            throw new ArgumentException("distroName is required", nameof(distroName));

        var (_, stderr, exitCode) = await RunProcessAsync(
            "wsl.exe", ["--terminate", distroName], Encoding.Unicode, ct);
        if (exitCode != 0)
            throw new InvalidOperationException(
                $"wsl --terminate ({distroName}) failed with exit {exitCode}. stderr: {stderr.Trim()}");
    }

    public async Task UnregisterAsync(string distroName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distroName))
            throw new ArgumentException("distroName is required", nameof(distroName));

        // 既に未登録なら wsl.exe は exit 非 0 + stderr "ディストリビューションが見つかりません".
        // rollback 用途では「未登録なら no-op」が便利なので、まず terminate (ベストエフォート)
        // してから unregister を投げ、exit code は exception 化しない方針。
        try
        {
            await RunProcessAsync("wsl.exe", ["--terminate", distroName], Encoding.Unicode, ct);
        }
        catch { /* terminate 失敗は無視 (元々動いていない可能性) */ }

        // unregister の exit code は確認しない。失敗時の戻り値判別は呼び出し側で
        // ListDistrosAsync を後で読むか、 stderr を見て行う想定。
        await RunProcessAsync("wsl.exe", ["--unregister", distroName], Encoding.Unicode, ct);
    }

    public async Task<string?> GetIpAsync(string distroName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distroName)) return null;

        // `wsl -d <name> -- hostname -I` の標準出力は Linux 側 (UTF-8) からそのまま流れる。
        // Windows 側 wsl.exe のログは UTF-16LE だが、`--` 以降は子プロセスの素の出力。
        // 経験的に hostname -I は ASCII のみなので UTF-8 で読めば確実。
        var stdout = await RunWslUtf8Async(
            ["-d", distroName, "--", "hostname", "-I"],
            allowNonZeroExit: true,
            ct);

        if (string.IsNullOrWhiteSpace(stdout)) return null;

        var match = Ipv4Regex.Match(stdout);
        return match.Success ? match.Value : null;
    }

    private static async Task<List<string>> RunWslUtf16Async(string[] args, bool allowNonZeroExit, CancellationToken ct)
    {
        var (stdout, _, exitCode) = await RunProcessAsync("wsl.exe", args, Encoding.Unicode, ct);

        if (exitCode != 0)
        {
            // `wsl.exe -l -q --running` returns non-zero when no distros are running.
            if (allowNonZeroExit)
                return new List<string>();

            throw new InvalidOperationException(
                $"wsl.exe exited with code {exitCode}.");
        }

        return stdout
            .Split(['\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Trim('\0').Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    private static async Task<string> RunWslUtf8Async(string[] args, bool allowNonZeroExit, CancellationToken ct)
    {
        var (stdout, stderr, exitCode) = await RunProcessAsync("wsl.exe", args, Encoding.UTF8, ct);

        if (exitCode != 0 && !allowNonZeroExit)
        {
            throw new InvalidOperationException(
                $"wsl.exe exited with code {exitCode}. stderr: {stderr.Trim()}");
        }

        return stdout;
    }

    private static async Task<(string stdout, string stderr, int exitCode)> RunProcessAsync(
        string fileName, string[] args, Encoding encoding, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding  = encoding,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        await using var _ = ct.Register(() => { try { p.Kill(true); } catch { /* best effort */ } });

        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);

        await p.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return (stdout, stderr, p.ExitCode);
    }
}
