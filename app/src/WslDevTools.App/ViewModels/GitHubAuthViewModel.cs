using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Logging;

namespace WslDevTools.App.ViewModels;

public sealed partial class TokenRow : ObservableObject
{
    public string Distro { get; init; } = "";
    public string Description { get; init; } = "";
    public string Repos { get; init; } = "";
    public string Permissions { get; init; } = "";

    [ObservableProperty] private string? issuedOn;
    [ObservableProperty] private string? expiresOn;
    [ObservableProperty] private int? daysLeft;
    [ObservableProperty] private string status = "未登録";

    /// <summary>
    /// 契約 (github.config.psd1) を編集したが Re-setup PAT がまだ走っていない時に立つ。
    /// state.json の <c>contractEditedOn</c> から復元される。
    /// </summary>
    [ObservableProperty] private bool isContractDrifted;

    /// <summary>
    /// Setup ボタンの表示文言。state 未登録なら "Setup..." 既存なら "Re-setup..."。
    /// </summary>
    public string SetupButtonText =>
        string.IsNullOrWhiteSpace(IssuedOn) ? "Setup..." : "Re-setup...";

    partial void OnIssuedOnChanged(string? value)
    {
        OnPropertyChanged(nameof(SetupButtonText));
    }
}

public partial class GitHubAuthViewModel : ObservableObject
{
    private const string LogSource = "GitHub";

    private readonly IGitHubConfigStore _contracts;
    private readonly ITokenStateStore _state;
    private readonly IAppSettingsStore _settings;
    private readonly IAppLog _log;

    /// <summary>
    /// Setup ダイアログを開くためのフック。App 層から DI で受け取る。
    /// 戻り値: ダイアログでセットアップ成功なら true。
    /// </summary>
    public Func<string, Task<bool>>? SetupDialogOpener { get; set; }

    /// <summary>
    /// 編集ダイアログを開くフック (既存契約)。引数: 編集対象 distro / 既存 distro 一覧。
    /// 戻り値: 保存成功なら true。
    /// </summary>
    public Func<TokenContract, IReadOnlyList<string>, Task<bool>>? EditDialogOpener { get; set; }

    /// <summary>
    /// 新規追加ダイアログを開くフック。
    /// </summary>
    public Func<IReadOnlyList<string>, Task<bool>>? AddDialogOpener { get; set; }

    /// <summary>
    /// 削除確認ダイアログ (yes/no)。yes なら true を返す。
    /// </summary>
    public Func<string, Task<bool>>? DeleteConfirmer { get; set; }

    public ObservableCollection<TokenRow> Rows { get; } = new();

    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private string? statusMessage;

    /// <summary>
    /// 直近に読み込んだ契約のキャッシュ。Edit 時に元の TokenContract を渡すために保持する。
    /// </summary>
    private IReadOnlyList<TokenContract> _lastLoaded = Array.Empty<TokenContract>();

    public GitHubAuthViewModel(
        IGitHubConfigStore contracts,
        ITokenStateStore   state,
        IAppSettingsStore  settings,
        IAppLog            log)
    {
        _contracts = contracts;
        _state     = state;
        _settings  = settings;
        _log       = log;
    }

    partial void OnStatusMessageChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        _log.Log(StatusLevels.ClassifyMessage(value), LogSource, value);
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        StatusMessage = "Loading...";
        try
        {
            var contracts   = await _contracts.LoadContractsAsync();
            var state       = await _state.LoadStateAsync();
            var appSettings = await _settings.LoadAsync();
            var threshold   = appSettings.PatWarningThresholdDays;
            if (threshold < 1)  threshold = 1;
            if (threshold > 90) threshold = 90;

            _lastLoaded = contracts;

            Rows.Clear();
            foreach (var c in contracts)
            {
                var row = new TokenRow
                {
                    Distro      = c.Distro,
                    Description = c.Description,
                    Repos       = c.Repos is { Count: > 0 } ? string.Join(", ", c.Repos) : "-",
                    Permissions = c.Permissions is { Count: > 0 }
                        ? string.Join(", ", c.Permissions.Select(kv => $"{kv.Key}={kv.Value}"))
                        : "-",
                };

                if (state.TryGetValue(c.Distro, out var entry))
                {
                    row.IssuedOn          = string.IsNullOrWhiteSpace(entry.IssuedOn) ? null : entry.IssuedOn;
                    row.ExpiresOn         = string.IsNullOrWhiteSpace(entry.ExpiresOn) ? null : entry.ExpiresOn;
                    row.DaysLeft          = TryComputeDaysLeft(entry.ExpiresOn);
                    row.IsContractDrifted = !string.IsNullOrWhiteSpace(entry.ContractEditedOn);
                    row.Status            = row.IsContractDrifted
                        ? "再登録要"
                        : ClassifyStatus(row.DaysLeft, hasIssued: !string.IsNullOrWhiteSpace(entry.IssuedOn), threshold);
                }
                else
                {
                    row.Status = "未登録";
                }

                Rows.Add(row);
            }

            StatusMessage = $"{Rows.Count} contract(s)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// 行の Setup ボタンから呼ばれる。Window 起動は外部から渡された opener に委譲する
    /// (ViewModel 層が WPF Window 型に直接触らない設計)。
    /// </summary>
    [RelayCommand]
    public async Task SetupAsync(TokenRow? row)
    {
        if (row is null) return;
        if (SetupDialogOpener is null)
        {
            StatusMessage = "Setup dialog opener が未登録です (DI 設定を確認してください)";
            return;
        }

        try
        {
            var ok = await SetupDialogOpener(row.Distro);
            // 成否にかかわらず最新の state.json を反映するために再読込
            await LoadAsync();
            StatusMessage = ok
                ? $"Setup OK: {row.Distro}"
                : $"Setup 終了 (要確認): {row.Distro}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Setup エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task EditAsync(TokenRow? row)
    {
        if (row is null) return;
        if (EditDialogOpener is null)
        {
            StatusMessage = "Edit dialog opener が未登録です (DI 設定を確認してください)";
            return;
        }

        var contract = _lastLoaded.FirstOrDefault(c => c.Distro == row.Distro);
        if (contract is null)
        {
            StatusMessage = $"contract '{row.Distro}' が見つかりません (再読込してください)";
            return;
        }

        // Setup PAT 済みかどうか (state.json に IssuedOn が入っているか) を編集前に確認しておく。
        // 編集後に契約と PAT 実績が乖離する可能性があるのは、過去に Setup 済みの行のみ。
        var hadIssuedBeforeEdit = !string.IsNullOrWhiteSpace(row.IssuedOn);

        try
        {
            var existing = _lastLoaded.Select(c => c.Distro).ToList();
            var ok = await EditDialogOpener(contract, existing);
            if (ok)
            {
                if (hadIssuedBeforeEdit)
                {
                    // 契約変更 → Re-setup を促すドリフトフラグを立てる (best effort)
                    try
                    {
                        await _state.MarkContractEditedAsync(row.Distro);
                    }
                    catch (Exception ex)
                    {
                        StatusMessage = $"契約は更新しましたが state.json への drift マークに失敗: {ex.Message}";
                        await LoadAsync();
                        return;
                    }

                    await LoadAsync();
                    StatusMessage = $"契約を変更しました: {row.Distro}。\n" +
                                    $"PAT 実績 (Issued/Expires) は契約変更前のままです。\n" +
                                    $"GitHub 側で PAT を再発行のうえ、行の [Re-setup PAT] ボタンから実績を更新してください。";
                }
                else
                {
                    await LoadAsync();
                    StatusMessage = $"更新しました: {row.Distro}";
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"編集エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task AddAsync()
    {
        if (AddDialogOpener is null)
        {
            StatusMessage = "Add dialog opener が未登録です (DI 設定を確認してください)";
            return;
        }

        try
        {
            var existing = _lastLoaded.Select(c => c.Distro).ToList();
            var ok = await AddDialogOpener(existing);
            if (ok)
            {
                await LoadAsync();
                StatusMessage = "新規契約を追加しました";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"追加エラー: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task DeleteAsync(TokenRow? row)
    {
        if (row is null) return;
        if (DeleteConfirmer is null)
        {
            StatusMessage = "Delete confirmer が未登録です (DI 設定を確認してください)";
            return;
        }

        try
        {
            var confirmed = await DeleteConfirmer(row.Distro);
            if (!confirmed) return;

            var removed = await _contracts.RemoveContractAsync(row.Distro);
            if (!removed)
            {
                StatusMessage = $"契約が見つかりませんでした: {row.Distro}";
                await LoadAsync();
                return;
            }

            // state.json も同時クリーンアップ (best effort)
            try
            {
                await _state.RemoveAsync(row.Distro);
            }
            catch (Exception ex)
            {
                StatusMessage = $"契約は削除しましたが state.json の更新に失敗: {ex.Message}";
                await LoadAsync();
                return;
            }

            await LoadAsync();
            StatusMessage = $"削除しました: {row.Distro}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"削除エラー: {ex.Message}";
        }
    }

    private static int? TryComputeDaysLeft(string? expiresOn)
    {
        if (string.IsNullOrWhiteSpace(expiresOn)) return null;
        // Accept both "yyyy-MM-dd" and full ISO 8601.
        if (DateTime.TryParse(expiresOn, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
        {
            return (int)Math.Floor((dt.Date - DateTime.Now.Date).TotalDays);
        }
        return null;
    }

    private static string ClassifyStatus(int? daysLeft, bool hasIssued, int threshold) => daysLeft switch
    {
        null when !hasIssued => "未登録",
        null                 => "未登録",
        < 0                  => "期限切れ",
        int d when d < threshold => "期限間近",
        _                    => "有効",
    };
}
