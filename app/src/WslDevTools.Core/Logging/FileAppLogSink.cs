using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WslDevTools.Core.Logging;

/// <summary>
/// <see cref="IAppLog"/> に Add される <see cref="AppLogEntry"/> を
/// <c>%LOCALAPPDATA%\WslDevTools\logs\app-YYYYMMDD.log</c> に追記するファイルシンク。
/// 起動時に当日のファイルから直近エントリを replay して in-memory バッファを再構築する
/// (<see cref="SeedFromAsync"/>)。古いファイルは <see cref="Retention"/> を超えたら削除する
/// (<see cref="TrimOldFiles"/>)。
/// </summary>
public sealed class FileAppLogSink : IDisposable
{
    private readonly IAppLog _log;
    private readonly string _logsDir;
    private readonly TimeSpan _retention;
    private readonly object _writeLock = new();
    private bool _seeding;
    private bool _disposed;

    private static readonly Regex LineRegex = new(
        @"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<lvl>\w+)\s*\] \[(?<src>[^\]]+)\] (?<msg>.*)$",
        RegexOptions.Compiled);

    public FileAppLogSink(IAppLog log, string? logsDir = null, TimeSpan? retention = null)
    {
        _log       = log;
        _logsDir   = logsDir ?? DefaultDir();
        _retention = retention ?? TimeSpan.FromDays(14);
        Directory.CreateDirectory(_logsDir);
        _log.CollectionChanged += OnLogChanged;
    }

    public string LogsDirectory => _logsDir;
    public TimeSpan Retention   => _retention;

    public string FilePathFor(DateOnly date) =>
        Path.Combine(_logsDir, $"app-{date:yyyyMMdd}.log");

    public string CurrentFilePath() =>
        FilePathFor(DateOnly.FromDateTime(DateTime.Now));

    /// <summary>
    /// 指定した日付のファイルから末尾 <paramref name="maxEntries"/> 行を replay して
    /// <see cref="IAppLog"/> に流し込む。replay 中は CollectionChanged の自フックを
    /// 抑制してファイルへの再書き込みを防ぐ。
    /// </summary>
    public async Task<int> SeedFromAsync(
        DateOnly date,
        int maxEntries = 500,
        CancellationToken ct = default)
    {
        var path = FilePathFor(date);
        if (!File.Exists(path)) return 0;

        string[] lines;
        try
        {
            lines = await File.ReadAllLinesAsync(path, Encoding.UTF8, ct);
        }
        catch (IOException)
        {
            return 0;
        }

        var slice = lines.Length <= maxEntries
            ? lines
            : lines[(lines.Length - maxEntries)..];

        var seeded = 0;
        _seeding = true;
        try
        {
            foreach (var line in slice)
            {
                if (TryParseLine(line, out var entry))
                {
                    _log.Add(entry);
                    seeded++;
                }
            }
        }
        finally { _seeding = false; }
        return seeded;
    }

    /// <summary><see cref="Retention"/> より古いログファイルを削除する。例外は best-effort。</summary>
    public void TrimOldFiles()
    {
        try
        {
            var threshold = DateTime.Now - _retention;
            foreach (var f in Directory.EnumerateFiles(_logsDir, "app-*.log"))
            {
                try
                {
                    var info = new FileInfo(f);
                    if (info.LastWriteTime < threshold) info.Delete();
                }
                catch
                {
                    // best effort per-file
                }
            }
        }
        catch
        {
            // best effort
        }
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_seeding) return;
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        if (e.NewItems is null) return;
        foreach (var item in e.NewItems)
        {
            if (item is AppLogEntry entry) AppendSafe(entry);
        }
    }

    private void AppendSafe(AppLogEntry entry)
    {
        try
        {
            var line = FormatLine(entry) + Environment.NewLine;
            lock (_writeLock)
            {
                File.AppendAllText(CurrentFilePath(), line, Encoding.UTF8);
            }
        }
        catch
        {
            // ファイル書き込みの失敗でアプリを巻き込まない
        }
    }

    private static string FormatLine(AppLogEntry e)
    {
        // 1 行 1 エントリにするため改行は ↵ に置換 (replay 時もそのまま保持)。
        var msg = (e.Message ?? string.Empty)
            .Replace("\r\n", " ↵ ", StringComparison.Ordinal)
            .Replace("\n",   " ↵ ", StringComparison.Ordinal)
            .Replace("\r",   " ↵ ", StringComparison.Ordinal);
        var ts = e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        return $"{ts} [{LevelToken(e.Level)}] [{e.Source}] {msg}";
    }

    private static string LevelToken(AppLogLevel l) => l switch
    {
        AppLogLevel.Info    => "INFO   ",
        AppLogLevel.Warning => "WARNING",
        AppLogLevel.Error   => "ERROR  ",
        _                    => "UNKNOWN",
    };

    private static bool TryParseLine(string line, out AppLogEntry entry)
    {
        entry = null!;
        if (string.IsNullOrEmpty(line)) return false;

        var m = LineRegex.Match(line);
        if (!m.Success) return false;

        if (!DateTime.TryParseExact(
                m.Groups["ts"].Value,
                "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var ts))
            return false;

        var lvl = m.Groups["lvl"].Value.Trim() switch
        {
            "INFO"    => AppLogLevel.Info,
            "WARNING" => AppLogLevel.Warning,
            "ERROR"   => AppLogLevel.Error,
            _         => AppLogLevel.Info,
        };

        entry = new AppLogEntry(
            Timestamp: ts,
            Level:     lvl,
            Source:    m.Groups["src"].Value,
            Message:   m.Groups["msg"].Value);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _log.CollectionChanged -= OnLogChanged; } catch { }
    }

    private static string DefaultDir()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WslDevTools", "logs");
    }
}
