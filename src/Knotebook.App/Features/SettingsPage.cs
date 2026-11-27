using Knotebook.Application;
using Knotebook.Infrastructure.AiProviders;
using Knotebook.Infrastructure.SyncProviders;
using Microsoft.Maui.Storage;

namespace Knotebook.App.Features;

public sealed class SettingsPage : ContentPage
{
    private readonly ISecretStore _secrets;
    private readonly ILocalWorkspace _workspace;
    private readonly SyncUseCases _sync;
    private readonly AppSync _appSync;
    private readonly BackupUseCases _backups;
    private readonly Label _status = new();
    private readonly Label _local = new();
    private readonly Picker _ai = new() { ItemsSource = Enum.GetNames<AiProvider>() };
    private readonly Entry _model = new() { Placeholder = "模型 ID" };
    private readonly Entry _aiKey = new() { Placeholder = "API 密钥（留空保留当前值）", IsPassword = true };
    private readonly Switch _auto = new() { IsToggled = AppSettings.AutoOrganize };
    private readonly Switch _createTopics = new() { IsToggled = AppSettings.AllowNewTopics };
    private readonly Picker _cloud = new() { ItemsSource = new[] { "仅本地", "OneDrive", "Google Drive", "Notion" } };
    private readonly Entry _token = new() { Placeholder = "访问令牌（留空保留当前值）", IsPassword = true };
    private readonly Entry _clientId = new() { Placeholder = "OAuth 客户端 ID（可选）" };
    private readonly Entry _refreshToken = new() { Placeholder = "刷新令牌（可选）", IsPassword = true };
    private readonly Entry _clientSecret = new() { Placeholder = "Google OAuth 客户端密钥（如需）", IsPassword = true };
    private readonly Entry _notion = new() { Placeholder = "Notion 数据源 ID" };
    private bool _busy;

    public SettingsPage(ISecretStore secrets, ILocalWorkspace workspace, SyncUseCases sync,
        AppSync appSync, BackupUseCases backups)
    {
        _secrets = secrets;
        _workspace = workspace;
        _sync = sync;
        _appSync = appSync;
        _backups = backups;
        Title = "设置";
        _ai.SelectedIndex = (int)AppSettings.AiProvider;
        _model.Text = AppSettings.Model(AppSettings.AiProvider);
        _ai.SelectedIndexChanged += (_, _) =>
        {
            if (_ai.SelectedIndex < 0)
                return;
            _aiKey.Text = "";
            _model.Text = AppSettings.Model((AiProvider)_ai.SelectedIndex);
        };
        _cloud.SelectedIndex = AppSettings.Cloud is { } selected ? (int)selected + 1 : 0;
        _notion.Text = AppSettings.NotionDataSource;
        UpdateCredentialFields();
        _cloud.SelectedIndexChanged += (_, _) =>
        {
            _token.Text = "";
            _refreshToken.Text = "";
            _clientSecret.Text = "";
            UpdateCredentialFields();
        };
        var content = new VerticalStackLayout
        {
            Padding = 20, Spacing = 9,
            Children =
            {
                Heading("AI 整理"), _ai, _model, _aiKey,
                Row("自动归类与入库", _auto), Row("允许创建主题", _createTopics),
                ActionButton("保存 AI 设置", SaveAiAsync),
                Heading("在线存储"), _cloud, _token, _clientId, _refreshToken, _clientSecret, _notion,
                new Label { Text = "请使用自己的授权凭据。OneDrive 和 Google Drive 配置 OAuth 客户端与刷新令牌后可自动续期。" },
                ActionButton("保存存储设置", SaveCloudAsync), ActionButton("立即同步", async () => { await _appSync.RunAsync(); }),
                ActionButton("查看同步冲突", ShowConflictsAsync), _local,
                Heading("备份"), ActionButton("导出本地备份", ExportAsync),
                ActionButton("导出被替换的旧数据", ExportRecoveryAsync),
                ActionButton("导入备份", ImportAsync), _status
            }
        };
#if WINDOWS
        var startup = new Switch { IsToggled = DesktopSidebar.StartsWithWindows() };
        startup.Toggled += (_, e) =>
        {
            try { DesktopSidebar.SetStartup(e.Value); }
            catch (Exception error) { _status.Text = UiErrors.Describe(error); }
        };
        content.Insert(0, Row("开机后打开待办侧栏", startup));
#endif
        Content = new ScrollView { Content = content };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _appSync.StatusChanged -= OnSync;
        _appSync.StatusChanged += OnSync;
        UpdateStatus();
    }

    protected override void OnDisappearing()
    {
        _appSync.StatusChanged -= OnSync;
        base.OnDisappearing();
    }

    private void OnSync(object? sender, string value) { _status.Text = value; UpdateStatus(); }

    private void UpdateStatus()
    {
        try
        {
            var count = _workspace.ReadPending(_workspace.ReadActiveEpoch()).Count;
            _local.Text = $"待同步 {count} 条 · 最近同步：{(string.IsNullOrEmpty(AppSettings.LastSync) ? "暂无" : AppSettings.LastSync)}";
        }
        catch (Exception e) { _status.Text = UiErrors.Describe(e); }
    }

    private async Task SaveAiAsync()
    {
        var provider = (AiProvider)_ai.SelectedIndex;
        if (!string.IsNullOrWhiteSpace(_aiKey.Text))
            await _secrets.SetAsync(ProviderAiOrganizer.SecretKey(provider), _aiKey.Text.Trim());
        AppSettings.AiProvider = provider;
        AppSettings.Model(provider, _model.Text?.Trim() ?? "");
        Preferences.Default.Set("ai.auto", _auto.IsToggled);
        Preferences.Default.Set("ai.newTopics", _createTopics.IsToggled);
        _aiKey.Text = "";
        _status.Text = "AI 设置已保存。";
    }

    private async Task SaveCloudAsync()
    {
        var destination = _cloud.SelectedIndex > 0 ? (CloudProvider?)(_cloud.SelectedIndex - 1) : null;
        var notionId = _notion.Text?.Trim() ?? "";
        if (destination == CloudProvider.Notion && !Guid.TryParse(notionId, out _))
            throw new ArgumentException("请填写 Notion 数据源 ID。");
        if (destination is { } provider)
        {
            if (AppSettings.Cloud is { } previous && previous != provider)
                throw new InvalidOperationException("更换存储请先导出备份，使用新安装的数据空间恢复。");
            if (!string.IsNullOrWhiteSpace(_token.Text))
                await _secrets.SetAsync(CloudConnectionFactory.SecretKey(provider), _token.Text.Trim());
            if (provider != CloudProvider.Notion)
            {
                if (!string.IsNullOrWhiteSpace(_refreshToken.Text))
                    await _secrets.SetAsync(CloudConnectionFactory.RefreshKey(provider), _refreshToken.Text.Trim());
                if (provider == CloudProvider.GoogleDrive && !string.IsNullOrWhiteSpace(_clientSecret.Text))
                    await _secrets.SetAsync(CloudConnectionFactory.ClientSecretKey(provider), _clientSecret.Text.Trim());
                Preferences.Default.Set($"sync.client.{provider}", _clientId.Text?.Trim() ?? "");
            }
        }
        Preferences.Default.Set("sync.provider", destination?.ToString() ?? "");
        Preferences.Default.Set("sync.notion.dataSource", notionId);
        _token.Text = "";
        _refreshToken.Text = "";
        _clientSecret.Text = "";
        _status.Text = "存储设置已保存。";
    }

    private void UpdateCredentialFields()
    {
        var index = _cloud.SelectedIndex;
        _token.IsVisible = index > 0;
        _notion.IsVisible = index == 3;
        _clientId.IsVisible = index is 1 or 2;
        _refreshToken.IsVisible = index is 1 or 2;
        _clientSecret.IsVisible = index == 2;
        _clientId.Text = index is 1 or 2 ? AppSettings.CloudClientId((CloudProvider)(index - 1)) : "";
    }

    private async Task ExportAsync()
    {
        await using var destination = await BackupFiles.PickSaveAsync($"Knotebook-{DateTime.Now:yyyyMMdd-HHmmss}.knotebook");
        if (destination is null)
            return;
        await _backups.ExportAsync(destination, CancellationToken.None);
        _status.Text = "备份已导出。";
    }

    private async Task ImportAsync()
    {
        var selected = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "选择 Knotebook 备份" });
        if (selected is null)
            return;
        await using var file = await selected.OpenReadAsync();
        var backup = await _backups.OpenAsync(file, CancellationToken.None);
        var current = await Task.Run(_backups.Capture);
        var choice = await DisplayActionSheetAsync("导入方式", "取消", "覆盖并同步", "合并（默认）", "仅覆盖本机");
        var mode = choice switch
        {
            "合并（默认）" => RestoreMode.Merge,
            "仅覆盖本机" => RestoreMode.LocalReplacement,
            "覆盖并同步" => RestoreMode.SharedReplacement,
            _ => (RestoreMode?)null
        };
        if (mode is null)
            return;
        if (mode == RestoreMode.SharedReplacement && AppSettings.Cloud is null)
            throw new InvalidOperationException("请先配置共享存储。");
        var preview = _backups.Preview(current, backup, mode.Value);
        var impact = $"新增 {preview.Inserted} 条，变化 {preview.Changed} 条，移除 {preview.Removed} 条。";
        if (mode != RestoreMode.Merge)
            impact += preview.AffectsOtherDevices ? "\n本机将保留恢复前备份，其他设备下次同步时也会替换。" :
                "\n本机将保留恢复前备份并暂停同步，云端和其他设备不会改变。";
        if (!await DisplayAlertAsync("确认导入", impact, preview.AffectsOtherDevices ? "确认覆盖并同步" : "确认", "取消"))
            return;
        if (mode == RestoreMode.Merge)
        {
            await Task.Run(() => _backups.Merge(backup));
            _appSync.QueueLocalChanges();
        }
        else
            await _backups.ReplaceAsync(current, backup, mode.Value,
                Path.Combine(FileSystem.AppDataDirectory, "recovery"), CancellationToken.None);
        _status.Text = "已导入备份。";
        if (mode == RestoreMode.SharedReplacement)
            await _appSync.RunAsync();
    }

    private async Task ShowConflictsAsync()
    {
        var conflicts = await Task.Run(_sync.Conflicts);
        var restores = await Task.Run(_sync.RestoreConflicts);
        if (conflicts.Count == 0 && restores.Count == 0)
        {
            _status.Text = "当前没有待选版本。";
            return;
        }
        var page = new ContentPage();
        var list = new VerticalStackLayout { Padding = 20, Spacing = 8 };
        var back = new Button { Text = "返回" };
        back.Clicked += async (_, _) => await page.Navigation.PopModalAsync();
        list.Add(back);
        list.Add(Heading("同步冲突"));
        if (restores.Count > 0)
        {
            list.Add(Heading("共享恢复版本"));
            foreach (var candidate in restores)
            {
                var choose = new Button { Text = $"查看版本 · {candidate.Epoch.ToString("N")[..8]} · {candidate.RecordCount} 条" };
                choose.Clicked += async (_, _) =>
                {
                    if (!choose.IsEnabled)
                        return;
                    choose.IsEnabled = false;
                    try
                    {
                        var current = await Task.Run(_backups.Capture);
                        var proposed = await Task.Run(() => _sync.RestoreChoice(candidate.Epoch));
                        var changes = _backups.Preview(current, proposed, RestoreMode.SharedReplacement);
                        if (!await page.DisplayAlertAsync("确定共享恢复版本",
                            $"新增 {changes.Inserted} 条，变化 {changes.Changed} 条，移除 {changes.Removed} 条。\n将保留当前备份并同步替换。",
                            "确认同步替换", "取消"))
                            return;
                        await _backups.PreserveAsync(current, Path.Combine(FileSystem.AppDataDirectory, "recovery"),
                            CancellationToken.None);
                        await Task.Run(() => _sync.ResolveRestore(candidate.Epoch, current));
                        await page.Navigation.PopModalAsync();
                        await _appSync.RunAsync();
                    }
                    catch (Exception e) { await page.DisplayAlertAsync("无法恢复", UiErrors.Describe(e), "完成"); }
                    finally { choose.IsEnabled = true; }
                };
                list.Add(choose);
            }
        }
        foreach (var conflict in conflicts)
        {
            var row = new VerticalStackLayout { Padding = new Thickness(0, 12) };
            row.Add(new Label { Text = $"记录 {conflict.Key.Kind} · {conflict.Key.Id:N}" });
            foreach (var version in conflict.Versions.Heads)
            {
                row.Add(new Label { Text = version.IsDeletion ? "已删除版本" : version.ContentJson });
                var choose = new Button { Text = $"保留此版本 · {version.CreatedAt.ToLocalTime():g}" };
                choose.Clicked += async (_, _) =>
                {
                    try
                    {
                        await Task.Run(() => _sync.Resolve(conflict, version.Id));
                        list.Remove(row);
                        UpdateStatus();
                    }
                    catch (Exception ex) { await page.DisplayAlertAsync("无法选择", UiErrors.Describe(ex), "完成"); }
                };
                row.Add(choose);
            }
            list.Add(row);
        }
        page.Content = new ScrollView { Content = list };
        await Navigation.PushModalAsync(page);
    }

    private async Task ExportRecoveryAsync()
    {
        var epochs = await Task.Run(_backups.RecoverableEpochs);
        var recovery = Path.Combine(FileSystem.AppDataDirectory, "recovery");
        var files = Directory.Exists(recovery)
            ? Directory.EnumerateFiles(recovery, "*.knotebook").OrderByDescending(File.GetLastWriteTime).ToArray() : [];
        var options = files.Select((file, index) => $"恢复前备份 {index + 1} · {File.GetLastWriteTime(file):g}")
            .Concat(epochs.Select((id, index) => $"旧设备待同步记录 {index + 1} · {id.ToString("N")[..8]}")).ToArray();
        if (options.Length == 0)
        {
            _status.Text = "没有保存的旧版本。";
            return;
        }
        var selected = Array.IndexOf(options, await DisplayActionSheetAsync("选择旧数据", "取消", null, options));
        if (selected < 0)
            return;
        await using var destination = await BackupFiles.PickSaveAsync("Knotebook-recovery.knotebook");
        if (destination is null)
            return;
        if (selected < files.Length)
        {
            await using var source = File.OpenRead(files[selected]);
            await source.CopyToAsync(destination);
        }
        else
            await _backups.ExportEpochAsync(epochs[selected - files.Length], destination, CancellationToken.None);
        _status.Text = "旧数据已导出。";
    }

    private Button ActionButton(string title, Func<Task> action)
    {
        var button = new Button { Text = title };
        button.Clicked += async (_, _) =>
        {
            if (_busy)
                return;
            _busy = true;
            button.IsEnabled = false;
            try { await action(); UpdateStatus(); }
            catch (Exception e) { _status.Text = UiErrors.Describe(e); }
            finally { button.IsEnabled = true; _busy = false; }
        };
        return button;
    }

    private static Label Heading(string text) => new() { Text = text, FontSize = 22, Margin = new Thickness(0, 12, 0, 0) };
    private static View Row(string text, Switch toggle) => new HorizontalStackLayout
    { Spacing = 12, Children = { new Label { Text = text, VerticalOptions = LayoutOptions.Center }, toggle } };
}
