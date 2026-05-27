using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using WslDevTools.App.ViewModels;

using MessageBox       = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage  = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace WslDevTools.App.Views;

public partial class GitHubAuthPage : Page
{
    public GitHubAuthPage(GitHubAuthViewModel viewModel, IServiceProvider services)
    {
        InitializeComponent();
        DataContext = viewModel;

        // SetupDialogOpener を注入: distro 名で SetupGitHubAuthWindow を ShowDialog する。
        viewModel.SetupDialogOpener = async distro =>
        {
            var window = services.GetRequiredService<SetupGitHubAuthWindow>();
            window.Owner = Window.GetWindow(this);

            await window.InitializeAsync(distro);

            var result = window.ShowDialog();
            return result == true;
        };

        // EditDialogOpener: 既存契約を編集
        viewModel.EditDialogOpener = (contract, existing) =>
        {
            var window = services.GetRequiredService<EditTokenContractWindow>();
            window.Owner = Window.GetWindow(this);
            window.InitForEdit(contract, existing);
            var result = window.ShowDialog();
            return Task.FromResult(result == true);
        };

        // AddDialogOpener: 新規契約を追加
        viewModel.AddDialogOpener = existing =>
        {
            var window = services.GetRequiredService<EditTokenContractWindow>();
            window.Owner = Window.GetWindow(this);
            window.InitForCreate(existing);
            var result = window.ShowDialog();
            return Task.FromResult(result == true);
        };

        // 削除確認ダイアログ
        viewModel.DeleteConfirmer = distro =>
        {
            var owner = Window.GetWindow(this);
            var msg = $"'{distro}' の契約を削除しますか?\n\n" +
                      "github.config.psd1 の Tokens エントリと、" +
                      ".gh-tokens.state.json 内の対応エントリを削除します。\n" +
                      "GitHub 側の PAT は別途手動で revoke してください。";
            var result = MessageBox.Show(
                owner,
                msg,
                "Delete token contract",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Cancel);
            return Task.FromResult(result == MessageBoxResult.OK);
        };

        Loaded += async (_, _) =>
        {
            if (viewModel.LoadCommand.CanExecute(null))
                await viewModel.LoadAsync();
        };
    }
}
