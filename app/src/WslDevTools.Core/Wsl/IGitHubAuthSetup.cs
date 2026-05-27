using System.Security;

namespace WslDevTools.Core.Wsl;

/// <summary>
/// PAT 認証の最終結果。
/// PAT 値はこのレコード内に決して含めない (Output には gh CLI のステータス出力のみ)。
/// </summary>
public sealed record SetupResult(
    bool                  Success,
    string                Output,
    IReadOnlyList<string> AccessibleRepos,
    IReadOnlyList<string> InaccessibleRepos,
    bool                  StateUpdated);

/// <summary>
/// GitHub PAT を distro 内の gh CLI に登録するセットアップランナー。
///
/// 実装は <c>Setup-DistroGitHub.ps1</c> を経由せず、wsl.exe を直接子プロセス起動して
/// <c>gh auth login --with-token</c> の stdin に PAT を流し込む。
/// PowerShell 経由を避ける理由:
///   - 中継プロセス数を減らし、PAT 文字列のメモリ・パイプ・ログ痕跡を最小化する
///   - <c>Read-Host -AsSecureString</c> は対話端末を要求するためノンインタラクティブ起動と相性が悪い
///   - state.json の更新も C# 側で完結させ、PowerShell スクリプト依存を最小化する
/// </summary>
public interface IGitHubAuthSetup
{
    /// <summary>
    /// PAT を stdin から渡して distro 内 gh CLI に認証を行う。
    /// 認証成功後、契約 (<see cref="Configs.TokenContract"/>) の Repos を順次
    /// <c>gh repo view</c> で検証してアクセス可否を判定し、最後に state.json を更新する。
    ///
    /// PAT 値は <see cref="SecureString"/> で受け取り、メソッド内で短時間 string 化された後
    /// 即座に 0 埋めされる。<paramref name="onLine"/> や例外メッセージに PAT 値が漏出しないよう
    /// 実装側で徹底すること (gh CLI の出力にトークンは含まれないが、念のためフィルタする)。
    /// </summary>
    /// <param name="distro">対象 distro 名 (github.config.psd1 の Tokens[].Distro)</param>
    /// <param name="pat">SecureString に格納された Fine-grained PAT</param>
    /// <param name="onLine">進捗ログコールバック (UI 表示用)。PAT 値は決して渡さない。</param>
    Task<SetupResult> RunAsync(
        string             distro,
        SecureString       pat,
        Action<string>     onLine,
        CancellationToken  ct = default);
}
