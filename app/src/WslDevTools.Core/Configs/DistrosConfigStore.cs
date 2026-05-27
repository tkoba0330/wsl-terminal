using System.Globalization;
using System.Text;
using WslDevTools.Core.PowerShell;

namespace WslDevTools.Core.Configs;

public sealed class DistrosConfigStore : IDistrosConfigStore
{
    private readonly PsRunner _ps;
    private readonly IAppSettingsStore? _settingsStore;
    private readonly string? _scriptsDirOverride;

    public DistrosConfigStore(PsRunner ps, IAppSettingsStore settingsStore)
        : this(ps, settingsStore, scriptsDirOverride: null) { }

    /// <summary>テスト用: scriptsDir を直接指定する。</summary>
    public DistrosConfigStore(PsRunner ps, string scriptsDir)
        : this(ps, settingsStore: null, scriptsDirOverride: scriptsDir) { }

    private DistrosConfigStore(PsRunner ps, IAppSettingsStore? settingsStore, string? scriptsDirOverride)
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

    public async Task<IReadOnlyList<DistroDefinition>> LoadAsync(CancellationToken ct = default)
    {
        var scriptsDir   = await GetScriptsDirAsync(ct);
        var validatePath = Path.Combine(scriptsDir, "_Validate-DistrosConfig.ps1");
        var configPath   = Path.Combine(scriptsDir, "distros.config.psd1");

        // PowerShell スクリプトでバリデーション関数を dot-source し、結果を pscustomobject に整形して
        // ConvertTo-Json で返す。
        // 注意: PS 5.1 では `,$arr | ConvertTo-Json` が `{value:[...],Count:N}` ラッパーで出力されるため、
        // 必ず `ConvertTo-Json -InputObject @(...)` の **パラメータ形式** を使う (PS 5.1 / 7 両対応)。
        var script = $@"
. '{EscapeSingleQuotes(validatePath)}'
$cfg = Get-ValidatedDistrosConfig -ConfigPath '{EscapeSingleQuotes(configPath)}'
$arr = @($cfg.Distros | ForEach-Object {{
    [pscustomobject]@{{
        Name           = $_.Name
        TargetSystem   = $_.TargetSystem
        Purpose        = $_.Purpose
        Repository     = $_.Repository
    }}
}})
ConvertTo-Json -InputObject $arr -Depth 10
";

        var dtos = await _ps.InvokeJsonArrayAsync<JsonShape.DistroDto>(script, ct);

        return dtos
            .Where(d => !string.IsNullOrWhiteSpace(d.Name))
            .Select(d => new DistroDefinition(
                Name:         d.Name!,
                TargetSystem: d.TargetSystem ?? string.Empty,
                Purpose:      d.Purpose ?? string.Empty,
                Repository:   d.Repository))
            .ToList();
    }

    public async Task AppendDistroAsync(DistroDefinition newDistro, CancellationToken ct = default)
    {
        if (newDistro is null) throw new ArgumentNullException(nameof(newDistro));
        if (string.IsNullOrWhiteSpace(newDistro.Name))
            throw new ArgumentException("Name は空にできません", nameof(newDistro));

        var scriptsDir = await GetScriptsDirAsync(ct);
        var configPath = Path.Combine(scriptsDir, "distros.config.psd1");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"config 不在: {configPath}", configPath);

        // 1. 元ファイルをそのまま読み込み (BOM/改行コードは Encoding 判定後に再現)
        var rawBytes = await File.ReadAllBytesAsync(configPath, ct);
        var (originalText, hadBom) = DecodeUtf8(rawBytes);

        // 2. 末尾近辺の `  )` (Distros 配列の閉じ括弧) を検出する。最終 '}' (root hashtable) の
        //    直前に最後に出現する単独 ')' を `Distros = @( ... )` の閉じとみなす。
        //    挿入は `)` を含む行の **行頭** に対して行う (= 直前の改行文字の直後)。
        //    こうすると `)` 行の元のインデントが残り、新エントリの後に元の `  )` がそのまま
        //    続く形になる。
        var closeParenIndex = FindDistrosCloseParenIndex(originalText);
        if (closeParenIndex < 0)
            throw new InvalidOperationException(
                "distros.config.psd1 の Distros 配列の閉じ括弧 ')' を特定できませんでした。" +
                "ファイル末尾の構造を確認してください。");

        // `)` の行頭位置を求める (直前の '\n' の次)
        int insertIndex = closeParenIndex;
        while (insertIndex > 0 && originalText[insertIndex - 1] != '\n')
            insertIndex--;

        var newline = DetectNewline(originalText);
        var entryText = BuildEntryText(newDistro, newline);

        // 既存末尾と新エントリの間に空行を 1 行確保するため、挿入位置の前にどれだけ
        // 空行があるかを見る。
        var prefix = EnsureBlankLineBefore(originalText, insertIndex, newline);

        // 3. 文字列構築 → ファイル書き戻し (UTF-8 BOM 維持)
        var newText = originalText.Substring(0, insertIndex)
                    + prefix
                    + entryText
                    + originalText.Substring(insertIndex);

        // 4. backup に元バイト列を保持しておき、validation 失敗時に書き戻す。
        var backupBytes = rawBytes;

        // 5. 書き出し: BOM の有無は元ファイルに合わせる
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom);
        await File.WriteAllTextAsync(configPath, newText, encoding, ct);

        // 6. validation: Get-ValidatedDistrosConfig を再実行
        try
        {
            await ValidateAsync(ct);
        }
        catch
        {
            // rollback: 元のバイト列を書き戻す
            try
            {
                await File.WriteAllBytesAsync(configPath, backupBytes, CancellationToken.None);
            }
            catch
            {
                // best effort
            }
            throw;
        }
    }

    private async Task ValidateAsync(CancellationToken ct)
    {
        var scriptsDir   = await GetScriptsDirAsync(ct);
        var validatePath = Path.Combine(scriptsDir, "_Validate-DistrosConfig.ps1");
        var configPath   = Path.Combine(scriptsDir, "distros.config.psd1");
        var script = $@"
. '{EscapeSingleQuotes(validatePath)}'
[void](Get-ValidatedDistrosConfig -ConfigPath '{EscapeSingleQuotes(configPath)}')
'OK'
";
        var stdout = await _ps.InvokeAsync(script, ct);
        if (!stdout.Contains("OK"))
            throw new InvalidOperationException(
                "Get-ValidatedDistrosConfig が想定外の出力を返しました: " + stdout.Trim());
    }

    public async Task<bool> RemoveDistroAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("name は空にできません", nameof(name));

        var scriptsDir = await GetScriptsDirAsync(ct);
        var configPath = Path.Combine(scriptsDir, "distros.config.psd1");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"config 不在: {configPath}", configPath);

        var rawBytes = await File.ReadAllBytesAsync(configPath, ct);
        var (originalText, hadBom) = DecodeUtf8(rawBytes);
        var newline = DetectNewline(originalText);

        var lines = originalText.Split(new[] { newline }, StringSplitOptions.None);

        if (!TryLocateEntry(lines, name, out var braceOpen, out var braceClose))
            return false;

        // ヘッダーコメントブロックを含めるため、@{ の直前にある連続した
        // `# ----` から `# ----` までのコメント行 (および空白行) を削除対象に含める。
        int removeStart = braceOpen;
        for (int j = braceOpen - 1; j >= 0; j--)
        {
            var t = lines[j].TrimStart();
            if (t.StartsWith("#"))
            {
                removeStart = j;
                continue;
            }
            // コメント連続が切れたら停止
            break;
        }

        // 削除範囲の前後の空白行も整える: removeStart の直前の空行を削除しない
        int removeEnd = braceClose;
        // エントリ末尾の `}` の次に空白行があれば吸収 (区切りの空行を消すため)
        if (removeEnd + 1 < lines.Length && string.IsNullOrWhiteSpace(lines[removeEnd + 1]))
        {
            removeEnd = removeEnd + 1;
        }

        // 新しい行配列を構築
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

    public async Task<bool> UpdateDistroAsync(DistroDefinition updated, CancellationToken ct = default)
    {
        if (updated is null) throw new ArgumentNullException(nameof(updated));
        if (string.IsNullOrWhiteSpace(updated.Name))
            throw new ArgumentException("Name は空にできません", nameof(updated));

        var scriptsDir = await GetScriptsDirAsync(ct);
        var configPath = Path.Combine(scriptsDir, "distros.config.psd1");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"config 不在: {configPath}", configPath);

        var rawBytes = await File.ReadAllBytesAsync(configPath, ct);
        var (originalText, hadBom) = DecodeUtf8(rawBytes);
        var newline = DetectNewline(originalText);

        var lines = originalText.Split(new[] { newline }, StringSplitOptions.None);

        if (!TryLocateEntry(lines, updated.Name, out var braceOpen, out var braceClose))
            return false;

        // 該当 @{ 行のインデント (e.g. "    ") をそのまま継承する。
        // body は 2 段深い (e.g. "      Name = ...")。
        var entryIndent = ExtractLeadingWhitespace(lines[braceOpen]);
        var bodyIndent  = entryIndent + "  ";

        // 新しい @{ ... } ブロックを再構築 (コメントブロックには触らない)
        var rebuilt = BuildEntryBody(updated, entryIndent, bodyIndent, newline);

        var newLines = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (i == braceOpen)
            {
                // 再構築ブロックを 1 件として挿入 (改行で split して個別行に展開)
                foreach (var bl in rebuilt.Split(new[] { newline }, StringSplitOptions.None))
                    newLines.Add(bl);
                continue;
            }
            if (i > braceOpen && i <= braceClose)
            {
                // 元エントリの中身はスキップ
                continue;
            }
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
    /// 指定 Name を持つ distro エントリを行配列から探し、その `@{` 行と対応する `}` 行を返す。
    /// 見つからなければ false。
    /// </summary>
    private static bool TryLocateEntry(string[] lines, string name, out int braceOpenLine, out int braceCloseLine)
    {
        braceOpenLine  = -1;
        braceCloseLine = -1;

        var quoted = "'" + name.Replace("'", "''") + "'";
        var regex = new System.Text.RegularExpressions.Regex(
            @"^\s*Name\s*=\s*" + System.Text.RegularExpressions.Regex.Escape(quoted) + @"\s*$");

        for (int i = 0; i < lines.Length; i++)
        {
            if (!regex.IsMatch(lines[i])) continue;

            // 上方向に遡って最寄りの `@{` を見つける (同じインデント階層)
            int braceOpen = -1;
            for (int j = i - 1; j >= 0; j--)
            {
                var t = lines[j].TrimStart();
                if (t.StartsWith("@{")) { braceOpen = j; break; }
            }
            if (braceOpen < 0) continue;

            // 下方向に下り、対応する `}` を見つける (ネスト考慮)
            int depth = 1;
            int braceClose = -1;
            for (int j = braceOpen + 1; j < lines.Length; j++)
            {
                foreach (var c in lines[j])
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) { braceClose = j; break; }
                    }
                }
                if (braceClose >= 0) break;
            }
            if (braceClose < 0) continue;

            braceOpenLine  = braceOpen;
            braceCloseLine = braceClose;
            return true;
        }
        return false;
    }

    private static string ExtractLeadingWhitespace(string line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
        return line.Substring(0, i);
    }

    /// <summary>
    /// `@{ ... }` ブロックのみを生成する (周囲のコメント・空行は付けない)。
    /// 末尾改行は付けない。
    /// </summary>
    private static string BuildEntryBody(DistroDefinition d, string entryIndent, string bodyIndent, string nl)
    {
        var sb = new StringBuilder();
        sb.Append(entryIndent).Append("@{").Append(nl);
        sb.Append(bodyIndent).Append("Name         = '").Append(PsEscape(d.Name)).Append("'").Append(nl);
        sb.Append(bodyIndent).Append("TargetSystem = '").Append(PsEscape(d.TargetSystem)).Append("'").Append(nl);
        sb.Append(bodyIndent).Append("Purpose      = '").Append(PsEscape(d.Purpose)).Append("'").Append(nl);
        if (!string.IsNullOrWhiteSpace(d.Repository))
        {
            sb.Append(bodyIndent).Append("Repository   = '").Append(PsEscape(d.Repository!)).Append("'").Append(nl);
        }
        sb.Append(entryIndent).Append("}");  // 末尾の改行は呼び出し側で行配列に展開時に付くため省略
        return sb.ToString();
    }

    private static string BuildEntryText(DistroDefinition d, string nl)
    {
        var sb = new StringBuilder();

        // 既存末尾と区別するため空行 1 行とインデント 4 スペース
        sb.Append("    # ----------------------------------------------------------------").Append(nl);
        sb.Append("    # 対象システム  : ").Append(SanitizeComment(d.TargetSystem)).Append(nl);
        sb.Append("    # 主な用途      : ").Append(SanitizeComment(d.Purpose)).Append(nl);
        if (!string.IsNullOrWhiteSpace(d.Repository))
        {
            sb.Append("    # 関連リポジトリ: ").Append(SanitizeComment(d.Repository!)).Append(nl);
        }
        sb.Append("    # ----------------------------------------------------------------").Append(nl);
        sb.Append("    @{").Append(nl);
        sb.Append("      Name         = '").Append(PsEscape(d.Name)).Append("'").Append(nl);
        sb.Append("      TargetSystem = '").Append(PsEscape(d.TargetSystem)).Append("'").Append(nl);
        sb.Append("      Purpose      = '").Append(PsEscape(d.Purpose)).Append("'").Append(nl);
        if (!string.IsNullOrWhiteSpace(d.Repository))
        {
            sb.Append("      Repository   = '").Append(PsEscape(d.Repository!)).Append("'").Append(nl);
        }
        sb.Append("    }").Append(nl);
        sb.Append(nl); // 末尾に空行
        return sb.ToString();
    }

    /// <summary>
    /// `Distros` 配列の閉じ括弧 ')' の位置を特定。
    /// アルゴリズム: 末尾から最初の '}' (= ルート hashtable の閉じ) を見つけ、その前の
    /// 最後に出現する ')' を Distros 配列の閉じとみなす。
    /// </summary>
    private static int FindDistrosCloseParenIndex(string text)
    {
        // 末尾から '}' (ルート hashtable closing) を探す
        int rootCloseIdx = -1;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == '}')
            {
                rootCloseIdx = i;
                break;
            }
            // それ以外の非空白文字が先に来たらフォーマット不正
            if (!char.IsWhiteSpace(text[i]))
            {
                return -1;
            }
        }
        if (rootCloseIdx < 0) return -1;

        // rootCloseIdx より前で最後に出てくる ')' を探す
        for (int i = rootCloseIdx - 1; i >= 0; i--)
        {
            if (text[i] == ')')
            {
                return i;
            }
            if (!char.IsWhiteSpace(text[i]))
            {
                // ')' より先に他の非空白に当たった = フォーマット不正
                return -1;
            }
        }
        return -1;
    }

    /// <summary>
    /// 挿入位置の直前の行に既に空行があれば空文字、なければ改行 1 個を返す。
    /// </summary>
    private static string EnsureBlankLineBefore(string text, int insertIndex, string nl)
    {
        // 挿入位置直前の改行を最大 2 個まで遡って探し、改行 2 個 (= 空行 1 行) があれば
        // 追加不要、それ未満なら改行 1 個を補う。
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
                // \r は \r\n の一部としてカウント済みになるのでスキップ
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
        // ファイル中で最初に見つけた改行を採用 (CRLF / LF どちらでも)。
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

    /// <summary>
    /// コメント行に入れる文字列。改行は単独空白に潰し、CR/LF を排除。
    /// </summary>
    private static string SanitizeComment(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static string EscapeSingleQuotes(string s) => s.Replace("'", "''");
}
