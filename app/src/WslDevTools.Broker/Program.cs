using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WslDevTools.Contracts;
using WslDevTools.Core.Network;
using CoreHostsEntry = WslDevTools.Core.Network.HostsEntry;

namespace WslDevTools.Broker;

internal static class Program
{
    /// <summary>引数 --parent-pid &lt;pid&gt; で受け取った親 PID。0 = 監視しない。</summary>
    private static int _parentPid;

    /// <summary>正常終了 (ShutdownCommand or 親死亡 or 接続なしタイムアウト) フラグ。</summary>
    private static readonly CancellationTokenSource _cts = new();

    /// <summary>接続が一度もない状態が続いたら自殺するためのアイドルタイムアウト。</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);

    private static int Main(string[] args)
    {
        try
        {
            ParseArgs(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Argument error: " + ex.Message);
            return 2;
        }

        // 親プロセス監視 (parent が死んだら自殺)
        if (_parentPid > 0)
        {
            try
            {
                StartParentWatcher(_parentPid, _cts);
            }
            catch (ArgumentException)
            {
                // 既に死んでいる場合は即終了
                return 0;
            }
        }

        var pipeName = BrokerProtocol.PipeNameFor(
            Environment.UserName,
            Process.GetCurrentProcess().SessionId);

        try
        {
            RunServerLoopAsync(pipeName, _cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Broker fatal: " + ex);
            return 1;
        }
    }

    private static void ParseArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--parent-pid":
                    if (i + 1 >= args.Length)
                        throw new ArgumentException("--parent-pid requires a value");
                    if (!int.TryParse(args[++i], out _parentPid))
                        throw new ArgumentException("--parent-pid must be an integer");
                    break;
                default:
                    throw new ArgumentException("Unknown argument: " + args[i]);
            }
        }
    }

    /// <summary>
    /// 親 PID の Process オブジェクトを取得し、Exited event で自身の cts を Cancel する。
    /// EnableRaisingEvents が確実に動かない場合に備え、3 秒間隔の polling もバックアップで回す。
    /// </summary>
    private static void StartParentWatcher(int parentPid, CancellationTokenSource cts)
    {
        Process parent;
        try
        {
            parent = Process.GetProcessById(parentPid);
        }
        catch (ArgumentException)
        {
            // 親が既に存在しない -> 起動する意味なし
            cts.Cancel();
            throw;
        }

        try
        {
            parent.EnableRaisingEvents = true;
            parent.Exited += (_, _) =>
            {
                try { cts.Cancel(); } catch { /* best effort */ }
            };
        }
        catch
        {
            // Exited event が張れない場合でも polling で fallback。
        }

        // バックアップ polling (3 秒間隔)。Exited event の取りこぼしや、
        // SafeProcessHandle が ACL で奪われたケースを救う。
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false);
                    try
                    {
                        var p = Process.GetProcessById(parentPid);
                        if (p.HasExited)
                        {
                            cts.Cancel();
                            return;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // process not found
                        cts.Cancel();
                        return;
                    }
                    catch
                    {
                        // best effort
                    }
                }
            }
            catch (OperationCanceledException) { /* normal */ }
        });
    }

    private static async Task RunServerLoopAsync(string pipeName, CancellationToken ct)
    {
        var security = BuildPipeSecurity();

        while (!ct.IsCancellationRequested)
        {
            // 1 接続ずつ serial に処理 (並列不要 / 操作は破壊的なので競合させたくない)。
            using var server = NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                pipeSecurity: security);

            // 接続待ちにアイドルタイムアウトを掛ける (誰も来なければ自殺)
            using var idleCts  = new CancellationTokenSource(IdleTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, idleCts.Token);

            try
            {
                await server.WaitForConnectionAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (idleCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // アイドルタイムアウト = 通常終了
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            BrokerCommand? cmd;
            try
            {
                cmd = await ReadCommandAsync(server, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await TryWriteResponseAsync(server, new ErrorResponse("Bad request: " + ex.Message), ct).ConfigureAwait(false);
                continue;
            }

            if (cmd is null)
            {
                await TryWriteResponseAsync(server, new ErrorResponse("Empty or unrecognized command"), ct).ConfigureAwait(false);
                continue;
            }

            BrokerResponse response;
            try
            {
                response = await HandleAsync(cmd, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new ErrorResponse(ex.Message);
            }

            await TryWriteResponseAsync(server, response, ct).ConfigureAwait(false);

            if (cmd is ShutdownCommand)
            {
                _cts.Cancel();
                return;
            }
        }
    }

    /// <summary>
    /// 現ユーザー (Broker を起動したユーザー) のみに ReadWrite を許可する PipeSecurity。
    /// admin で動いている Broker に対し、通常権限の同一ユーザの App プロセスから接続させるため、
    /// CurrentUser SID を ACL に積む。
    /// </summary>
    private static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();
        var currentUser = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Cannot resolve current user SID");

        security.AddAccessRule(new PipeAccessRule(
            currentUser,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        // SYSTEM / Administrators にも明示許可 (Broker 自身からの diagnostics 用)
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return security;
    }

    private static async Task<BrokerCommand?> ReadCommandAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var line = await ReadLineAsync(pipe, BrokerProtocol.MaxMessageBytes, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line)) return null;
        return JsonSerializer.Deserialize<BrokerCommand>(line, BrokerProtocol.JsonOptions);
    }

    private static async Task TryWriteResponseAsync(NamedPipeServerStream pipe, BrokerResponse response, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(response, BrokerProtocol.JsonOptions);
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
            try { pipe.WaitForPipeDrain(); } catch { /* best effort */ }
        }
        catch
        {
            // クライアント側が切断していても落ちないように
        }
    }

    /// <summary>
    /// パイプから 1 行 (LF 終端) を UTF-8 で読む。max を超えたら例外。
    /// </summary>
    private static async Task<string> ReadLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[1024];
        using var ms = new MemoryStream();
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) break;
            var b = buffer[0];
            if (b == (byte)'\n') break;
            if (b == (byte)'\r') continue;
            ms.WriteByte(b);
            if (ms.Length > maxBytes)
                throw new InvalidOperationException(
                    $"Message exceeded {maxBytes} bytes; aborting to avoid DoS.");
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // -----------------------------------------------------------------------
    // Command handlers
    // -----------------------------------------------------------------------

    private static async Task<BrokerResponse> HandleAsync(BrokerCommand cmd, CancellationToken ct)
    {
        return cmd switch
        {
            PingCommand                 => new OkResponse("pong"),
            ShutdownCommand             => new OkResponse("shutting down"),
            SyncHostsEntriesCommand s   => await HandleSyncHostsEntriesAsync(s, ct).ConfigureAwait(false),
            UnregisterDistroCommand u   => await HandleUnregisterDistroAsync(u, ct).ConfigureAwait(false),
            _                           => new ErrorResponse("Unsupported command: " + cmd.GetType().Name),
        };
    }

    private static async Task<BrokerResponse> HandleSyncHostsEntriesAsync(SyncHostsEntriesCommand cmd, CancellationToken ct)
    {
        try
        {
            var manager = new HostsFileManager();
            // Contracts.HostsEntry → Core.Network.HostsEntry に詰め替え (型は同名だが namespace が違う)
            var contractEntries = cmd.Entries ?? (IReadOnlyList<WslDevTools.Contracts.HostsEntry>)Array.Empty<WslDevTools.Contracts.HostsEntry>();
            var coreEntries = contractEntries
                .Select(e => new CoreHostsEntry(e.Hostname, e.IpAddress))
                .ToList();
            var result = await manager.WriteBlockAsync(coreEntries, ct).ConfigureAwait(false);
            return new SyncHostsEntriesResponse(
                Added:   result.Added,
                Updated: result.Updated,
                Removed: result.Removed,
                Log:     result.Log);
        }
        catch (Exception ex)
        {
            return new ErrorResponse("Failed to write hosts file: " + ex.Message);
        }
    }

    private static async Task<BrokerResponse> HandleUnregisterDistroAsync(UnregisterDistroCommand cmd, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cmd.DistroName))
            return new ErrorResponse("DistroName is required");

        // 名前のサニティチェック (空白除外)。"--" などは弾く。
        var name = cmd.DistroName.Trim();
        if (name.StartsWith("-") || name.Contains(' ') || name.Contains('"') || name.Contains('\''))
            return new ErrorResponse("Invalid distro name: " + name);

        var log = new List<string>();
        var script = ResolveRemoveDevDistroScript();
        if (script is null)
        {
            return new ErrorResponse(
                "Remove-DevDistro.ps1 が見つかりません。C:\\wsl\\scripts\\Remove-DevDistro.ps1 を配置してください。");
        }

        // PowerShell で Remove-DevDistro.ps1 -Name <name> を実行。
        // 既存スクリプトが portproxy 削除 -> wsl unregister -> vhdx 削除を扱う。
        // 注意: -Confirm:$false を -File モードで渡すと powershell.exe が "$false" を
        // リテラル文字列として渡してしまい SwitchParameter 変換に失敗する。
        // 代わりに -Command で起動し、$ConfirmPreference を None に強制する。
        var psCommand =
            "$ErrorActionPreference='Stop'; $ConfirmPreference='None'; " +
            $"& '{script.Replace("'", "''")}' -Name '{name.Replace("'", "''")}'; " +
            "exit $LASTEXITCODE";
        var psArgs = new[]
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy", "Bypass",
            "-Command", psCommand,
        };

        var (stdout, stderr, exit) = await RunProcessAsync("powershell.exe", psArgs, Encoding.UTF8, ct).ConfigureAwait(false);

        if (stdout.Length > 0) log.Add("stdout: " + stdout.Trim());
        if (stderr.Length > 0) log.Add("stderr: " + stderr.Trim());

        if (exit != 0)
        {
            return new ErrorResponse(
                $"Remove-DevDistro.ps1 failed (exit {exit}). " + (stderr.Trim().Length > 0 ? stderr.Trim() : stdout.Trim()));
        }

        // 注意: hosts エントリ削除件数 / unregister 成否は stdout から正確には判定できないので
        // HostsEntriesRemoved は -1 (= 不明) を返さず 0 とし、log を信頼する設計とする。
        return new UnregisterDistroResponse(
            DistroUnregistered: true,
            HostsEntriesRemoved: 0,
            Log: log);
    }

    private static string? ResolveRemoveDevDistroScript()
    {
        // 最初の候補は固定パス (本プロジェクトの想定)
        var fixedPath = @"C:\wsl\scripts\Remove-DevDistro.ps1";
        if (File.Exists(fixedPath)) return fixedPath;

        // フォールバック: env var 経由
        var fromEnv = Environment.GetEnvironmentVariable("WSLDEVTOOLS_REMOVE_DISTRO_SCRIPT");
        if (!string.IsNullOrEmpty(fromEnv) && File.Exists(fromEnv)) return fromEnv;

        return null;
    }

    private static async Task<(string stdout, string stderr, int exitCode)> RunProcessAsync(
        string fileName, string[] args, Encoding encoding, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding  = encoding,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {fileName}");

        await using var _ = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { /* best effort */ } });

        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);

        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (stdout, stderr, p.ExitCode);
    }
}
