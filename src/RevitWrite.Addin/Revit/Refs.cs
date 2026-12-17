using Autodesk.Revit.DB;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Revit;

/// <summary>
/// Turns an ElementRef from a batch into an element of the model. Ids and unique_ids are
/// looked up directly; names are matched exactly (case-sensitive) and must match one
/// element only. A reference that resolves to the wrong kind of element is refused.
/// </summary>
internal static class Refs
{
    /// <summary>A short, stable description of an element another element points at.</summary>
    public static object? Describe(Document doc, ElementId id)
    {
        if (id == ElementId.InvalidElementId) return null;
        var e = doc.GetElement(id);
        if (e is null) return new { id = id.Value };
        return new
        {
            id = id.Value,
            unique_id = e.UniqueId,
            name = Elements.NameOf(e),
            category = e.Category?.Name,
            family = (e as ElementType)?.FamilyName,
        };
    }

    public static string Show(Document doc, ElementId id)
    {
        if (id == ElementId.InvalidElementId) return "(none)";
        var e = doc.GetElement(id);
        return e is null ? $"[{id.Value}]" : $"'{Elements.NameOf(e)}' [{id.Value}]";
    }

    // ------------------------------------------------------------------ element-valued parameters

    /// <summary>
    /// What an element-valued parameter points at, when that can be told from the parameter
    /// itself: a material spec, or a builtin whose name says level, material or phase.
    /// </summary>
    public static string? KindOf(Parameter p)
    {
        try
        {
            if (p.Definition.GetDataType() == SpecTypeId.Reference.Material) return ElementKinds.Material;
        }
        catch { /* no data type */ }
        if ((p.Definition as InternalDefinition)?.BuiltInParameter is { } b && b != BuiltInParameter.INVALID)
        {
            var n = b.ToString();
            if (n.Contains("MATERIAL")) return ElementKinds.Material;
            if (n.Contains("PHASE")) return ElementKinds.Phase;
            if (n.Contains("LEVEL")) return ElementKinds.Level;
        }
        return null;
    }

    private static Type ClassOf(string kind) => kind switch
    {
        ElementKinds.Level => typeof(Level),
        ElementKinds.Material => typeof(Material),
        ElementKinds.Phase => typeof(Phase),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The element id an element-valued parameter should be set to (InvalidElementId for none).</summary>
    public static bool ForParameter(Document doc, Parameter p, ElementRef r, out ElementId id, out string? error)
    {
        id = ElementId.InvalidElementId;
        error = null;
        if (r.None == true) return true;

        var inferred = KindOf(p);
        if (r.Kind is not null && inferred is not null && r.Kind != inferred)
        {
            error = $"'{p.Definition.Name}' points at a {inferred}, but kind says {r.Kind}.";
            return false;
        }
        var kind = inferred ?? r.Kind;

        Element? e;
        if (!string.IsNullOrWhiteSpace(r.Name))
        {
            if (kind is null)
            {
                error = $"Can't tell from '{p.Definition.Name}' what kind of element it points at, so a name can't be looked up. " +
                        $"Add kind ({string.Join(", ", ElementKinds.All)}) or give the element's unique_id.";
                return false;
            }
            e = ByName(doc, ClassOf(kind), r.Name, kind, out error);
        }
        else e = ById(doc, r, out error);
        if (e is null) return false;

        if (kind is not null && !ClassOf(kind).IsInstanceOfType(e))
        {
            error = $"{r} is a {e.Category?.Name ?? e.GetType().Name} ('{Elements.NameOf(e)}'), not a {kind}; " +
                    $"'{p.Definition.Name}' needs a {kind}.";
            return false;
        }
        id = e.Id;
        return true;
    }

    // ------------------------------------------------------------------ types

    /// <summary>A type the element can change to: one of element.GetValidTypes().</summary>
    public static ElementType? TypeFor(Document doc, Element element, ElementRef r, out string? error)
    {
        var valid = element.GetValidTypes().Select(doc.GetElement).OfType<ElementType>().ToList();
        if (valid.Count == 0)
        {
            error = $"Revit offers no other types for this {element.Category?.Name ?? "element"}.";
            return null;
        }
        ElementType? t;
        if (!string.IsNullOrWhiteSpace(r.Name))
        {
            t = PickType(valid, r, out error);
            if (t is null && error is null)
            {
                var near = valid.Where(v => string.Equals(Elements.NameOf(v), r.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(v => $"'{v.FamilyName}: {Elements.NameOf(v)}'").ToList();
                error = $"no type {r} that this element can change to" +
                        (near.Count > 0 ? $" (names differ only in case: {string.Join(", ", near)})." : ". get_element lists the valid types.");
            }
            return t;
        }
        var e = ById(doc, r, out error);
        if (e is null) return null;
        t = valid.FirstOrDefault(v => v.Id == e.Id);
        if (t is null)
            error = $"{r} ('{Elements.NameOf(e)}', {e.Category?.Name}) is not a type this element can change to. get_element lists the valid types.";
        return t;
    }

    /// <summary>Does the element's current type match the ref? (The guard for change_type.)</summary>
    public static bool TypeMatches(Element type, ElementRef r)
    {
        if (!string.IsNullOrWhiteSpace(r.UniqueId)) return type.UniqueId == r.UniqueId;
        if (r.Id is not null) return type.Id.Value == r.Id;
        return Elements.NameOf(type) == r.Name &&
               (r.Family is null || (type as ElementType)?.FamilyName == r.Family);
    }

    /// <summary>A loadable family type (FamilySymbol) to place.</summary>
    public static FamilySymbol? Symbol(Document doc, ElementRef r, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(r.Name))
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<ElementType>().ToList();
            var t = PickType(all, r, out error);
            if (t is null && error is null)
                error = $"no loaded family type {r}. Load the family first, or check the name with find_elements (types: true).";
            return t as FamilySymbol;
        }
        var e = ById(doc, r, out error);
        if (e is null) return null;
        if (e is FamilySymbol fs) return fs;
        error = $"{r} is '{Elements.NameOf(e)}' ({e.GetType().Name}), not a loadable family type. " +
                "place_family places loadable families (doors, windows, furniture, columns...); system families such as walls are not placed this way.";
        return null;
    }

    private static ElementType? PickType(IEnumerable<ElementType> candidates, ElementRef r, out string? error)
    {
        error = null;
        var matches = candidates.Where(t => Elements.NameOf(t) == r.Name && (r.Family is null || t.FamilyName == r.Family)).ToList();
        if (matches.Count > 1)
        {
            error = $"{matches.Count} types are called '{r.Name}': " +
                    string.Join(", ", matches.Select(m => $"'{m.FamilyName}: {Elements.NameOf(m)}' (unique_id {m.UniqueId})")) +
                    ". Add family, or use unique_id.";
            return null;
        }
        return matches.FirstOrDefault();
    }

    // ------------------------------------------------------------------ levels and hosts

    public static Level? Level(Document doc, ElementRef r, out string? error)
    {
        var e = !string.IsNullOrWhiteSpace(r.Name)
            ? ByName(doc, typeof(Level), r.Name, "level", out error)
            : ById(doc, r, out error);
        if (e is null) return null;
        if (e is Level l) return l;
        error = $"{r} is '{Elements.NameOf(e)}' ({e.Category?.Name ?? e.GetType().Name}), not a level.";
        return null;
    }

    public static Element? ById(Document doc, ElementRef r, out string? error)
    {
        var e = Elements.Find(doc, new IntentTarget { UniqueId = r.UniqueId, Id = r.Id }, out error);
        return e;
    }

    private static Element? ByName(Document doc, Type cls, string name, string kind, out string? error)
    {
        error = null;
        var all = new FilteredElementCollector(doc).OfClass(cls).ToElements();
        var matches = all.Where(e => Elements.NameOf(e) == name).ToList();
        if (matches.Count == 1) return matches[0];
        if (matches.Count > 1)
        {
            error = $"{matches.Count} {kind}s are called '{name}'; use unique_id: " +
                    string.Join(", ", matches.Select(m => m.UniqueId));
            return null;
        }
        var near = all.Where(e => string.Equals(Elements.NameOf(e), name, StringComparison.OrdinalIgnoreCase))
            .Select(e => $"'{Elements.NameOf(e)}'").ToList();
        error = $"no {kind} called '{name}' (names are matched exactly)" +
                (near.Count > 0 ? $"; did you mean {string.Join(" or ", near)}?" : ".");
        return null;
    }
}
