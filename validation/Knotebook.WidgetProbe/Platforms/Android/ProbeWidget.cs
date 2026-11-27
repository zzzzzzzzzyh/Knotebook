using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Widget;

namespace Knotebook.WidgetProbe.Platforms.Android;

[BroadcastReceiver(Label = "Knotebook 待办验证", Exported = false)]
[IntentFilter(new[] { AppWidgetManager.ActionAppwidgetUpdate })]
[MetaData("android.appwidget.provider", Resource = "@xml/probe_widget_info")]
public sealed class ProbeWidget : AppWidgetProvider
{
    private const string ShowTodo = "com.knotebook.widgetprobe.SHOW_TODO";
    private const string ShowLong = "com.knotebook.widgetprobe.SHOW_LONG";
    private const string CompleteTodo = "com.knotebook.widgetprobe.COMPLETE_TODO";
    private const string CompleteLong = "com.knotebook.widgetprobe.COMPLETE_LONG";

    public override void OnUpdate(Context? context, AppWidgetManager? manager, int[]? ids)
    {
        if (context is null || manager is null || ids is null)
            return;

        foreach (var id in ids)
            Render(context, manager, id);
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
            return;

        base.OnReceive(context, intent);
        if (intent.Action is not (ShowTodo or ShowLong or CompleteTodo or CompleteLong))
            return;

        var id = intent.GetIntExtra(AppWidgetManager.ExtraAppwidgetId, AppWidgetManager.InvalidAppwidgetId);
        if (id == AppWidgetManager.InvalidAppwidgetId)
            return;

        var manager = AppWidgetManager.GetInstance(context)!;
        if (intent.Action is CompleteTodo or CompleteLong)
        {
            ProbeStore.Complete(intent.Action == CompleteLong);
            RefreshAll(context);
            return;
        }

        Preferences.Default.Set(TabKey(id), intent.Action == ShowLong);
        Render(context, manager, id);
    }

    internal static bool RequestPin(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return false;

        var manager = AppWidgetManager.GetInstance(context)!;
        using var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(ProbeWidget)));
        return manager.IsRequestPinAppWidgetSupported && manager.RequestPinAppWidget(provider, null, null);
    }

    internal static void RefreshAll(Context context)
    {
        var manager = AppWidgetManager.GetInstance(context)!;
        using var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(ProbeWidget)));
        foreach (var id in manager.GetAppWidgetIds(provider) ?? [])
            Render(context, manager, id);
    }

    private static void Render(Context context, AppWidgetManager manager, int id)
    {
        var longTask = Preferences.Default.Get(TabKey(id), false);
        var state = ProbeStore.Read();
        var done = longTask ? state.LongTaskDone : state.TodoDone;
        using var view = new RemoteViews(context.PackageName, Resource.Layout.probe_widget);
        view.SetTextViewText(Resource.Id.probe_task, done ? "暂无未完成事项" :
            longTask ? "长期任务样例" : "待办样例");
        view.SetViewVisibility(Resource.Id.probe_complete, done
            ? global::Android.Views.ViewStates.Gone : global::Android.Views.ViewStates.Visible);
        view.SetOnClickPendingIntent(Resource.Id.probe_todo, Action(context, id, ShowTodo));
        view.SetOnClickPendingIntent(Resource.Id.probe_long, Action(context, id, ShowLong));
        view.SetOnClickPendingIntent(Resource.Id.probe_complete, Action(context, id,
            longTask ? CompleteLong : CompleteTodo));
        using var open = new Intent(context, typeof(MainActivity));
        view.SetOnClickPendingIntent(Resource.Id.probe_open, PendingIntent.GetActivity(
            context, id, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
        manager.UpdateAppWidget(id, view);
    }

    private static PendingIntent? Action(Context context, int id, string action)
    {
        using var intent = new Intent(context, typeof(ProbeWidget));
        intent.SetAction(action);
        intent.PutExtra(AppWidgetManager.ExtraAppwidgetId, id);
        return PendingIntent.GetBroadcast(context, id, intent,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
    }

    private static string TabKey(int id) => $"widget-probe-tab-{id}";
}
