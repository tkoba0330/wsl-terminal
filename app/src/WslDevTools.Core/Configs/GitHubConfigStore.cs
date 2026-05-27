using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WslDevTools.Core.PowerShell;

namespace WslDevTools.Core.Configs;

public sealed class GitHubConfigStore : IGitHubConfigStore
{
    private readonly PsRunner _ps;

    /// <summary>
    /// _Validate-GitHubConfig.ps1 と一致する Permissions の許可キー一覧。Metadata 必須は別途 validator で強制。
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedPermissionKeys = new[]
    {
        "Contents", "Issues", "PullRequests", "Metadata",
        "Actions", "Administration", "Codespaces", "Deployments",
        "Environments", "Pages", "Secrets", "Variables", "Webhooks",
        "Workflows", "RepositoryAdvisories", "RepositoryProjects",
    };

    public static readonly IReadOnlyList<string> AllowedPermissionValues = new[]
    {
        "read", "write", "none",
    };

    private readonly IAppSettingsStore? _settingsStore;
    private readonly string? _scriptsDirOverride;

    public GitHubConfigStore(PsRunner ps, IAppSettingsStore settingsStore)
        : this(ps, settingsStore, scriptsDirOverride: null) { }

    /// <summary>テスト用: scriptsDir を直接指定する。</summary>
    public GitHubConfigStore(PsRunner ps, string scriptsDir)
        : this(ps, settingsStore: null, scriptsDirOverride: scriptsDir) { }

    private GitHubConfigStore(PsRunner ps, IAppSettingsStore? settingsStore, string? scriptsDirOverride)
    {
        _ps = ps;
        _settingsStore = settingsStore;
        _scriptsDirOverride = scriptsDirOverride;
    }

    private async Task<string> GetScriptsDirAsync(CancellationToken ct = default)
    {
        if (_scriptsDirOverride is not null) return _scriptsDirOverride;
        if (_settingsStore is null) return @"C:\wsl\scripts";
        var s = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return AppSettingsPaths.ScriptsDir(s);
    }

    public async Task<IReadOnlyList<TokenContract>> LoadContractsAsync(CancellationToken ct = default)
    {
        var scriptsDir   = await GetScriptsDirAsync(ct);
        var validatePath = Path.Combine(scriptsDir, "_Validate-GitHubConfig.ps1");
        var configPath   = Path.Combine(scriptsDir, "github.config.psd1");
        // 注意: PS 5.1 では `,$arr | ConvertTo-Json` がラッパーになるため必ず -InputObject 形式。
        var script = $@"
. '{EscapeSingleQuotes(validatePath)}'
$cfg = Get-ValidatedGitHubConfig -ConfigPath '{EscapeSingleQuotes(configPath)}'
$arr = @($cfg.Tokens | ForEach-Object {{
    $perms = @{{}}
    foreach ($k in $_.Permissions.Keys) {{ $perms[$k] = [string]$_.Permissions[$k] }}
    [pscustomobject]@{{
        Distro         = $_.Distro
        Description    = $_.Description
        Repos          = @($_.Repos)
        Permissions    = $perms
        ExpirationDays = $_.ExpirationDays
    }}
}})
ConvertTo-Json -InputObject $arr -Depth 10
";

        var dtos = await _ps.InvokeJsonArrayAsync<JsonShape.TokenContractDto>(script, ct);

        return dtos
            .Where(t => !string.IsNullOrWhiteSpace(t.Distro))
            .Select(t => new TokenContract(
                Distro:         t.Distro!,
                Description:    t.Description ?? string.Empty,
                Repos:          t.Repos ?? new List<string>(),
                Permissions:    t.Permissions ?? new Dictionary<string, string>(),
                ExpirationDays: t.ExpirationDays))
            .ToList();
    }

    public async Task AppendContractAsync(TokenContract newContract, CancellationToken ct = default)
    {
        if (newContract is null) throw new ArgumentNullException(nameof(newContract));
        if (string.IsNullOrWhiteSpace(newContract.Distro))
            throw new ArgumentException("Distro は空にできません", nameof(newContract));

        var scriptsDir = await GetScriptsDirAsync(ct);
        var configPath = Path.Combine(scriptsDir, "github.config.psd1");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"config 不在: {configPath}", configPath);

        var rawBytes = await File.ReadAllBytesAsync(configPath, ct);
        var (originalText, hadBom) = DecodeUtf8(rawBytes);

        // `Tokens` 配列の閉じ ')' を特定
        var closeParenIndex = FindTokensCloseParenIndex(originalText);
        if (closeParenIndex < 0)
            throw new InvalidOperationException(
                "github.config.psd1 の Tokens 配列の閉じ括弧 ')' を特定できませんでした。" +
                "ファイル末尾の構造を確認してください。");

        // `)` の行頭位置を求める (直前の '\n' の次)
        int insertIndex = closeParenIndex;
        while (insertIndex > 0 && originalText[insertIndex - 1] != '\n')
            insertIndex--;

        var newline = DetectNewline(originalText);
        var entryText = BuildEntryText(newContract, newline);

        var prefix = EnsureBlankLineBefore(originalText, insertIndex, newline);

        var newText = originalText.Substring(0, insertIndex)
                    + prefix
                    + entryText
                    + originalText.Substring(insertIndex);

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom);
        await File.WriteAllTextAsync(configPath, newText, encoding, ct);

        try
        {
            await ValidateAsync(ct);
        }
        catch
        {
            try { await File.WriteAllBytesAsync(configPath, rawBytes, CancellationToken.None); }
            catch { /* best effort */ }
            throw;
        }
    }

    public async Task<bool> UpdateContractAsync(TokenContract updated, CancellationToken ct = default)
    {
        if (updated is null) throw new ArgumentNullException(nameof(updated));
        if (string.IsNullOrWhiteSpace(updated.Distro))
            throw new ArgumentException("Distro は空にできません", nameof(updated));

        var scriptsDir = await GetScriptsDirAsync(ct);
        var configPath = Path.Combine(scriptsDir, "github.config.psd1");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"config 不在: {configPath}", configPath);

        var rawBytes = await File.ReadAllBytesAsync(configPath, ct);
        var (originalText, hadBom) = DecodeUtf8(rawBytes);
        var newline = DetectNewline(originalText);

        var lines = originalText.Split(new[] { newline }, StringSplitOptions.None);

        if (!TryFindEntryRange(lines, updated.Distro, out int braceOpen, out int braceClose))
            return false;

        // ヘッダーコメントブロック (連続する `# ` 行) も置換対象に含める
        int headerStart = braceOpen;
        for (int j = braceOpen - 1; j >= 0; j--)
        {
            var t = lines[j].TrimStart();
            if (t.StartsWith("#"))
            {
                headerStart = j;
                continue;
            }
            break;
        }

        // 新エントリテキストを生成 (BuildEntryText は末尾に空行 1 行を付加するので削る)
        var entryWithBlankLine = BuildEntryText(updated, newline);
        // 末尾の余分な改行を取り除く: BuildEntryText は最後に `<nl>` を 2 個追加している (closing brace + blank line)
        // ここでは置換用に末尾の "blank line" 部 (1 つの newline) を取り除く
        var entryText = entryWithBlankLine;
        if (entryText.EndsWith(newline + newline, StringComparison.Ordinal))
        {
            entryText = entryText.Substring(0, entryText.Length - newline.Length);
        }

        // 行配列で範囲置換: [headerStart, braceClose] を新エントリで置換
        var newLines = new List<string>(lines.Length);
        for (int i = 0; i < headerStart; i++) newLines.Add(lines[i]);

        // entryText は末尾 newline で終わる文字列。これを行に分解して 1 行ずつ追加。
        // ただし末尾の空文字 (最後の改行の後) は除外する。
        var entryLines = entryText.Split(new[] { newline }, StringSplitOptions.None);
        // 末尾要素が "" なら除去 (改行で終わっているケース)
        if (entryLines.Length > 0 && entryLines[entryLines.Length - 1].Length == 0)
        {
            for (int i = 0; i < entryLines.Length - 1; i++) newLines.Add(entryLines[i]);
        }
        else
        {
            newLines.AddRange(entryLines);
        }

        for (int i = braceClose + 1; i < lines.Length; i++) newLines.Add(lines[i]);

        var newText = string.Join(newline, newLines);

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom);
        await File.WriteAllTextAsync(configPath, newText, encoding, ct);

        try
        {
            await ValidateAsync(ct);
        }
        catch
        {
            try { await File.WriteAllBytesAsync(configPath, rawBytes, CancellationToken.None); }
            catch { /* best effort */ }
            throw;
        }

        return true;
    }

    public async Task<bool> RemoveContractAsync(string distro, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distro))
            throw new ArgumentException("distro は空にできません", nameof(distro));

        var scriptsDir = await GetScriptsDirAsync(ct);
        var configPath = Path.Combine(scriptsDir, "github.config.psd1");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"config 不在: {configPath}", configPath);

        var rawBytes = await File.ReadAllBytesAsync(configPath, ct);
        var (originalText, hadBom) = DecodeUtf8(rawBytes);
        var newline = DetectNewline(originalText);

        var lines = originalText.Split(new[] { newline }, StringSplitOptions.None);

        if (!TryFindEntryRange(lines, distro, out int braceOpen, out int braceClose))
            return false;

        // ヘッダーコメントブロックを含めるため @{ の直前の連続コメント行も削除対象
        int removeStart = braceOpen;
        for (int j = braceOpen - 1; j >= 0; j--)
        {
            var t = lines[j].TrimStart();
            if (t.StartsWith("#"))
            {
                removeStart = j;
                continue;
            }
            break;
        }

        int removeEnd = braceClose;
        // 直後の空白行を吸収
        if (removeEnd + 1 < lines.Length && string.IsNullOrWhiteSpace(lines[removeEnd + 1]))
        {
            removeEnd = removeEnd + 1;
        }

        var newLines = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (i >= removeStart && i <= removeEnd) continue;
            newLines.Add(lines[i]);
        }
        var newText = string.Join(newline, newLines);

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom);
        await File.WriteAllTextAsync(configPath, newText, encoding, ct);

        try
        {
            await ValidateAsync(ct);
        }
        catch
        {
            try { await File.WriteAllBytesAsync(configPath, rawBytes, CancellationToken.None); }
            catch { /* best effort */ }
            throw;
        }

        return true;
    }

    /// <summary>
    /// 行配列から <c>Distro = '&lt;distro&gt;'</c> を含むエントリの <c>@{</c>/<c>}</c> 範囲を求める。
    /// 見つからなければ false。
    /// </summary>
    private static bool TryFindEntryRange(string[] lines, string distro, out int braceOpen, out int braceClose)
    {
        braceOpen  = -1;
        braceClose = -1;
        var quoted = "'" + distro.Replace("'", "''") + "'";
        var regex = new Regex(
            @"^\s*Distro\s*=\s*" + Regex.Escape(quoted) + @"\s*$");

        for (int i = 0; i < lines.Length; i++)
        {
            if (!regex.IsMatch(lines[i])) continue;

            int open = -1;
            for (int j = i - 1; j >= 0; j--)
            {
                var t = lines[j].TrimStart();
                if (t.StartsWith("@{")) { open = j; break; }
            }
            if (open < 0) continue;

            int depth = 1;
            int close = -1;
            for (int j = open + 1; j < lines.Length; j++)
            {
                foreach (var c in lines[j])
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) { close = j; break; }
                    }
                }
                if (close >= 0) break;
            }
            if (close < 0) continue;

            braceOpen  = open;
            braceClose = close;
            return true;
        }
        return false;
    }

    private async Task ValidateAsync(CancellationToken ct)
    {
        var scriptsDir   = await GetScriptsDirAsync(ct);
        var validatePath = Path.Combine(scriptsDir, "_Validate-GitHubConfig.ps1");
        var configPath   = Path.Combine(scriptsDir, "github.config.psd1");
        var script = $@"
. '{EscapeSingleQuotes(validatePath)}'
[void](Get-ValidatedGitHubConfig -ConfigPath '{EscapeSingleQuotes(configPath)}')
'OK'
";
        var stdout = await _ps.InvokeAsync(script, ct);
        if (!stdout.Contains("OK"))
            throw new InvalidOperationException(
                "Get-ValidatedGitHubConfig が想定外の出力を返しました: " + stdout.Trim());
    }

    /// <summary>
    /// hashtable リテラルブロックを生成。インデントは 4-space (Tokens 配列の中なので)。
    /// 末尾には空行 1 行を含める。
    /// </summary>
    private static string BuildEntryText(TokenContract c, string nl)
    {
        var sb = new StringBuilder();

        var firstLineDesc = ExtractFirstLine(c.Description, maxLen: 80);

        sb.Append("    # ----------------------------------------------------------------").Append(nl);
        sb.Append("    # 対象 distro       : ").Append(SanitizeComment(c.Distro)).Append(nl);
        sb.Append("    # 主な用途         : ").Append(firstLineDesc).Append(nl);
        sb.Append("    # ----------------------------------------------------------------").Append(nl);
        sb.Append("    @{").Append(nl);
        sb.Append("      Distro         = '").Append(PsEscape(c.Distro)).Append("'").Append(nl);
        sb.Append("      Description    = '").Append(PsEscape(c.Description)).Append("'").Append(nl);

        // Repos
        if (c.Repos is null || c.Repos.Count == 0)
        {
            sb.Append("      Repos          = @()").Append(nl);
        }
        else if (c.Repos.Count == 1)
        {
            sb.Append("      Repos          = @('").Append(PsEscape(c.Repos[0])).Append("')").Append(nl);
        }
        else
        {
            sb.Append("      Repos          = @(").Append(nl);
            for (int i = 0; i < c.Repos.Count; i++)
            {
                sb.Append("        '").Append(PsEscape(c.Repos[i])).Append("'");
                if (i < c.Repos.Count - 1) sb.Append(",");
                sb.Append(nl);
            }
            sb.Append("      )").Append(nl);
        }

        // Permissions: 安定した順番で出力 (許可リスト準拠)
        sb.Append("      Permissions    = @{").Append(nl);
        var perms = c.Permissions ?? new Dictionary<string, string>();
        // AllowedPermissionKeys に含まれる順 + Metadata は必ず最後 (見た目上の慣行に合わせる)
        var ordered = new List<KeyValuePair<string, string>>();
        foreach (var k in AllowedPermissionKeys)
        {
            if (k == "Metadata") continue;
            if (perms.TryGetValue(k, out var v)) ordered.Add(new KeyValuePair<string, string>(k, v));
        }
        // 許可リスト外のキーがあったら末尾に追加 (validator が reject するが書き出しはしておく)
        foreach (var kv in perms)
        {
            if (kv.Key == "Metadata") continue;
            if (!AllowedPermissionKeys.Contains(kv.Key))
                ordered.Add(kv);
        }

        foreach (var kv in ordered)
        {
            sb.Append("        ")
              .Append(kv.Key.PadRight(12))
              .Append(" = '").Append(PsEscape(kv.Value)).Append("'")
              .Append(nl);
        }
        // Metadata は必須なので必ず最後に出力 (なければ 'read' を補う)
        var metaValue = perms.TryGetValue("Metadata", out var mv) && !string.IsNullOrWhiteSpace(mv)
            ? mv
            : "read";
        sb.Append("        ")
          .Append("Metadata".PadRight(12))
          .Append(" = '").Append(PsEscape(metaValue)).Append("'")
          .Append(nl);
        sb.Append("      }").Append(nl);

        sb.Append("      ExpirationDays = ")
          .Append(c.ExpirationDays.ToString(CultureInfo.InvariantCulture))
          .Append(nl);

        sb.Append("    }").Append(nl);
        sb.Append(nl); // 末尾に空行
        return sb.ToString();
    }

    /// <summary>
    /// `Tokens` 配列の閉じ括弧 ')' の位置を特定。
    /// アルゴリズム: 末尾から最初の '}' (= ルート hashtable の閉じ) を見つけ、その前の
    /// 最後に出現する ')' を Tokens 配列の閉じとみなす。
    /// </summary>
    private static int FindTokensCloseParenIndex(string text)
    {
        int rootCloseIdx = -1;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == '}')
            {
                rootCloseIdx = i;
                break;
            }
            if (!char.IsWhiteSpace(text[i]))
            {
                return -1;
            }
        }
        if (rootCloseIdx < 0) return -1;

        for (int i = rootCloseIdx - 1; i >= 0; i--)
        {
            if (text[i] == ')')
            {
                return i;
            }
            if (!char.IsWhiteSpace(text[i]))
            {
                return -1;
            }
        }
        return -1;
    }

    private static string EnsureBlankLineBefore(string text, int insertIndex, string nl)
    {
        int newlineCount = 0;
        for (int i = insertIndex - 1; i >= 0; i--)
        {
            char c = text[i];
            if (c == '\n')
            {
                newlineCount++;
                if (newlineCount >= 2) return string.Empty;
            }
            else if (c == '\r')
            {
                continue;
            }
            else if (char.IsWhiteSpace(c))
            {
                continue;
            }
            else
            {
                break;
            }
        }
        return newlineCount >= 2 ? string.Empty : nl;
    }

    private static string DetectNewline(string text)
    {
        var idx = text.IndexOf('\n');
        if (idx > 0 && text[idx - 1] == '\r') return "\r\n";
        return idx >= 0 ? "\n" : "\r\n";
    }

    private static (string text, bool hadBom) DecodeUtf8(byte[] bytes)
    {
        bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var noBomBytes = hasBom ? bytes.AsSpan(3).ToArray() : bytes;
        return (Encoding.UTF8.GetString(noBomBytes), hasBom);
    }

    private static string PsEscape(string s) => s.Replace("'", "''");

    private static string SanitizeComment(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    /// <summary>
    /// Description の 1 行目のみ (改行で打ち切り)、長さ maxLen 以内に切り詰めて返す。
    /// </summary>
    private static string ExtractFirstLine(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var first = s;
        int nl = first.IndexOfAny(new[] { '\r', '\n' });
        if (nl >= 0) first = first.Substring(0, nl);
        first = first.Trim();
        if (first.Length > maxLen) first = first.Substring(0, maxLen);
        return first;
    }

    private static string EscapeSingleQuotes(string s) => s.Replace("'", "''");
}
