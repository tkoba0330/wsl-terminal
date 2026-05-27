using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using WslDevTools.Core.Configs;

namespace WslDevTools.Core.Wsl;

/// <summary>
/// <see cref="IGitHubAuthSetup"/> の実装。wsl.exe を直接起動し、
/// distro 内の gh CLI に PAT を stdin で食わせて認証を行う。
///
/// セキュリティ要点:
/// <list type="bullet">
///   <item>PAT 値の文字列化は <see cref="SecureStringToPlain"/> 内に局所化し、
///         try / finally で必ず <see cref="Marshal.ZeroFreeBSTR"/> + 文字配列 0 埋めする</item>
///   <item>子プロセスへは ArgumentList ではなく <see cref="StreamWriter"/> 経由 (stdin)</item>
///   <item>一時ファイルを介さない (file system 痕跡を残さない)</item>
///   <item>進捗ログ・例外メッセージには gh CLI の stdout/stderr のみ載せ、PAT 値は載せない</item>
/// </list>
/// </summary>
public sealed class GitHubAuthSetup : IGitHubAuthSetup
{
    private readonly IGitHubConfigStore _contracts;
    private readonly ITokenStateStore   _state;
    private readonly string             _wslUser;

    public GitHubAuthSetup(
        IGitHubConfigStore contracts,
        ITokenStateStore   state,
        string?            wslUser = null)
    {
        _contracts = contracts;
        _state     = state;
        _wslUser   = string.IsNullOrWhiteSpace(wslUser) ? "dev" : wslUser;
    }

    public async Task<SetupResult> RunAsync(
        string            distro,
        SecureString      pat,
        Action<string>    onLine,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distro))
            throw new ArgumentException("distro は必須です", nameof(distro));
        ArgumentNullException.ThrowIfNull(pat);
        ArgumentNullException.ThrowIfNull(onLine);

        // 契約取得
        onLine("Loading contract from github.config.psd1...");
        var contracts = await _contracts.LoadContractsAsync(ct);
        var contract  = contracts.FirstOrDefault(c =>
            string.Equals(c.Distro, distro, StringComparison.Ordinal));

        if (contract is null)
            throw new InvalidOperationException(
                $"distro '{distro}' は github.config.psd1 (Tokens) に未定義です。先にエントリを追加してください。");

        // 認証実行 (PAT は SecureStringToPlain の中だけで文字列化、即破棄)
        onLine($"[1/3] Authenticating in distro '{distro}' (gh auth login --with-token)...");
        var loginOutput = await SecureStringToPlain(pat, async plain =>
        {
            return await RunGhAuthLoginAsync(distro, _wslUser, plain, onLine, ct);
        });

        // gh auth status 確認
        onLine("[2/3] gh auth status...");
        var status = await RunWslCommandAsync(
            new[] { "gh", "auth", "status" },
            distro, _wslUser, stdin: null, ct);
        AppendLines(status.Stdout, onLine);
        AppendLines(status.Stderr, onLine);

        if (status.ExitCode != 0)
        {
            // 認証失敗。state は更新しない。
            onLine($"gh auth status failed with exit code {status.ExitCode}.");
            return new SetupResult(
                Success:           false,
                Output:            CombineOutput("auth status", status),
                AccessibleRepos:   Array.Empty<string>(),
                InaccessibleRepos: contract.Repos.ToList(),
                StateUpdated:      false);
        }

        // リポジトリアクセス検証
        onLine($"[3/3] Verifying repository access for {contract.Repos.Count} repo(s)...");
        var accessible   = new List<string>();
        var inaccessible = new List<string>();
        foreach (var repo in contract.Repos)
        {
            ct.ThrowIfCancellationRequested();
            onLine($"  Checking: {repo} ...");
            var rv = await RunWslCommandAsync(
                new[] { "gh", "repo", "view", repo, "--json", "nameWithOwner", "-q", ".nameWithOwner" },
                distro, _wslUser, stdin: null, ct);

            if (rv.ExitCode == 0 && !string.IsNullOrWhiteSpace(rv.Stdout))
            {
                onLine($"    OK : {rv.Stdout.Trim()}");
                accessible.Add(repo);
            }
            else
            {
                onLine($"    NG : {repo}");
                if (!string.IsNullOrWhiteSpace(rv.Stderr))
                    onLine($"         (stderr: {rv.Stderr.Trim()})");
                inaccessible.Add(repo);
            }
        }

        // state.json 更新
        // gh auth login が成功した時点で「PAT は登録された」と判定し state は更新する。
        // 個別 repo のアクセス失敗は権限ミスマッチである可能性があり、UI 側で警告表示する。
        var today   = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expires = DateTime.Now
            .AddDays(contract.ExpirationDays > 0 ? contract.ExpirationDays : 30)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Re-setup PAT が成功したら contractEditedOn (ドリフトフラグ) はクリアする。
        onLine("Updating state.json (.gh-tokens.state.json)...");
        await _state.UpsertAsync(
            distro,
            new TokenStateEntry(
                IssuedOn:         today,
                ExpiresOn:        expires,
                VerifiedOn:       today,
                ContractEditedOn: null),
            ct);

        var success = inaccessible.Count == 0;
        onLine(success
            ? $"Done. {accessible.Count}/{contract.Repos.Count} repos accessible. Expires: {expires}"
            : $"Done with warnings. {accessible.Count}/{contract.Repos.Count} repos accessible. Expires: {expires}");

        return new SetupResult(
            Success:           success,
            Output:            $"auth status:\n{status.Stdout}\n{status.Stderr}".Trim(),
            AccessibleRepos:   accessible,
            InaccessibleRepos: inaccessible,
            StateUpdated:      true);
    }

    /// <summary>
    /// wsl.exe を起動して <c>gh auth login --with-token</c> を呼び、stdin に PAT を渡す。
    /// 戻り値は gh の stdout/stderr (PAT 値は含まない)。
    /// </summary>
    private static async Task<string> RunGhAuthLoginAsync(
        string             distro,
        string             user,
        string             plainToken,
        Action<string>     onLine,
        CancellationToken  ct)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute        = false,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding  = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-d");        psi.ArgumentList.Add(distro);
        psi.ArgumentList.Add("-u");        psi.ArgumentList.Add(user);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("gh");
        psi.ArgumentList.Add("auth");
        psi.ArgumentList.Add("login");
        psi.ArgumentList.Add("--with-token");
        psi.ArgumentList.Add("--hostname");
        psi.ArgumentList.Add("github.com");

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start wsl.exe for gh auth login.");

        await using (var _ = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } }))
        {
            // stdin に PAT を書き込んで即閉じる。改行は付けない (gh は EOF まで読む)。
            // PAT 文字列はここで一回だけ Process パイプに流し、以後 string への参照は呼び出し側で破棄される。
            try
            {
                await p.StandardInput.WriteAsync(plainToken.AsMemory(), ct);
                await p.StandardInput.FlushAsync(ct);
            }
            finally
            {
                p.StandardInput.Close();
            }

            var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            // gh CLI は通常 stdout に何も吐かず stderr に "! Authentication complete." 等を出す。
            // どちらにも PAT 値は含まれないことを GitHub CLI 仕様で確認済み。
            AppendLines(stdout, onLine);
            AppendLines(stderr, onLine);

            if (p.ExitCode != 0)
                throw new InvalidOperationException(
                    $"gh auth login failed (exit={p.ExitCode}). " +
                    $"stderr: {Sanitize(stderr).Trim()}");

            return stdout + (string.IsNullOrEmpty(stderr) ? string.Empty : "\n" + stderr);
        }
    }

    private readonly record struct WslRun(string Stdout, string Stderr, int ExitCode);

    private static async Task<WslRun> RunWslCommandAsync(
        string[]           cmd,
        string             distro,
        string             user,
        string?            stdin,
        CancellationToken  ct)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute        = false,
            RedirectStandardInput  = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding  = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(distro);
        psi.ArgumentList.Add("-u"); psi.ArgumentList.Add(user);
        psi.ArgumentList.Add("--");
        foreach (var a in cmd) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start wsl.exe.");

        await using var _ = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });

        if (stdin is not null)
        {
            try
            {
                await p.StandardInput.WriteAsync(stdin.AsMemory(), ct);
                await p.StandardInput.FlushAsync(ct);
            }
            finally
            {
                p.StandardInput.Close();
            }
        }

        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);

        return new WslRun(await stdoutTask, await stderrTask, p.ExitCode);
    }

    /// <summary>
    /// SecureString を一時的に plain string に変換し <paramref name="action"/> に渡す。
    /// action 完了後 (例外時も) 必ず BSTR を ZeroFreeBSTR で破棄し、string オブジェクトの
    /// 内部バッファも (CLR が許す範囲で) 0 埋めする。
    ///
    /// 注意: .NET の string は不変なため、GC が回収するまで完全に痕跡を消すことはできない。
    /// しかし string オブジェクトを直接受け渡すよりは寿命を最短化できる。
    /// </summary>
    private static async Task<string> SecureStringToPlain(
        SecureString secure, Func<string, Task<string>> action)
    {
        IntPtr bstr = IntPtr.Zero;
        string? plain = null;
        try
        {
            bstr  = Marshal.SecureStringToBSTR(secure);
            plain = Marshal.PtrToStringBSTR(bstr);
            return await action(plain);
        }
        finally
        {
            if (bstr != IntPtr.Zero) Marshal.ZeroFreeBSTR(bstr);
            // string 自体は不変だが、内部バッファを unsafe で 0 埋めしておく
            if (plain is not null) ZeroOutString(plain);
        }
    }

    /// <summary>
    /// string の内部バッファを 0 埋めする (best-effort)。
    /// インターン化された string や同値な別 string が存在する場合は影響範囲がある可能性があるため、
    /// PAT のように高エントロピーで非インターン化される文字列にのみ使うこと。
    /// </summary>
    private static unsafe void ZeroOutString(string s)
    {
        if (s.Length == 0) return;
        fixed (char* p = s)
        {
            for (int i = 0; i < s.Length; i++) p[i] = '\0';
        }
    }

    private static void AppendLines(string text, Action<string> onLine)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var safe = Sanitize(line);
            if (!string.IsNullOrWhiteSpace(safe)) onLine(safe);
        }
    }

    /// <summary>
    /// 念のため出力からトークン形式の文字列をマスクする防御フィルタ。
    /// gh CLI の正常系出力には PAT は含まれないが、将来仕様変更があっても漏れないように。
    /// </summary>
    private static string Sanitize(string line)
    {
        if (string.IsNullOrEmpty(line)) return line;
        // github_pat_xxx... / ghp_xxx... 形式をマスク
        line = System.Text.RegularExpressions.Regex.Replace(
            line, @"github_pat_[A-Za-z0-9_]+", "github_pat_***");
        line = System.Text.RegularExpressions.Regex.Replace(
            line, @"\bghp_[A-Za-z0-9]+", "ghp_***");
        return line;
    }

    private static string CombineOutput(string label, WslRun r) =>
        $"{label} (exit={r.ExitCode}):\nstdout: {r.Stdout}\nstderr: {r.Stderr}".Trim();
}
