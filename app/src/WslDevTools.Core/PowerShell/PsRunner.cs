using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace WslDevTools.Core.PowerShell;

/// <summary>
/// Windows PowerShell 5.1 (powershell.exe) または PowerShell 7+ (pwsh.exe) を子プロセスで起動し、
/// -Command スクリプトを実行する基盤。Phase 1 では powershell.exe を既定とする
/// (Windows 標準同梱で外部依存ゼロのため)。
///
/// 注意:
///  - PowerShell 5.1 の標準出力は既定で OEM コードページ (例: CP932)。OutputEncoding を UTF-8 に
///    設定してもスクリプト側で `[Console]::OutputEncoding = [Text.UTF8Encoding]::new()` を仕込まないと
///    日本語が化けるケースがある。本ランナーは prelude を自動付与する。
///  - ConvertTo-Json は単一オブジェクトを配列にしないため、配列を期待するときはスクリプト側で
///    `,@($x) | ConvertTo-Json -Depth 10` (カンマで配列ラップ) のイディオムを使うか、
///    JSON 受信側で「object なら [object] にラップ」する処理を入れる。本ランナー InvokeJsonAsync は
///    呼び出し側に任せ、汎用的な T を返す。
/// </summary>
public sealed class PsRunner
{
    public string PowerShellExePath { get; }
    public TimeSpan DefaultTimeout { get; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    public PsRunner(string? powerShellExePath = null, TimeSpan? defaultTimeout = null)
    {
        PowerShellExePath = powerShellExePath ?? "powershell.exe";
        DefaultTimeout    = defaultTimeout ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// PowerShell スクリプトを実行し、stdout 文字列を返す。
    /// stderr は警告として無視する (Phase 1 ではログ層なし)。
    /// 終了コードが 0 でない場合は <see cref="InvalidOperationException"/>。
    /// </summary>
    public async Task<string> InvokeAsync(string powerShellScript, CancellationToken ct = default)
    {
        // 出力を UTF-8 に固定する prelude をスクリプト先頭に差し込む。
        // 5.1 ではスクリプト内で OutputEncoding を上書きしないと日本語が ?? になるため。
        //
        // 既知の問題: Process.Start + RedirectStandardOutput + -NonInteractive の組合せで
        // powershell.exe (5.1) を起動すると、Microsoft.PowerShell.Utility モジュールの
        // auto-loading が機能せず、Import-PowerShellDataFile / ConvertTo-Json などが
        // CommandNotFoundException になる。明示的に Import-Module する。
        var fullScript =
            "Import-Module Microsoft.PowerShell.Utility -Force; " +
            "Import-Module Microsoft.PowerShell.Management -Force; " +
            "$OutputEncoding = [Text.UTF8Encoding]::new(); " +
            "[Console]::OutputEncoding = [Text.UTF8Encoding]::new(); " +
            "$ErrorActionPreference = 'Stop'; " +
            powerShellScript;

        var psi = new ProcessStartInfo(PowerShellExePath)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding  = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-OutputFormat");
        psi.ArgumentList.Add("Text");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(fullScript);

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {PowerShellExePath}");

        // ct と timeout を合成
        using var timeoutCts = new CancellationTokenSource(DefaultTimeout);
        using var linkedCts  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var linkedToken      = linkedCts.Token;

        await using var _ = linkedToken.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(true); } catch { /* best effort */ }
        });

        var stdoutTask = p.StandardOutput.ReadToEndAsync(linkedToken);
        var stderrTask = p.StandardError.ReadToEndAsync(linkedToken);

        try
        {
            await p.WaitForExitAsync(linkedToken);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"PowerShell script timed out after {DefaultTimeout.TotalSeconds:F0}s.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"PowerShell exited with code {p.ExitCode}. stderr: {stderr.Trim()}");
        }

        return stdout;
    }

    /// <summary>
    /// PowerShell スクリプトを実行して JSON で deserialize する。
    /// 空文字 / 空白のみの場合は default(T)。
    /// </summary>
    public async Task<T?> InvokeJsonAsync<T>(string powerShellScript, CancellationToken ct = default)
    {
        var stdout = await InvokeAsync(powerShellScript, ct);
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0) return default;

        return JsonSerializer.Deserialize<T>(trimmed, JsonOptions);
    }

    /// <summary>
    /// JSON が配列を期待するケース向け。ConvertTo-Json は単一オブジェクトを {} で返すので、
    /// 戻りが配列でなければ単一要素配列としてラップして deserialize する。
    /// </summary>
    public async Task<IReadOnlyList<T>> InvokeJsonArrayAsync<T>(
        string powerShellScript, CancellationToken ct = default)
    {
        var stdout = await InvokeAsync(powerShellScript, ct);
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0) return Array.Empty<T>();

        // 先頭文字で判定 (BOM 除去)
        var bomTrimmed = trimmed.TrimStart('﻿').TrimStart();
        if (bomTrimmed.Length == 0) return Array.Empty<T>();

        if (bomTrimmed[0] == '[')
        {
            var arr = JsonSerializer.Deserialize<List<T>>(bomTrimmed, JsonOptions);
            return arr ?? new List<T>();
        }

        // 単一オブジェクトを配列に包む
        var single = JsonSerializer.Deserialize<T>(bomTrimmed, JsonOptions);
        return single is null ? Array.Empty<T>() : new[] { single };
    }
}
