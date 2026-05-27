using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace WslDevTools.Core.Logging;

public enum AppLogLevel
{
    Info,
    Warning,
    Error,
}

public sealed record AppLogEntry(
    DateTime    Timestamp,
    AppLogLevel Level,
    string      Source,
    string      Message);

public interface IAppLog : INotifyCollectionChanged, IEnumerable<AppLogEntry>
{
    /// <summary>現在保持しているログ件数。</summary>
    int Count { get; }

    /// <summary>このバッファが保持する最大件数。</summary>
    int Capacity { get; }

    /// <summary>
    /// 既製の <see cref="AppLogEntry"/> をそのまま追加する (Timestamp は変更しない)。
    /// 過去ログのファイルからの replay 用。
    /// </summary>
    void Add(AppLogEntry entry);

    /// <summary>新規エントリを <see cref="DateTime.Now"/> で作成して追加する。</summary>
    void Log(AppLogLevel level, string source, string message);

    /// <summary>すべてのログを破棄する (CollectionChanged: Reset を発火)。</summary>
    void Clear();
}

public static class AppLogExtensions
{
    public static void Info   (this IAppLog log, string source, string message) => log.Log(AppLogLevel.Info,    source, message);
    public static void Warning(this IAppLog log, string source, string message) => log.Log(AppLogLevel.Warning, source, message);
    public static void Error  (this IAppLog log, string source, string message) => log.Log(AppLogLevel.Error,   source, message);
}

/// <summary>
/// 直近 <see cref="Capacity"/> 件のログをスレッドセーフに保持する in-memory リングバッファ。
/// <see cref="ObservableCollection{T}"/> を内部に持ち <see cref="CollectionChanged"/> を
/// そのまま通知するので、UI 側は <see cref="ObservableCollection{T}"/> を bind したのと
/// 同じ感覚で使える (UI dispatcher への marshal は呼び出し側責務)。
/// </summary>
public sealed class InMemoryAppLog : IAppLog
{
    private readonly object _gate = new();
    private readonly ObservableCollection<AppLogEntry> _entries = new();

    public InMemoryAppLog(int capacity = 500)
    {
        if (capacity < 1) capacity = 1;
        Capacity = capacity;
        _entries.CollectionChanged += (_, e) => CollectionChanged?.Invoke(this, e);
    }

    public int Capacity { get; }
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public void Log(AppLogLevel level, string source, string message)
    {
        Add(new AppLogEntry(
            Timestamp: DateTime.Now,
            Level:     level,
            Source:    string.IsNullOrWhiteSpace(source)  ? "(unknown)" : source,
            Message:   message ?? string.Empty));
    }

    public void Add(AppLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            _entries.Add(entry);
            // リングバッファ: 古い側から削る
            while (_entries.Count > Capacity)
            {
                _entries.RemoveAt(0);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public IEnumerator<AppLogEntry> GetEnumerator()
    {
        // スナップショットを返す (列挙中の変更で例外にしない)
        AppLogEntry[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.ToArray();
        }
        return ((IEnumerable<AppLogEntry>)snapshot).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
