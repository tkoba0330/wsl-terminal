using System.Windows.Controls;
using WslDevTools.App.ViewModels;

namespace WslDevTools.App.Views;

public partial class LogsPage : Page
{
    public LogsPage(LogsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
