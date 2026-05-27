using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using WslDevTools.App.ViewModels;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Logging;

namespace WslDevTools.App.Tray;

/// <summary>
/// Hosts the tray icon (H.NotifyIcon.Wpf) and routes interactions to MainWindow / view-model.
/// H.NotifyIcon.Wpf creates its own message-only window internally, so this works fully
/// from code-behind without being attached to the WPF visual tree.
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    private readonly MainWindow _mainWindow;
    private readonly MainWindowViewModel _viewModel;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IAppLog _log;
    private readonly TaskbarIcon _taskbarIcon;
    private readonly MenuItem _patStatusItem;
    private readonly MenuItem _autoSyncItem;
    private bool _disposed;

    public TrayIconHost(MainWindow mainWindow, MainWindowViewModel viewModel, IAppSettingsStore settingsStore, IAppLog log)
    {
        _mainWindow = mainWindow;
        _viewModel = viewModel;
        _settingsStore = settingsStore;
        _log = log;

        // wpfui の ControlsDictionary は MenuItem / ContextMenu / Separator に
        // Mica 風背景 + drop shadow + transition を仕込んでおり、Popup が出るたび
        // DWM composition + soft rendering で重い (毎回 1 秒以上の遅延)。
        // トレイメニューだけ WPF 標準の Aero スタイルに戻す (Style = null) ことで
        // 描画コストを 1〜2ms に抑える。本体 UI は wpfui のまま。
        _patStatusItem = new MenuItem { Header = "Open GitHub Auth (PAT status)", Style = null };
        _patStatusItem.Click += (_, _) => OpenGitHubAuth();

        _autoSyncItem = new MenuItem
        {
            Header      = "Auto-sync hosts on startup",
            IsCheckable = true,
            Style       = null,
        };
        _autoSyncItem.Click += OnAutoSyncToggled;

        _taskbarIcon = new TaskbarIcon
        {
            ToolTipText = "WSL Dev Tools",
            IconSource = LoadTrayIcon(),
            ContextMenu = BuildMenu(),
            NoLeftClickDelay = true,
        };
        _taskbarIcon.TrayMouseDoubleClick += OnTrayDoubleClick;

        // 現在の設定をチェック状態に反映 (best effort)。
        _ = LoadAutoSyncStateAsync();
    }

    private async Task LoadAutoSyncStateAsync()
    {
        try
        {
            var settings = await _settingsStore.LoadAsync();
            var dispatcher = Application.Current?.Dispatcher ?? _taskbarIcon.Dispatcher;
            if (dispatcher.CheckAccess())
            {
                _autoSyncItem.IsChecked = settings.AutoSyncHostsOnStartup;
            }
            else
            {
                dispatcher.Invoke(() => _autoSyncItem.IsChecked = settings.AutoSyncHostsOnStartup);
            }
        }
        catch
        {
            // 設定ロード失敗時はデフォルト (false) のまま
        }
    }

    private async void OnAutoSyncToggled(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = await _settingsStore.LoadAsync();
            settings.AutoSyncHostsOnStartup = _autoSyncItem.IsChecked;
            await _settingsStore.SaveAsync(settings);
        }
        catch (Exception ex)
        {
            // 保存失敗をユーザーに伝え、UI 上のチェック状態を巻き戻す
            ShowBalloon("WSL Dev Tools", $"設定保存に失敗: {ex.Message}", NotificationIcon.Warning);
            _autoSyncItem.IsChecked = !_autoSyncItem.IsChecked;
        }
    }

    public void Show()
    {
        // H.NotifyIcon.Wpf registers eagerly when the icon is set. ForceCreate ensures the
        // underlying message-only window is up before we hand control back.
        _taskbarIcon.ForceCreate();

        // ContextMenu の初回 IsOpen=true は Popup HwndSource 生成 + テンプレ展開 +
        // フォント解決で ~1 秒同期ブロックする。起動直後の idle 時に画面外で 1 度
        // 開閉して暖機しておくと、ユーザーの初回右クリックも 2 回目以降と同等の速さになる。
        Application.Current?.Dispatcher.BeginInvoke(
            new Action(PreWarmContextMenu),
            DispatcherPriority.ApplicationIdle);
    }

    private void PreWarmContextMenu()
    {
        var menu = _taskbarIcon.ContextMenu;
        if (menu is null) return;

        try
        {
            var origPlacement = menu.Placement;
            var origH = menu.HorizontalOffset;
            var origV = menu.VerticalOffset;
            // 画面外に出してチラつきを防ぐ
            menu.Placement = PlacementMode.AbsolutePoint;
            menu.HorizontalOffset = -10000;
            menu.VerticalOffset = -10000;
            menu.IsOpen = true;
            menu.IsOpen = false;
            // 元に戻す (実利用時のデフォルト挙動を維持)
            menu.Placement = origPlacement;
            menu.HorizontalOffset = origH;
            menu.VerticalOffset = origV;
        }
        catch
        {
            // best effort — pre-warm 失敗時は通常通り初回だけ遅くなるだけ
        }
    }

    /// <summary>
    /// Display a tray balloon notification. Marshals to the UI thread so callers from
    /// BackgroundService timers can invoke this safely. Best-effort: any exception is
    /// swallowed (the caller may still attempt the toast path as a fallback).
    /// </summary>
    public bool ShowBalloon(string title, string message, NotificationIcon icon = NotificationIcon.Warning)
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher
                          ?? _taskbarIcon.Dispatcher;
            if (dispatcher.CheckAccess())
            {
                _taskbarIcon.ShowNotification(title, message, icon);
            }
            else
            {
                dispatcher.Invoke(() => _taskbarIcon.ShowNotification(title, message, icon));
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Update the tray context-menu summary line to reflect the current PAT health.
    /// Marshalled to the UI thread.
    /// </summary>
    public void UpdatePatStatusSummary(string summary)
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher
                          ?? _taskbarIcon.Dispatcher;
            if (dispatcher.CheckAccess())
            {
                _patStatusItem.Header = summary;
            }
            else
            {
                dispatcher.Invoke(() => _patStatusItem.Header = summary);
            }
        }
        catch
        {
            // best effort
        }
    }

    private static BitmapImage LoadTrayIcon()
    {
        var uri = new Uri(
            "pack://application:,,,/WslDevTools.App;component/Resources/tray.ico",
            UriKind.Absolute);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = uri;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private ContextMenu BuildMenu()
    {
        // Style = null で wpfui の MergedDictionaries を回避し、WPF 標準スタイルに切替。
        // 詳細はコンストラクタの _patStatusItem 初期化コメントを参照。
        var menu = new ContextMenu { Style = null };

        var openItem = new MenuItem { Header = "Open Console", Style = null };
        openItem.Click += (_, _) => ShowMainWindow();

        var refreshItem = new MenuItem { Header = "Refresh", Style = null };
        refreshItem.Click += (_, _) =>
        {
            if (_viewModel.RefreshCommand.CanExecute(null))
            {
                _viewModel.RefreshCommand.Execute(null);
            }
        };

        var separator1 = new Separator { Style = null };
        var separator2 = new Separator { Style = null };

        var exitItem = new MenuItem { Header = "Exit", Style = null };
        exitItem.Click += (_, _) => Application.Current.Shutdown();

        var separator3 = new Separator { Style = null };

        menu.Items.Add(openItem);
        menu.Items.Add(refreshItem);
        menu.Items.Add(separator1);
        menu.Items.Add(_patStatusItem);
        menu.Items.Add(separator2);
        menu.Items.Add(_autoSyncItem);
        menu.Items.Add(separator3);
        menu.Items.Add(exitItem);

        return menu;
    }

    private void OnTrayDoubleClick(object sender, RoutedEventArgs e) => ShowMainWindow();

    private void ShowMainWindow()
    {
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    private void OpenGitHubAuth()
    {
        ShowMainWindow();
        _mainWindow.NavigateToGitHubAuth();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _taskbarIcon.TrayMouseDoubleClick -= OnTrayDoubleClick;
            _taskbarIcon.Dispose();
        }
        catch
        {
            // best effort cleanup
        }
    }
}
