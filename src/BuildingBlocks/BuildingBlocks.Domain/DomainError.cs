namespace BuildingBlocks.Domain;

public sealed record DomainError(
    string Code,
    string Message,
    string? CurrentContext = null,
    string? SuggestedNextStep = null)
{
    public static readonly DomainError None = new(string.Empty, string.Empty);

    public static DomainError Validation(
        string message,
        string? currentContext = null,
        string? suggestedNextStep = null) =>
        new("VALIDATION_ERROR", message, currentContext, suggestedNextStep);

    public static DomainError Unauthorized(
        string message = "Autenticación requerida.",
        string? suggestedNextStep = "Proporciona un token JWT Bearer válido en la cabecera Authorization.") =>
        new("UNAUTHORIZED", message, null, suggestedNextStep);

    public static DomainError Forbidden(
        string message,
        string? currentContext = null,
        string? suggestedNextStep = null) =>
        new("FORBIDDEN", message, currentContext, suggestedNextStep);

    public static DomainError NotFound(
        string code,
        string message,
        string? currentContext = null,
        string? suggestedNextStep = null) =>
        new(code, message, currentContext, suggestedNextStep);

    public static DomainError Conflict(
        string code,
        string message,
        string? currentContext = null,
        string? suggestedNextStep = null) =>
        new(code, message, currentContext, suggestedNextStep);

    public string ToFormattedAgentMessage()
    {
        var lines = new List<string>
        {
            $"[{Code}] {Message}",
        };

        if (!string.IsNullOrWhiteSpace(CurrentContext))
        {
            lines.Add($"Contexto actual: {CurrentContext}");
        }

        if (!string.IsNullOrWhiteSpace(SuggestedNextStep))
        {
            lines.Add($"Siguiente paso sugerido: {SuggestedNextStep}");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
