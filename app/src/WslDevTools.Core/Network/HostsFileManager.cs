using System.Text;

namespace WslDevTools.Core.Network;

/// <summary>
/// Windows の hosts ファイル (<c>%WINDIR%\System32\drivers\etc\hosts</c>) に対して、
/// WslDevTools 管理ブロックの中だけを idempotent に書き換えるユーティリティ。
/// 書き込みは管理者権限が必要なので、App 側からは <see cref="IBrokerClient"/> 経由で
/// 呼び出すことを想定している。Broker と CLI 双方が同じフォーマットを使う前提なので、
/// PowerShell 版 (<c>Sync-WslHostsEntries.ps1</c>) と挙動を揃えること。
///
/// フォーマット:
/// <code>
/// # === BEGIN WslDevTools ===
/// 172.24.90.110\tsaisan
/// 172.24.66.42\tworepoNET10
/// # === END WslDevTools ===
/// </code>
/// </summary>
public sealed record HostsEntry(string Hostname, string IpAddress);

public sealed record HostsSyncResult(
    int Added,
    int Updated,
    int Removed,
    IReadOnlyList<string> Log);

public interface IHostsFileManager
{
    string FilePath { get; }
    Task<IReadOnlyList<HostsEntry>> ReadBlockAsync(CancellationToken ct = default);
    Task<HostsSyncResult> WriteBlockAsync(IReadOnlyList<HostsEntry> entries, CancellationToken ct = default);
    Task<bool> RemoveBlockAsync(CancellationToken ct = default);
}

public sealed class HostsFileManager : IHostsFileManager
{
    public const string BeginMarker = "# === BEGIN WslDevTools ===";
    public const string EndMarker   = "# === END WslDevTools ===";

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HostsFileManager(string? filePath = null)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _filePath = filePath;
            return;
        }

        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.System);
        _filePath = Path.Combine(systemRoot, "drivers", "etc", "hosts");
    }

    public string FilePath => _filePath;

    public async Task<IReadOnlyList<HostsEntry>> ReadBlockAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_filePath)) return Array.Empty<HostsEntry>();

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(_filePath, ct);
        }
        catch (IOException)
        {
            return Array.Empty<HostsEntry>();
        }

        var (newline, _, _) = DetectMeta(raw);
        var lines           = raw.Split(new[] { newline }, StringSplitOptions.None);

        if (!TryFindBlockRange(lines, out var beginIdx, out var endIdx))
            return Array.Empty<HostsEntry>();

        return ParseEntries(lines, beginIdx, endIdx);
    }

    public async Task<HostsSyncResult> WriteBlockAsync(IReadOnlyList<HostsEntry> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        // 入力を正規化 (空 hostname / 空 IP は捨て、hostname の重複は最後勝ち)
        var normalized = NormalizeEntries(entries);

        await _gate.WaitAsync(ct);
        try
        {
            byte[] originalBytes;
            string originalText;
            bool   hadBom;
            string newline;

            if (File.Exists(_filePath))
            {
                originalBytes = await File.ReadAllBytesAsync(_filePath, ct);
                (originalText, hadBom, newline) = DecodeAndDetect(originalBytes);
            }
            else
            {
                originalBytes = Array.Empty<byte>();
                originalText  = string.Empty;
                hadBom        = false;
                newline       = Environment.NewLine;
            }

            // 既存ブロックをパースして diff を計算
            var oldLines   = originalText.Length == 0
                ? Array.Empty<string>()
                : originalText.Split(new[] { newline }, StringSplitOptions.None);

            IReadOnlyList<HostsEntry> existing;
            if (TryFindBlockRange(oldLines, out var oldBegin, out var oldEnd))
                existing = ParseEntries(oldLines, oldBegin, oldEnd);
            else
                existing = Array.Empty<HostsEntry>();

            var diff = ComputeDiff(existing, normalized);

            // 新しいブロックの内容を作る
            var blockLines = BuildBlockLines(normalized);

            string newText;
            if (oldBegin >= 0)
            {
                // 既存ブロックを置換
                var head = string.Join(newline, oldLines.Take(oldBegin));
                var tail = string.Join(newline, oldLines.Skip(oldEnd + 1));
                var middle = string.Join(newline, blockLines);

                var sb = new StringBuilder();
                if (!string.IsNullOrEmpty(head))
                {
                    sb.Append(head);
                    sb.Append(newline);
                }
                sb.Append(middle);
                if (!string.IsNullOrEmpty(tail))
                {
                    sb.Append(newline);
                    sb.Append(tail);
                }
                newText = sb.ToString();
            }
            else
            {
                // ファイル末尾にブロックを追記
                var sb = new StringBuilder(originalText);
                if (originalText.Length > 0 && !originalText.EndsWith(newline, StringComparison.Ordinal))
                {
                    sb.Append(newline);
                }
                if (originalText.Length > 0 && !originalText.EndsWith(newline + newline, StringComparison.Ordinal))
                {
                    // ブロック直前に空行を 1 行入れて視認性を上げる (ファイル末尾の改行 1 つを除いて確保)
                    sb.Append(newline);
                }
                sb.Append(string.Join(newline, blockLines));
                sb.Append(newline);
                newText = sb.ToString();
            }

            // 妥当性検証: 自分でパースし直して entries が一致するか
            var validateLines = newText.Split(new[] { newline }, StringSplitOptions.None);
            if (!TryFindBlockRange(validateLines, out var vBegin, out var vEnd))
                throw new InvalidOperationException("生成した hosts ブロックが自己検証で見つかりません。");

            var roundTrip = ParseEntries(validateLines, vBegin, vEnd);
            if (!EntriesEqual(roundTrip, normalized))
                throw new InvalidOperationException("生成した hosts ブロックの round-trip パースが期待値と一致しません。");

            // 書き出し: tmp -> File.Move (atomic)
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom);
            var dir      = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";

            try
            {
                await File.WriteAllTextAsync(tmp, newText, encoding, ct);
                File.Move(tmp, _filePath, overwrite: true);
            }
            catch
            {
                // 失敗時は元バイト列を書き戻す
                if (originalBytes.Length > 0)
                {
                    try { await File.WriteAllBytesAsync(_filePath, originalBytes, CancellationToken.None); }
                    catch { /* best effort */ }
                }
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { /* best effort */ }
                }
                throw;
            }

            return diff;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveBlockAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(_filePath)) return false;

            var originalBytes = await File.ReadAllBytesAsync(_filePath, ct);
            var (originalText, hadBom, newline) = DecodeAndDetect(originalBytes);

            var lines = originalText.Split(new[] { newline }, StringSplitOptions.None);
            if (!TryFindBlockRange(lines, out var beginIdx, out var endIdx))
                return false;

            // 削除範囲の前後の空行を 1 行だけ吸収して整える
            var removeStart = beginIdx;
            var removeEnd   = endIdx;
            if (removeStart > 0 && string.IsNullOrWhiteSpace(lines[removeStart - 1]))
                removeStart--;

            var newLines = new List<string>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                if (i >= removeStart && i <= removeEnd) continue;
                newLines.Add(lines[i]);
            }
            var newText  = string.Join(newline, newLines);
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom);

            var tmp = _filePath + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tmp, newText, encoding, ct);
                File.Move(tmp, _filePath, overwrite: true);
            }
            catch
            {
                try { await File.WriteAllBytesAsync(_filePath, originalBytes, CancellationToken.None); }
                catch { /* best effort */ }
                if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
                throw;
            }
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------- helpers ----------

    private static IReadOnlyList<HostsEntry> NormalizeEntries(IReadOnlyList<HostsEntry> input)
    {
        var byName = new Dictionary<string, HostsEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in input)
        {
            if (e is null) continue;
            var host = (e.Hostname ?? string.Empty).Trim();
            var ip   = (e.IpAddress ?? string.Empty).Trim();
            if (host.Length == 0 || ip.Length == 0) continue;
            byName[host] = new HostsEntry(host, ip); // 同名は後勝ち
        }
        return byName.Values
                     .OrderBy(e => e.Hostname, StringComparer.OrdinalIgnoreCase)
                     .ToList();
    }

    private static HostsSyncResult ComputeDiff(
        IReadOnlyList<HostsEntry> before,
        IReadOnlyList<HostsEntry> after)
    {
        var beforeMap = before.ToDictionary(e => e.Hostname, e => e.IpAddress, StringComparer.OrdinalIgnoreCase);
        var afterMap  = after.ToDictionary(e => e.Hostname, e => e.IpAddress, StringComparer.OrdinalIgnoreCase);

        var added   = 0;
        var updated = 0;
        var removed = 0;
        var log     = new List<string>();

        foreach (var (host, ip) in afterMap)
        {
            if (!beforeMap.TryGetValue(host, out var oldIp))
            {
                added++;
                log.Add($"+ {host} -> {ip}");
            }
            else if (!string.Equals(oldIp, ip, StringComparison.Ordinal))
            {
                updated++;
                log.Add($"~ {host} : {oldIp} -> {ip}");
            }
        }
        foreach (var (host, ip) in beforeMap)
        {
            if (!afterMap.ContainsKey(host))
            {
                removed++;
                log.Add($"- {host} (was {ip})");
            }
        }
        if (log.Count == 0) log.Add("(no change)");

        return new HostsSyncResult(added, updated, removed, log);
    }

    private static IReadOnlyList<string> BuildBlockLines(IReadOnlyList<HostsEntry> entries)
    {
        var lines = new List<string>(entries.Count + 2)
        {
            BeginMarker,
        };
        foreach (var e in entries)
        {
            lines.Add($"{e.IpAddress}\t{e.Hostname}");
        }
        lines.Add(EndMarker);
        return lines;
    }

    private static bool TryFindBlockRange(IReadOnlyList<string> lines, out int beginIdx, out int endIdx)
    {
        beginIdx = -1;
        endIdx   = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (beginIdx < 0)
            {
                if (string.Equals(t, BeginMarker, StringComparison.Ordinal)) beginIdx = i;
            }
            else
            {
                if (string.Equals(t, EndMarker, StringComparison.Ordinal))
                {
                    endIdx = i;
                    return true;
                }
            }
        }
        beginIdx = -1;
        endIdx   = -1;
        return false;
    }

    private static IReadOnlyList<HostsEntry> ParseEntries(IReadOnlyList<string> lines, int beginIdx, int endIdx)
    {
        var result = new List<HostsEntry>();
        for (int i = beginIdx + 1; i < endIdx; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            var parts = line.Split(new[] { '\t', ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            result.Add(new HostsEntry(parts[1].Trim(), parts[0].Trim()));
        }
        return result;
    }

    private static bool EntriesEqual(IReadOnlyList<HostsEntry> a, IReadOnlyList<HostsEntry> b)
    {
        if (a.Count != b.Count) return false;
        var ad = a.ToDictionary(e => e.Hostname, e => e.IpAddress, StringComparer.OrdinalIgnoreCase);
        foreach (var e in b)
        {
            if (!ad.TryGetValue(e.Hostname, out var ip)) return false;
            if (!string.Equals(ip, e.IpAddress, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static (string Newline, bool HadBom, Encoding Enc) DetectMeta(string text)
    {
        // text 単独だと BOM 判定はできない。BOM は DecodeAndDetect で扱う。
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return (newline, false, Encoding.UTF8);
    }

    private static (string Text, bool HadBom, string Newline) DecodeAndDetect(byte[] bytes)
    {
        bool hadBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = hadBom
            ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : Encoding.UTF8.GetString(bytes);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return (text, hadBom, newline);
    }
}
