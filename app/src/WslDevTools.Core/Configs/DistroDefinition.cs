namespace WslDevTools.Core.Configs;

public sealed record DistroDefinition(
    string Name,
    string TargetSystem,
    string Purpose,
    string? Repository);

public interface IDistrosConfigStore
{
    Task<IReadOnlyList<DistroDefinition>> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// distros.config.psd1 に新規 distro エントリを round-trip 追記する。
    /// テキスト末尾の Distros 配列の閉じ括弧 ')' の直前に、ヘッダーコメント付きの
    /// hashtable リテラルを挿入し、UTF-8 (BOM 付き) で書き戻す。書き出し後は
    /// Get-ValidatedDistrosConfig で再 validation を行い、失敗したら例外を投げる
    /// (この場合呼び出し側で rollback 判断する)。
    /// </summary>
    Task AppendDistroAsync(DistroDefinition newDistro, CancellationToken ct = default);

    /// <summary>
    /// distros.config.psd1 から指定された distro エントリ (ヘッダーコメントを含む) を削除し、
    /// validation 後に書き戻す。エントリが存在しない場合は false を返す (例外は投げない)。
    /// validation 失敗時は元のバイト列に rollback して例外を投げる。
    /// </summary>
    Task<bool> RemoveDistroAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// 指定 distro のエントリを置換する。Name は変更不可 (リネームしたい場合は
    /// Remove + Append で対応)。値の round-trip 編集モード:
    /// 該当エントリの @{...} ブロックを丸ごと再構築して書き戻し、
    /// その上下のコメントブロックは元のまま保持する。
    /// </summary>
    Task<bool> UpdateDistroAsync(DistroDefinition updated, CancellationToken ct = default);
}
