using Microsoft.Extensions.Hosting;
using WslDevTools.Core.Wsl;

namespace WslDevTools.Core.Status;

public sealed record DistroStatus(string Name, bool IsRunning, string? IpAddress);

public sealed class DistroStatusUpdatedEventArgs : EventArgs
{
    public IReadOnlyList<DistroStatus> Statuses { get; }
    public DistroStatusUpdatedEventArgs(IReadOnlyList<DistroStatus> s) => Statuses = s;
}

/// <summary>
/// 5 秒間隔で `wsl -l -q` および running distro の IP を取得し、変化があれば
/// <see cref="Updated"/> を発火する BackgroundService。
/// 初回ポーリングは起動直後に同期的に走る。例外は握り潰して次の周期に進む
/// (Phase 1 ではログ層なし)。
/// </summary>
public sealed class DistroStatusPoller : BackgroundService
{
    private readonly IWslCli _wsl;
    private readonly TimeSpan _interval;
    private volatile IReadOnlyList<DistroStatus> _current = Array.Empty<DistroStatus>();

    public event EventHandler<DistroStatusUpdatedEventArgs>? Updated;

    public IReadOnlyList<DistroStatus> Current => _current;

    public DistroStatusPoller(IWslCli wsl) : this(wsl, TimeSpan.FromSeconds(5))
    {
    }

    // テスト用に間隔を差し替えできるコンストラクタ
    public DistroStatusPoller(IWslCli wsl, TimeSpan interval)
    {
        _wsl = wsl;
        _interval = interval;
    }

    /// <summary>
    /// 即時 1 回ポーリング。Refresh ボタンなど、UI から on-demand で呼ぶための公開 API。
    /// 通常の周期実行と直列化しないので、複数同時呼び出しでも安全 (個々の呼び出しはそれぞれ
    /// 独立に状態を更新し、Updated イベントは変化があった呼び出しでだけ発火する)。
    /// </summary>
    public Task RefreshAsync(CancellationToken ct = default) => PollOnceAsync(ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 起動直後に 1 回即実行
        await PollOnceAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 通常停止
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        try
        {
            var infos = await _wsl.ListDistrosAsync(ct).ConfigureAwait(false);
            var statuses = new List<DistroStatus>(infos.Count);

            foreach (var info in infos)
            {
                string? ip = null;
                if (info.IsRunning)
                {
                    try
                    {
                        ip = await _wsl.GetIpAsync(info.Name, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // IP 取得失敗は null のまま
                    }
                }
                statuses.Add(new DistroStatus(info.Name, info.IsRunning, ip));
            }

            var snapshot = (IReadOnlyList<DistroStatus>)statuses;

            // 変化があった場合のみイベント発火 (初回 = 必ず発火)
            if (HasChanged(_current, snapshot))
            {
                _current = snapshot;
                Updated?.Invoke(this, new DistroStatusUpdatedEventArgs(snapshot));
            }
            else
            {
                _current = snapshot;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Phase 1 はログ無し。次の周期へ
        }
    }

    private static bool HasChanged(IReadOnlyList<DistroStatus> a, IReadOnlyList<DistroStatus> b)
    {
        if (a.Count != b.Count) return true;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.Name, y.Name, StringComparison.Ordinal)) return true;
            if (x.IsRunning != y.IsRunning) return true;
            if (!string.Equals(x.IpAddress, y.IpAddress, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
