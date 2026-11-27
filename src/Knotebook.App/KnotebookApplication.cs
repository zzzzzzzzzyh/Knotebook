using Knotebook.App.Features;

namespace Knotebook.App;

public sealed class KnotebookApplication(
    TodoPage todoPage, KnowledgePage knowledgePage, SettingsPage settingsPage, AppSync sync)
    : Microsoft.Maui.Controls.Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var navigation = new TabbedPage();
        navigation.Children.Add(knowledgePage);
        navigation.Children.Add(todoPage);
        navigation.Children.Add(settingsPage);
        navigation.CurrentPage = todoPage;
        var window = new Window(navigation) { Title = "Knotebook" };
#if WINDOWS
        (IPlatformApplication.Current?.Services.GetService(typeof(DesktopSidebar)) as DesktopSidebar)?.Attach(window);
#endif
        window.Created += (_, _) =>
        {
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
            if (AppSettings.Cloud is not null)
                _ = sync.RunAsync();
        };
        window.Resumed += (_, _) =>
        {
            if (AppSettings.Cloud is not null)
                _ = sync.RunAsync();
        };
        window.Destroying += (_, _) => Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
        return window;
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        if (e.NetworkAccess == NetworkAccess.Internet && AppSettings.Cloud is not null)
            _ = sync.RunAsync();
    }
}
