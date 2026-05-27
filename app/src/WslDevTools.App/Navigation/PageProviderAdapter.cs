using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Abstractions;

namespace WslDevTools.App.Navigation;

/// <summary>
/// Bridges wpfui's <see cref="INavigationViewPageProvider"/> contract to the host's
/// <see cref="IServiceProvider"/>. NavigationView calls <see cref="GetPage"/> with the page
/// type referenced by the navigation item's <c>TargetPageType</c>; we resolve the page
/// instance from DI so view-models (and their dependencies) are wired correctly.
/// </summary>
public sealed class PageProviderAdapter : INavigationViewPageProvider
{
    private readonly IServiceProvider _services;

    public PageProviderAdapter(IServiceProvider services) => _services = services;

    public object? GetPage(Type pageType)
    {
        if (pageType is null) return null;
        // Use GetService (not GetRequiredService) so an unregistered page type returns null
        // and NavigationView can fall back to its default behaviour rather than crashing.
        return _services.GetService(pageType);
    }
}
