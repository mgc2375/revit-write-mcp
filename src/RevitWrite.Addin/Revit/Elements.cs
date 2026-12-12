using Autodesk.Revit.DB;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Revit;

internal static class Elements
{
    public static ElementId ToId(long value) => new(value);

    public static string? NameOf(Element? e)
    {
        if (e is null) return null;
        try { return e.Name; } catch { return null; }
    }

    public static object Summary(Element e)
    {
        var doc = e.Document;
        var type = doc.GetElement(e.GetTypeId());
        return new
        {
            id = e.Id.Value,
            unique_id = e.UniqueId,
            category = e.Category?.Name,
            name = NameOf(e),
            type = type is null ? null : NameOf(type),
        };
    }

    /// <summary>
    /// Finds the target. If both id and unique_id are given they must name the same element:
    /// numeric ids can be reused after a sync, and a silent mismatch would edit the wrong thing.
    /// </summary>
    public static Element? Find(Document doc, IntentTarget? target, out string? error)
    {
        error = null;
        if (target is null) { error = "no target given."; return null; }
        Element? byUnique = null, byId = null;
        if (!string.IsNullOrWhiteSpace(target.UniqueId))
        {
            byUnique = doc.GetElement(target.UniqueId);
            if (byUnique is null) { error = $"no element with unique_id {target.UniqueId} in {doc.Title}."; return null; }
        }
        if (target.Id is > 0)
        {
            byId = doc.GetElement(ToId(target.Id.Value));
            if (byId is null && byUnique is null) { error = $"no element with id {target.Id} in {doc.Title}."; return null; }
        }
        if (byUnique is not null && byId is not null && byUnique.Id != byId.Id)
        {
            error = $"id {target.Id} and unique_id {target.UniqueId} are different elements " +
                    $"({byId.Id.Value} vs {byUnique.Id.Value}). Re-read the element and use its unique_id.";
            return null;
        }
        return byUnique ?? byId;
    }

    /// <summary>A point that moves with the element, in feet: location point, curve start, or bounding-box minimum.</summary>
    public static XYZ? ReferencePoint(Element e) => e.Location switch
    {
        LocationPoint lp => lp.Point,
        LocationCurve lc => lc.Curve.GetEndPoint(0),
        _ => e.get_BoundingBox(null)?.Min,
    };

    public static double[] Mm(XYZ p) =>
        new[] { Round(p.X * UnitNames.MmPerFoot), Round(p.Y * UnitNames.MmPerFoot), Round(p.Z * UnitNames.MmPerFoot) };

    public static object? LocationMm(Element e) => e.Location switch
    {
        LocationPoint lp => new { point_mm = Mm(lp.Point) },
        LocationCurve lc => new { start_mm = Mm(lc.Curve.GetEndPoint(0)), end_mm = Mm(lc.Curve.GetEndPoint(1)) },
        _ => null,
    };

    public static object? BoundingBoxMm(Element e)
    {
        var bb = e.get_BoundingBox(null);
        return bb is null ? null : new { min_mm = Mm(bb.Min), max_mm = Mm(bb.Max) };
    }

    private static double Round(double v) => Math.Round(v, 3);

    /// <summary>
    /// Worksharing state that would make an edit wrong or impossible: owned by someone else,
    /// or the local copy is behind central (editing it would overwrite a newer change).
    /// </summary>
    public static string? WorksharingProblem(Document doc, Element e)
    {
        if (!doc.IsWorkshared) return null;
        var status = WorksharingUtils.GetCheckoutStatus(doc, e.Id, out var owner);
        if (status == CheckoutStatus.OwnedByOtherUser)
            return $"{NameOf(e) ?? e.Id.Value.ToString()} is checked out by {owner}; ask them to synchronise and relinquish it.";
        var updates = WorksharingUtils.GetModelUpdatesStatus(doc, e.Id);
        if (updates == ModelUpdatesStatus.UpdatedInCentral)
            return $"{NameOf(e) ?? e.Id.Value.ToString()} has been changed in the central model since your last sync; synchronise first, then re-read and preview again.";
        if (updates == ModelUpdatesStatus.DeletedInCentral)
            return $"{NameOf(e) ?? e.Id.Value.ToString()} has been deleted in the central model; synchronise first.";
        return null;
    }
}
