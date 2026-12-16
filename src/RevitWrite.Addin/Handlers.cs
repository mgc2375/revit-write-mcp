using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitWrite.Addin.Revit;
using RevitWrite.Protocol;

namespace RevitWrite.Addin;

/// <summary>Runs one request on Revit's thread. Reads are read-only; writes go preview -> approval -> apply.</summary>
internal sealed class Handlers
{
    private readonly RevisionTracker _tracker;
    private readonly PreviewStore _previews;
    private readonly ManifestStore _manifests;
    private readonly string _revitVersion;

    public Handlers(RevisionTracker tracker, PreviewStore previews, ManifestStore manifests, string revitVersion)
    {
        _tracker = tracker;
        _previews = previews;
        _manifests = manifests;
        _revitVersion = revitVersion;
    }

    public Response Handle(UIApplication app, Request request, int queueLength)
    {
        var doc = app.ActiveUIDocument?.Document;
        if (request.Method == Methods.Status) return Response.Success(request.Id, Status(app, doc, queueLength));
        if (doc is null)
            return Response.Failure(request.Id, ErrorCodes.NoDocument, "No model is open in Revit.");

        return request.Method switch
        {
            Methods.FindElements => FindElements(doc, request),
            Methods.GetElement => GetElement(doc, request),
            Methods.PreviewIntents => Preview(doc, request),
            Methods.ApplyIntents => Apply(doc, request),
            _ => Response.Failure(request.Id, ErrorCodes.UnknownMethod, $"Unknown method '{request.Method}'."),
        };
    }

    // ------------------------------------------------------------------ reads

    private object Status(UIApplication app, Document? active, int queueLength) => new
    {
        revit_version = _revitVersion,
        addin_version = typeof(Handlers).Assembly.GetName().Version?.ToString(),
        user = app.Application.Username,
        queue_length = queueLength,
        pending_previews = _previews.Count,
        recent_manifests = _manifests.Recent(),
        active_document = active is null ? null : DocumentInfo(active),
        open_documents = app.Application.Documents.Cast<Document>()
            .Where(d => !d.IsLinked).Select(d => d.Title).ToList(),
    };

    private object DocumentInfo(Document doc) => new
    {
        title = doc.Title,
        path = doc.PathName,
        central_path = CentralPath(doc),
        is_workshared = doc.IsWorkshared,
        is_family = doc.IsFamilyDocument,
        is_read_only = doc.IsReadOnly,
        is_modified = doc.IsModified,
        revision = _tracker.Get(doc),
    };

    private static Response FindElements(Document doc, Request request)
    {
        var category = Str(request, "category");
        if (string.IsNullOrWhiteSpace(category) ||
            !Enum.TryParse<BuiltInCategory>("OST_" + category, ignoreCase: false, out var bic))
            return Response.Failure(request.Id, ErrorCodes.BadRequest,
                $"'{category}' is not a category. Use the BuiltInCategory name without OST_, e.g. Doors, Walls, Rooms, Windows, StructuralColumns.");

        var nameContains = Str(request, "name_contains");
        var limit = Math.Clamp(Int(request, "limit") ?? 50, 1, 500);
        var offset = Math.Max(0, Int(request, "offset") ?? 0);
        var includeTypes = Bool(request, "types") ?? false;

        var collector = new FilteredElementCollector(doc).OfCategory(bic);
        collector = includeTypes ? collector.WhereElementIsElementType() : collector.WhereElementIsNotElementType();
        var matches = collector.ToElements()
            .Where(e => string.IsNullOrEmpty(nameContains) ||
                        (Elements.NameOf(e) ?? "").Contains(nameContains, StringComparison.OrdinalIgnoreCase) ||
                        (Elements.NameOf(doc.GetElement(e.GetTypeId())) ?? "").Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Id.Value)
            .ToList();

        var page = matches.Skip(offset).Take(limit).Select(e => new
        {
            id = e.Id.Value,
            unique_id = e.UniqueId,
            name = Elements.NameOf(e),
            family = (e as ElementType ?? doc.GetElement(e.GetTypeId()) as ElementType)?.FamilyName,
            type = Elements.NameOf(doc.GetElement(e.GetTypeId())),
            level = e.LevelId is { } lid && lid != ElementId.InvalidElementId ? Elements.NameOf(doc.GetElement(lid)) : null,
            elevation_mm = e is Level lv ? Math.Round(lv.Elevation * UnitNames.MmPerFoot, 3) : (double?)null,
        }).ToList();

        return Response.Success(request.Id, new
        {
            document = doc.Title,
            category,
            total = matches.Count,
            offset,
            returned = page.Count,
            more = offset + page.Count < matches.Count,
            elements = page,
        });
    }

    private static Response GetElement(Document doc, Request request)
    {
        var target = new IntentTarget { Id = Long(request, "id"), UniqueId = Str(request, "unique_id") };
        var e = Elements.Find(doc, target, out var error);
        if (e is null) return Response.Failure(request.Id, ErrorCodes.NotFound, error!);

        var type = doc.GetElement(e.GetTypeId());
        object? worksharing = null;
        if (doc.IsWorkshared)
        {
            var checkout = WorksharingUtils.GetCheckoutStatus(doc, e.Id, out var owner);
            worksharing = new
            {
                workset = doc.GetWorksetTable().GetWorkset(e.WorksetId)?.Name,
                checkout = checkout.ToString(),
                owner,
                updates = WorksharingUtils.GetModelUpdatesStatus(doc, e.Id).ToString(),
            };
        }

        return Response.Success(request.Id, new
        {
            document = doc.Title,
            id = e.Id.Value,
            unique_id = e.UniqueId,
            category = e.Category?.Name,
            name = Elements.NameOf(e),
            type = type is null ? null : new { id = type.Id.Value, unique_id = type.UniqueId, family = (type as ElementType)?.FamilyName, name = Elements.NameOf(type) },
            valid_types = ValidTypes(doc, e),
            pinned = e.Pinned,
            level = e.LevelId is { } lid && lid != ElementId.InvalidElementId ? Elements.NameOf(doc.GetElement(lid)) : null,
            location = Elements.LocationMm(e),
            bounding_box = Elements.BoundingBoxMm(e),
            worksharing,
            note = "Numbers in value are exact, converted from Revit's internal units (lengths in mm, areas in m2, volumes in m3, angles in degrees); display is Revit's formatted text, rounded to the project's settings.",
            instance_parameters = e.Parameters.Cast<Parameter>()
                .OrderBy(p => p.Definition.Name).Select(p => Params.Describe(p, Scopes.Instance)).ToList(),
            type_parameters = type?.Parameters.Cast<Parameter>()
                .OrderBy(p => p.Definition.Name).Select(p => Params.Describe(p, Scopes.Type)).ToList(),
        });
    }

    private const int MaxValidTypes = 100;

    /// <summary>The types change_type can switch this element to.</summary>
    private static object? ValidTypes(Document doc, Element e)
    {
        if (e is ElementType) return null;
        ICollection<ElementId> ids;
        try { ids = e.GetValidTypes(); } catch { return null; }
        var types = ids.Select(doc.GetElement).OfType<ElementType>()
            .OrderBy(t => t.FamilyName).ThenBy(t => Elements.NameOf(t))
            .Select(t => new { unique_id = t.UniqueId, family = t.FamilyName, name = Elements.NameOf(t) })
            .ToList();
        return new
        {
            total = types.Count,
            truncated = types.Count > MaxValidTypes,
            types = types.Take(MaxValidTypes).ToList(),
        };
    }

    // ------------------------------------------------------------------ writes

    private Response Preview(Document doc, Request request)
    {
        IntentBatch batch;
        try
        {
            var node = request.Params?["batch"]
                ?? throw new JsonException("params.batch is missing.");
            batch = node.Deserialize<IntentBatch>(Json.Options) ?? throw new JsonException("params.batch is null.");
        }
        catch (JsonException ex)
        {
            return Response.Failure(request.Id, ErrorCodes.InvalidBatch, $"The batch is not valid JSON for the intents format: {ex.Message}");
        }

        var issues = IntentValidator.Validate(batch);
        if (issues.Count > 0)
            return Response.Failure(request.Id, ErrorCodes.InvalidBatch,
                $"{issues.Count} problem(s) in the batch; nothing was run.", issues.Select(i => i.ToString()).ToList());

        if (WriteBlocker(doc) is { } blocked) return Response.Failure(request.Id, ErrorCodes.WrongDocument, blocked);
        if (!DocumentMatches(doc, batch.Document!))
            return Response.Failure(request.Id, ErrorCodes.WrongDocument,
                $"The batch is for '{batch.Document}', but the active model is '{doc.Title}' ({doc.PathName}). Switch to the right model in Revit, or correct document.");

        BatchResult result;
        using (_tracker.Suppress())
            result = IntentExecutor.Run(doc, batch, apply: false, preview: null);

        var entry = _previews.Add(batch, RevisionTracker.KeyOf(doc), doc.Title, _tracker.Get(doc), result);
        var changes = result.Intents.Count(o => o.Status == Statuses.Ok);
        var canApply = changes > 0 && !(batch.Atomic && result.AnyFailure);

        return Response.Success(request.Id, new
        {
            preview_id = entry.Id,
            expires_in_minutes = (int)PreviewStore.Lifetime.TotalMinutes,
            document = doc.Title,
            outcome = result.Outcome,
            can_apply = canApply,
            why_not = canApply ? null :
                changes == 0 ? "No intent would change anything." :
                "The batch is atomic and some intents failed: fix or remove them and preview again (or set atomic to false to skip them).",
            note = "Nothing has been changed: the preview ran every intent and then rolled the model back.",
            counts = result.Counts,
            intents = result.Intents,
        });
    }

    private Response Apply(Document doc, Request request)
    {
        var previewId = Str(request, "preview_id");
        if (string.IsNullOrWhiteSpace(previewId))
            return Response.Failure(request.Id, ErrorCodes.BadRequest, "preview_id is required.");
        var entry = _previews.Take(previewId);
        if (entry is null)
            return Response.Failure(request.Id, ErrorCodes.StalePreview,
                $"No pending preview {previewId}: previews are single-use and expire after {PreviewStore.Lifetime.TotalMinutes:0} minutes. Preview the batch again.");

        if (RevisionTracker.KeyOf(doc) != entry.DocumentKey)
            return Response.Failure(request.Id, ErrorCodes.WrongDocument,
                $"The preview was for '{entry.DocumentTitle}' but the active model is now '{doc.Title}'. Switch back to it and preview again.");
        var now = _tracker.Get(doc);
        if (now != entry.Revision)
            return Response.Failure(request.Id, ErrorCodes.StalePreview,
                $"The model has changed {now - entry.Revision} time(s) since the preview (edits, undo or sync), so the preview may no longer be what would happen. Re-read what you need and preview again.");
        if (WriteBlocker(doc) is { } blocked) return Response.Failure(request.Id, ErrorCodes.WrongDocument, blocked);

        var batch = entry.Batch;
        if (!entry.Result.Intents.Any(o => o.Status == Statuses.Ok))
            return Response.Failure(request.Id, ErrorCodes.InvalidBatch, "The preview had nothing to apply.");
        if (batch.Atomic && entry.Result.AnyFailure)
            return Response.Failure(request.Id, ErrorCodes.InvalidBatch,
                "The preview had failures and the batch is atomic, so applying it would change nothing. Fix the batch and preview again.");

        var asked = DateTimeOffset.Now;
        var approved = Approval.Ask(doc, batch, entry.Result);
        var decided = DateTimeOffset.Now;
        Log.Info($"Preview {entry.Id} '{batch.Job}' on {doc.Title}: {(approved ? "approved" : "rejected")} by {Environment.UserName}.");

        if (!approved)
        {
            var rejectedPath = _manifests.Save(batch.Job, entry.Id, Manifest(doc, entry, "rejected", asked, decided, null));
            return Response.Failure(request.Id, ErrorCodes.Rejected,
                "The reviewer rejected the changes in Revit. Nothing was changed.", new { manifest = rejectedPath });
        }

        BatchResult result;
        try
        {
            using (_tracker.Suppress())
                result = IntentExecutor.Run(doc, batch, apply: true, preview: entry.Result.Intents);
        }
        catch (Exception ex)
        {
            Log.Error($"Apply {entry.Id} failed", ex);
            var failedPath = _manifests.Save(batch.Job, entry.Id, Manifest(doc, entry, "error: " + ex.Message, asked, decided, null));
            return Response.Failure(request.Id, ErrorCodes.Internal,
                $"Applying failed and was rolled back: {ex.Message}", new { manifest = failedPath });
        }

        // Count the apply itself as a change, so no other preview made before it can be applied after it.
        _tracker.Bump(doc);
        var path = _manifests.Save(batch.Job, entry.Id, Manifest(doc, entry, result.Outcome, asked, decided, result));
        Log.Info($"Preview {entry.Id} '{batch.Job}' on {doc.Title}: {result.Outcome}; manifest {path}.");
        return Response.Success(request.Id, new
        {
            outcome = result.Outcome,
            undo = result.Outcome is "applied" or "partially_applied"
                ? $"Everything is one undo step in Revit: \"Claude: {batch.Job}\"." : null,
            manifest = path,
            counts = result.Counts,
            intents = result.Intents,
        });
    }

    private object Manifest(Document doc, PreviewEntry entry, string outcome, DateTimeOffset asked, DateTimeOffset decided, BatchResult? applied) => new
    {
        schema = "revit-write/manifest-v1",
        outcome,
        job = entry.Batch.Job,
        finding_register = entry.Batch.FindingRegister,
        document = DocumentInfo(doc),
        revit_version = _revitVersion,
        windows_user = Environment.UserName,
        revit_user = doc.Application.Username,
        machine = Environment.MachineName,
        preview_id = entry.Id,
        previewed_at = entry.CreatedAt,
        approval_asked_at = asked,
        decided_at = decided,
        atomic = entry.Batch.Atomic,
        batch = entry.Batch,
        preview = entry.Result,
        result = applied,
    };

    // ------------------------------------------------------------------ helpers

    private static string? WriteBlocker(Document doc)
    {
        if (doc.IsFamilyDocument) return $"'{doc.Title}' is a family; edits are only supported in project models.";
        if (doc.IsReadOnly) return $"'{doc.Title}' is open read-only.";
        if (doc.IsLinked) return $"'{doc.Title}' is a linked model; open it directly to edit it.";
        return null;
    }

    private static string? CentralPath(Document doc)
    {
        if (!doc.IsWorkshared) return null;
        try
        {
            var central = doc.GetWorksharingCentralModelPath();
            return central is null ? null : ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
        }
        catch { return null; }
    }

    /// <summary>
    /// The batch names its model by title, file name or path. A workshared local copy also
    /// answers to its central model's name, since that is the name people use.
    /// </summary>
    internal static bool DocumentMatches(Document doc, string wanted)
    {
        var names = new List<string?> { doc.Title, doc.PathName, CentralPath(doc) };
        return DocumentNames.Matches(wanted, names);
    }

    private static string? Str(Request r, string name) =>
        r.Params?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(Request r, string name) =>
        r.Params?[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static long? Long(Request r, string name) =>
        r.Params?[name] is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;

    private static bool? Bool(Request r, string name) =>
        r.Params?[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}
