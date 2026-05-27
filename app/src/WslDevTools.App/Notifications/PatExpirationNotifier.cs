using System.Globalization;
using System.Reflection;
using H.NotifyIcon.Core;
using Microsoft.Extensions.Hosting;
using WslDevTools.App.Tray;
using WslDevTools.Core.Logging;
using WslDevTools.Core.Notifications;

namespace WslDevTools.App.Notifications;

/// <summary>
/// 起動時 + 24h 周期で <see cref="IPatExpirationChecker"/> を呼び、Warning/Expired を
/// 検出したらトースト通知 (Microsoft.Toolkit.Uwp.Notifications) または
/// <see cref="TrayIconHost"/> のバルーンで通知する BackgroundService。
/// 同一 distro の同一警告は 1 日に 1 回まで。
/// <para>例外は黙殺 (Phase 5 で Serilog 統合)。</para>
/// </summary>
public sealed class PatExpirationNotifier : BackgroundService
{
    /// <summary>起動直後の Tray 初期化を待つための猶予 (Phase 0 ガイダンス)。</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(5);

    /// <summary>定期チェック間隔。1 日 1 回。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private const string LogSource = "PAT-Notifier";

    private readonly IPatExpirationChecker _checker;
    private readonly TrayIconHost _tray;
    private readonly IAppLog _log;

    /// <summary>
    /// 同一 distro × 同一日に通知済かを判定する簡易記録。
    /// プロセス終了で消える (再起動するとまた当日の通知が出る) — Phase 4a の鬱陶しさ回避は
    /// ベストエフォートで足りるとの判断。
    /// </summary>
    private readonly Dictionary<string, DateTime> _lastNotified =
        new(StringComparer.Ordinal);

    public PatExpirationNotifier(IPatExpirationChecker checker, TrayIconHost tray, IAppLog log)
    {
        _checker = checker;
        _tray    = tray;
        _log     = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StartupDelay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await CheckAndNotifyAsync(ct).ConfigureAwait(false);

        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await CheckAndNotifyAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 通常停止
        }
    }

    private async Task CheckAndNotifyAsync(CancellationToken ct)
    {
        IReadOnlyList<PatExpirationStatus> list;
        try
        {
            list = await _checker.EvaluateAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(LogSource, $"PAT 期限評価に失敗: {ex.Message}");
            return;
        }

        // Tray メニューのサマリ更新は通知の有無に関わらず行う
        UpdateTraySummary(list);

        var today = DateTime.Today;
        foreach (var s in list)
        {
            if (s.Level == PatExpirationLevel.Healthy) continue;

            if (_lastNotified.TryGetValue(s.Distro, out var last) && last == today)
                continue;

            _lastNotified[s.Distro] = today;

            var (title, message) = BuildNotificationText(s);
            var logLevel = s.Level == PatExpirationLevel.Expired ? AppLogLevel.Error : AppLogLevel.Warning;
            _log.Log(logLevel, LogSource, $"{title} — {message}");

            // 1) Toast 経路 (Microsoft.Toolkit.Uwp.Notifications) を試行。
            //    型がリンクされていない / AUMID 未設定 / sideload 制限などの理由で失敗するので
            //    リフレクションで安全に呼び、失敗時は黙ってバルーンにフォールバック。
            var toastOk = TryShowToast(title, message);

            // 2) Tray バルーンも試行 (確実な経路)。Toast が出ていなくても
            //    片方でユーザに気付かせるのが目的。
            _tray.ShowBalloon(title, message, ToBalloonIcon(s.Level));

            // toastOk は将来の Serilog 統合時のメトリクス用 (現状は未使用で警告抑止のため _ に代入)。
            _ = toastOk;
        }
    }

    private void UpdateTraySummary(IReadOnlyList<PatExpirationStatus> list)
    {
        var expiredCount = 0;
        var warningCount = 0;
        foreach (var s in list)
        {
            if (s.Level == PatExpirationLevel.Expired) expiredCount++;
            else if (s.Level == PatExpirationLevel.Warning) warningCount++;
        }

        string summary;
        if (expiredCount == 0 && warningCount == 0)
        {
            summary = list.Count == 0
                ? "GitHub Auth (no PATs configured)"
                : "GitHub Auth (all PATs healthy)";
        }
        else if (expiredCount > 0 && warningCount > 0)
        {
            summary = $"GitHub Auth ({expiredCount} expired, {warningCount} expiring soon)";
        }
        else if (expiredCount > 0)
        {
            summary = expiredCount == 1
                ? "GitHub Auth (1 PAT expired)"
                : $"GitHub Auth ({expiredCount} PATs expired)";
        }
        else
        {
            summary = warningCount == 1
                ? "GitHub Auth (1 PAT expiring soon)"
                : $"GitHub Auth ({warningCount} PATs expiring soon)";
        }

        _tray.UpdatePatStatusSummary(summary);
    }

    private static (string Title, string Message) BuildNotificationText(PatExpirationStatus s)
    {
        var dateText = s.ExpiresOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (s.Level == PatExpirationLevel.Expired)
        {
            var elapsed = -s.DaysLeft;
            var subtitle = s.DaysLeft == 0
                ? "expires today"
                : (elapsed == 1 ? "expired 1 day ago" : $"expired {elapsed} days ago");
            return (
                $"PAT expired: {s.Distro}",
                $"Expired on {dateText} ({subtitle}). Re-issue from GitHub Auth page.");
        }
        else // Warning
        {
            var subtitle = s.DaysLeft == 1 ? "1 day left" : $"{s.DaysLeft} days left";
            return (
                $"PAT expiring soon: {s.Distro}",
                $"Expires on {dateText} ({subtitle}). Re-issue from GitHub Auth page.");
        }
    }

    private static NotificationIcon ToBalloonIcon(PatExpirationLevel level) =>
        level switch
        {
            PatExpirationLevel.Expired => NotificationIcon.Error,
            PatExpirationLevel.Warning => NotificationIcon.Warning,
            _                           => NotificationIcon.Info,
        };

    /// <summary>
    /// <c>Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder</c> がアプリにリンクされていれば
    /// それでトーストを出す。未リンク / 失敗時は false を返してフォールバック側に任せる。
    /// </summary>
    private static bool TryShowToast(string title, string message)
    {
        try
        {
            var builderType = Type.GetType(
                "Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder, Microsoft.Toolkit.Uwp.Notifications",
                throwOnError: false);
            if (builderType is null) return false;

            var builder = Activator.CreateInstance(builderType);
            if (builder is null) return false;

            var addText = builderType.GetMethod(
                "AddText",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: new[] { typeof(string) },
                modifiers: null);
            if (addText is null) return false;

            addText.Invoke(builder, new object?[] { title });
            addText.Invoke(builder, new object?[] { message });

            var show = builderType.GetMethod(
                "Show",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (show is null) return false;

            show.Invoke(builder, parameters: null);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
