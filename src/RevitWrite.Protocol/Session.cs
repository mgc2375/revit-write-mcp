namespace RevitWrite.Protocol;

/// <summary>
/// Written by the add-in when Revit starts, one file per Revit process, so the MCP
/// server can find the port and the per-session secret. Lives in the user's own
/// local app-data folder, so another Windows user on the machine cannot read it.
/// </summary>
public sealed class SessionInfo
{
    public int Pid { get; set; }
    public int Port { get; set; }
    public string Token { get; set; } = "";
    public string RevitVersion { get; set; } = "";
    public string AddinVersion { get; set; } = "";
    public string User { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }

    public const string DirEnvVar = "REVIT_WRITE_SESSION_DIR";

    public static string Directory =>
        Environment.GetEnvironmentVariable(DirEnvVar) is { Length: > 0 } overridden
            ? overridden
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RevitWriteMcp", "sessions");

    public static string PathFor(int pid) => Path.Combine(Directory, $"{pid}.json");
}
