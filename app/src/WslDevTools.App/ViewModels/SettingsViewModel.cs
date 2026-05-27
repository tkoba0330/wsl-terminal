using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Logging;

namespace WslDevTools.App.ViewModels;

/// <summary>
/// アプリ全体の永続設定 (<see cref="AppSettings"/>) を編集する画面の VM。
/// 値を変えるたびに自動保存し、最終保存時刻を <see cref="StatusMessage"/> に出す。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private const string LogSource = "Settings";

    private readonly IAppSettingsStore _store;
    private readonly IAppLog _log;
    private bool _suppressAutoSave;

    [ObservableProperty] private bool   autoSyncHostsOnStartup;
    [ObservableProperty] private int    patWarningThresholdDays = 14;
    [ObservableProperty] private string wslRootDirectory = @"C:\wsl";
    [ObservableProperty] private bool   enableDistroRevoke;
    [ObservableProperty] private string settingsFilePath = string.Empty;
    [ObservableProperty] private string? statusMessage;

    public SettingsViewModel(IAppSettingsStore store, IAppLog log)
    {
        _store = store;
        _log = log;
        if (store is AppSettingsStore concrete) SettingsFilePath = concrete.FilePath;
    }

    partial void OnStatusMessageChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        _log.Log(StatusLevels.ClassifyMessage(value), LogSource, value);
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        try
        {
            var s = await _store.LoadAsync();
            _suppressAutoSave = true;
            try
            {
                AutoSyncHostsOnStartup = s.AutoSyncHostsOnStartup;
                PatWarningThresholdDays    = s.PatWarningThresholdDays;
                WslRootDirectory           = string.IsNullOrWhiteSpace(s.WslRootDirectory) ? @"C:\wsl" : s.WslRootDirectory;
                EnableDistroRevoke         = s.EnableDistroRevoke;
            }
            finally
            {
                _suppressAutoSave = false;
            }
            StatusMessage = "Loaded.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Load 失敗: {ex.Message}";
        }
    }

    partial void OnAutoSyncHostsOnStartupChanged(bool value)        => _ = SaveAsync();
    partial void OnPatWarningThresholdDaysChanged(int value)            => _ = SaveAsync();
    partial void OnEnableDistroRevokeChanged(bool value)                => _ = SaveAsync();
    partial void OnWslRootDirectoryChanged(string value)                => _ = SaveAsync();

    private async Task SaveAsync()
    {
        if (_suppressAutoSave) return;

        // しきい値を 1..90 に丸める (UI で勝手に補正しても丸めの責任は VM 側)。
        var clamped = PatWarningThresholdDays;
        if (clamped < 1)  clamped = 1;
        if (clamped > 90) clamped = 90;
        if (clamped != PatWarningThresholdDays)
        {
            _suppressAutoSave = true;
            try { PatWarningThresholdDays = clamped; }
            finally { _suppressAutoSave = false; }
            // setter で再帰呼び出しを避けるため、丸めた値で 1 度だけ保存に進む
        }

        try
        {
            var s = new AppSettings
            {
                AutoSyncHostsOnStartup = AutoSyncHostsOnStartup,
                PatWarningThresholdDays    = clamped,
                WslRootDirectory           = string.IsNullOrWhiteSpace(WslRootDirectory) ? @"C:\wsl" : WslRootDirectory.Trim(),
                EnableDistroRevoke         = EnableDistroRevoke,
            };
            await _store.SaveAsync(s);
            StatusMessage = $"Saved at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save 失敗: {ex.Message}";
        }
    }

    [RelayCommand]
    private void BrowseWslRoot()
    {
        // .NET 8+ の WPF に同梱されている OpenFolderDialog を使う (Forms 依存なし)。
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title            = "WSL 管理ルートディレクトリを選択",
            InitialDirectory = string.IsNullOrWhiteSpace(WslRootDirectory) ? @"C:\wsl" : WslRootDirectory,
        };
        if (dlg.ShowDialog() == true)
        {
            WslRootDirectory = dlg.FolderName;
        }
    }
}
