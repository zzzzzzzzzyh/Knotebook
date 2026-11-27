namespace Knotebook.WidgetProbe;

// The desktop smoke runner uses an isolated directory in place of MAUI's app data directory.
internal static class FileSystem
{
    public static string AppDataDirectory { get; set; } = "";
}

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length != 2)
            throw new ArgumentException("Pass an existing isolated data directory and a test phase.");

        FileSystem.AppDataDirectory = args[0];
        switch (args[1])
        {
            case "write-todo":
                AssertState(false, false);
                ProbeStore.Complete(false);
                break;
            case "write-long":
                AssertState(true, false);
                ProbeStore.Complete(true);
                break;
            case "read-both":
                AssertState(true, true);
                break;
            default:
                throw new ArgumentException("Unknown test phase.");
        }

        Console.WriteLine($"PASS {args[1]}");
        return 0;
    }

    private static void AssertState(bool todoDone, bool longDone)
    {
        if (ProbeStore.Read() != new ProbeState(todoDone, longDone))
            throw new InvalidOperationException("The persisted task state did not match.");
    }
}
