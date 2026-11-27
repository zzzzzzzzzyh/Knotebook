using Knotebook.Infrastructure.AiProviders;
using Knotebook.Infrastructure.SyncProviders;

namespace Knotebook.App;

internal static class AppSettings
{
    public static AiProvider AiProvider
    {
        get => Enum.TryParse<AiProvider>(Preferences.Default.Get("ai.provider", "DeepSeek"), out var provider)
            ? provider : AiProvider.DeepSeek;
        set => Preferences.Default.Set("ai.provider", value.ToString());
    }

    public static string Model(AiProvider provider) => Preferences.Default.Get($"ai.model.{provider}", "");
    public static void Model(AiProvider provider, string model) => Preferences.Default.Set($"ai.model.{provider}", model);
    public static bool AutoOrganize => Preferences.Default.Get("ai.auto", false);
    public static bool AllowNewTopics => Preferences.Default.Get("ai.newTopics", false);
    public static CloudProvider? Cloud =>
        Enum.TryParse<CloudProvider>(Preferences.Default.Get("sync.provider", ""), out var provider) ? provider : null;
    public static string NotionDataSource => Preferences.Default.Get("sync.notion.dataSource", "");
    public static string CloudClientId(CloudProvider provider) => Preferences.Default.Get($"sync.client.{provider}", "");
    public static string LastSync => Preferences.Default.Get("sync.last", "");
}
