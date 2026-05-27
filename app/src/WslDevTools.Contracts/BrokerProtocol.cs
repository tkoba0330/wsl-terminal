using System.Text.Json;
using System.Text.Json.Serialization;

namespace WslDevTools.Contracts;

// ---------------------------------------------------------------------------
// Commands (App -> Broker)
// ---------------------------------------------------------------------------

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(PingCommand),               "ping")]
[JsonDerivedType(typeof(SyncHostsEntriesCommand),   "sync-hosts")]
[JsonDerivedType(typeof(UnregisterDistroCommand),   "unregister-distro")]
[JsonDerivedType(typeof(ShutdownCommand),           "shutdown")]
public abstract record BrokerCommand;

public sealed record PingCommand : BrokerCommand;

/// <summary>
/// Windows hosts ファイルの WslDevTools 管理ブロックを <paramref name="Entries"/> で置き換える。
/// 1 エントリ = distro 名 + 現在の eth0 IPv4。空リストを送るとブロックを削除と等価になる。
/// </summary>
public sealed record SyncHostsEntriesCommand(IReadOnlyList<HostsEntry> Entries) : BrokerCommand;

public sealed record UnregisterDistroCommand(string DistroName) : BrokerCommand;

public sealed record ShutdownCommand : BrokerCommand;

/// <summary>
/// hosts エントリ (distro 名 → IPv4)。Broker / App / Core で共有する DTO。
/// </summary>
public sealed record HostsEntry(string Hostname, string IpAddress);

// ---------------------------------------------------------------------------
// Responses (Broker -> App)
// ---------------------------------------------------------------------------

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(OkResponse),                  "ok")]
[JsonDerivedType(typeof(ErrorResponse),               "error")]
[JsonDerivedType(typeof(SyncHostsEntriesResponse),    "sync-hosts-result")]
[JsonDerivedType(typeof(UnregisterDistroResponse),    "unregister-distro-result")]
public abstract record BrokerResponse;

public sealed record OkResponse(string? Message = null) : BrokerResponse;

public sealed record ErrorResponse(string Message) : BrokerResponse;

public sealed record SyncHostsEntriesResponse(
    int Added,
    int Updated,
    int Removed,
    IReadOnlyList<string> Log) : BrokerResponse;

public sealed record UnregisterDistroResponse(bool DistroUnregistered, int HostsEntriesRemoved, IReadOnlyList<string> Log) : BrokerResponse;

// ---------------------------------------------------------------------------
// Protocol metadata
// ---------------------------------------------------------------------------

public static class BrokerProtocol
{
    /// <summary>
    /// 1 メッセージ (要求 / 応答) の最大バイト数。これを超えるペイロードは reject。
    /// 巨大なリスト送り付けによる DoS / メモリ消費爆発を防ぐ。
    /// </summary>
    public const int MaxMessageBytes = 1 * 1024 * 1024; // 1MB

    /// <summary>
    /// パイプ名: ユーザー別・セッション別にユニーク化。
    /// 同じユーザの別セッション (RDP / fast user switching) でも衝突しない。
    /// </summary>
    public static string PipeNameFor(string userName, int sessionId)
        => $"WslDevTools-Broker-{Sanitize(userName)}-{sessionId}";

    /// <summary>
    /// 既定の JSON シリアライズ設定。polymorphic 判別子 "$type" を含む 1 行 JSON。
    /// </summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented        = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static string Sanitize(string name)
    {
        // パイプ名に使用できない文字 (\ / 等) を除去・置換。Windows のユーザー名は
        // 通常 ASCII のみだが防御的に。
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                sb.Append(c);
            else
                sb.Append('_');
        }
        return sb.ToString();
    }
}
