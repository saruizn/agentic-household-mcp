using System.Globalization;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Domain;
using ModelContextProtocol.Protocol;

namespace BuildingBlocks.Mcp;

public sealed record McpToolResponsePayload(
    string ConfirmationAndDiff,
    string DomainBreakdown,
    string WarningsAndSummary,
    IReadOnlyCollection<string>? Warnings = null,
    object? StructuredData = null);

public static class McpResponseFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string FormatSuccessMarkdown(McpToolResponsePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var sb = new StringBuilder();
        sb.AppendLine("### 1. Confirmación y Diff");
        sb.AppendLine(payload.ConfirmationAndDiff.Trim());
        sb.AppendLine();
        sb.AppendLine("### 2. Desglose del Dominio");
        sb.AppendLine(payload.DomainBreakdown.Trim());
        sb.AppendLine();
        sb.AppendLine("### 3. Advertencias y Estado Resumido");

        if (payload.Warnings is { Count: > 0 })
        {
            foreach (var warning in payload.Warnings)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- [ADVERTENCIA] {warning}");
            }
        }
        else
        {
            sb.AppendLine("- Sin advertencias.");
        }

        sb.AppendLine(payload.WarningsAndSummary.Trim());

        if (payload.StructuredData is not null)
        {
            sb.AppendLine();
            sb.AppendLine("```json");
            sb.AppendLine(JsonSerializer.Serialize(payload.StructuredData, JsonOptions));
            sb.AppendLine("```");
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatErrorText(DomainError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.ToFormattedAgentMessage();
    }

    public static CallToolResult ToSuccessCallToolResult(McpToolResponsePayload payload)
    {
        var text = FormatSuccessMarkdown(payload);
        return new CallToolResult
        {
            IsError = false,
            Content =
            [
                new TextContentBlock { Text = text },
            ],
        };
    }

    public static CallToolResult ToErrorCallToolResult(DomainError error)
    {
        var text = FormatErrorText(error);
        return new CallToolResult
        {
            IsError = true,
            Content =
            [
                new TextContentBlock { Text = text },
            ],
        };
    }

    public static CallToolResult FromResult<T>(
        Result<T> result,
        Func<T, McpToolResponsePayload> mapSuccess)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(mapSuccess);

        return result.IsSuccess
            ? ToSuccessCallToolResult(mapSuccess(result.Value))
            : ToErrorCallToolResult(result.Error);
    }

    public static string SerializeResourceJson(object data) =>
        JsonSerializer.Serialize(data, JsonOptions);
}
