using WslDevTools.Core.Logging;

namespace WslDevTools.App.ViewModels;

/// <summary>
/// 既存 VM の <c>StatusMessage</c> 文字列から <see cref="AppLogLevel"/> を推定する。
/// VM ごとに level を持ち回らず、partial OnStatusMessageChanged 内でこれを呼ぶだけで
/// それなりの分類が得られる ("失敗" / "Error" → Error, "キャンセル" / "skipped" → Warning)。
/// </summary>
internal static class StatusLevels
{
    private static readonly string[] ErrorTokens = new[]
    {
        "失敗", "エラー", "Error", "error", "exception", "Exception",
    };

    private static readonly string[] WarningTokens = new[]
    {
        "キャンセル", "Cancel", "cancel", "skipped", "warn", "Warn", "未登録",
        "再登録要", "拒否",
    };

    public static AppLogLevel ClassifyMessage(string message)
    {
        if (string.IsNullOrEmpty(message)) return AppLogLevel.Info;
        foreach (var t in ErrorTokens)
            if (message.Contains(t, StringComparison.Ordinal)) return AppLogLevel.Error;
        foreach (var t in WarningTokens)
            if (message.Contains(t, StringComparison.Ordinal)) return AppLogLevel.Warning;
        return AppLogLevel.Info;
    }
}
