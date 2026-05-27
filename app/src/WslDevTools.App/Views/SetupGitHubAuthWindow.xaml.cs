using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Wpf.Ui.Controls;
using WslDevTools.App.ViewModels;

// MessageBox / MessageBoxButton は WPF 標準と Wpf.Ui の両方に存在するため、
// 標準を明示エイリアス。PasswordBox は WPF 標準を使う (Wpf.Ui の PasswordBox とは別)。
using MessageBox       = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage  = System.Windows.MessageBoxImage;
using PasswordBox      = System.Windows.Controls.PasswordBox;

namespace WslDevTools.App.Views;

/// <summary>
/// PAT 入力ダイアログ。PasswordBox.SecurePassword から SecureString を取り出し、
/// ViewModel 経由で <see cref="WslDevTools.Core.Wsl.IGitHubAuthSetup"/> に渡す。
///
/// セキュリティ:
///   - PasswordBox.Password (plain string) は形式の先頭マッチ判定のみで使い、利用後即破棄
///   - SecurePassword は ViewModel に渡してそこで Dispose
///   - ダイアログ Closing 時に PasswordBox.Clear() で UI 側のバッファも破棄
/// </summary>
public partial class SetupGitHubAuthWindow : FluentWindow
{
    private readonly SetupGitHubAuthViewModel _vm;

    public SetupGitHubAuthWindow(SetupGitHubAuthViewModel viewModel)
    {
        InitializeComponent();
        _vm         = viewModel;
        DataContext = viewModel;

        // ログの自動スクロールは LogBox の TextChanged で実行 (XAML 側で Hook 済)。

        Closing += OnClosing;
    }

    private void LogBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb)
        {
            tb.CaretIndex = tb.Text.Length;
            tb.ScrollToEnd();
        }
    }

    /// <summary>
    /// Setup ボタン押下後、呼び出し側 (GitHubAuthPage) から distro 名を渡して非同期初期化する。
    /// </summary>
    public Task InitializeAsync(string distro) => _vm.InitializeAsync(distro);

    private void PatBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        // Password (plain) は形式判定のために 1 度だけ参照し、ローカル変数も即解放する。
        // SecurePassword 自体は Submit のタイミングで取り出す。
        //
        // 判定:
        //   - 空 / 空白のみ: 警告抑止 (まだ入力途中なので注意喚起しない)
        //   - クリップボード経由のペーストで前後にスペース・改行が入る場合があるので Trim
        //   - 'github_pat_' で始まれば OK、そうでなければ警告
        if (sender is PasswordBox pb)
        {
            string current = pb.Password;
            try
            {
                var trimmed = current.Trim();
                bool ok = trimmed.Length == 0
                       || trimmed.StartsWith("github_pat_", StringComparison.Ordinal);
                _vm.NotifyPatFormat(ok);
            }
            finally
            {
                // ローカル変数の参照は破棄。.NET の string は不変だが寿命を最短化するため
                // 明示的に空文字に置き換える。
                current = string.Empty;
            }
        }
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBusy)            return;
        if (!_vm.IsContractLoaded) return;

        // PasswordBox.SecurePassword はアクセスのたびに新しい SecureString を返す。
        // これを ViewModel に渡し、ViewModel 側で finally に Dispose する。
        var secure = PatBox.SecurePassword;
        if (secure.Length == 0)
        {
            MessageBox.Show(this,
                "PAT が入力されていません。",
                "Setup GitHub PAT",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            secure.Dispose();
            return;
        }

        // PasswordBox の内容は送信開始時点でクリアし、UI 側にも残さない
        PatBox.Clear();

        _vm.PendingSecurePassword = secure;
        await _vm.SubmitCommand.ExecuteAsync(null);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBusy) return;
        try { DialogResult = _vm.HasResult && _vm.ResultSuccess; } catch (InvalidOperationException) { /* not modal */ }
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.IsBusy)
        {
            e.Cancel = true;
            MessageBox.Show(this,
                "実行中はウィンドウを閉じられません。",
                "Setup GitHub PAT",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // PasswordBox の内部バッファを最終的に破棄
        try { PatBox.Clear(); } catch { /* best effort */ }
    }
}

/// <summary>
/// bool → "Updated" / "Not updated" 表示。state.json 更新有無の表示に使う。
/// </summary>
public sealed class BoolToYesNoConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? (b ? "Updated" : "Not updated") : "Not updated";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
