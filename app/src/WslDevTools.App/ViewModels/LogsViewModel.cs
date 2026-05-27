using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Logging;

namespace WslDevTools.App.ViewModels;

/// <summary>
/// 1 行ぶんのログを UI に bind する DTO。<see cref="AppLogEntry"/> を表示用に整形する。
/// </summary>
public sealed class LogRow
{
    public LogRow(AppLogEntry e)
    {
        Entry = e;
    }

    public AppLogEntry Entry { get; }
    public string TimeText  => Entry.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string LevelText => Entry.Level.ToString();
    public string Source    => Entry.Source;
    public string Message   => Entry.Message;
}

public partial class LogsViewModel : ObservableObject
{
    private readonly IAppLog _log;
    private readonly FileAppLogSink? _fileSink;

    /// <summary>表示中のログ行 (フィルタ適用後)。</summary>
    public ObservableCollection<LogRow> Rows { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceFilter))]
    private string? selectedSource = AllSources;

    /// <summary>"All" を選択時に使う sentinel。</summary>
    public const string AllSources = "(All sources)";

    /// <summary>Source ドロップダウンの候補。動的に増える。</summary>
    public ObservableCollection<string> AvailableSources { get; } = new() { AllSources };

    [ObservableProperty] private bool showInfo    = true;
    [ObservableProperty] private bool showWarning = true;
    [ObservableProperty] private bool showError   = true;

    [ObservableProperty] private string? searchText;

    [ObservableProperty] private string? statusMessage;

    public string SourceFilter => string.IsNullOrEmpty(SelectedSource) ? AllSources : SelectedSource!;

    public LogsViewModel(IAppLog log, FileAppLogSink? fileSink = null)
    {
        _log      = log;
        _fileSink = fileSink;
        _log.CollectionChanged += OnLogChanged;

        // 既に入っているログを取り込む
        foreach (var e in _log) Append(e, applyFilter: true);
        StatusMessage = $"{Rows.Count} entries (capacity {_log.Capacity})";
    }

    public string? LogsDirectory => _fileSink?.LogsDirectory;

    partial void OnShowInfoChanged(bool value)         => Refresh();
    partial void OnShowWarningChanged(bool value)      => Refresh();
    partial void OnShowErrorChanged(bool value)        => Refresh();
    partial void OnSelectedSourceChanged(string? value) => Refresh();
    partial void OnSearchTextChanged(string? value)    => Refresh();

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // UI スレッドへ marshal
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) Apply(e);
        else dispatcher.BeginInvoke(() => Apply(e));
    }

    private void Apply(NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                if (e.NewItems is null) break;
                foreach (var item in e.NewItems)
                {
                    if (item is AppLogEntry entry) Append(entry, applyFilter: true);
                }
                break;
            case NotifyCollectionChangedAction.Remove:
                // リングバッファで先頭が落ちる場合 — UI 側でも対応する Source の最初の出現を消す。
                if (e.OldItems is null) break;
                foreach (var item in e.OldItems)
                {
                    if (item is AppLogEntry entry)
                    {
                        var match = Rows.FirstOrDefault(r => ReferenceEquals(r.Entry, entry));
                        if (match is not null) Rows.Remove(match);
                    }
                }
                break;
            case NotifyCollectionChangedAction.Reset:
                Rows.Clear();
                break;
            default:
                Refresh();
                break;
        }
        StatusMessage = $"{Rows.Count} shown / {_log.Count} total (capacity {_log.Capacity})";
    }

    private void Append(AppLogEntry entry, bool applyFilter)
    {
        // Source 候補を維持
        if (!AvailableSources.Contains(entry.Source))
            AvailableSources.Add(entry.Source);

        if (applyFilter && !Matches(entry)) return;
        Rows.Add(new LogRow(entry));
    }

    private bool Matches(AppLogEntry e)
    {
        if (e.Level == AppLogLevel.Info    && !ShowInfo)    return false;
        if (e.Level == AppLogLevel.Warning && !ShowWarning) return false;
        if (e.Level == AppLogLevel.Error   && !ShowError)   return false;

        var src = SourceFilter;
        if (!string.Equals(src, AllSources, StringComparison.Ordinal)
            && !string.Equals(src, e.Source, StringComparison.Ordinal))
            return false;

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            if (e.Message.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) < 0
                && e.Source.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) < 0)
                return false;
        }

        return true;
    }

    private void Refresh()
    {
        Rows.Clear();
        foreach (var e in _log)
        {
            if (Matches(e)) Rows.Add(new LogRow(e));
        }
        StatusMessage = $"{Rows.Count} shown / {_log.Count} total (capacity {_log.Capacity})";
    }

    [RelayCommand]
    private void ClearLog()
    {
        _log.Clear();
        StatusMessage = "Cleared.";
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        if (string.IsNullOrEmpty(LogsDirectory))
        {
            StatusMessage = "ログ保存先が未設定です (in-memory のみ)";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName        = LogsDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"フォルダを開けませんでした: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CopyLog()
    {
        try
        {
            var text = string.Join(Environment.NewLine,
                Rows.Select(r => $"{r.TimeText}  [{r.LevelText,-7}] {r.Source}: {r.Message}"));
            Clipboard.SetText(text);
            StatusMessage = $"Copied {Rows.Count} entries to clipboard.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Copy 失敗: {ex.Message}";
        }
    }
}
