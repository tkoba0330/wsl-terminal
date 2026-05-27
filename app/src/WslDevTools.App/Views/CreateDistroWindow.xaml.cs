using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Wpf.Ui.Controls;
using WslDevTools.App.ViewModels;
using WslDevTools.Core.Configs;

// MessageBox / MessageBoxButton / MessageBoxImage は WPF 標準と Wpf.Ui の両方に存在するため
// 標準を明示エイリアスする (`using Wpf.Ui.Controls` していると曖昧になる)。
using MessageBox       = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage  = System.Windows.MessageBoxImage;

namespace WslDevTools.App.Views;

public partial class CreateDistroWindow : FluentWindow
{
    private readonly CreateDistroViewModel _vm;

    public CreateDistroWindow(CreateDistroViewModel viewModel)
    {
        InitializeComponent();
        _vm         = viewModel;
        DataContext = viewModel;

        // Auto-scroll to bottom when log grows
        viewModel.PropertyChanged += OnVmPropertyChanged;
        viewModel.PropertyChanged += OnVmCreatedChanged;

        Loaded += async (_, _) => await viewModel.InitializeAsync();
        Closing += OnClosing;
    }

    /// <summary>
    /// Recreate フローで既存 DistroDefinition の内容を pre-fill する。Window を表示する前に呼ぶ。
    /// </summary>
    public void PrefillFromDefinition(DistroDefinition def) => _vm.PrefillFromDefinition(def);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CreateDistroViewModel.LogText))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogTextBox.ScrollToEnd();
            }));
        }
    }

    private void OnVmCreatedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CreateDistroViewModel.WasCreated) && _vm.WasCreated)
        {
            // 自動で閉じる: ダイアログ結果 true で
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    DialogResult = true;
                }
                catch (InvalidOperationException)
                {
                    // ShowDialog ではなく Show 起動された場合 DialogResult が
                    // 設定できないので Close で代替。
                    Close();
                }
            }));
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // 実行中は閉じない (誤操作防止)
        if (_vm.IsRunning)
        {
            e.Cancel = true;
            MessageBox.Show(
                this,
                "実行中はウィンドウを閉じられません。先に [Stop] でキャンセルしてください。",
                "Create Distro",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning) return;
        try
        {
            DialogResult = _vm.WasCreated;
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        Close();
    }
}

/// <summary>
/// bool 値を反転 (IsEnabled 用に IsRunning を反転して使う)。
/// </summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

/// <summary>
/// null / 空文字なら Collapsed、それ以外は Visible。
/// </summary>
public sealed class NullOrEmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null) return Visibility.Collapsed;
        if (value is string s && string.IsNullOrEmpty(s)) return Visibility.Collapsed;
        return Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
