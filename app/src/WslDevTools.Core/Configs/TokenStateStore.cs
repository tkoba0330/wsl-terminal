using System.Text;
using System.Text.Json;

namespace WslDevTools.Core.Configs;

public sealed class TokenStateStore : ITokenStateStore
{
    private readonly IAppSettingsStore? _settingsStore;
    private readonly string? _stateFilePathOverride;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private const string DefaultComment =
        "Setup-DistroGitHub.ps1 / WSL Dev Tools が自動更新する。手動編集も可。distro 単位でトークン発行・期限の実績を保持する。";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented        = true,
        Encoder              = System.Text.Encodings.Web.JavaScriptEncoder
                                   .UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    public TokenStateStore(IAppSettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    /// <summary>テスト用: scriptsDir を直接指定する。</summary>
    public TokenStateStore(string scriptsDir)
    {
        _stateFilePathOverride = Path.Combine(scriptsDir, ".gh-tokens.state.json");
    }

    private async Task<string> GetStateFilePathAsync(CancellationToken ct = default)
    {
        if (_stateFilePathOverride is not null) return _stateFilePathOverride;
        if (_settingsStore is null) return @"C:\wsl\scripts\.gh-tokens.state.json";
        var s = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return AppSettingsPaths.TokenStatePath(s);
    }

    public async Task<IReadOnlyDictionary<string, TokenStateEntry>> LoadStateAsync(CancellationToken ct = default)
    {
        var empty = new Dictionary<string, TokenStateEntry>(StringComparer.Ordinal);
        var stateFilePath = await GetStateFilePathAsync(ct);

        if (!File.Exists(stateFilePath)) return empty;

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(stateFilePath, ct);
        }
        catch (IOException)
        {
            return empty;
        }

        if (string.IsNullOrWhiteSpace(raw)) return empty;

        JsonShape.TokenStateRoot? root;
        try
        {
            root = JsonSerializer.Deserialize<JsonShape.TokenStateRoot>(raw, ReadOptions);
        }
        catch (JsonException)
        {
            return empty;
        }

        if (root?.Tokens is null || root.Tokens.Count == 0) return empty;

        var result = new Dictionary<string, TokenStateEntry>(StringComparer.Ordinal);
        foreach (var (key, dto) in root.Tokens)
        {
            if (string.IsNullOrWhiteSpace(key) || dto is null) continue;
            result[key] = new TokenStateEntry(
                IssuedOn:         dto.IssuedOn ?? string.Empty,
                ExpiresOn:        dto.ExpiresOn ?? string.Empty,
                VerifiedOn:       dto.VerifiedOn ?? string.Empty,
                ContractEditedOn: string.IsNullOrWhiteSpace(dto.ContractEditedOn) ? null : dto.ContractEditedOn);
        }

        return result;
    }

    public async Task UpsertAsync(string distro, TokenStateEntry entry, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distro))
            throw new ArgumentException("distro は必須です", nameof(distro));
        ArgumentNullException.ThrowIfNull(entry);

        await _writeGate.WaitAsync(ct);
        try
        {
            var stateFilePath = await GetStateFilePathAsync(ct);
            // 既存ファイルを読み込んで comment は保ったまま該当エントリだけ上書き。
            JsonShape.TokenStateRoot root = await ReadRootOrDefaultAsync(stateFilePath, ct);

            root.Tokens ??= new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal);

            root.Tokens[distro] = new JsonShape.TokenStateDto
            {
                IssuedOn         = entry.IssuedOn,
                ExpiresOn        = entry.ExpiresOn,
                VerifiedOn       = entry.VerifiedOn,
                ContractEditedOn = entry.ContractEditedOn,
            };

            // ディレクトリを保証
            var dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // BOM 無し UTF-8 で書き込み (PowerShell の Set-Content -Encoding UTF8 と同等の互換性)。
            // 一旦 .tmp に書いて File.Move でアトミック置換。
            var tmp = stateFilePath + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                var json = JsonSerializer.Serialize(root, WriteOptions);
                await sw.WriteAsync(json);
                await sw.FlushAsync(ct);
            }

            // .NET の File.Move は overwrite サポート (net5+)
            File.Move(tmp, stateFilePath, overwrite: true);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> RemoveAsync(string distro, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distro))
            throw new ArgumentException("distro は必須です", nameof(distro));

        await _writeGate.WaitAsync(ct);
        try
        {
            var stateFilePath = await GetStateFilePathAsync(ct);
            if (!File.Exists(stateFilePath)) return false;

            var root = await ReadRootOrDefaultAsync(stateFilePath, ct);
            if (root.Tokens is null || root.Tokens.Count == 0) return false;
            if (!root.Tokens.ContainsKey(distro)) return false;

            root.Tokens.Remove(distro);

            var dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = stateFilePath + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                var json = JsonSerializer.Serialize(root, WriteOptions);
                await sw.WriteAsync(json);
                await sw.FlushAsync(ct);
            }

            File.Move(tmp, stateFilePath, overwrite: true);
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task MarkContractEditedAsync(string distro, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(distro))
            throw new ArgumentException("distro は必須です", nameof(distro));

        await _writeGate.WaitAsync(ct);
        try
        {
            var stateFilePath = await GetStateFilePathAsync(ct);
            var root = await ReadRootOrDefaultAsync(stateFilePath, ct);
            root.Tokens ??= new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal);

            var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            if (root.Tokens.TryGetValue(distro, out var dto) && dto is not null)
            {
                dto.ContractEditedOn = today;
            }
            else
            {
                // state エントリ自体が無ければ新規作成 (issued/expires/verified は空のまま)。
                // 「契約は変わったが Setup PAT がまだ走っていない」状態を表現する。
                root.Tokens[distro] = new JsonShape.TokenStateDto
                {
                    IssuedOn         = string.Empty,
                    ExpiresOn        = string.Empty,
                    VerifiedOn       = string.Empty,
                    ContractEditedOn = today,
                };
            }

            var dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = stateFilePath + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                var json = JsonSerializer.Serialize(root, WriteOptions);
                await sw.WriteAsync(json);
                await sw.FlushAsync(ct);
            }

            File.Move(tmp, stateFilePath, overwrite: true);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<JsonShape.TokenStateRoot> ReadRootOrDefaultAsync(string stateFilePath, CancellationToken ct)
    {
        if (!File.Exists(stateFilePath))
            return new JsonShape.TokenStateRoot
            {
                Comment = DefaultComment,
                Tokens  = new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal),
            };

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(stateFilePath, ct);
        }
        catch (IOException)
        {
            return new JsonShape.TokenStateRoot
            {
                Comment = DefaultComment,
                Tokens  = new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal),
            };
        }

        if (string.IsNullOrWhiteSpace(raw))
            return new JsonShape.TokenStateRoot
            {
                Comment = DefaultComment,
                Tokens  = new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal),
            };

        JsonShape.TokenStateRoot? root;
        try
        {
            root = JsonSerializer.Deserialize<JsonShape.TokenStateRoot>(raw, ReadOptions);
        }
        catch (JsonException)
        {
            // 壊れた JSON は上書きしてしまわず、新規 root を返してから書き出す段階で置換する
            return new JsonShape.TokenStateRoot
            {
                Comment = DefaultComment,
                Tokens  = new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal),
            };
        }

        return root ?? new JsonShape.TokenStateRoot
        {
            Comment = DefaultComment,
            Tokens  = new Dictionary<string, JsonShape.TokenStateDto>(StringComparer.Ordinal),
        };
    }
}
