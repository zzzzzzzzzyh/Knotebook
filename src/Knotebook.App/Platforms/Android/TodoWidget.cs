using Android.App;
using Android.App.Job;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Android.Widget;
using Knotebook.Application;
using Knotebook.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Knotebook.App;

[BroadcastReceiver(Label = "Knotebook 待办", Exported = false)]
[IntentFilter(new[] { AppWidgetManager.ActionAppwidgetUpdate })]
[MetaData("android.appwidget.provider", Resource = "@xml/todo_widget_info")]
public sealed class TodoWidget : AppWidgetProvider
{
    private const string ShowAction = "com.knotebook.app.widget.ACTION";
    private const string ShowLong = "com.knotebook.app.widget.LONG";
    private const string FlipPage = "com.knotebook.app.widget.PAGE";
    private const string Complete = "com.knotebook.app.widget.DONE";
    private const string Sync = "com.knotebook.app.widget.SYNC";
    private static IServiceProvider Services => IPlatformApplication.Current?.Services
        ?? throw new InvalidOperationException("Knotebook services are unavailable.");

    public override void OnUpdate(Context? context, AppWidgetManager? manager, int[]? ids)
    {
        if (context is null || manager is null || ids is null)
            return;
        foreach (var id in ids)
            Render(context, manager, id);
    }

    public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? manager,
        int id, Bundle? newOptions)
    {
        base.OnAppWidgetOptionsChanged(context, manager, id, newOptions);
        if (context is not null && manager is not null)
            Render(context, manager, id);
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
            return;
        base.OnReceive(context, intent);
        var action = intent.Action;
        if (action is not (ShowAction or ShowLong or FlipPage or Complete or Sync))
            return;
        var widgetId = intent.GetIntExtra(AppWidgetManager.ExtraAppwidgetId, AppWidgetManager.InvalidAppwidgetId);
        if (widgetId == AppWidgetManager.InvalidAppwidgetId)
            return;
        var id = intent.GetStringExtra("record");
        var revision = intent.GetStringExtra("revision");
        var page = intent.GetIntExtra("page", 0);
        var pending = GoAsync();
        _ = Task.Run(() =>
        {
            try
            {
                switch (action)
                {
                    case ShowAction or ShowLong:
                        Preferences.Default.Set(TabKey(widgetId), action == ShowLong);
                        Preferences.Default.Set(PageKey(widgetId), 0);
                        break;
                    case FlipPage:
                        Preferences.Default.Set(PageKey(widgetId), page);
                        break;
                    case Complete:
                        if (Guid.TryParse(id, out var key) && Guid.TryParse(revision, out var expected))
                            Services.GetRequiredService<ITodoUseCases>().SetCompleted(key, expected, true);
                        WidgetSyncJob.Schedule(context, requested: false);
                        break;
                    case Sync:
                        WidgetSyncJob.Schedule(context, requested: true);
                        break;
                }
                RefreshAll(context);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("KnotebookWidget", ex.GetType().Name);
                RefreshAll(context);
            }
            finally { pending?.Finish(); }
        });
    }

    internal static void RefreshAll(Context context)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null)
            return;
        using var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(TodoWidget)));
        foreach (var id in manager.GetAppWidgetIds(provider) ?? [])
            Render(context, manager, id);
    }

    private static void Render(Context context, AppWidgetManager manager, int id)
    {
        var longTerm = Preferences.Default.Get(TabKey(id), false);
        TodoRow[] rows;
        try
        {
            rows = Services.GetRequiredService<ITodoUseCases>().Read().Where(row => !row.Item.IsArchived &&
                row.Item.Kind == (longTerm ? TodoKind.LongTerm : TodoKind.Action))
                .OrderBy(row => row.Item.DueDate is null).ThenBy(row => row.Item.DueDate).ToArray();
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("KnotebookWidget", ex.GetType().Name);
            rows = [];
        }
        var height = manager.GetAppWidgetOptions(id)?.GetInt(AppWidgetManager.OptionAppwidgetMinHeight, 210) ?? 210;
        var pageSize = Math.Clamp((height - 124) / 38, 1, 4);
        var pages = Math.Max(1, (rows.Length + pageSize - 1) / pageSize);
        var page = Math.Clamp(Preferences.Default.Get(PageKey(id), 0), 0, pages - 1);
        using var view = new RemoteViews(context.PackageName, Resource.Layout.todo_widget);
        view.SetTextViewText(Resource.Id.widget_status, longTerm ? "长期任务" : "待办事项");
        view.SetTextViewText(Resource.Id.widget_feedback, Preferences.Default.Get("widget.sync", ""));
        view.SetOnClickPendingIntent(Resource.Id.widget_action, Broadcast(context, id, ShowAction));
        view.SetOnClickPendingIntent(Resource.Id.widget_long, Broadcast(context, id, ShowLong));
        view.SetOnClickPendingIntent(Resource.Id.widget_sync, Broadcast(context, id, Sync));
        view.SetViewVisibility(Resource.Id.widget_next, pages > 1
            ? global::Android.Views.ViewStates.Visible : global::Android.Views.ViewStates.Gone);
        view.SetTextViewText(Resource.Id.widget_next, $"{page + 1}/{pages} →");
        view.SetOnClickPendingIntent(Resource.Id.widget_next, Broadcast(context, id, FlipPage, page: (page + 1) % pages));
        using var open = new Intent(context, typeof(MainActivity));
        view.SetOnClickPendingIntent(Resource.Id.widget_open, PendingIntent.GetActivity(context, id, open,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
        view.RemoveAllViews(Resource.Id.widget_rows);
        foreach (var todo in rows.Skip(page * pageSize).Take(pageSize))
        {
            using var row = new RemoteViews(context.PackageName, Resource.Layout.todo_widget_row);
            row.SetTextViewText(Resource.Id.widget_label, todo.Item.DueDate is DateOnly date
                ? $"{todo.Item.Title} · {date:MM-dd}" : todo.Item.Title);
            row.SetOnClickPendingIntent(Resource.Id.widget_complete, Broadcast(context, id, Complete, todo));
            view.AddView(Resource.Id.widget_rows, row);
        }
        if (rows.Length == 0)
            view.SetTextViewText(Resource.Id.widget_status, longTerm ? "暂无长期任务" : "暂无待办事项");
        manager.UpdateAppWidget(id, view);
    }

    private static PendingIntent? Broadcast(Context context, int widgetId, string action, TodoRow? todo = null, int page = 0)
    {
        using var intent = new Intent(context, typeof(TodoWidget));
        intent.SetAction(action);
        intent.SetData(global::Android.Net.Uri.Parse($"knotebook://widget/{widgetId}/{action}/{todo?.RevisionId:N}"));
        intent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
        intent.PutExtra("page", page);
        if (todo is not null)
        {
            intent.PutExtra("record", todo.Item.Id.ToString());
            intent.PutExtra("revision", todo.RevisionId.ToString());
        }
        return PendingIntent.GetBroadcast(context, widgetId, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
    }

    private static string TabKey(int id) => $"widget.tab.{id}";
    private static string PageKey(int id) => $"widget.page.{id}";
}

[Service(Permission = "android.permission.BIND_JOB_SERVICE", Exported = true)]
public sealed class WidgetSyncJob : JobService
{
    private const int JobId = 48741;
    private CancellationTokenSource? _run;

    internal static void Schedule(Context context, bool requested)
    {
        if (AppSettings.Cloud is null)
        {
            if (requested)
                Preferences.Default.Set("widget.sync", "尚未配置在线存储");
            return;
        }
        if (requested)
            Preferences.Default.Set("widget.sync", "等待联网同步");
        var scheduler = context.GetSystemService(JobSchedulerService) as JobScheduler;
        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(WidgetSyncJob)));
        using var builder = new JobInfo.Builder(JobId, component);
        builder.SetRequiredNetworkType(NetworkType.Any);
        using var job = builder.Build();
        if (scheduler is not null && job is not null)
            scheduler.Schedule(job);
    }

    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters is null || IPlatformApplication.Current?.Services.GetService<AppSync>() is not { } sync)
            return false;
        var run = new CancellationTokenSource();
        _run = run;
        _ = RunAsync();
        return true;

        async Task RunAsync()
        {
            try
            {
                var result = await sync.RunAsync(run.Token);
                if (run.IsCancellationRequested)
                    return;
                Preferences.Default.Set("widget.sync", result);
                try { TodoWidget.RefreshAll(this); }
                finally { JobFinished(parameters, false); }
            }
            finally
            {
                if (ReferenceEquals(_run, run))
                    _run = null;
                run.Dispose();
            }
        }
    }

    public override bool OnStopJob(JobParameters? parameters)
    {
        _run?.Cancel();
        return true;
    }
}
