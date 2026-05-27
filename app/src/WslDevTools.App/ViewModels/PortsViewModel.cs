using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Contracts;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Elevation;
using WslDevTools.Core.Logging;
using WslDevTools.Core.Status;

namespace WslDevTools.App.ViewModels;

public sealed partial class PortRow : ObservableObject
{
    public required string DistroName { get; init; }
    public required string Purpose { get; init; }
    public required int Preferred { get; init; }
    public required int Actual { get; init; }
    public DateTime? FirstAllocatedAt { get; init; }
    public DateTime? LastAccessedAt   { get; init; }

    [ObservableProperty] private string? distroIp;
    [ObservableProperty] private bool isRunning;

    /// <summary>preferred と actual がずれているか (= 衝突回避でシフトされたか)。</summary>
    public bool IsShifted => Preferred != Actual;

    /// <summary>UI 用: actual ポート (preferred と異なる場合は (preferred→actual) と注記)。</summary>
    public string PortDisplay => IsShifted ? $"{Actual}  (preferred {Preferred})" : Actual.ToString();

    /// <summary>distro 名で開く URL (hosts に登録された名前 → 直接 distro IP)。</summary>
    public string HostnameUrl => $"http://{DistroName}:{Actual}";

    /// <summary>IP で開く URL (現在 IP が分かっている時のみ)。</summary>
    public string? IpUrl => string.IsNullOrWhiteSpace(DistroIp) ? null : $"http://{DistroIp}:{Actual}";

    public bool CanOpenByIp        => IsRunning && !string.IsNullOrWhiteSpace(DistroIp);
    public bool CanOpenByHostname  => IsRunning;

    partial void OnDistroIpChanged(string? value)
    {
        OnPropertyChanged(nameof(IpUrl));
        OnPropertyChanged(nameof(CanOpenByIp));
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOpenByIp));
        OnPropertyChanged(nameof(CanOpenByHostname));
    }
}

/// <summary>
/// distro 単位のグループ。Expander ヘッダに Name + IP + offset + active バッジを表示、
/// 展開時に Ports[] (Host/Inner/Purpose) を表示。
/// </summary>
public sealed partial class PortGroup : ObservableObject
{
    public required string DistroName { get; init; }
    public ObservableCollection<PortRow> Ports { get; } = new();

    [ObservableProperty] private string? distroIp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveBadgeText))]
    [NotifyPropertyChangedFor(nameof(ActiveBadgeBackground))]
    [NotifyPropertyChangedFor(nameof(ActiveBadgeBorder))]
    [NotifyPropertyChangedFor(nameof(ActiveBadgeForeground))]
    private bool isRunning;

    [ObservableProperty] private bool isExpanded;          // ユーザ操作で展開状態保持

    /// <summary>このグループが含む port 数 (allocation 件数)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalCountText))]
    private int totalCount;

    /// <summary>distro 内で最後に wsldev-port が呼ばれた時刻 (= 任意の purpose の lastAccessedAt の最大値)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastAccessedDisplay))]
    private DateTime? lastAccessedAt;

    public string TotalCountText => TotalCount == 0 ? "no allocations" : $"{TotalCount} port(s)";

    /// <summary>"updated 5m ago" 風の人間可読タイムスタンプ。</summary>
    public string LastAccessedDisplay
    {
        get
        {
            if (LastAccessedAt is null) return string.Empty;
            var diff = DateTime.Now - LastAccessedAt.Value;
            if (diff.TotalSeconds < 60) return "updated just now";
            if (diff.TotalMinutes < 60) return $"updated {(int)diff.TotalMinutes}m ago";
            if (diff.TotalHours < 24)   return $"updated {(int)diff.TotalHours}h ago";
            if (diff.TotalDays < 7)     return $"updated {(int)diff.TotalDays}d ago";
            return $"updated {LastAccessedAt:yyyy-MM-dd}";
        }
    }

    private static readonly Brush GreenBg     = new SolidColorBrush(Color.FromRgb(0xE8, 0xF5, 0xE9));
    private static readonly Brush GreenBorder = new SolidColorBrush(Color.FromRgb(0xA5, 0xD6, 0xA7));
    private static readonly Brush GreenFg     = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
    private static readonly Brush GrayBg      = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE));
    private static readonly Brush GrayBorder  = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
    private static readonly Brush GrayFg      = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));

    static PortGroup()
    {
        GreenBg.Freeze();   GreenBorder.Freeze();   GreenFg.Freeze();
        GrayBg.Freeze();    GrayBorder.Freeze();    GrayFg.Freeze();
    }

    public string ActiveBadgeText => IsRunning ? "running" : "stopped";

    public Brush ActiveBadgeBackground => IsRunning ? GreenBg : GrayBg;
    public Brush ActiveBadgeBorder     => IsRunning ? GreenBorder : GrayBorder;
    public Brush ActiveBadgeForeground => IsRunning ? GreenFg : GrayFg;
}

public partial class PortsViewModel : ObservableObject
{
    private const string LogSource = "Ports";

    private readonly IDistrosConfigStore _config;
    private readonly IPortAllocationsStore _allocations;
    private readonly DistroStatusPoller _poller;
    private readonly IBrokerClient _broker;
    private readonly IAppLog _log;

    public ObservableCollection<PortGroup> Groups { get; } = new();

    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private bool isSyncing;
    [ObservableProperty] private string? statusMessage;

    public PortsViewModel(
        IDistrosConfigStore config,
        IPortAllocationsStore allocations,
        DistroStatusPoller poller,
        IBrokerClient broker,
        IAppLog log)
    {
        _config = config;
        _allocations = allocations;
        _poller = poller;
        _broker = broker;
        _log = log;
        _poller.Updated += OnStatusUpdated;
    }

    partial void OnStatusMessageChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        _log.Log(StatusLevels.ClassifyMessage(value), LogSource, value);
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
            // Refresh ボタン押下時に最新の running / IPv4 を取り込むためポラーを on-demand で 1 回。
            try { await _poller.RefreshAsync(); } catch { }

            // distros.config.psd1 は表示順 + config 登録分を出すために読む (空 distro でも見せる)
            var defs = await _config.LoadAsync();

            // .port-allocations.json から動的 allocation を読む
            IReadOnlyList<PortAllocation> allocs;
            try { allocs = await _allocations.LoadAsync(); }
            catch { allocs = Array.Empty<PortAllocation>(); }
            var allocsByDistro = allocs
                .GroupBy(a => a.Distro, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            // 既存の展開状態を保存して再構築後に復元する。初回 (空) ならデフォルトは全展開。
            var prevExpanded = Groups.ToDictionary(g => g.DistroName, g => g.IsExpanded, StringComparer.OrdinalIgnoreCase);
            var firstLoad = Groups.Count == 0;

            // distro 順は config の順 + (config に無いが allocation はある) を末尾追加
            var ordered = new List<string>();
            var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in defs) { if (seen.Add(d.Name)) ordered.Add(d.Name); }
            foreach (var d in allocsByDistro.Keys) { if (seen.Add(d)) ordered.Add(d); }

            Groups.Clear();
            int totalRows = 0;

            foreach (var name in ordered)
            {
                var group = new PortGroup
                {
                    DistroName = name,
                    IsExpanded = firstLoad ? true : prevExpanded.GetValueOrDefault(name, true),
                };

                if (allocsByDistro.TryGetValue(name, out var rows))
                {
                    DateTime? maxTouched = null;
                    foreach (var a in rows.OrderBy(r => r.Actual))
                    {
                        var row = new PortRow
                        {
                            DistroName       = name,
                            Purpose          = a.Purpose,
                            Preferred        = a.Preferred,
                            Actual           = a.Actual,
                            FirstAllocatedAt = a.FirstAllocatedAt,
                            LastAccessedAt   = a.LastAccessedAt,
                        };
                        group.Ports.Add(row);
                        if (a.LastAccessedAt is { } t && (maxTouched is null || t > maxTouched)) maxTouched = t;
                    }
                    group.TotalCount      = rows.Count;
                    group.LastAccessedAt  = maxTouched;
                }
                else
                {
                    group.TotalCount = 0;
                }

                Groups.Add(group);
                totalRows += group.TotalCount;
            }

            MergeStatus(_poller.Current);

            var runningCount = Groups.Count(g => g.IsRunning);
            StatusMessage = $"{Groups.Count} distro(s) ({runningCount} running), {totalRows} allocation(s)";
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
        foreach (var g in Groups)
        {
            if (byName.TryGetValue(g.DistroName, out var s))
            {
                g.IsRunning = s.IsRunning;
                g.DistroIp = s.IpAddress;
                foreach (var row in g.Ports)
                {
                    row.DistroIp  = s.IpAddress;
                    row.IsRunning = s.IsRunning;
                }
            }
        }
    }

    /// <summary>
    /// 各 running distro の eth0 IP を Windows hosts ファイル
    /// (<c>%WINDIR%\System32\drivers\etc\hosts</c>) の WslDevTools 管理ブロックに反映する。
    /// running でない distro はエントリ非対象 (= ブロックから消える)。
    /// </summary>
    [RelayCommand]
    public async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        try
        {
            StatusMessage = "管理者権限を要求しています...";
            try
            {
                await _broker.EnsureRunningAsync();
            }
            catch (BrokerLaunchCanceledException)
            {
                StatusMessage = "Sync をキャンセルしました (UAC 拒否)";
                return;
            }
            catch (BrokerException ex)
            {
                StatusMessage = $"Broker 起動失敗: {ex.Message}";
                return;
            }

            // 直前の poller スナップショットから entry を構築
            var statuses = _poller.Current;
            var defs     = await _config.LoadAsync();
            var defNames = new HashSet<string>(defs.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);

            var entries     = new List<HostsEntry>();
            int skippedStop = 0, skippedNoIp = 0;
            foreach (var s in statuses)
            {
                // distros.config.psd1 に登録された distro のみ対象
                if (!defNames.Contains(s.Name)) continue;

                if (!s.IsRunning)
                {
                    skippedStop++;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(s.IpAddress))
                {
                    skippedNoIp++;
                    continue;
                }
                entries.Add(new HostsEntry(s.Name, s.IpAddress!));
            }

            StatusMessage = $"Sync 中... ({entries.Count} entry(s))";
            try
            {
                var resp = await _broker.SendAsync<SyncHostsEntriesResponse>(new SyncHostsEntriesCommand(entries));
                var skippedSummary = (skippedStop + skippedNoIp) > 0
                    ? $" (skipped: {skippedStop} stopped, {skippedNoIp} no-ip)"
                    : string.Empty;
                StatusMessage = $"Sync 完了: +{resp.Added} ~{resp.Updated} -{resp.Removed}{skippedSummary}";
                // 反映を取り込む
                await LoadAsync();
            }
            catch (BrokerException ex)
            {
                StatusMessage = $"Sync 失敗: {ex.Message}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
        }
    }

    [RelayCommand]
    private void OpenByIp(PortRow? row)
    {
        if (row?.IpUrl is null)
        {
            StatusMessage = "IP が未取得のため開けません (Refresh で取得)";
            return;
        }
        TryOpenInBrowser(row.IpUrl);
    }

    [RelayCommand]
    private void OpenByHostname(PortRow? row)
    {
        if (row is null) return;
        TryOpenInBrowser(row.HostnameUrl);
    }

    private void TryOpenInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName        = url,
                UseShellExecute = true,
            });
            StatusMessage = $"開きました: {url}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ブラウザを開けませんでした ({url}): {ex.Message}";
        }
    }
}
