using System.Globalization;
using WslDevTools.Core.Configs;

namespace WslDevTools.Core.Notifications;

/// <summary>
/// <see cref="IGitHubConfigStore"/> と <see cref="ITokenStateStore"/> を組み合わせて
/// 各 distro の PAT 期限を評価する実装。
/// <para>state.json に該当エントリが無い (= 未登録) distro は結果に含めない。
/// 「未登録」は本通知系の対象外 (Phase 4a の鬱陶しさ回避方針)。</para>
/// </summary>
public sealed class PatExpirationChecker : IPatExpirationChecker
{
    private const string ExpiresOnFormat   = "yyyy-MM-dd";

    private readonly IGitHubConfigStore _contracts;
    private readonly ITokenStateStore _state;
    private readonly IAppSettingsStore _settings;

    public PatExpirationChecker(
        IGitHubConfigStore contracts,
        ITokenStateStore   state,
        IAppSettingsStore  settings)
    {
        _contracts = contracts;
        _state     = state;
        _settings  = settings;
    }

    public async Task<IReadOnlyList<PatExpirationStatus>> EvaluateAsync(CancellationToken ct = default)
    {
        var contracts = await _contracts.LoadContractsAsync(ct).ConfigureAwait(false);
        var state     = await _state.LoadStateAsync(ct).ConfigureAwait(false);
        var settings  = await _settings.LoadAsync(ct).ConfigureAwait(false);

        // 範囲外の値を防御 (UI 側で 1..90 強制してはいるが)。既定 14。
        var threshold = settings.PatWarningThresholdDays;
        if (threshold < 1)  threshold = 1;
        if (threshold > 90) threshold = 90;

        var today = DateTime.Today;
        var result = new List<PatExpirationStatus>(contracts.Count);

        foreach (var c in contracts)
        {
            if (!state.TryGetValue(c.Distro, out var entry)) continue;
            if (string.IsNullOrWhiteSpace(entry.ExpiresOn))   continue;

            if (!DateTime.TryParseExact(
                    entry.ExpiresOn,
                    ExpiresOnFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var expiresOn))
            {
                continue; // 不正フォーマットは黙殺。Phase 5 でログ予定。
            }

            var daysLeft = (int)Math.Floor((expiresOn.Date - today).TotalDays);
            var level    = ClassifyLevel(daysLeft, threshold);

            result.Add(new PatExpirationStatus(
                Distro:    c.Distro,
                ExpiresOn: expiresOn.Date,
                DaysLeft:  daysLeft,
                Level:     level));
        }

        return result;
    }

    private static PatExpirationLevel ClassifyLevel(int daysLeft, int threshold) =>
        daysLeft switch
        {
            <= 0                 => PatExpirationLevel.Expired,
            int d when d < threshold => PatExpirationLevel.Warning,
            _                    => PatExpirationLevel.Healthy,
        };
}
