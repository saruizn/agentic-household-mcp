using System.Globalization;
using System.Text;

namespace Core.Domain;

public enum MemberStatus
{
    Managed = 0,
    Linked = 1,
    Archived = 2,
}

public enum MemberRole
{
    Member = 0,
    Admin = 1,
}

public static class AliasNormalizer
{
    public static string Normalize(string alias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);

        var trimmed = string.Join(
            ' ',
            alias.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        var decomposed = trimmed.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
