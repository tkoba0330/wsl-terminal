using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Contracts;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Elevation;
using WslDevTools.Core.Logging;
using WslDevTools.Core.Status;
using WslDevTools.Core.Wsl;

namespace WslDevTools.App.ViewModels;

public sealed partial class DistroRow : ObservableObject
{
    /// <summary>config に存在する distro 用。</summary>
    public DistroRow(DistroDefinition def)
    {
        Name          = def.Name;
        TargetSystem  = def.TargetSystem;
        Purpose       = def.Purpose;
        IsConfigured  = true;
    }

    /// <summary>config に未定義だが WSL に登録されている distro 用。</summary>
    public DistroRow(string wslName)
    {
        Name          = wslName;
        TargetSystem  = "(unconfigured)";
        Purpose       = string.Empty;
        IsConfigured  = false;
    }

    public string Name { get; }
    public string TargetSystem { get; }
    public string Purpose { get; }
    public bool   IsConfigured { get; }

    /// <summary>
    /// Ports 列の表示。Phase 8+ では .port-allocations.json から動的に取得した値を
    /// LoadAsync が "vite:5173, api:8000" 形式で設定する。未割当 / unconfigured は "-"。
    /// </summary>
    [ObservableProperty] private string portsSummary = "-";

    /// <summary>Edit ボタンの enable 制御: config に登録済 かつ Busy 中でない。</summary>
    public bool CanEdit => IsConfigured && !IsBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    [NotifyPropertyChangedFor(nameof(ToggleSymbol))]
    private bool isRunning;

    [ObservableProperty] private string? ipAddress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool isBusy;     // Start/Stop 実行中はボタン無効化

    public bool CanToggle => !IsBusy;
    public string ToggleText => IsRunning ? "Stop" : "Start";
    public string ToggleSymbol => IsRunning ? "Stop24" : "Play24";
}

public partial class DistrosViewModel : ObservableObject
{
    private const string LogSource = "Distros";

    private readonly IDistrosConfigStore _config;
    private readonly IWslCli _wsl;
    private readonly DistroStatusPoller _poller;
    private readonly IBrokerClient _broker;
    private readonly IAppSettingsStore _settings;
    private readonly IAppLog _log;
    private readonly IDistroCreator _creator;
    private readonly IPortAllocationsStore _portAllocations;

    public ObservableCollection<DistroRow> Rows { get; } = new();

    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private string? statusMessage;

    /// <summary>
    /// Settings の <c>EnableDistroRevoke</c> を反映する。Page 側の Remove ボタン
    /// Visibility をこのプロパティにバインドする。LoadAsync のたびに反映する。
    /// </summary>
    [ObservableProperty] private bool isRevokeEnabled;

    /// <summary>
    /// Edit ボタンが押された時に発火。Page 側で DI から <c>EditDistroWindow</c> を解決し、
    /// 現在の <c>DistroDefinition</c> を渡して ShowDialog する責務を持つ。
    /// (VM 自身は Window / DI に依存しない)
    /// </summary>
    public event EventHandler<DistroRow>? EditRequested;

    /// <summary>
    /// Recreate ボタンが押されたときに発火。Page 側で「現在の distro を unregister + dir 削除 +
    /// config から削除 → CreateDistroWindow を pre-fill して開く」を実行する責務を持つ。
    /// </summary>
    public event EventHandler<DistroDefinition>? RecreateRequested;

    /// <summary>
    /// Destroy ボタンが押されたときに発火。Page 側で typed-confirm ダイアログを開き、
    /// 確認できたら「WSL unregister + dir 削除 + config 削除 + port allocation 解放」を
    /// 実行する責務を持つ。
    /// </summary>
    public event EventHandler<DistroRow>? DestroyRequested;

    public DistrosViewModel(
        IDistrosConfigStore config,
        IWslCli wsl,
        DistroStatusPoller poller,
        IBrokerClient broker,
        IAppSettingsStore settings,
        IAppLog log,
        IDistroCreator creator,
        IPortAllocationsStore portAllocations)
    {
        _config          = config;
        _wsl             = wsl;
        _poller          = poller;
        _broker          = broker;
        _settings        = settings;
        _log             = log;
        _creator         = creator;
        _portAllocations = portAllocations;
        _poller.Updated += OnStatusUpdated;
    }

    partial void OnStatusMessageChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        _log.Log(StatusLevels.ClassifyMessage(value), LogSource, value);
    }

    [RelayCommand]
    private async Task ToggleAsync(DistroRow? row)
    {
        if (row is null || row.IsBusy) return;
        row.IsBusy = true;
        try
        {
            if (row.IsRunning)
            {
                StatusMessage = $"Stopping {row.Name}...";
                await _wsl.StopAsync(row.Name);
                row.IsRunning = false;
                row.IpAddress = null;
                StatusMessage = $"Stopped {row.Name}";
            }
            else
            {
                StatusMessage = $"Starting {row.Name}...";
                await _wsl.StartAsync(row.Name);
                row.IsRunning = true;
                // IP は次の poll で埋まる
                StatusMessage = $"Started {row.Name}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error toggling {row.Name}: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    [RelayCommand]
    private void Edit(DistroRow? row)
    {
        if (row is null) return;
        if (!row.IsConfigured) return;     // unconfigured な distro には設定そのものが無い
        if (row.IsBusy) return;
        EditRequested?.Invoke(this, row);
    }

    /// <summary>
    /// 既存 distro を完全に破棄する。Page 側で typed-name confirmation ダイアログを開き、
    /// 確認できたら実 destroy 処理 (unregister + dir + config + ports release) を実行する。
    /// Recreate と異なり、削除後の再作成フローには進まない。
    /// </summary>
    [RelayCommand]
    private void Destroy(DistroRow? row)
    {
        if (row is null || row.IsBusy) return;
        // 未 config の distro (wsl --import 等で直接作られたもの) も対象とする。
        DestroyRequested?.Invoke(this, row);
    }

    /// <summary>
    /// 既存 distro を unregister + dir 削除 + config 削除 → 同じ設定で再作成する。
    /// テストサイクル高速化用。実際の unregister + 削除 + Create ダイアログ表示は Page 側で行う。
    /// </summary>
    [RelayCommand]
    private async Task RecreateAsync(DistroRow? row)
    {
        if (row is null || row.IsBusy) return;
        if (!row.IsConfigured)
        {
            StatusMessage = $"Recreate は config 登録済 distro のみ対象: {row.Name}";
            return;
        }

        // 最新の config からエントリを取り直す (Rows の表示は stale な可能性)
        DistroDefinition? def;
        try
        {
            var all = await _config.LoadAsync();
            def = all.FirstOrDefault(d => string.Equals(d.Name, row.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            StatusMessage = $"Recreate: config 読込失敗 ({row.Name}): {ex.Message}";
            return;
        }
        if (def is null)
        {
            StatusMessage = $"Recreate: '{row.Name}' が config に見つかりません";
            return;
        }

        var owner = Application.Current?.MainWindow;
        var question =
            $"{row.Name} を破棄して同じ設定で再作成しますか?\n\n" +
            "・WSL --unregister + vhdx ディレクトリ削除 (管理者権限不要)\n" +
            "・config から一度削除 → Create ダイアログを pre-fill 表示\n" +
            "・hosts 同期は実行しません (テスト用途想定)\n\n" +
            "この操作は取り消せません。";

        var result = owner is null
            ? MessageBox.Show(question, "Recreate distro", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : MessageBox.Show(owner, question, "Recreate distro", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        RecreateRequested?.Invoke(this, def);
    }

    /// <summary>
    /// 既存 distro に init-distro.sh を再適用する (idempotent)。半端初期化の修復 /
    /// init スクリプト更新の行き渡らせに使う。Repair-DevDistro.ps1 を呼ぶ。
    /// </summary>
    [RelayCommand]
    private async Task RepairInitAsync(DistroRow? row)
    {
        if (row is null || row.IsBusy) return;
        if (!row.IsConfigured)
        {
            StatusMessage = $"Repair init は config 登録済 distro のみ対象: {row.Name}";
            return;
        }

        var owner = Application.Current?.MainWindow;
        var question =
            $"{row.Name} に init-distro.sh を再適用しますか?\n\n" +
            "・apt 再インストール / wsldev-port 再配置 / .bashrc ブロック追記等が走ります\n" +
            "・所要時間 ~5 分。init-distro.sh は idempotent なので既存設定は壊れません\n" +
            "・完了後 distro が一度 terminate されます (再起動で反映)";

        var result = owner is null
            ? MessageBox.Show(question, "Repair init", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : MessageBox.Show(owner, question, "Repair init", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        row.IsBusy = true;
        try
        {
            StatusMessage = $"Repairing {row.Name}...";
            await _creator.RepairAsync(row.Name, line => _log.Info(LogSource, line));
            StatusMessage = $"Repaired {row.Name}";
            // 再起動でステータスが変わるので 1 度 poller を回す
            try { await _poller.RefreshAsync(); } catch { }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Repair cancelled: {row.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Repair failed ({row.Name}): {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(DistroRow? row)
    {
        if (row is null || row.IsBusy) return;

        var owner = Application.Current?.MainWindow;
        var question =
            $"{row.Name} を撤去しますか?\n\n" +
            "・WSL から unregister されます (vhdx も削除)\n" +
            "・hosts ブロック内の該当 distro エントリも削除されます (次回 Sync で反映)\n\n" +
            "この操作は取り消せません。";

        var result = owner is null
            ? MessageBox.Show(question, "Remove distro", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            : MessageBox.Show(owner, question, "Remove distro", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        row.IsBusy = true;
        try
        {
            StatusMessage = $"管理者権限を要求しています ({row.Name})...";
            try
            {
                await _broker.EnsureRunningAsync();
            }
            catch (BrokerLaunchCanceledException)
            {
                StatusMessage = $"撤去をキャンセルしました (UAC 拒否)";
                return;
            }
            catch (BrokerException ex)
            {
                StatusMessage = $"Broker 起動失敗: {ex.Message}";
                return;
            }

            StatusMessage = $"Removing {row.Name}...";
            try
            {
                var resp = await _broker.SendAsync<UnregisterDistroResponse>(new UnregisterDistroCommand(row.Name));
                StatusMessage = resp.DistroUnregistered
                    ? $"Removed {row.Name}"
                    : $"Removed (script reported partial): {row.Name}";
            }
            catch (BrokerException ex)
            {
                StatusMessage = $"Remove 失敗 ({row.Name}): {ex.Message}";
                return;
            }

            // distros.config.psd1 から該当エントリを削除 (config に登録されていた distro のみ)
            if (row.IsConfigured)
            {
                try
                {
                    var removed = await _config.RemoveDistroAsync(row.Name);
                    if (removed)
                        StatusMessage = $"Removed {row.Name} (config からも削除)";
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Removed {row.Name}, ただし config 編集失敗: {ex.Message}";
                }
            }

            // リストから消す (再ロード)
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error removing {row.Name}: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    private void OnStatusUpdated(object? sender, DistroStatusUpdatedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        if (dispatcher.CheckAccess()) MergeStatus(e.Statuses);
        else dispatcher.Invoke(() => MergeStatus(e.Statuses));
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        StatusMessage = "Loading...";
        try
        {
            // 0. 設定 (Revoke 有効化フラグ) を反映
            try
            {
                var s = await _settings.LoadAsync();
                IsRevokeEnabled = s.EnableDistroRevoke;
            }
            catch
            {
                IsRevokeEnabled = false;
            }

            // 0.5. Refresh 押下時の体感を改善するため、ポラーを on-demand で 1 回回して
            //      最新の running 状態 / IPv4 を取り込む (best-effort, 失敗は無視)。
            try { await _poller.RefreshAsync(); } catch { }

            // 1. config に登録された distro と、その metadata を取得。
            var defs = await _config.LoadAsync();
            var defsByName = defs.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

            // 2. 実際に WSL に登録されている distro 一覧を取得。
            //    Poller がまだ動いていない初回の場合は WslCli で直接取得。
            IReadOnlyList<string> wslNames;
            if (_poller.Current.Count > 0)
            {
                wslNames = _poller.Current.Select(s => s.Name).ToList();
            }
            else
            {
                var infos = await _wsl.ListDistrosAsync();
                wslNames = infos.Select(i => i.Name).ToList();
            }

            // 3. config + WSL 登録済 の合集和。並び順は「config 順 → 残り (WSL 順)」。
            var ordered = new List<string>(defs.Count + wslNames.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in defs)
            {
                if (seen.Add(d.Name)) ordered.Add(d.Name);
            }
            foreach (var n in wslNames)
            {
                if (seen.Add(n)) ordered.Add(n);
            }

            Rows.Clear();
            int configured = 0, unconfigured = 0;
            foreach (var name in ordered)
            {
                if (defsByName.TryGetValue(name, out var def))
                {
                    Rows.Add(new DistroRow(def));
                    configured++;
                }
                else
                {
                    Rows.Add(new DistroRow(name));
                    unconfigured++;
                }
            }

            // Phase 8+: Ports 列は .port-allocations.json 由来。各 distro の (purpose:actual)
            // を "vite:5173, api:8000" 形式で表示する。読込失敗 / 未割当は "-"。
            try
            {
                var allocations = await _portAllocations.LoadAsync();
                var byDistro = allocations
                    .GroupBy(a => a.Distro, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => string.Join(", ",
                            g.OrderBy(a => a.Purpose, StringComparer.Ordinal)
                             .Select(a => $"{a.Purpose}:{a.Actual}")),
                        StringComparer.OrdinalIgnoreCase);
                foreach (var row in Rows)
                {
                    if (byDistro.TryGetValue(row.Name, out var summary) && !string.IsNullOrEmpty(summary))
                        row.PortsSummary = summary;
                }
            }
            catch
            {
                // .port-allocations.json 読込失敗は致命でないので無視 (各 row は既定値 "-" のまま)
            }

            MergeStatus(_poller.Current);

            StatusMessage = unconfigured > 0
                ? $"{Rows.Count} distro(s): {configured} configured, {unconfigured} unconfigured"
                : $"{Rows.Count} distro(s)";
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

    private void MergeStatus(IReadOnlyList<DistroStatus> statuses)
    {
        if (statuses is null || statuses.Count == 0) return;
        var byName = statuses.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows)
        {
            if (byName.TryGetValue(row.Name, out var s))
            {
                row.IsRunning = s.IsRunning;
                row.IpAddress = s.IpAddress;
            }
        }
    }
}
