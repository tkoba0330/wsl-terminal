namespace WslDevTools.Core.Notifications;

/// <summary>
/// 1 個の distro の PAT 期限ステータス。
/// <para>DaysLeft は今日 (ローカル日付) を基準にした残日数。
/// 0 は今日が期限日、負値は期限切れ後の経過日数 (絶対値が経過日数)。</para>
/// </summary>
public sealed record PatExpirationStatus(
    string Distro,
    DateTime ExpiresOn,
    int DaysLeft,
    PatExpirationLevel Level);

/// <summary>
/// PAT の期限ステータスレベル。
/// <list type="bullet">
///   <item><description><see cref="Healthy"/>: 残 14 日以上</description></item>
///   <item><description><see cref="Warning"/>: 残 14 日未満かつ期限内</description></item>
///   <item><description><see cref="Expired"/>: 期限切れ (DaysLeft &lt;= -1) もしくは今日 (DaysLeft == 0)</description></item>
/// </list>
/// 注: 期限当日 (DaysLeft == 0) は <see cref="Expired"/> として扱う。
/// </summary>
public enum PatExpirationLevel
{
    Healthy,
    Warning,
    Expired,
}

/// <summary>
/// 全 distro の PAT 期限を 1 回スキャンして <see cref="PatExpirationStatus"/> リストを返す。
/// 通知レイヤ (App 層 BackgroundService) がフィルタリング・通知抑止を担当する。
/// </summary>
public interface IPatExpirationChecker
{
    Task<IReadOnlyList<PatExpirationStatus>> EvaluateAsync(CancellationToken ct = default);
}
