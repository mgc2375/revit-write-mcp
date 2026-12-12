using RevitWrite.Protocol;

namespace RevitWrite.Addin.Server;

/// <summary>
/// One request waiting for Revit. It is either run or abandoned, never both: a request the
/// caller gave up on before it started is skipped, so a write never lands after the
/// caller has been told it timed out.
/// </summary>
internal sealed class PendingRequest
{
    private const int Queued = 0, Running = 1, Abandoned = 2;
    private int _state = Queued;

    public PendingRequest(Request request) => Request = request;

    public Request Request { get; }

    public TaskCompletionSource<Response> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Called on Revit's thread. False if the caller already gave up.</summary>
    public bool TryStart() => Interlocked.CompareExchange(ref _state, Running, Queued) == Queued;

    /// <summary>Called on the connection thread. False if Revit has already started it.</summary>
    public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Queued) == Queued;
}
