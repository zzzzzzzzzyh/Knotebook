using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Runtime;

namespace Knotebook.App;

[Activity(Theme = "@style/Maui.MainTheme", MainLauncher = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation |
        ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public sealed class MainActivity : MauiAppCompatActivity
{
    private const int BackupDocumentRequest = 7641;
    private TaskCompletionSource<Stream?>? _backupDocument;

    internal Task<Stream?> CreateBackupDocumentAsync(string fileName)
    {
        if (_backupDocument is not null)
            throw new InvalidOperationException("已有一个备份文件选择窗口。");
        var completion = new TaskCompletionSource<Stream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("application/zip");
        intent.PutExtra(Intent.ExtraTitle, fileName);
        _backupDocument = completion;
        try
        {
#pragma warning disable CS0618
            StartActivityForResult(intent, BackupDocumentRequest);
#pragma warning restore CS0618
        }
        catch { _backupDocument = null; throw; }
        return completion.Task;
    }

#pragma warning disable CS0672, CS0618
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != BackupDocumentRequest || _backupDocument is not { } completion)
            return;
        _backupDocument = null;
        try
        {
            var stream = resultCode == Result.Ok && data?.Data is { } uri
                ? ContentResolver?.OpenOutputStream(uri, "wt") : null;
            completion.SetResult(stream);
        }
        catch (Exception error) { completion.SetException(error); }
    }
#pragma warning restore CS0672, CS0618

    protected override void OnDestroy()
    {
        _backupDocument?.TrySetCanceled();
        _backupDocument = null;
        base.OnDestroy();
    }
}

[Application]
public sealed class MainApplication(nint handle, JniHandleOwnership ownership)
    : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
