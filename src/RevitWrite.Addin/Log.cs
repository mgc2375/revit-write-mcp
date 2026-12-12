namespace RevitWrite.Addin;

/// <summary>Plain append-only log in %LOCALAPPDATA%\RevitWriteMcp\logs. Never throws.</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitWriteMcp", "logs");

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.AppendAllText(Path.Combine(Directory, "addin.log"),
                    $"{DateTimeOffset.Now:O} {level} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take Revit down.
        }
    }
}
