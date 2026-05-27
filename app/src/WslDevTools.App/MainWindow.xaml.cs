using System.ComponentModel;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;
using WslDevTools.App.Navigation;
using WslDevTools.App.ViewModels;
using WslDevTools.App.Views;

namespace WslDevTools.App;

/// <summary>
/// Interaction logic for MainWindow.xaml. Hosts the wpfui NavigationView shell and is kept
/// alive across hide/show cycles so the tray-icon "Open Console" path can re-show the same
/// window without reconstructing the navigation stack.
/// </summary>
public partial class MainWindow : FluentWindow
{
    public MainWindow(MainWindowViewModel viewModel, PageProviderAdapter pageProvider)
    {
        InitializeComponent();
        DataContext = viewModel;

        // Wire DI-backed page resolution. NavigationView calls into the provider whenever a
        // NavigationViewItem with TargetPageType is activated; the provider returns instances
        // built by the host's IServiceProvider so view-models (and their dependencies) flow in.
        Nav.SetPageProviderService(pageProvider);

        // Pre-select the first item so users land on Distros without an extra click.
        Loaded += (_, _) =>
        {
            if (Nav.MenuItems.Count > 0 && Nav.MenuItems[0] is NavigationViewItem first)
            {
                Nav.Navigate(first.TargetPageType ?? typeof(DistrosPage));
            }
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Phase 0/1: closing the window only hides it. The app keeps running in the tray and
        // is terminated via the tray's "Exit" menu item.
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }

    /// <summary>
    /// Phase 4a: tray から PAT 期限通知をクリックされたときに GitHubAuth ページに飛ばす。
    /// MainWindow は singleton なので毎回新規ナビゲートして問題ない。
    /// </summary>
    public void NavigateToGitHubAuth()
    {
        try
        {
            Nav.Navigate(typeof(GitHubAuthPage));
        }
        catch
        {
            // ナビゲーション失敗は best-effort: ウィンドウは既に開いているので致命ではない
        }
    }
}
