using Autodesk.Revit.UI;
using RevitWrite.Addin.Revit;
using RevitWrite.Addin.Server;

namespace RevitWrite.Addin;

/// <summary>Revit entry point (named in RevitWrite.addin).</summary>
public sealed class App : IExternalApplication
{
    private RequestServer? _server;

    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            var version = application.ControlledApplication.VersionNumber;
            var tracker = new RevisionTracker();
            application.ControlledApplication.DocumentChanged += tracker.OnDocumentChanged;
            var dispatcher = new Dispatcher(new Handlers(tracker, new PreviewStore(), new ManifestStore(), version));
            var externalEvent = ExternalEvent.Create(dispatcher);
            _server = new RequestServer(dispatcher, externalEvent, version);
            _server.Start();
        }
        catch (Exception ex)
        {
            // A failed start must not stop Revit; the log says why the MCP server can't connect.
            Log.Error("Startup failed", ex);
        }
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        _server?.Dispose();
        return Result.Succeeded;
    }
}
