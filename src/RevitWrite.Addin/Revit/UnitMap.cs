using Autodesk.Revit.DB;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Revit;

/// <summary>Maps the intent unit names to Revit units, and converts exactly.</summary>
internal static class UnitMap
{
    public static ForgeTypeId? FromKey(string key)
    {
        if (key.StartsWith(UnitNames.ForgePrefix, StringComparison.Ordinal))
            return new ForgeTypeId(key[UnitNames.ForgePrefix.Length..]);
        return key switch
        {
            "mm" => UnitTypeId.Millimeters,
            "cm" => UnitTypeId.Centimeters,
            "m" => UnitTypeId.Meters,
            "mm2" => UnitTypeId.SquareMillimeters,
            "m2" => UnitTypeId.SquareMeters,
            "mm3" => UnitTypeId.CubicMillimeters,
            "m3" => UnitTypeId.CubicMeters,
            "deg" => UnitTypeId.Degrees,
            "rad" => UnitTypeId.Radians,
            "percent" => UnitTypeId.Percentage,
            _ => null,
        };
    }

    /// <summary>Type ids carry a version suffix ("...:length-2.0.0"); compare without it.</summary>
    public static bool Same(ForgeTypeId? a, ForgeTypeId? b) =>
        a is not null && b is not null && BaseId(a.TypeId) == BaseId(b.TypeId);

    private static string BaseId(string typeId)
    {
        var dash = typeId.LastIndexOf('-');
        return dash > 0 && dash + 1 < typeId.Length && char.IsDigit(typeId[dash + 1]) ? typeId[..dash] : typeId;
    }

    public static ForgeTypeId? SpecOf(Parameter p)
    {
        try { return p.Definition.GetDataType(); } catch { return null; }
    }

    public static bool IsMeasurable(ForgeTypeId? spec)
    {
        if (spec is null || string.IsNullOrEmpty(spec.TypeId)) return false;
        try { return UnitUtils.IsMeasurableSpec(spec); } catch { return false; }
    }

    public static bool IsYesNo(Parameter p) => Same(SpecOf(p), SpecTypeId.Boolean.YesNo);

    /// <summary>
    /// The unit values of this kind are reported in: millimetres, m², m³ and degrees for the
    /// common kinds (fixed, so numbers never depend on a project's display settings), otherwise
    /// the parameter's own display unit.
    /// </summary>
    public static (string Key, ForgeTypeId Unit) CanonicalFor(Parameter p, ForgeTypeId spec)
    {
        if (Same(spec, SpecTypeId.Length)) return ("mm", UnitTypeId.Millimeters);
        if (Same(spec, SpecTypeId.Area)) return ("m2", UnitTypeId.SquareMeters);
        if (Same(spec, SpecTypeId.Volume)) return ("m3", UnitTypeId.CubicMeters);
        if (Same(spec, SpecTypeId.Angle)) return ("deg", UnitTypeId.Degrees);
        var display = p.GetUnitTypeId();
        return (UnitNames.ForgePrefix + display.TypeId, display);
    }

    public static string SpecLabel(ForgeTypeId? spec)
    {
        if (spec is null || string.IsNullOrEmpty(spec.TypeId)) return "unitless";
        try { return LabelUtils.GetLabelForSpec(spec); } catch { return spec.TypeId; }
    }

    /// <summary>Converts a number in the given unit to Revit internal units, checking the unit fits.</summary>
    public static double ToInternal(double value, string unitKey, ForgeTypeId? spec, out string? error)
    {
        error = null;
        if (unitKey == UnitNames.Internal) return value;
        if (!IsMeasurable(spec))
        {
            if (unitKey == UnitNames.None) return value;
            error = $"the parameter is {SpecLabel(spec)} (no units), so unit must be 'none', not '{unitKey}'.";
            return double.NaN;
        }
        if (unitKey == UnitNames.None)
        {
            error = $"the parameter is a {SpecLabel(spec)}; give a unit (e.g. mm, m2, deg).";
            return double.NaN;
        }
        var unit = FromKey(unitKey);
        if (unit is null) { error = $"unknown unit '{unitKey}'."; return double.NaN; }
        bool fits;
        try { fits = UnitUtils.IsValidUnit(spec!, unit); } catch { fits = false; }
        if (!fits)
        {
            error = $"'{unitKey}' is not a unit for a {SpecLabel(spec)} parameter.";
            return double.NaN;
        }
        return UnitUtils.ConvertToInternalUnits(value, unit);
    }
}
