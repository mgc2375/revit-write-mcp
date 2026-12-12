using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RevitWrite.McpServer;
using RevitWrite.Protocol;

namespace RevitWrite.Tests;

/// <summary>The MCP server's client against a stand-in for the add-in, over a real loopback socket.</summary>
[Collection("session-dir")]
public sealed class RevitClientTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rwm-tests-" + Guid.NewGuid().ToString("N"));

    public RevitClientTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(SessionInfo.DirEnvVar, _dir);
        Environment.SetEnvironmentVariable(RevitClient.PidEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SessionInfo.DirEnvVar, null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void WriteSession(int pid, int port, string token, DateTimeOffset? started = null) =>
        File.WriteAllText(Path.Combine(_dir, $"{pid}.json"), Json.Serialize(new SessionInfo
        {
            Pid = pid, Port = port, Token = token, RevitVersion = "2026", StartedAt = started ?? DateTimeOffset.Now,
        }));

    /// <summary>Answers one request the way the add-in does: checks the token, echoes the id.</summary>
    private static (int Port, Task<Request> Received) FakeAddin(string token, Func<Request, Response> answer)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = Json.Deserialize<Request>((await Framing.ReadAsync(stream))!);
            var response = request.Token == token
                ? answer(request)
                : Response.Failure(request.Id, ErrorCodes.Unauthorized, "bad token");
            await Framing.WriteAsync(stream, Json.Serialize(response));
            listener.Stop();
            return request;
        });
        return (port, received);
    }

    [Fact]
    public async Task Sends_the_token_and_method_and_returns_the_result()
    {
        var (port, received) = FakeAddin("secret", r => Response.Success(r.Id, new { title = "105428-Model" }));
        WriteSession(Environment.ProcessId, port, "secret");

        var (response, note) = await new RevitClient().CallAsync(Methods.Status, new JsonObject { ["x"] = 1 });

        Assert.True(response.Ok);
        Assert.Equal("105428-Model", response.Result!["title"]!.GetValue<string>());
        Assert.Null(note);
        var request = await received;
        Assert.Equal(Methods.Status, request.Method);
        Assert.Equal(1, request.Params!["x"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_wrong_token_is_refused_by_the_addin()
    {
        var (port, _) = FakeAddin("secret", r => Response.Success(r.Id, new { }));
        WriteSession(Environment.ProcessId, port, "not-the-secret");
        var (response, _) = await new RevitClient().CallAsync(Methods.Status, null);
        Assert.False(response.Ok);
        Assert.Equal(ErrorCodes.Unauthorized, response.Error!.Code);
    }

    [Fact]
    public async Task A_reply_to_a_different_request_is_rejected()
    {
        var (port, _) = FakeAddin("secret", _ => Response.Success("someone-else", new { }));
        WriteSession(Environment.ProcessId, port, "secret");
        await Assert.ThrowsAsync<InvalidDataException>(() => new RevitClient().CallAsync(Methods.Status, null));
    }

    [Fact]
    public void No_session_files_means_revit_is_not_running() =>
        Assert.Throws<RevitUnavailableException>(() => new RevitClient().SelectSession());

    [Fact]
    public void Session_files_of_dead_processes_are_ignored()
    {
        WriteSession(int.MaxValue - 7, 1, "t");
        Assert.Throws<RevitUnavailableException>(() => new RevitClient().SelectSession());
    }

    [Fact]
    public async Task An_unreachable_port_is_reported_clearly()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listens here now
        WriteSession(Environment.ProcessId, port, "t");
        var ex = await Assert.ThrowsAsync<RevitUnavailableException>(() => new RevitClient().CallAsync(Methods.Status, null));
        Assert.Contains("Could not reach Revit", ex.Message);
    }
}
