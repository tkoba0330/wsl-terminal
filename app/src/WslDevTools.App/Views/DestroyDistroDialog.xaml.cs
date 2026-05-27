using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace WslDevTools.App.Views;

/// <summary>
/// Destroy 操作の確認用ダイアログ。GitHub 風の typed-name confirmation で
/// 誤操作を防ぐ。distro 名と完全一致するテキストが入力されたら Destroy ボタンが
/// 有効化される。ShowDialog 結果は true (Destroy 実行)、false (Cancel)。
/// </summary>
public partial class DestroyDistroDialog : FluentWindow
{
    private readonly string _expectedName;

    public DestroyDistroDialog(string distroName)
    {
        InitializeComponent();
        _expectedName            = distroName;
        ExpectedNameDisplay.Text = distroName;
        OpDistroName1.Text       = distroName;
        OpDistroName2.Text       = distroName;
        Title                    = $"Destroy distro — {distroName}";
        Loaded += (_, _) => TypedNameBox.Focus();
    }

    private void TypedNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var typed = TypedNameBox.Text ?? string.Empty;
        var matches = string.Equals(typed, _expectedName, System.StringComparison.Ordinal);
        DestroyButton.IsEnabled = matches;
        MismatchHint.Visibility = (typed.Length > 0 && !matches) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DestroyButton_Click(object sender, RoutedEventArgs e)
    {
        try { DialogResult = true; } catch (System.InvalidOperationException) { }
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        try { DialogResult = false; } catch (System.InvalidOperationException) { }
        Close();
    }
}
