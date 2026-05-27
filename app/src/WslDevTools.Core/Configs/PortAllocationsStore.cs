using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WslDevTools.Core.Configs;

/// <summary>
/// Allocate-Port.ps1 が書き出す .port-allocations.json を read-only で読み出すためのストア。
/// 書き込みは PowerShell 側に集約 (locking / idempotent allocation 含めて 1 箇所で管理する設計)。
/// アプリ側は GUI 表示用に状態を見るだけ。
/// </summary>
public sealed record PortAllocation(
    string Distro,
    string Purpose,
    int Preferred,
    int Actual,
    DateTime? FirstAllocatedAt,
    DateTime? LastAccessedAt);

public interface IPortAllocationsStore
{
    Task<IReadOnlyList<PortAllocation>> LoadAsync(CancellationToken ct = default);
}

public sealed class PortAllocationsStore : IPortAllocationsStore
{
    private readonly IAppSettingsStore? _settingsStore;
    private readonly string? _filePathOverride;

    public PortAllocationsStore(IAppSettingsStore settingsStore)
        : this(settingsStore, null) { }

    /// <summary>テスト用: filePath を直接指定する。</summary>
    public PortAllocationsStore(string filePath)
        : this(null, filePath) { }

    private PortAllocationsStore(IAppSettingsStore? settingsStore, string? filePathOverride)
    {
        _settingsStore     = settingsStore;
        _filePathOverride  = filePathOverride;
    }

    private async Task<string> GetFilePathAsync(CancellationToken ct = default)
    {
        if (_filePathOverride is not null) return _filePathOverride;
        if (_settingsStore is null) return @"C:\wsl\scripts\.port-allocations.json";
        var s = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        return Path.Combine(AppSettingsPaths.ScriptsDir(s), ".port-allocations.json");
    }

    public async Task<IReadOnlyList<PortAllocation>> LoadAsync(CancellationToken ct = default)
    {
        var path = await GetFilePathAsync(ct);
        if (!File.Exists(path)) return Array.Empty<PortAllocation>();

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(path, ct);
        }
        catch (IOException)
        {
            return Array.Empty<PortAllocation>();
        }

        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<PortAllocation>();

        Root? root;
        try
        {
            root = JsonSerializer.Deserialize<Root>(raw, ReadOptions);
        }
        catch (JsonException)
        {
            return Array.Empty<PortAllocation>();
        }
        if (root?.Allocations is null || root.Allocations.Count == 0) return Array.Empty<PortAllocation>();

        var result = new List<PortAllocation>(capacity: root.Allocations.Count * 4);
        foreach (var (distro, purposes) in root.Allocations)
        {
            if (string.IsNullOrWhiteSpace(distro) || purposes is null) continue;
            foreach (var (purpose, dto) in purposes)
            {
                if (string.IsNullOrWhiteSpace(purpose) || dto is null) continue;
                if (dto.Actual <= 0) continue;
                result.Add(new PortAllocation(
                    Distro:           distro,
                    Purpose:          purpose,
                    Preferred:        dto.Preferred > 0 ? dto.Preferred : dto.Actual,
                    Actual:           dto.Actual,
                    FirstAllocatedAt: ParseDate(dto.FirstAllocatedAt),
                    LastAccessedAt:   ParseDate(dto.LastAccessedAt)));
            }
        }
        return result;
    }

    private static DateTime? ParseDate(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null
        : DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt.ToLocalTime()
            : (DateTime?)null;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    private sealed class Root
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("comment")]
        public string? Comment { get; set; }

        [JsonPropertyName("allocations")]
        public Dictionary<string, Dictionary<string, AllocationDto>>? Allocations { get; set; }
    }

    private sealed class AllocationDto
    {
        [JsonPropertyName("preferred")]
        public int Preferred { get; set; }

        [JsonPropertyName("actual")]
        public int Actual { get; set; }

        [JsonPropertyName("firstAllocatedAt")]
        public string? FirstAllocatedAt { get; set; }

        [JsonPropertyName("lastAccessedAt")]
        public string? LastAccessedAt { get; set; }
    }
}
