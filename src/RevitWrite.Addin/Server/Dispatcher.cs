using System.Collections.Concurrent;
using Autodesk.Revit.UI;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Server;

/// <summary>
/// Revit's API may only be used from Revit's own thread, inside an API context. Requests
/// from the socket are queued here and run when Revit raises the external event.
/// </summary>
internal sealed class Dispatcher : IExternalEventHandler
{
    private readonly ConcurrentQueue<PendingRequest> _queue = new();
    private readonly Handlers _handlers;

    public Dispatcher(Handlers handlers) => _handlers = handlers;

    public int QueueLength => _queue.Count;

    public void Enqueue(PendingRequest request) => _queue.Enqueue(request);

    public void Execute(UIApplication app)
    {
        while (_queue.TryDequeue(out var pending))
        {
            if (!pending.TryStart())
            {
                Log.Info($"Skipped {pending.Request.Method} {pending.Request.Id}: the caller gave up before Revit was free.");
                continue;
            }
            Response response;
            try
            {
                response = _handlers.Handle(app, pending.Request, QueueLength);
            }
            catch (Exception ex)
            {
                // Anything escaping here would end this event for good.
                Log.Error($"{pending.Request.Method} {pending.Request.Id} failed", ex);
                response = Response.Failure(pending.Request.Id, ErrorCodes.Internal, ex.Message);
            }
            pending.Completion.TrySetResult(response);
        }
    }

    public string GetName() => "Revit Write MCP";
}
