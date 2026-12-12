namespace RevitWrite.Protocol;

/// <summary>
/// Decides whether the model a batch names is the model that is open. A batch may name it by
/// title, file name (with or without .rvt) or full path; a workshared local copy also answers
/// to its central model's name and path.
/// </summary>
public static class DocumentNames
{
    public static bool Matches(string wanted, IEnumerable<string?> candidates)
    {
        var w = Clean(wanted);
        if (w.Length == 0) return false;
        var isPath = w.Contains('\\');
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            if (isPath ? string.Equals(Clean(c), w, StringComparison.OrdinalIgnoreCase)
                       : string.Equals(FileName(c), w, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string Clean(string s)
    {
        s = s.Trim().Replace('/', '\\');
        return s.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
    }

    private static string FileName(string s) => Clean(s).Split('\\').Last();
}
