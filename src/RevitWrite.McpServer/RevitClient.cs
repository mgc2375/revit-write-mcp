using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RevitWrite.Protocol;

namespace RevitWrite.McpServer;

public sealed class RevitUnavailableException(string message) : Exception(message);

/// <summary>Finds the running Revit (via its session file) and sends it one request per connection.</summary>
public sealed class RevitClient
{
    public const string PidEnvVar = "REVIT_WRITE_PID";
    internal const string SkipPidCheckEnvVar = "REVIT_WRITE_SKIP_PID_CHECK";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public sealed record Selected(SessionInfo Session, string? Note);

    public Selected SelectSession()
    {
        var dir = SessionInfo.Directory;
        var sessions = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.json").Select(TryRead).Where(s => s is not null && IsAlive(s.Pid)).Select(s => s!).ToList()
            : new List<SessionInfo>();

        if (sessions.Count == 0)
            throw new RevitUnavailableException(
                "Revit is not running with the Revit Write MCP add-in. Open Revit (the add-in starts with it) " +
                $"and try again. If Revit is open, check the add-in log in {Path.Combine(Path.GetDirectoryName(dir) ?? dir, "logs")}.");

        if (Environment.GetEnvironmentVariable(PidEnvVar) is { Length: > 0 } wanted && int.TryParse(wanted, out var pid))
            return new Selected(
                sessions.FirstOrDefault(s => s.Pid == pid)
                ?? throw new RevitUnavailableException($"{PidEnvVar}={pid}, but no Revit with that process id has the add-in running."),
                null);

        var chosen = sessions.OrderByDescending(s => s.StartedAt).First();
        var note = sessions.Count > 1
            ? $"{sessions.Count} Revit sessions are running; using Revit {chosen.RevitVersion} (pid {chosen.Pid}, started {chosen.StartedAt:t}). " +
              $"Set {PidEnvVar} to choose another: {string.Join(", ", sessions.Where(s => s != chosen).Select(s => $"Revit {s.RevitVersion} pid {s.Pid}"))}."
            : null;
        return new Selected(chosen, note);
    }

    public async Task<(Response Response, string? Note)> CallAsync(string method, JsonObject? parameters, CancellationToken ct = default)
    {
        var selected = SelectSession();
        var session = selected.Session;
        var request = new Request { Method = method, Token = session.Token, Params = parameters };

        using var tcp = new TcpClient();
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(ConnectTimeout);
            await tcp.ConnectAsync(IPAddress.Loopback, session.Port, connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            throw new RevitUnavailableException(
                $"Could not reach Revit {session.RevitVersion} (pid {session.Pid}) on 127.0.0.1:{session.Port}: {ex.Message}. " +
                "Revit may be closing or the add-in may have stopped; restart Revit if this persists.");
        }

        var stream = tcp.GetStream();
        await Framing.WriteAsync(stream, Json.Serialize(request), ct).ConfigureAwait(false);

        // Longer than the add-in's own wait, so the add-in always reports first.
        using var reply = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reply.CancelAfter(Methods.Timeout(method) + TimeSpan.FromMinutes(2));
        string? text;
        try
        {
            text = await Framing.ReadAsync(stream, reply.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RevitUnavailableException(
                $"Revit did not answer {method} in time. If this was an apply, check Revit and the newest manifest " +
                "(revit_status lists them) before assuming anything did or did not change.");
        }
        if (text is null) throw new RevitUnavailableException("Revit closed the connection without answering.");

        var response = Json.Deserialize<Response>(text);
        if (response.Id != request.Id)
            throw new InvalidDataException($"Revit answered request {response.Id}, not {request.Id}.");
        return (response, selected.Note);
    }

    private static SessionInfo? TryRead(string path)
    {
        try { return Json.Deserialize<SessionInfo>(File.ReadAllText(path)); }
        catch { return null; }
    }

    private static bool IsAlive(int pid)
    {
        if (Environment.GetEnvironmentVariable(SkipPidCheckEnvVar) == "1") return true;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
