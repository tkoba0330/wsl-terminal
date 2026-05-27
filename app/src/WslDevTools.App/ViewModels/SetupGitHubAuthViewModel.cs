using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Wsl;

namespace WslDevTools.App.ViewModels;

/// <summary>
/// 個別 PAT 表示用の小さな構造体 (DataGrid binding 用)。
/// </summary>
public sealed class PermissionRow
{
    public string Key   { get; init; } = "";
    public string Value { get; init; } = "";
    public string Display => Value switch
    {
        "read"  => "Read-only",
        "write" => "Read and write",
        "none"  => "No access",
        _       => Value,
    };
}

/// <summary>
/// PAT 入力ダイアログの ViewModel。
///
/// 取り扱い注意: <c>PasswordBox.SecurePassword</c> から得た <see cref="SecureString"/> を
/// <see cref="IGitHubAuthSetup"/> に渡し、その中で短時間 plain string 化される。
/// ViewModel 自身は plain string PAT を保持しない。
/// </summary>
public partial class SetupGitHubAuthViewModel : ObservableObject
{
    private readonly IGitHubConfigStore _contracts;
    private readonly IGitHubAuthSetup   _setup;

    public ObservableCollection<PermissionRow> Permissions { get; } = new();
    public ObservableCollection<string>        Repos       { get; } = new();
    public ObservableCollection<string>        LogLines    { get; } = new();

    [ObservableProperty] private string  distro             = "";
    [ObservableProperty] private string  description        = "";
    [ObservableProperty] private int     expirationDays;
    [ObservableProperty] private bool    isContractLoaded;
    [ObservableProperty] private string? contractError;

    /// <summary>表示用に Repos を改行区切りで結合したテキスト (TextBox 表示で選択コピー可)。</summary>
    [ObservableProperty] private string reposText = "";

    /// <summary>表示用に LogLines を改行区切りで結合したテキスト (TextBox 表示で選択コピー可)。</summary>
    [ObservableProperty] private string logText = "";

    [ObservableProperty] private bool    isBusy;
    [ObservableProperty] private bool    hasResult;
    [ObservableProperty] private bool    resultSuccess;
    [ObservableProperty] private string? resultMessage;
    [ObservableProperty] private bool    stateUpdated;

    [ObservableProperty] private int     accessibleCount;
    [ObservableProperty] private int     totalRepoCount;

    /// <summary>
    /// PasswordBox は SecurePassword を直接 binding しないのが WPF の流儀のため、
    /// ダイアログ側 (code-behind) で <see cref="SecureString"/> をここに渡す。
    /// 実行直前にだけセットされ、実行後に Dispose される。
    /// </summary>
    public SecureString? PendingSecurePassword { private get; set; }

    /// <summary>
    /// PAT 形式の事前警告 (github_pat_ で始まらない場合に true)。
    /// </summary>
    [ObservableProperty] private bool patFormatWarning;

    public SetupGitHubAuthViewModel(IGitHubConfigStore contracts, IGitHubAuthSetup setup)
    {
        _contracts = contracts;
        _setup     = setup;
    }

    /// <summary>
    /// 開く前に呼ぶ。distro 名から契約 (github.config.psd1 の Tokens 行) を読み込む。
    /// </summary>
    public async Task InitializeAsync(string distro)
    {
        Distro = distro;
        try
        {
            var contracts = await _contracts.LoadContractsAsync();
            var c = contracts.FirstOrDefault(x => x.Distro == distro);
            if (c is null)
            {
                ContractError    = $"distro '{distro}' は github.config.psd1 に未定義です。";
                IsContractLoaded = false;
                return;
            }

            Description    = c.Description;
            ExpirationDays = c.ExpirationDays;

            Repos.Clear();
            foreach (var r in c.Repos) Repos.Add(r);
            ReposText = string.Join(Environment.NewLine, c.Repos);

            Permissions.Clear();
            foreach (var kv in c.Permissions.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                Permissions.Add(new PermissionRow { Key = kv.Key, Value = kv.Value });

            TotalRepoCount   = c.Repos.Count;
            IsContractLoaded = true;
        }
        catch (Exception ex)
        {
            ContractError    = $"契約読込エラー: {ex.Message}";
            IsContractLoaded = false;
        }
    }

    [RelayCommand]
    private void OpenGitHubTokenPage()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName        = "https://github.com/settings/personal-access-tokens/new",
                UseShellExecute = true,
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            AppendLog($"ブラウザ起動失敗: {ex.Message}");
        }
    }

    /// <summary>
    /// 入力された PAT の形式チェック。
    /// 引数の <paramref name="isAcceptable"/> は code-behind 側で trim 後に判定済みの結果。
    /// 空 / 空白のみ / 'github_pat_' で始まる場合は受容 (警告なし)、それ以外で警告を立てる。
    /// </summary>
    public void NotifyPatFormat(bool isAcceptable)
    {
        PatFormatWarning = !isAcceptable;
    }

    [RelayCommand]
    public async Task SubmitAsync()
    {
        if (IsBusy)              return;
        if (!IsContractLoaded)   return;

        var secure = PendingSecurePassword;
        PendingSecurePassword = null;
        if (secure is null || secure.Length == 0)
        {
            AppendLog("PAT が入力されていません。");
            return;
        }

        IsBusy        = true;
        HasResult     = false;
        ResultMessage = null;
        StateUpdated  = false;
        LogLines.Clear();
        LogText       = "";

        try
        {
            var result = await _setup.RunAsync(
                distro: Distro,
                pat:    secure,
                onLine: line => Application.Current?.Dispatcher.Invoke(() => AppendLog(line)),
                ct:     CancellationToken.None);

            ResultSuccess   = result.Success;
            AccessibleCount = result.AccessibleRepos.Count;
            TotalRepoCount  = result.AccessibleRepos.Count + result.InaccessibleRepos.Count;
            StateUpdated    = result.StateUpdated;

            if (result.Success)
            {
                ResultMessage = $"成功: {AccessibleCount}/{TotalRepoCount} repos accessible.";
            }
            else
            {
                var ng = string.Join(", ", result.InaccessibleRepos);
                ResultMessage = result.InaccessibleRepos.Count > 0
                    ? $"警告: {AccessibleCount}/{TotalRepoCount} repos accessible. NG: {ng}"
                    : "失敗: 認証ステータスを確認できませんでした。";
            }

            HasResult = true;
        }
        catch (OperationCanceledException)
        {
            ResultSuccess = false;
            ResultMessage = "中断されました。";
            HasResult     = true;
        }
        catch (Exception ex)
        {
            ResultSuccess = false;
            // 例外メッセージに PAT 値が含まれない実装になっている (GitHubAuthSetup 側で sanitize)
            ResultMessage = $"エラー: {ex.Message}";
            HasResult     = true;
            AppendLog(ResultMessage);
        }
        finally
        {
            // SecureString を確実に破棄
            try { secure?.Dispose(); } catch { /* best effort */ }
            IsBusy = false;
        }
    }

    private void AppendLog(string line)
    {
        // 防御的に念のためここでもトークン形式のサニタイズを行う
        var safe = System.Text.RegularExpressions.Regex.Replace(
            line, @"github_pat_[A-Za-z0-9_]+", "github_pat_***");
        safe = System.Text.RegularExpressions.Regex.Replace(
            safe, @"\bghp_[A-Za-z0-9]+", "ghp_***");
        LogLines.Add(safe);
        LogText = LogText.Length == 0 ? safe : LogText + Environment.NewLine + safe;
    }
}
