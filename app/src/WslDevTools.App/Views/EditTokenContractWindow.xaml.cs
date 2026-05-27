using System.ComponentModel;
using System.Windows;
using Wpf.Ui.Controls;
using WslDevTools.App.ViewModels;

using MessageBox       = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage  = System.Windows.MessageBoxImage;

namespace WslDevTools.App.Views;

/// <summary>
/// `github.config.psd1` の Tokens 配列エントリを編集 / 新規作成するダイアログ。
/// 親 (GitHubAuthPage) は <see cref="InitForEdit"/> または <see cref="InitForCreate"/> を呼んでから ShowDialog する。
/// </summary>
public partial class EditTokenContractWindow : FluentWindow
{
    private readonly EditTokenContractViewModel _vm;

    public EditTokenContractWindow(EditTokenContractViewModel viewModel)
    {
        InitializeComponent();
        _vm         = viewModel;
        DataContext = viewModel;

        viewModel.PropertyChanged += OnVmPropertyChanged;
        Closing += OnClosing;
    }

    /// <summary>既存契約を編集モードで初期化する。</summary>
    public void InitForEdit(WslDevTools.Core.Configs.TokenContract contract, IEnumerable<string> existingDistros)
        => _vm.InitForEdit(contract, existingDistros);

    /// <summary>新規追加モードで初期化する。</summary>
    public void InitForCreate(IEnumerable<string> existingDistros)
        => _vm.InitForCreate(existingDistros);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditTokenContractViewModel.WasSaved) && _vm.WasSaved)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { DialogResult = true; }
                catch (InvalidOperationException) { Close(); }
            }));
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBusy) return;
        await _vm.SaveCommand.ExecuteAsync(null);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBusy) return;
        try { DialogResult = false; } catch (InvalidOperationException) { /* ignore */ }
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.IsBusy)
        {
            e.Cancel = true;
            MessageBox.Show(this,
                "保存中はウィンドウを閉じられません。",
                "Edit Token Contract",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }
}
