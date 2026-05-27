using System.Windows.Controls;
using WslDevTools.App.ViewModels;

namespace WslDevTools.App.Views;

public partial class PortsPage : Page
{
    public PortsPage(PortsViewModel viewModel)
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
