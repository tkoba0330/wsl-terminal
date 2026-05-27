using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Configs;

namespace WslDevTools.App.ViewModels;

/// <summary>
/// Phase 4b: 既存 distro の distros.config.psd1 上の設定を編集する VM。
/// Name は read-only。リネームしたい場合は Remove + Create で対応する方針。
/// Phase 8+: Ports は .port-allocations.json での動的払い出しに移行したため当 VM では扱わない。
/// </summary>
public partial class EditDistroViewModel : ObservableObject
{
    private readonly IDistrosConfigStore _config;

    [ObservableProperty] private string name = string.Empty;
    [ObservableProperty] private string targetSystem = string.Empty;
    [ObservableProperty] private string purpose = string.Empty;
    [ObservableProperty] private string repository = string.Empty;

    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private string statusText = "Ready";
    [ObservableProperty] private string? validationError;

    /// <summary>Save が成功したら true。Window 側で閉じてリストを再読込するのに使う。</summary>
    [ObservableProperty] private bool wasSaved;

    /// <summary>元値の snapshot (変更検知用)。</summary>
    private DistroDefinition? _original;

    public EditDistroViewModel(IDistrosConfigStore config)
    {
        _config = config;
    }

    /// <summary>
    /// 編集対象の distro を読み込んで VM を初期化する。Window 側で ShowDialog 前に呼ぶこと。
    /// </summary>
    public void Load(DistroDefinition def)
    {
        if (def is null) throw new ArgumentNullException(nameof(def));
        _original    = def;
        Name         = def.Name;
        TargetSystem = def.TargetSystem;
        Purpose      = def.Purpose;
        Repository   = def.Repository ?? string.Empty;

        StatusText      = "Ready";
        ValidationError = null;
        WasSaved        = false;
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (IsRunning) return;
        if (_original is null)
        {
            ValidationError = "編集対象が読み込まれていません。";
            return;
        }

        ValidationError = null;
        var error = await ValidateAsync();
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        IsRunning = true;
        SaveCommand.NotifyCanExecuteChanged();

        try
        {
            StatusText = "Saving distros.config.psd1...";
            var def = BuildDefinition();
            var ok = await _config.UpdateDistroAsync(def);
            if (!ok)
            {
                StatusText      = "Error";
                ValidationError = $"distros.config.psd1 から '{def.Name}' のエントリを特定できませんでした。";
                return;
            }

            StatusText = "Saved";
            WasSaved   = true;
        }
        catch (Exception ex)
        {
            StatusText      = "Error: " + ex.Message;
            ValidationError = ex.Message;
        }
        finally
        {
            IsRunning = false;
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanSave() => !IsRunning;

    private DistroDefinition BuildDefinition() =>
        new(
            Name:         Name.Trim(), // 表示専用 (read-only)
            TargetSystem: (TargetSystem ?? string.Empty).Trim(),
            Purpose:      (Purpose ?? string.Empty).Trim(),
            Repository:   string.IsNullOrWhiteSpace(Repository) ? null : Repository.Trim());

    private Task<string?> ValidateAsync()
    {
        if (_original is null) return Task.FromResult<string?>("編集対象が読み込まれていません。");

        if (string.IsNullOrWhiteSpace(TargetSystem))
            return Task.FromResult<string?>("TargetSystem は必須です。");
        if (string.IsNullOrWhiteSpace(Purpose))
            return Task.FromResult<string?>("Purpose は必須です。");

        return Task.FromResult<string?>(null);
    }
}
