using Knotebook.Application;
using Knotebook.Infrastructure.SyncProviders;

namespace Knotebook.App;

public sealed class AppSync(SyncUseCases sync, CloudConnectionFactory factory, ILocalWorkspace workspace)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public event EventHandler<string>? StatusChanged;
    public event EventHandler? DataChanged;

    public void QueueLocalChanges()
    {
#if ANDROID
        try { WidgetSyncJob.Schedule(global::Android.App.Application.Context, requested: false); }
        catch (Exception e) { global::Android.Util.Log.Warn("KnotebookSync", e.GetType().Name); }
#endif
    }

    public async Task<string> RunAsync(CancellationToken ct = default)
    {
        var provider = AppSettings.Cloud;
        if (provider is null)
            return Notify("尚未配置在线存储。");
        if (!await _gate.WaitAsync(0))
            return "正在同步…";
        try
        {
            if (workspace.IsSyncPaused())
                return Notify("本机覆盖后已暂停同步。");
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet)
                return Notify("当前离线，修改已保存在本机。");
            Notify("正在同步…");
            var connection = await factory.ConnectAsync(provider.Value, AppSettings.NotionDataSource,
                AppSettings.CloudClientId(provider.Value), ct);
            var result = await Task.Run(() => sync.SynchronizeAsync(connection, ct), ct);
            if (result.FinishedAt is DateTimeOffset time)
                Preferences.Default.Set("sync.last", time.ToLocalTime().ToString("g"));
            if (result.Paused)
                return Notify("本机覆盖后已暂停同步。");
            if (result.RestoreConflict)
                return Notify("检测到同时覆盖共享数据的冲突，请在设置中查看。");
            if (result.WaitingForRestore)
                return Notify("等待完整的共享备份。");
            MainThread.BeginInvokeOnMainThread(() => DataChanged?.Invoke(this, EventArgs.Empty));
#if ANDROID
            TodoWidget.RefreshAll(global::Android.App.Application.Context);
#elif WINDOWS
            MainThread.BeginInvokeOnMainThread(() =>
                (IPlatformApplication.Current?.Services.GetService(typeof(DesktopSidebar)) as DesktopSidebar)?.Refresh());
#endif
            return Notify($"同步完成 · 发送 {result.Uploaded} 条");
        }
        catch (Exception e)
        {
            return Notify(Features.UiErrors.Describe(e));
        }
        finally { _gate.Release(); }
    }

    private string Notify(string text)
    {
        MainThread.BeginInvokeOnMainThread(() => StatusChanged?.Invoke(this, text));
        return text;
    }
}
