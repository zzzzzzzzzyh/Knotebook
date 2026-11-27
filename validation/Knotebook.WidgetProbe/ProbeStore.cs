using System.Text.Json;

namespace Knotebook.WidgetProbe;

internal sealed record ProbeState(bool TodoDone = false, bool LongTaskDone = false);

internal static class ProbeStore
{
    private static readonly object Gate = new();
    private static string StatePath => Path.Combine(FileSystem.AppDataDirectory, "widget-probe.json");

    public static ProbeState Read()
    {
        lock (Gate)
        {
            return File.Exists(StatePath)
                ? JsonSerializer.Deserialize<ProbeState>(File.ReadAllText(StatePath)) ?? new()
                : new();
        }
    }

    public static void Complete(bool longTask)
    {
        lock (Gate)
        {
            var current = Read();
            Save(longTask ? current with { LongTaskDone = true } : current with { TodoDone = true });
        }
    }

    public static void Reset()
    {
        lock (Gate)
            Save(new());
    }

    private static void Save(ProbeState state)
    {
        var path = StatePath;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state));
        File.Move(temporary, path, overwrite: true);
    }
}
