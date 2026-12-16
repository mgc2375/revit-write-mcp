using Autodesk.Revit.DB;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Revit;

/// <summary>An exact reading of one parameter value.</summary>
internal sealed record ParamValue(object? Value, string? Unit, double? Internal, string? Display);

internal static class Params
{
    /// <summary>
    /// Reads a parameter exactly. Numbers are converted from Revit's internal units with
    /// UnitUtils, not taken from the display string, so they are never rounded to the
    /// project's display precision. The display string is kept alongside as evidence.
    /// </summary>
    public static ParamValue Read(Parameter p)
    {
        string? display = null;
        try { display = p.AsValueString(); } catch { /* some parameters have none */ }
        if (!p.HasValue) return new ParamValue(null, null, null, display);

        switch (p.StorageType)
        {
            case StorageType.Double:
            {
                var raw = p.AsDouble();
                var spec = UnitMap.SpecOf(p);
                if (UnitMap.IsMeasurable(spec))
                {
                    try
                    {
                        var (key, unit) = UnitMap.CanonicalFor(p, spec!);
                        var v = Math.Round(UnitUtils.ConvertFromInternalUnits(raw, unit), 9);
                        return new ParamValue(v, key, raw, display);
                    }
                    catch
                    {
                        // No usable display unit: report the exact internal value rather than guess.
                        return new ParamValue(raw, UnitNames.Internal, raw, display);
                    }
                }
                return new ParamValue(raw, UnitNames.None, raw, display);
            }
            case StorageType.Integer:
                return UnitMap.IsYesNo(p)
                    ? new ParamValue(p.AsInteger() != 0, null, null, display)
                    : new ParamValue(p.AsInteger(), null, null, display);
            case StorageType.ElementId:
            {
                // The element it points at, not just a number: ids alone are unreadable and not stable across syncs.
                var id = p.AsElementId();
                var doc = p.Element?.Document;
                var target = doc is null ? (object?)new { id = id.Value } : Refs.Describe(doc, id);
                var shown = id == ElementId.InvalidElementId ? "(none)" : doc is null ? display : Elements.NameOf(doc.GetElement(id)) ?? display;
                return new ParamValue(target, null, null, shown);
            }
            case StorageType.String:
                return new ParamValue(p.AsString(), null, null, display ?? p.AsString());
            default:
                return new ParamValue(null, null, null, display);
        }
    }

    public static object Describe(Parameter p, string scope)
    {
        var v = Read(p);
        var bip = (p.Definition as InternalDefinition)?.BuiltInParameter;
        return new
        {
            name = p.Definition.Name,
            scope,
            storage = p.StorageType.ToString(),
            builtin = bip is { } b && b != BuiltInParameter.INVALID ? b.ToString() : null,
            shared_guid = p.IsShared ? p.GUID.ToString() : null,
            spec = UnitMap.SpecOf(p)?.TypeId,
            read_only = p.IsReadOnly,
            value = v.Value,
            unit = v.Unit,
            @internal = v.Internal,
            display = v.Display,
        };
    }

    /// <summary>
    /// Finds the parameter an intent means, on the instance or the type as asked. A name that
    /// matches more than one parameter is refused (a project parameter and a shared parameter
    /// can share a name), and a name that only exists on the other scope is reported as such,
    /// never silently used.
    /// </summary>
    public static Parameter? Resolve(Document doc, Element element, Intent intent,
        out Element? holder, out string scope, out string? error)
    {
        error = null;
        scope = intent.Scope ?? Scopes.Instance;
        holder = scope == Scopes.Type ? doc.GetElement(element.GetTypeId()) : element;
        if (holder is null)
        {
            error = "the element has no type, so scope 'type' does not apply.";
            return null;
        }

        Parameter? found = null;
        string label;
        if (!string.IsNullOrWhiteSpace(intent.Builtin))
        {
            label = $"builtin {intent.Builtin}";
            if (!Enum.TryParse<BuiltInParameter>(intent.Builtin, ignoreCase: false, out var bip) || bip == BuiltInParameter.INVALID)
            {
                error = $"'{intent.Builtin}' is not a BuiltInParameter name.";
                return null;
            }
            found = holder.get_Parameter(bip);
        }
        else if (!string.IsNullOrWhiteSpace(intent.ParameterGuid))
        {
            label = $"shared parameter {intent.ParameterGuid}";
            found = holder.get_Parameter(Guid.Parse(intent.ParameterGuid));
        }
        else
        {
            label = $"'{intent.Parameter}'";
            var matches = holder.GetParameters(intent.Parameter);
            if (matches.Count > 1)
            {
                var which = string.Join("; ", matches.Select(m =>
                    m.IsShared ? $"shared {m.GUID}" :
                    (m.Definition as InternalDefinition)?.BuiltInParameter is { } b && b != BuiltInParameter.INVALID ? $"builtin {b}" :
                    $"project parameter id {m.Id.Value}"));
                error = $"{matches.Count} parameters are called {label} on this {scope}: {which}. Use parameter_guid or builtin to say which.";
                return null;
            }
            found = matches.FirstOrDefault();
        }

        if (found is null)
        {
            var other = scope == Scopes.Type ? element : doc.GetElement(element.GetTypeId());
            var otherHas = other is not null && !ReferenceEquals(other, holder) && HasParameter(other, intent);
            error = otherHas
                ? $"{label} is not an {scope} parameter here, but the element's {(scope == Scopes.Type ? "instance" : "type")} has it. " +
                  $"Set scope to '{(scope == Scopes.Type ? Scopes.Instance : Scopes.Type)}' if that is what you mean" +
                  (scope == Scopes.Instance ? " (a type edit changes every instance of the type)." : ".")
                : $"{label} was not found on the {scope}.";
            return null;
        }
        return found;
    }

    private static bool HasParameter(Element e, Intent intent)
    {
        if (!string.IsNullOrWhiteSpace(intent.Builtin))
            return Enum.TryParse<BuiltInParameter>(intent.Builtin, out var bip) && e.get_Parameter(bip) is not null;
        if (!string.IsNullOrWhiteSpace(intent.ParameterGuid))
            return e.get_Parameter(Guid.Parse(intent.ParameterGuid)) is not null;
        return e.GetParameters(intent.Parameter).Count > 0;
    }
}
