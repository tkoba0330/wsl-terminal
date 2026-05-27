using System.Windows.Controls;
using WslDevTools.App.ViewModels;

namespace WslDevTools.App.Views;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Loaded += async (_, _) =>
        {
            if (viewModel.LoadCommand.CanExecute(null))
                await viewModel.LoadAsync();
        };
    }
}
