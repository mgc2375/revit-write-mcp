using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.UI;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Server;

/// <summary>
/// Listens on 127.0.0.1 only, on a port the OS picks, and accepts a request only if it
/// carries this session's random token. The port and token are written to the user's own
/// session file, which is how the MCP server finds them.
/// </summary>
internal sealed class RequestServer : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly ExternalEvent _event;
    private readonly string _revitVersion;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private string _token = "";
    private string? _sessionPath;

    public RequestServer(Dispatcher dispatcher, ExternalEvent externalEvent, string revitVersion)
    {
        _dispatcher = dispatcher;
        _event = externalEvent;
        _revitVersion = revitVersion;
    }

    public int Port { get; private set; }

    public void Start()
    {
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        WriteSessionFile();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        Log.Info($"Listening on 127.0.0.1:{Port} for Revit {_revitVersion}.");
    }

    private void WriteSessionFile()
    {
        var pid = Environment.ProcessId;
        var info = new SessionInfo
        {
            Pid = pid,
            Port = Port,
            Token = _token,
            RevitVersion = _revitVersion,
            AddinVersion = typeof(RequestServer).Assembly.GetName().Version?.ToString() ?? "",
            User = Environment.UserName,
            StartedAt = DateTimeOffset.Now,
        };
        Directory.CreateDirectory(SessionInfo.Directory);
        _sessionPath = SessionInfo.PathFor(pid);
        File.WriteAllText(_sessionPath, Json.Serialize(info, indented: true));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log.Error("Accept failed", ex);
                await Task.Delay(500, ct).ConfigureAwait(false);
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        var stream = client.GetStream();
        Request? request = null;
        Response response;
        try
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            var text = await Framing.ReadAsync(stream, readTimeout.Token).ConfigureAwait(false);
            if (text is null) return;
            request = Json.Deserialize<Request>(text);
            response = await ServeAsync(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error("Bad request", ex);
            response = Response.Failure(request?.Id ?? "", ErrorCodes.BadRequest, ex.Message);
        }
        try
        {
            await Framing.WriteAsync(stream, Json.Serialize(response), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not send the reply to {request?.Method} {request?.Id}; the caller had gone", ex);
        }
    }

    private async Task<Response> ServeAsync(Request request)
    {
        if (!TokenMatches(request.Token))
            return Response.Failure(request.Id, ErrorCodes.Unauthorized, "Wrong or missing session token.");
        if (!Methods.All.Contains(request.Method))
            return Response.Failure(request.Id, ErrorCodes.UnknownMethod, $"Unknown method '{request.Method}'.");

        var pending = new PendingRequest(request);
        _dispatcher.Enqueue(pending);
        _event.Raise();

        var timeout = Methods.Timeout(request.Method);
        var finished = await Task.WhenAny(pending.Completion.Task, Task.Delay(timeout)).ConfigureAwait(false);
        if (finished == pending.Completion.Task)
            return await pending.Completion.Task.ConfigureAwait(false);

        if (pending.TryAbandon())
            return Response.Failure(request.Id, ErrorCodes.Timeout,
                $"Revit did not pick up the request within {timeout.TotalMinutes:0} minutes, so it was cancelled " +
                "and nothing was changed. Revit only takes requests while it is idle: finish or cancel any " +
                "command or dialog that is open, then try again.");

        // Already running (e.g. waiting on the approval dialog): the outcome must be reported,
        // not guessed, so keep waiting for it.
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    private bool TokenMatches(string? supplied)
    {
        if (string.IsNullOrEmpty(supplied)) return false;
        var a = Encoding.UTF8.GetBytes(supplied);
        var b = Encoding.UTF8.GetBytes(_token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { /* shutting down */ }
        try { if (_sessionPath is not null) File.Delete(_sessionPath); } catch { /* best effort */ }
        _cts.Dispose();
    }
}
