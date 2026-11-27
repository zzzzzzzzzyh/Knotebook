using Android.App;
using Android.Runtime;

namespace Knotebook.WidgetProbe.Platforms.Android;

[Activity(Theme = "@style/Maui.MainTheme", MainLauncher = true)]
public sealed class MainActivity : MauiAppCompatActivity { }

[Application]
public sealed class MainApplication(nint handle, JniHandleOwnership ownership)
    : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
