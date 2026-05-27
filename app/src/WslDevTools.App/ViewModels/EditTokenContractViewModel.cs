using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Configs;

namespace WslDevTools.App.ViewModels;

public sealed partial class RepoRow : ObservableObject
{
    [ObservableProperty] private string repo = string.Empty;
}

public sealed partial class PermissionEditRow : ObservableObject
{
    [ObservableProperty] private string key   = string.Empty;
    [ObservableProperty] private string value = "read";

    /// <summary>Metadata エントリは固定 (削除不可)。</summary>
    public bool IsLocked { get; init; }
}

/// <summary>
/// `github.config.psd1` の Tokens エントリを GUI で編集 / 新規作成するための ViewModel。
/// IsCreateMode = true なら AppendContractAsync を、false なら UpdateContractAsync を呼ぶ。
/// </summary>
public partial class EditTokenContractViewModel : ObservableObject
{
    // Repos の owner/repo フォーマット (GitHub 規約に近いゆるい正規表現)
    private static readonly Regex RepoFormatRegex =
        new(@"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$", RegexOptions.Compiled);

    private readonly IGitHubConfigStore _store;

    public IReadOnlyList<string> AllowedPermissionKeys   => GitHubConfigStore.AllowedPermissionKeys;
    public IReadOnlyList<string> AllowedPermissionValues => GitHubConfigStore.AllowedPermissionValues;

    [ObservableProperty] private string distro         = string.Empty;
    [ObservableProperty] private string description    = string.Empty;
    [ObservableProperty] private int    expirationDays = 90;

    [ObservableProperty] private bool isCreateMode;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string? validationError;
    [ObservableProperty] private string? statusText;

    /// <summary>Save が成功したら true。Window 側で DialogResult に反映する。</summary>
    [ObservableProperty] private bool wasSaved;

    public ObservableCollection<RepoRow>             Repos       { get; } = new();
    public ObservableCollection<PermissionEditRow>   Permissions { get; } = new();

    /// <summary>新規作成時の重複チェック用に既存 distro 名一覧を渡しておく。</summary>
    public IReadOnlyList<string> ExistingDistros { get; private set; } = Array.Empty<string>();

    public EditTokenContractViewModel(IGitHubConfigStore store)
    {
        _store = store;
    }

    /// <summary>
    /// 既存契約を編集する場合に呼ぶ。
    /// </summary>
    public void InitForEdit(TokenContract contract, IEnumerable<string> existingDistros)
    {
        IsCreateMode    = false;
        Distro          = contract.Distro;
        Description     = contract.Description;
        ExpirationDays  = contract.ExpirationDays > 0 ? contract.ExpirationDays : 90;
        ExistingDistros = existingDistros.ToList();

        Repos.Clear();
        foreach (var r in contract.Repos)
            Repos.Add(new RepoRow { Repo = r });

        Permissions.Clear();
        // Metadata は先頭固定で出力 (lock)
        var metaValue = contract.Permissions.TryGetValue("Metadata", out var mv)
                         && !string.IsNullOrWhiteSpace(mv)
                            ? mv
                            : "read";
        Permissions.Add(new PermissionEditRow
        {
            Key      = "Metadata",
            Value    = metaValue,
            IsLocked = true,
        });
        foreach (var kv in contract.Permissions
                                   .Where(kv => kv.Key != "Metadata")
                                   .OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            Permissions.Add(new PermissionEditRow { Key = kv.Key, Value = kv.Value });
        }
    }

    /// <summary>
    /// 新規追加用に空テンプレートでセットアップする。
    /// </summary>
    public void InitForCreate(IEnumerable<string> existingDistros)
    {
        IsCreateMode    = true;
        Distro          = string.Empty;
        Description     = string.Empty;
        ExpirationDays  = 90;
        ExistingDistros = existingDistros.ToList();

        Repos.Clear();
        Repos.Add(new RepoRow { Repo = string.Empty });

        Permissions.Clear();
        // Metadata は必須なので最初から固定エントリで入れておく
        Permissions.Add(new PermissionEditRow
        {
            Key      = "Metadata",
            Value    = "read",
            IsLocked = true,
        });
        // Contents はよく使うので雛形として 1 行
        Permissions.Add(new PermissionEditRow { Key = "Contents", Value = "write" });
    }

    [RelayCommand]
    private void AddRepo()
    {
        if (IsBusy) return;
        Repos.Add(new RepoRow { Repo = string.Empty });
    }

    [RelayCommand]
    private void RemoveRepo(RepoRow? row)
    {
        if (IsBusy || row is null) return;
        Repos.Remove(row);
    }

    [RelayCommand]
    private void AddPermission()
    {
        if (IsBusy) return;
        // 既に存在しないキーをデフォルトに
        var used = new HashSet<string>(Permissions.Select(p => p.Key), StringComparer.Ordinal);
        var defaultKey = AllowedPermissionKeys.FirstOrDefault(k => !used.Contains(k))
                         ?? AllowedPermissionKeys[0];
        Permissions.Add(new PermissionEditRow { Key = defaultKey, Value = "read" });
    }

    [RelayCommand]
    private void RemovePermission(PermissionEditRow? row)
    {
        if (IsBusy || row is null) return;
        if (row.IsLocked) return;
        Permissions.Remove(row);
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (IsBusy) return;

        ValidationError = null;
        StatusText      = null;

        var error = Validate();
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        IsBusy = true;
        try
        {
            var perms = Permissions
                .Where(p => !string.IsNullOrWhiteSpace(p.Key))
                .GroupBy(p => p.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);

            var contract = new TokenContract(
                Distro:         Distro.Trim(),
                Description:    Description ?? string.Empty,
                Repos:          Repos.Select(r => r.Repo.Trim())
                                     .Where(r => !string.IsNullOrEmpty(r))
                                     .ToList(),
                Permissions:    perms,
                ExpirationDays: ExpirationDays);

            if (IsCreateMode)
            {
                await _store.AppendContractAsync(contract);
                StatusText = $"追加しました: {contract.Distro}";
            }
            else
            {
                var ok = await _store.UpdateContractAsync(contract);
                if (!ok)
                {
                    ValidationError = $"distro '{contract.Distro}' のエントリを github.config.psd1 内に見つけられませんでした。";
                    return;
                }
                StatusText = $"更新しました: {contract.Distro}";
            }

            WasSaved = true;
        }
        catch (Exception ex)
        {
            ValidationError = $"保存失敗: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string? Validate()
    {
        var errors = new List<string>();

        var distro = (Distro ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(distro))
        {
            errors.Add("Distro は必須です。");
        }
        else if (IsCreateMode && ExistingDistros.Contains(distro, StringComparer.Ordinal))
        {
            errors.Add($"Distro '{distro}' は既に存在します。");
        }

        if (string.IsNullOrWhiteSpace(Description))
            errors.Add("Description は必須です。");

        if (ExpirationDays < 1 || ExpirationDays > 366)
            errors.Add("ExpirationDays は 1-366 の範囲で指定してください。");

        var repoTexts = Repos.Select(r => r.Repo.Trim()).Where(r => !string.IsNullOrEmpty(r)).ToList();
        if (repoTexts.Count == 0)
        {
            errors.Add("Repos が空です (1 件以上必要)。");
        }
        else
        {
            foreach (var r in repoTexts)
            {
                if (!RepoFormatRegex.IsMatch(r))
                    errors.Add($"Repos の '{r}' は 'owner/repo' 形式ではありません。");
            }
        }

        // Permissions
        var permList = Permissions.Where(p => !string.IsNullOrWhiteSpace(p.Key)).ToList();
        if (permList.Count == 0)
        {
            errors.Add("Permissions が空です。");
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool hasMetadata = false;
            foreach (var p in permList)
            {
                if (!AllowedPermissionKeys.Contains(p.Key))
                    errors.Add($"Permissions に未知のキー '{p.Key}' があります。");
                if (!AllowedPermissionValues.Contains(p.Value))
                    errors.Add($"Permissions['{p.Key}']='{p.Value}' は許可値外 (read/write/none)。");
                if (!seen.Add(p.Key))
                    errors.Add($"Permissions に重複キー '{p.Key}' があります。");
                if (p.Key == "Metadata") hasMetadata = true;
            }
            if (!hasMetadata)
                errors.Add("Permissions.Metadata は必須です (GitHub が自動付与)。");
        }

        return errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
    }
}
