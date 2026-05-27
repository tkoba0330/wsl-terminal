namespace WslDevTools.Core.Wsl;

public interface IWslCli
{
    Task<IReadOnlyList<DistroInfo>> ListDistrosAsync(CancellationToken ct = default);

    /// <summary>
    /// `wsl -d &lt;name&gt; -- hostname -I` を実行し、最初の IPv4 アドレスを返す。
    /// 取得できない場合は null。distro が停止中の場合は wsl.exe が起動するため、
    /// 呼び出し側で running を確認してから呼ぶこと。
    /// </summary>
    Task<string?> GetIpAsync(string distroName, CancellationToken ct = default);

    /// <summary>
    /// distro を起動する (`wsl -d &lt;name&gt; -- true`)。既に起動済なら no-op に近い。
    /// </summary>
    Task StartAsync(string distroName, CancellationToken ct = default);

    /// <summary>
    /// distro を停止する (`wsl --terminate &lt;name&gt;`)。
    /// </summary>
    Task StopAsync(string distroName, CancellationToken ct = default);

    /// <summary>
    /// distro を WSL から登録解除する (`wsl --unregister &lt;name&gt;`)。
    /// 管理者権限不要。distro が未登録なら no-op (no throw)。
    /// vhdx ファイルも自動削除される (ただし格納ディレクトリは残る場合あり)。
    /// </summary>
    Task UnregisterAsync(string distroName, CancellationToken ct = default);
}
