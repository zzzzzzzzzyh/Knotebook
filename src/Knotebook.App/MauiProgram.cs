using Knotebook.App.Features;
using Knotebook.Application;
using Knotebook.Infrastructure.AiProviders;
using Knotebook.Infrastructure.Backup;
using Knotebook.Infrastructure.Persistence;
using Knotebook.Infrastructure.SyncProviders;
using Microsoft.Extensions.DependencyInjection;

namespace Knotebook.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder().UseMauiApp<KnotebookApplication>();
        builder.Services.AddSingleton<ILocalWorkspace>(_ =>
            new SqliteWorkspace(Path.Combine(FileSystem.AppDataDirectory, "knotebook.db")));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ITodoUseCases, TodoUseCases>();
        builder.Services.AddSingleton<KnowledgeUseCases>();
        builder.Services.AddSingleton<IKnowledgeUseCases>(services => services.GetRequiredService<KnowledgeUseCases>());
        builder.Services.AddSingleton<IBackupCodec, ZipBackupCodec>();
        builder.Services.AddSingleton<BackupUseCases>();
        builder.Services.AddSingleton<SyncUseCases>();
        builder.Services.AddSingleton<AppSync>();
#if WINDOWS
        builder.Services.AddSingleton<DesktopSidebar>();
#endif
        builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(90) });
        builder.Services.AddSingleton<ProviderAiOrganizer>();
        builder.Services.AddSingleton<CloudConnectionFactory>();
        builder.Services.AddSingleton<ISecretStore, DeviceSecretStore>();
        builder.Services.AddTransient<TodoPage>();
        builder.Services.AddTransient<AiReviewPage>();
        builder.Services.AddTransient<KnowledgePage>();
        builder.Services.AddTransient<SettingsPage>();
        return builder.Build();
    }
}

internal sealed class DeviceSecretStore : ISecretStore
{
    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync(key);
    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);
    public bool Remove(string key) => SecureStorage.Default.Remove(key);
}
