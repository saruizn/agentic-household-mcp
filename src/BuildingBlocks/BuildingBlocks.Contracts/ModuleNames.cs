namespace BuildingBlocks.Contracts;

public static class ModuleNames
{
    public const string Core = "CORE";
    public const string Finance = "FINANCE";
    public const string Pantry = "PANTRY";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Core,
        Finance,
        Pantry,
    };

    public static string Normalize(string moduleName) =>
        moduleName.Trim().ToUpperInvariant();
}
