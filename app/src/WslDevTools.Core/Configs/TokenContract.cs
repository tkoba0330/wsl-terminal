namespace WslDevTools.Core.Configs;

public sealed record TokenContract(
    string Distro,
    string Description,
    IReadOnlyList<string> Repos,
    IReadOnlyDictionary<string, string> Permissions,
    int ExpirationDays);

public sealed record TokenStateEntry(
    string IssuedOn,
    string ExpiresOn,
    string VerifiedOn,
    string? ContractEditedOn = null);

public interface IGitHubConfigStore
{
    Task<IReadOnlyList<TokenContract>> LoadContractsAsync(CancellationToken ct = default);

    /// <summary>
    /// 新規契約を <c>github.config.psd1</c> の <c>Tokens</c> 配列末尾に追記する。
    /// validation 失敗時はファイルを元バイト列にロールバック。
    /// </summary>
    Task AppendContractAsync(TokenContract newContract, CancellationToken ct = default);

    /// <summary>
    /// 既存契約 (<c>Distro</c> で同定) を <paramref name="updated"/> の内容で上書きする。
    /// 同じ Distro が無ければ false を返す (ファイルは触らない)。
    /// validation 失敗時はファイルをロールバック。
    /// </summary>
    Task<bool> UpdateContractAsync(TokenContract updated, CancellationToken ct = default);

    /// <summary>
    /// 指定 distro の契約エントリ (とその直前のヘッダーコメントブロック) を削除する。
    /// 該当が無ければ false。validation 失敗時はロールバック。
    /// </summary>
    Task<bool> RemoveContractAsync(string distro, CancellationToken ct = default);
}

public interface ITokenStateStore
{
    Task<IReadOnlyDictionary<string, TokenStateEntry>> LoadStateAsync(CancellationToken ct = default);

    /// <summary>
    /// state.json の <c>tokens[<paramref name="distro"/>]</c> を <paramref name="entry"/> で
    /// 上書き保存する。既存エントリは置換、ファイルが無ければ作成する。
    /// フォーマット:
    /// <code>
    /// {
    ///   "comment": "...",
    ///   "tokens": {
    ///     "&lt;distro&gt;": { "issuedOn", "expiresOn", "verifiedOn", "contractEditedOn" (任意) }
    ///   }
    /// }
    /// </code>
    /// repo 一覧は契約 (github.config.psd1) を SSOT とするため state には保存しない。
    /// </summary>
    Task UpsertAsync(string distro, TokenStateEntry entry, CancellationToken ct = default);

    /// <summary>
    /// state.json から指定 distro のエントリを除去。該当が無ければ false。
    /// </summary>
    Task<bool> RemoveAsync(string distro, CancellationToken ct = default);

    /// <summary>
    /// 指定 distro の契約 (github.config.psd1) が編集されたことを記録するために
    /// <c>contractEditedOn</c> = 今日 を立てる。state エントリが無ければ新規作成。
    /// 後続の <see cref="UpsertAsync"/> (Re-setup PAT 成功時) でクリアされる想定。
    /// </summary>
    Task MarkContractEditedAsync(string distro, CancellationToken ct = default);
}
