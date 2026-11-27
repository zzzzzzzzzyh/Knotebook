namespace Knotebook.App.Features;

internal static class BackupFiles
{
    public static async Task<Stream?> PickSaveAsync(string name)
    {
#if ANDROID
        if (Platform.CurrentActivity is not MainActivity activity)
            throw new InvalidOperationException("请在应用窗口内导出备份。");
        return await activity.CreateBackupDocumentAsync(name);
#elif WINDOWS
        var window = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView
            as Microsoft.UI.Xaml.Window ?? throw new InvalidOperationException("请在应用窗口内导出备份。");
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(name),
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeChoices.Add("Knotebook 备份", new[] { ".knotebook" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
            return null;
        return new FileStream(file.Path, FileMode.Create, FileAccess.Write, FileShare.None);
#else
        return null;
#endif
    }
}
