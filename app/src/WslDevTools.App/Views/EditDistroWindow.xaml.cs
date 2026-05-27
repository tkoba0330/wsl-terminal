using System.ComponentModel;
using System.Windows;
using Wpf.Ui.Controls;
using WslDevTools.App.ViewModels;
using WslDevTools.Core.Configs;

// MessageBox / MessageBoxButton / MessageBoxImage は WPF 標準と Wpf.Ui の両方に存在するため
// 標準を明示エイリアスする (`using Wpf.Ui.Controls` していると曖昧になる)。
using MessageBox       = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage  = System.Windows.MessageBoxImage;

namespace WslDevTools.App.Views;

public partial class EditDistroWindow : FluentWindow
{
    private readonly EditDistroViewModel _vm;

    public EditDistroWindow(EditDistroViewModel viewModel)
    {
        InitializeComponent();
        _vm         = viewModel;
        DataContext = viewModel;

        viewModel.PropertyChanged += OnVmSavedChanged;
        Closing += OnClosing;
    }

    /// <summary>
    /// Window 表示前に編集対象を渡すための公開ヘルパ。
    /// 呼び出し側 (DistrosPage) で <c>window.Initialize(def)</c> → <c>ShowDialog()</c>。
    /// </summary>
    public void Initialize(DistroDefinition def) => _vm.Load(def);

    private void OnVmSavedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditDistroViewModel.WasSaved) && _vm.WasSaved)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    DialogResult = true;
                }
                catch (InvalidOperationException)
                {
                    Close();
                }
            }));
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.IsRunning)
        {
            e.Cancel = true;
            MessageBox.Show(
                this,
                "保存処理中はウィンドウを閉じられません。完了するまでお待ちください。",
                "Edit Distro",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning) return;
        try
        {
            DialogResult = _vm.WasSaved;
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        Close();
    }
}
