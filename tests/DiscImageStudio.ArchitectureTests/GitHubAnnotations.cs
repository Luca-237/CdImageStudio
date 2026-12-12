/// <summary>Workflow commands that turn test output into annotations of the GitHub Actions run.</summary>
internal static class GitHubAnnotations
{
    public static bool Enabled => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    public static void Error(string message) => Write("error", message);

    public static void Notice(string message) => Write("notice", message);

    private static void Write(string level, string message)
    {
        if (!Enabled) return;
        // One annotation per call: GitHub keeps only a few per step, so callers join their lines.
        string text = message.Length > 30000 ? message[..30000] : message;
        Console.WriteLine($"::{level}::{text.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A")}");
    }
}
