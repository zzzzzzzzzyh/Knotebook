using Knotebook.App.Features;
using Knotebook.Application;
#if DEBUG
using Knotebook.Infrastructure.Development;
#endif
using Knotebook.Infrastructure.Persistence;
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
        builder.Services.AddSingleton<ISecretStore, DeviceSecretStore>();
        builder.Services.AddTransient<TodoReferencePage>();
#if DEBUG
        builder.Services.AddSingleton<IAiOrganizer, FakeAiOrganizer>();
        builder.Services.AddSingleton<IChangeStorage, InMemoryChangeStorage>();
#endif
        return builder.Build();
    }
}

internal sealed class DeviceSecretStore : ISecretStore
{
    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync(key);
    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);
    public bool Remove(string key) => SecureStorage.Default.Remove(key);
}
