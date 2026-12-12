using System.Text.RegularExpressions;
using RevitWrite.Protocol;

namespace RevitWrite.Addin;

/// <summary>Every apply (or rejection) leaves a JSON record of exactly what was asked and what happened.</summary>
internal sealed class ManifestStore
{
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitWriteMcp", "manifests");

    public string Save(string job, string previewId, object manifest)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var safeJob = Regex.Replace(job, @"[^A-Za-z0-9._-]+", "_");
        if (safeJob.Length > 60) safeJob = safeJob[..60];
        var path = Path.Combine(Directory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{safeJob}-{previewId[..8]}.json");
        File.WriteAllText(path, Json.Serialize(manifest, indented: true));
        return path;
    }

    public IReadOnlyList<string> Recent(int count = 5)
    {
        if (!System.IO.Directory.Exists(Directory)) return Array.Empty<string>();
        return new DirectoryInfo(Directory).GetFiles("*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc).Take(count).Select(f => f.FullName).ToList();
    }
}
