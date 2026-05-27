using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WslDevTools.Contracts;

namespace WslDevTools.Core.Elevation;

/// <summary>
/// 昇格ブローカー (WslDevTools.Broker.exe) を起動し、名前付きパイプ越しに JSON で通信するクライアント。
/// 通常権限のアプリから呼ぶことを想定。
/// </summary>
public interface IBrokerClient
{
    /// <summary>
    /// Broker プロセスが起動していることを保証する。未起動なら UAC で昇格起動して接続できるまで待つ。
    /// 既に動いているなら no-op。<see cref="OperationCanceledException"/> はユーザが UAC をキャンセル
    /// したときにも (BrokerLaunchCanceledException として) 投げる。
    /// </summary>
    Task EnsureRunningAsync(CancellationToken ct = default);

    /// <summary>
    /// コマンドを送って応答を得る。Broker 未起動なら EnsureRunningAsync を内部で呼ぶ。
    /// 期待した型と異なる応答 (ErrorResponse など) なら <see cref="BrokerException"/> を投げる。
    /// </summary>
    Task<TResponse> SendAsync<TResponse>(BrokerCommand cmd, CancellationToken ct = default)
        where TResponse : BrokerResponse;

    /// <summary>
    /// Broker を正常終了させる。Broker が動いていなければ no-op。
    /// </summary>
    Task ShutdownAsync(CancellationToken ct = default);

    /// <summary>Broker プロセスが起動済かどうか (ping ベースの軽い確認)。</summary>
    Task<bool> IsRunningAsync(CancellationToken ct = default);
}

public class BrokerException : Exception
{
    public BrokerException(string message) : base(message) { }
    public BrokerException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>UAC キャンセル時の例外 (UI 側で「キャンセルされました」を案内するため区別する)。</summary>
public sealed class BrokerLaunchCanceledException : BrokerException
{
    public BrokerLaunchCanceledException(string message, Exception? inner = null)
        : base(message, inner ?? new Exception(message)) { }
}

public sealed class BrokerClient : IBrokerClient, IDisposable
{
    /// <summary>UAC ダイアログで承認 → 起動 → パイプ ready までに待つ最長時間。</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    /// <summary>1 命令 (パイプ接続 -> 書 -> 読 -> 切断) のタイムアウト。</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _pipeName;

    public BrokerClient()
    {
        _pipeName = BrokerProtocol.PipeNameFor(
            Environment.UserName,
            Process.GetCurrentProcess().SessionId);
    }

    public async Task EnsureRunningAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 既に ping 通れば OK
            if (await TryPingAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false)) return;

            // 起動を試みる (UAC が走る)
            await LaunchBrokerAsync(ct).ConfigureAwait(false);

            // パイプが open するまで待つ
            using var startupCts = new CancellationTokenSource(StartupTimeout);
            using var linked     = CancellationTokenSource.CreateLinkedTokenSource(ct, startupCts.Token);

            while (!linked.IsCancellationRequested)
            {
                if (await TryPingAsync(TimeSpan.FromMilliseconds(500), linked.Token).ConfigureAwait(false)) return;
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300), linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }

            if (startupCts.IsCancellationRequested && !ct.IsCancellationRequested)
                throw new BrokerException(
                    $"Broker did not become ready within {StartupTimeout.TotalSeconds:F0}s.");
            throw new OperationCanceledException(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> IsRunningAsync(CancellationToken ct = default)
        => await TryPingAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);

    public async Task<TResponse> SendAsync<TResponse>(BrokerCommand cmd, CancellationToken ct = default)
        where TResponse : BrokerResponse
    {
        await EnsureRunningAsync(ct).ConfigureAwait(false);

        using var callCts = new CancellationTokenSource(CallTimeout);
        using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, callCts.Token);

        var response = await SendRawAsync(cmd, timeoutMs: (int)CallTimeout.TotalMilliseconds, linked.Token)
            .ConfigureAwait(false);

        return response switch
        {
            TResponse r              => r,
            ErrorResponse e          => throw new BrokerException(e.Message),
            null                     => throw new BrokerException("Broker returned no response."),
            _                        => throw new BrokerException(
                                            $"Unexpected response type {response.GetType().Name}, expected {typeof(TResponse).Name}"),
        };
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        // 動いていなければ何もしない (ping で軽く確認)
        if (!await TryPingAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false)) return;

        try
        {
            using var callCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, callCts.Token);
            await SendRawAsync(new ShutdownCommand(), timeoutMs: 5000, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            // shutdown 中の切断は想定内
        }
    }

    private async Task<bool> TryPingAsync(TimeSpan connectTimeout, CancellationToken ct)
    {
        try
        {
            using var connCts = new CancellationTokenSource(connectTimeout);
            using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, connCts.Token);
            var resp = await SendRawAsync(new PingCommand(), timeoutMs: (int)connectTimeout.TotalMilliseconds, linked.Token)
                .ConfigureAwait(false);
            return resp is OkResponse;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// パイプ接続 → JSON 1 行送信 → JSON 1 行受信。Broker 側は 1 接続 1 コマンドで設計。
    /// </summary>
    private async Task<BrokerResponse?> SendRawAsync(BrokerCommand cmd, int timeoutMs, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw;
        }

        var json = JsonSerializer.Serialize<BrokerCommand>(cmd, BrokerProtocol.JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        if (bytes.Length > BrokerProtocol.MaxMessageBytes)
            throw new BrokerException($"Outgoing message too large ({bytes.Length} bytes)");

        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);

        var line = await ReadLineAsync(pipe, BrokerProtocol.MaxMessageBytes, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line)) return null;
        return JsonSerializer.Deserialize<BrokerResponse>(line, BrokerProtocol.JsonOptions);
    }

    private static async Task<string> ReadLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buf = new byte[1];
        using var ms = new MemoryStream();
        while (true)
        {
            int read = await stream.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) break;
            var b = buf[0];
            if (b == (byte)'\n') break;
            if (b == (byte)'\r') continue;
            ms.WriteByte(b);
            if (ms.Length > maxBytes)
                throw new BrokerException($"Response exceeded {maxBytes} bytes");
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task LaunchBrokerAsync(CancellationToken ct)
    {
        var exe = ResolveBrokerExePath()
            ?? throw new BrokerException(
                "WslDevTools.Broker.exe が見つかりません。アプリと同梱されているか確認してください。");

        var psi = new ProcessStartInfo
        {
            FileName        = exe,
            UseShellExecute = true,         // Verb = "runas" のために必須
            Verb            = "runas",      // UAC 昇格
            CreateNoWindow  = true,
            WindowStyle     = ProcessWindowStyle.Hidden,
            Arguments       = $"--parent-pid {Environment.ProcessId}",
        };

        try
        {
            var p = Process.Start(psi);
            if (p is null)
                throw new BrokerException("Process.Start returned null when launching broker.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223 /* ERROR_CANCELLED */)
        {
            throw new BrokerLaunchCanceledException(
                "管理者権限の取得がキャンセルされました。", ex);
        }

        // 起動直後は接続できない (Broker 側が WaitForConnectionAsync するまでのラグ) 。
        // ここでは return し、呼び出し側で ping ループ。
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Broker 実行可能ファイルのパスを heuristic に解決する。
    /// 1) アプリ exe と同じディレクトリ
    /// 2) {app}\broker\WslDevTools.Broker.exe
    /// 3) 開発時の sibling 出力ディレクトリ (../../../../../WslDevTools.Broker/bin/{Config}/{TFM}/)
    /// </summary>
    private static string? ResolveBrokerExePath()
    {
        const string ExeName = "WslDevTools.Broker.exe";

        // 1) AppContext.BaseDirectory (= 実行 exe のディレクトリ) と同じ場所
        var baseDir = AppContext.BaseDirectory;
        var sameDir = Path.Combine(baseDir, ExeName);
        if (File.Exists(sameDir)) return sameDir;

        // 2) {app}\broker\WslDevTools.Broker.exe
        var underBroker = Path.Combine(baseDir, "broker", ExeName);
        if (File.Exists(underBroker)) return underBroker;

        // 3) sibling project の bin 出力 (開発時)
        //    baseDir = ...\WslDevTools.App\bin\Debug\net10.0-windows\
        //    target  = ...\WslDevTools.Broker\bin\Debug\net10.0-windows\WslDevTools.Broker.exe
        try
        {
            var dir = new DirectoryInfo(baseDir);
            // bin/<config>/<tfm> を 3 つ遡って プロジェクトディレクトリ (例: WslDevTools.App)
            var tfm        = dir;
            var config     = tfm?.Parent;     // bin/Debug
            var binDir     = config?.Parent;  // bin
            var projectDir = binDir?.Parent;  // WslDevTools.App
            var srcDir     = projectDir?.Parent;
            if (srcDir is null) return null;

            // sibling の WslDevTools.Broker を bin/<config>/<tfm> 配下から探す
            var brokerProject = Path.Combine(srcDir.FullName, "WslDevTools.Broker", "bin");
            if (!Directory.Exists(brokerProject)) return null;

            // bin/<config>/<tfm>/WslDevTools.Broker.exe
            var configName = config?.Name ?? "Debug";
            var tfmName    = tfm?.Name ?? "net10.0-windows";
            var candidate  = Path.Combine(brokerProject, configName, tfmName, ExeName);
            if (File.Exists(candidate)) return candidate;

            // 念のため、bin 配下を再帰的に探す (複数 tfm が並ぶケース)
            foreach (var found in Directory.EnumerateFiles(brokerProject, ExeName, SearchOption.AllDirectories))
            {
                return found;
            }
        }
        catch
        {
            // best effort
        }

        return null;
    }

    public void Dispose()
    {
        _gate.Dispose();
    }
}
