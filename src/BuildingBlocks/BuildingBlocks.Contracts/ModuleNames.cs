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

public sealed record ModuleDescriptor(
    string Name,
    string UriScheme,
    string Description,
    string? EntryResourceUriTemplate,
    bool IsAlwaysEnabled = false);

public static class ModuleCatalog
{
    public static IReadOnlyList<ModuleDescriptor> All { get; } =
    [
        new(
            ModuleNames.Core,
            "core",
            "Espacios de convivencia, identidad, miembros, roles, invitaciones y notas compartidas.",
            "core://workspaces/{workspaceId}",
            IsAlwaysEnabled: true),
        new(
            ModuleNames.Finance,
            "finance",
            "Gastos compartidos, cuenta común (SHARED_POOL), balances netos, deudas simplificadas, liquidaciones y recurrentes.",
            "finance://workspaces/{workspaceId}/summary"),
        new(
            ModuleNames.Pantry,
            "pantry",
            "Despensa cualitativa (HIGH/LOW/OUT/UNCLEAR), lista de la compra, caducidades y compras en curso.",
            "pantry://workspaces/{workspaceId}/inventory"),
    ];

    public static ModuleDescriptor? FindByName(string? moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName))
        {
            return null;
        }

        var normalized = ModuleNames.Normalize(moduleName);
        return All.FirstOrDefault(m => string.Equals(m.Name, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static ModuleDescriptor? FindByScheme(string? uriScheme)
    {
        if (string.IsNullOrWhiteSpace(uriScheme))
        {
            return null;
        }

        var normalized = uriScheme.Trim();
        return All.FirstOrDefault(m => string.Equals(m.UriScheme, normalized, StringComparison.OrdinalIgnoreCase));
    }
}
