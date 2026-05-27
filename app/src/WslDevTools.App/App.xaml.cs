using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WslDevTools.App.Navigation;
using WslDevTools.App.Tray;
using WslDevTools.App.ViewModels;
using WslDevTools.App.Views;
using WslDevTools.App.Notifications;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Elevation;
using WslDevTools.Core.Logging;
using WslDevTools.Core.Network;
using WslDevTools.Core.Notifications;
using WslDevTools.Core.PowerShell;
using WslDevTools.Core.Status;
using WslDevTools.Core.Wsl;

namespace WslDevTools.App;

/// <summary>
/// Interaction logic for App.xaml.
/// 軽量化のため Microsoft.Extensions.Hosting フルパッケージは使わず、
/// Microsoft.Extensions.DependencyInjection の ServiceCollection を直接使う。
/// BackgroundService (DistroStatusPoller / PatExpirationNotifier) は手動で Start/Stop する。
/// </summary>
public partial class App : Application
{
    private ServiceProvider? _services;
    private readonly List<IHostedService> _hostedServices = new();
    private TrayIconHost? _tray;
    private FileAppLogSink? _fileLogSink;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Phase 0: 起動失敗を握りつぶさず可視化する (恒久的な Serilog 導入は Phase 1)
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
            MessageBox.Show(ev.ExceptionObject?.ToString(), "WslDevTools (UnhandledException)");
        DispatcherUnhandledException += (_, ev) =>
        {
            MessageBox.Show(ev.Exception.ToString(), "WslDevTools (DispatcherUnhandledException)");
            ev.Handled = true;
        };

        try
        {
            var services = new ServiceCollection();

            // Core services
            services.AddSingleton<PsRunner>();
            services.AddSingleton<IWslCli, WslCli>();
            services.AddSingleton<IDistrosConfigStore, DistrosConfigStore>();
            services.AddSingleton<IGitHubConfigStore, GitHubConfigStore>();
            services.AddSingleton<ITokenStateStore, TokenStateStore>();
            services.AddSingleton<IAppSettingsStore, AppSettingsStore>();
            services.AddSingleton<IPortAllocationsStore, PortAllocationsStore>();
            services.AddSingleton<IAppLog>(_ => new InMemoryAppLog(capacity: 500));
            services.AddSingleton<FileAppLogSink>();

            // Status polling — singleton so view-models can subscribe to Updated.
            // BackgroundService としては OnStartup で手動 Start する (下記参照)。
            services.AddSingleton<DistroStatusPoller>();

            // Navigation infrastructure
            services.AddSingleton<PageProviderAdapter>();

            // ViewModels — kept as singletons so the DistroStatusPoller.Updated subscription
            // hooked up in their constructors lives for the application's lifetime instead of
            // leaking on every page navigation.
            services.AddSingleton<MainWindowViewModel>();
            services.AddSingleton<DistrosViewModel>();
            services.AddSingleton<PortsViewModel>();
            services.AddSingleton<GitHubAuthViewModel>();
            services.AddSingleton<SettingsViewModel>();
            services.AddSingleton<LogsViewModel>();

            // Pages — transient. NavigationView caches its current frame internally; new Page
            // instances on each navigation are cheap because the view-model state is held by
            // the singleton view-models above.
            services.AddTransient<DistrosPage>();
            services.AddTransient<PortsPage>();
            services.AddTransient<GitHubAuthPage>();
            services.AddTransient<SettingsPage>();
            services.AddTransient<LogsPage>();

            // Views — Singleton because the tray must be able to show/hide the same window.
            services.AddSingleton<MainWindow>();

            // Phase 2b: New-DevDistro wizard
            services.AddSingleton<IDistroCreator, DistroCreator>();
            services.AddTransient<CreateDistroViewModel>();
            services.AddTransient<CreateDistroWindow>();

            // Phase 2c: GitHub PAT setup dialog
            services.AddSingleton<IGitHubAuthSetup, GitHubAuthSetup>();
            services.AddTransient<SetupGitHubAuthViewModel>();
            services.AddTransient<SetupGitHubAuthWindow>();

            // Phase 3: elevation broker (singleton — 1 つの Broker プロセスを共有)
            services.AddSingleton<IBrokerClient, BrokerClient>();

            // Phase 4a: PAT 期限通知 — BackgroundService として手動 Start する (下記参照)
            services.AddSingleton<IPatExpirationChecker, PatExpirationChecker>();
            services.AddSingleton<PatExpirationNotifier>();

            // Phase 4b: distros 編集ダイアログ
            services.AddTransient<EditDistroViewModel>();
            services.AddTransient<EditDistroWindow>();

            // Phase 4c: github 契約編集ダイアログ
            services.AddTransient<EditTokenContractViewModel>();
            services.AddTransient<EditTokenContractWindow>();

            // Tray
            services.AddSingleton<TrayIconHost>();

            _services = services.BuildServiceProvider();

            // Phase 5c (ファイル永続化): IAppLog にファイル sink を装着し、当日のログを replay
            // してから BackgroundService を起動する。これで起動初期のログ (hosted services 由来) も
            // ファイルに残り、Logs ページにも前回までの履歴が並ぶ。
            try
            {
                _fileLogSink = _services.GetRequiredService<FileAppLogSink>();
                _fileLogSink.TrimOldFiles();
                await _fileLogSink.SeedFromAsync(DateOnly.FromDateTime(DateTime.Now));
            }
            catch
            {
                // ログ周りで起動を止めない
            }

            // BackgroundService を手動 Start (Microsoft.Extensions.Hosting フルパッケージ非依存)
            _hostedServices.Add(_services.GetRequiredService<DistroStatusPoller>());
            _hostedServices.Add(_services.GetRequiredService<PatExpirationNotifier>());
            foreach (var svc in _hostedServices)
            {
                await svc.StartAsync(CancellationToken.None);
            }

            // Start tray (this creates and registers the NotifyIcon).
            _tray = _services.GetRequiredService<TrayIconHost>();
            _tray.Show();

            // Phase 5a: 設定で有効なら、起動直後に hosts ファイルを自動同期。
            // poller の最初の Updated イベント (= 各 distro の IP が判明した時点) を待ってから
            // 1 度だけ走らせる。失敗・キャンセルはトレイ通知で知らせる (UI 立ち上げ不要)。
            await TryScheduleAutoSyncAsync(_services);

            // Phase 0/1: do not show MainWindow at startup.
            // ShutdownMode=OnExplicitShutdown keeps the app alive even with no visible window.
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "WslDevTools (OnStartup failed)");
            Shutdown(1);
        }
    }

    private async Task TryScheduleAutoSyncAsync(IServiceProvider services)
    {
        var log = services.GetService<IAppLog>();
        try
        {
            var settingsStore = services.GetRequiredService<IAppSettingsStore>();
            var settings      = await settingsStore.LoadAsync();
            if (!settings.AutoSyncHostsOnStartup)
            {
                log?.Info("Auto-sync", "AutoSyncHostsOnStartup is OFF — skipped.");
                return;
            }

            log?.Info("Auto-sync", "Scheduled: will run hosts sync after first poll.");
            var poller    = services.GetRequiredService<DistroStatusPoller>();
            var portsVm   = services.GetRequiredService<PortsViewModel>();

            // 既に Current が埋まっていれば即発火、未取得なら最初の Updated を 1 回だけ拾う。
            if (poller.Current.Count > 0)
            {
                FireSync(portsVm);
                return;
            }

            EventHandler<DistroStatusUpdatedEventArgs>? handler = null;
            handler = (_, _) =>
            {
                poller.Updated -= handler!;
                FireSync(portsVm);
            };
            poller.Updated += handler;
        }
        catch (Exception ex)
        {
            // 起動時の補助動作。設定ロード/サービス解決の失敗で OnStartup を巻き込まない。
            log?.Error("Auto-sync", $"スケジュール失敗: {ex.Message}");
        }

        static void FireSync(PortsViewModel vm)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;
            dispatcher.BeginInvoke(() =>
            {
                if (vm.SyncCommand.CanExecute(null))
                    vm.SyncCommand.Execute(null);
            });
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            // Phase 3: 昇格 Broker が常駐していれば停止 (best effort)
            if (_services is not null)
            {
                try
                {
                    var broker = _services.GetService<IBrokerClient>();
                    if (broker is not null)
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await broker.ShutdownAsync(cts.Token);
                    }
                }
                catch { /* best effort */ }
            }

            _tray?.Dispose();
            _fileLogSink?.Dispose();

            // BackgroundService を手動 Stop (Start と対称)
            foreach (var svc in _hostedServices)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await svc.StopAsync(stopCts.Token);
                }
                catch { /* best effort */ }
            }
            _hostedServices.Clear();

            _services?.Dispose();
        }
        finally
        {
            base.OnExit(e);
        }
    }
}
