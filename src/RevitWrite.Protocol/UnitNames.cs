namespace RevitWrite.Protocol;

/// <summary>
/// The unit names an intent may use. The add-in maps each to a Revit unit type and checks
/// it fits the parameter (no setting a length in degrees).
/// </summary>
public static class UnitNames
{
    public const string Internal = "internal";
    public const string None = "none";
    public const string ForgePrefix = "forge:";

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "mm", "cm", "m", "mm2", "m2", "mm3", "m3", "deg", "rad", "percent", None, Internal,
    };

    public static bool IsKnown(string? unit) =>
        unit is not null &&
        (Known.Contains(unit) || (unit.StartsWith(ForgePrefix, StringComparison.Ordinal) && unit.Length > ForgePrefix.Length));

    public const double MmPerFoot = 304.8;
}
