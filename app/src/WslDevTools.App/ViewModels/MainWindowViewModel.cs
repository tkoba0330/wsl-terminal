using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Wsl;

namespace WslDevTools.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IWslCli _wsl;

    public MainWindowViewModel(IWslCli wsl)
    {
        _wsl = wsl;
    }

    public ObservableCollection<DistroInfo> Distros { get; } = new();

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private string? statusMessage;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsLoading)
            return;

        IsLoading = true;
        StatusMessage = "Loading...";
        try
        {
            var list = await _wsl.ListDistrosAsync();
            Distros.Clear();
            foreach (var d in list)
            {
                Distros.Add(d);
            }
            StatusMessage = $"{list.Count} distro(s)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
