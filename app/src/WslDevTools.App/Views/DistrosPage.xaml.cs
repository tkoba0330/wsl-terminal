using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using WslDevTools.App.ViewModels;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Wsl;

namespace WslDevTools.App.Views;

public partial class DistrosPage : Page
{
    private readonly DistrosViewModel _viewModel;
    private readonly IServiceProvider _services;

    public DistrosPage(DistrosViewModel viewModel, IServiceProvider services)
    {
        InitializeComponent();
        _viewModel  = viewModel;
        _services   = services;
        DataContext = viewModel;
        viewModel.EditRequested     += OnEditRequested;
        viewModel.RecreateRequested += OnRecreateRequested;
        viewModel.DestroyRequested  += OnDestroyRequested;
        // Trigger an initial load so users see content immediately on first navigation.
        Loaded += async (_, _) =>
        {
            if (viewModel.LoadCommand.CanExecute(null))
                await viewModel.LoadAsync();
        };
        Unloaded += (_, _) =>
        {
            viewModel.EditRequested     -= OnEditRequested;
            viewModel.RecreateRequested -= OnRecreateRequested;
            viewModel.DestroyRequested  -= OnDestroyRequested;
        };
    }

    private async void OnRecreateRequested(object? sender, DistroDefinition def)
    {
        // 1. in-process destroy (admin 不要、ports release は省略 = 同じ名前で再作成するため
        //    purpose と actual の対応を意図的に残せるオプションを取れる)
        await DoInProcessDestroyAsync(def.Name, "Recreate", releasePorts: false);

        // 2. CreateDistroWindow を pre-fill して表示
        CreateDistroWindow window;
        try
        {
            window = _services.GetRequiredService<CreateDistroWindow>();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this)!,
                "CreateDistroWindow を解決できませんでした (DI 登録漏れ?): " + ex.Message,
                "WSL Dev Tools",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            await _viewModel.LoadAsync();
            return;
        }

        window.PrefillFromDefinition(def);
        window.Owner = Window.GetWindow(this);
        var result = window.ShowDialog();

        // 3. 結果に関わらず一覧をリロード (cancel された場合も既に古い entry は消えている)
        await _viewModel.LoadAsync();
        if (result == true)
        {
            _viewModel.StatusMessage = $"Recreated '{def.Name}'.";
        }
        else
        {
            _viewModel.StatusMessage = $"Recreate cancelled — '{def.Name}' は削除のみ完了。";
        }
    }

    private async void OnDestroyRequested(object? sender, DistroRow row)
    {
        // 1. 型確認ダイアログを開く
        var dialog = new DestroyDistroDialog(row.Name)
        {
            Owner = Window.GetWindow(this),
        };
        var confirmed = dialog.ShowDialog();
        if (confirmed != true)
        {
            _viewModel.StatusMessage = $"Destroy cancelled ({row.Name})";
            return;
        }

        // 2. row を busy 状態に (重複押下防止)
        row.IsBusy = true;
        try
        {
            // 3. 実 destroy 処理 (in-process、ports release も含む)
            await DoInProcessDestroyAsync(row.Name, "Destroy", releasePorts: true);

            // 4. 一覧をリロード
            await _viewModel.LoadAsync();
            _viewModel.StatusMessage = $"Destroyed '{row.Name}'.";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    /// <summary>
    /// distro の完全削除を in-process で実行する。Recreate と Destroy の両方から呼ばれる。
    /// admin 権限不要。各ステップは best-effort で失敗しても次に進む (StatusMessage には残す)。
    /// </summary>
    /// <param name="distroName">対象 distro 名</param>
    /// <param name="label">StatusMessage に出すラベル ("Recreate" / "Destroy")</param>
    /// <param name="releasePorts">.port-allocations.json の該当 entry を解放するか</param>
    private async Task DoInProcessDestroyAsync(string distroName, string label, bool releasePorts)
    {
        _viewModel.StatusMessage = $"{label}: removing '{distroName}'...";

        // 1. WSL unregister
        try
        {
            var wsl = _services.GetRequiredService<IWslCli>();
            await wsl.UnregisterAsync(distroName);
            _viewModel.StatusMessage = $"{label}: unregistered '{distroName}'";
        }
        catch (Exception ex)
        {
            _viewModel.StatusMessage = $"{label}: unregister 警告: {ex.Message}";
        }

        // 2. C:\wsl\<name>\ ディレクトリ削除
        try
        {
            var settings = await _services.GetRequiredService<IAppSettingsStore>().LoadAsync();
            var wslRoot  = AppSettingsPaths.ResolveWslRoot(settings);
            var dir      = Path.Combine(wslRoot, distroName);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
                _viewModel.StatusMessage = $"{label}: dir deleted ({dir})";
            }
        }
        catch (Exception ex)
        {
            _viewModel.StatusMessage = $"{label}: dir 削除警告: {ex.Message}";
        }

        // 3. distros.config.psd1 から entry 削除
        try
        {
            var configStore = _services.GetRequiredService<IDistrosConfigStore>();
            await configStore.RemoveDistroAsync(distroName);
            _viewModel.StatusMessage = $"{label}: config entry removed";
        }
        catch (Exception ex)
        {
            _viewModel.StatusMessage = $"{label}: config 削除警告: {ex.Message}";
        }

        // 4. ports release (Destroy のみ)
        if (releasePorts)
        {
            try
            {
                var settings   = await _services.GetRequiredService<IAppSettingsStore>().LoadAsync();
                var scriptsDir = AppSettingsPaths.ScriptsDir(settings);
                var script     = Path.Combine(scriptsDir, "Release-Ports.ps1");
                if (File.Exists(script))
                {
                    var psi = new ProcessStartInfo("powershell.exe")
                    {
                        UseShellExecute        = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError  = true,
                        CreateNoWindow         = true,
                    };
                    psi.ArgumentList.Add("-NoProfile");
                    psi.ArgumentList.Add("-NonInteractive");
                    psi.ArgumentList.Add("-ExecutionPolicy");
                    psi.ArgumentList.Add("Bypass");
                    psi.ArgumentList.Add("-File");
                    psi.ArgumentList.Add(script);
                    psi.ArgumentList.Add("-Distro");
                    psi.ArgumentList.Add(distroName);
                    using var p = Process.Start(psi);
                    if (p is not null)
                    {
                        await p.WaitForExitAsync();
                        _viewModel.StatusMessage = $"{label}: ports released";
                    }
                }
            }
            catch (Exception ex)
            {
                _viewModel.StatusMessage = $"{label}: ports release 警告: {ex.Message}";
            }
        }
    }

    private async void OnEditRequested(object? sender, DistroRow row)
    {
        // 1. config から最新の DistroDefinition を再取得 (stale な Rows 表示と config 実体のズレ回避)
        DistroDefinition? def = null;
        try
        {
            var config = _services.GetRequiredService<IDistrosConfigStore>();
            var all = await config.LoadAsync();
            def = all.FirstOrDefault(d => string.Equals(d.Name, row.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this)!,
                "config の読み込みに失敗しました: " + ex.Message,
                "WSL Dev Tools",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (def is null)
        {
            MessageBox.Show(
                Window.GetWindow(this)!,
                $"distros.config.psd1 に '{row.Name}' のエントリが見つかりません。",
                "WSL Dev Tools",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // 2. DI から EditDistroWindow を都度解決
        EditDistroWindow window;
        try
        {
            window = _services.GetRequiredService<EditDistroWindow>();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this)!,
                "EditDistroWindow を解決できませんでした (DI 登録漏れ?): " + ex.Message,
                "WSL Dev Tools",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        window.Initialize(def);
        window.Owner  = Window.GetWindow(this);
        var result = window.ShowDialog();
        if (result == true)
        {
            await _viewModel.LoadAsync();
            _viewModel.StatusMessage = $"'{row.Name}' を更新しました。";
        }
    }

    private async void CreateDistroButton_Click(object sender, RoutedEventArgs e)
    {
        // DI から CreateDistroWindow を都度解決 (Transient 想定)。
        // 登録されていなければユーザーに通知する。
        CreateDistroWindow window;
        try
        {
            window = _services.GetRequiredService<CreateDistroWindow>();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Window.GetWindow(this)!,
                "CreateDistroWindow を解決できませんでした (DI 登録漏れ?): " + ex.Message,
                "WSL Dev Tools",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        window.Owner = Window.GetWindow(this);
        var result = window.ShowDialog();
        if (result == true)
        {
            // 新エントリを反映
            await _viewModel.LoadAsync();
        }
    }
}
