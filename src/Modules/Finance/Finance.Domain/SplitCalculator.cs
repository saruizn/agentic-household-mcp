using BuildingBlocks.Domain;

namespace Finance.Domain;

public sealed record SplitInput(Guid MemberId, decimal? WeightOrExactAmount = null);

public sealed record SplitShare(Guid MemberId, long AmountCents);

public static class SplitCalculator
{
    public static Result<IReadOnlyList<SplitShare>> Calculate(
        long totalCents,
        LineSplitMode splitMode,
        IReadOnlyCollection<SplitInput> participants,
        DefaultSplitRuleType workspaceDefaultMode,
        IReadOnlyDictionary<Guid, decimal> workspaceDefaultWeights,
        IReadOnlyCollection<Guid> activeWorkspaceMemberIds)
    {
        if (totalCents <= 0)
        {
            return DomainError.Validation(
                "El importe de la línea debe ser mayor que 0.",
                suggestedNextStep: "Proporciona un importe positivo con hasta 2 decimales.");
        }

        if (splitMode == LineSplitMode.SharedPool)
        {
            return Result.Success<IReadOnlyList<SplitShare>>([]);
        }

        if (splitMode == LineSplitMode.Default)
        {
            if (workspaceDefaultMode == DefaultSplitRuleType.Weights && workspaceDefaultWeights.Count > 0)
            {
                var weightedParticipants = (participants.Count > 0
                        ? participants.Select(p => p.MemberId)
                        : activeWorkspaceMemberIds)
                    .Distinct()
                    .Select(id => new SplitInput(id, workspaceDefaultWeights.TryGetValue(id, out var w) ? w : 0m))
                    .Where(p => p.WeightOrExactAmount > 0m)
                    .ToList();

                if (weightedParticipants.Count == 0)
                {
                    return DomainError.Conflict(
                        "DEFAULT_WEIGHTS_EMPTY",
                        "No hay participantes activos con peso mayor que 0 en la regla por defecto.",
                        suggestedNextStep: "Configura los pesos con configure_finance_workspace o indica un reparto explícito (EQUAL/WEIGHTS/EXACT).");
                }

                return CalculateByWeights(totalCents, weightedParticipants);
            }

            var equalIds = (participants.Count > 0
                    ? participants.Select(p => p.MemberId)
                    : activeWorkspaceMemberIds)
                .Distinct()
                .ToList();

            return CalculateEqual(totalCents, equalIds);
        }

        if (splitMode == LineSplitMode.Equal)
        {
            var ids = (participants.Count > 0
                    ? participants.Select(p => p.MemberId)
                    : activeWorkspaceMemberIds)
                .Distinct()
                .ToList();

            return CalculateEqual(totalCents, ids);
        }

        if (splitMode == LineSplitMode.Weights)
        {
            return CalculateByWeights(totalCents, participants);
        }

        if (splitMode == LineSplitMode.Exact)
        {
            return CalculateExact(totalCents, participants);
        }

        return DomainError.Validation($"Modo de reparto '{splitMode}' no soportado.");
    }

    public static Result<IReadOnlyList<SplitShare>> CalculateEqual(
        long totalCents,
        IReadOnlyCollection<Guid> memberIds)
    {
        var ordered = memberIds.Distinct().OrderBy(id => id).ToList();
        if (ordered.Count == 0)
        {
            return DomainError.Validation(
                "Debe haber al menos un participante para repartir el gasto.",
                suggestedNextStep: "Indica los participantes o asegúrate de que existan miembros activos en el espacio.");
        }

        var baseShare = totalCents / ordered.Count;
        var remainder = (int)(totalCents % ordered.Count);

        var result = new List<SplitShare>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var cents = baseShare + (i < remainder ? 1 : 0);
            result.Add(new SplitShare(ordered[i], cents));
        }

        return Result.Success<IReadOnlyList<SplitShare>>(result);
    }

    private const decimal MaxWeight = 1_000_000m;

    public static Result<IReadOnlyList<SplitShare>> CalculateByWeights(
        long totalCents,
        IReadOnlyCollection<SplitInput> participants)
    {
        if (participants.Any(p => p.WeightOrExactAmount is < 0m))
        {
            return DomainError.Validation(
                "Los pesos de reparto no pueden ser negativos.",
                suggestedNextStep: "Proporciona pesos mayores o iguales a 0 para cada participante (ej. 60 y 40).");
        }

        if (participants.Any(p => p.WeightOrExactAmount is > MaxWeight))
        {
            return DomainError.Validation(
                $"Cada peso de reparto debe ser menor o igual que {MaxWeight}.",
                suggestedNextStep: "Usa pesos proporcionales razonables (ej. 60 y 40, o ingresos mensuales).");
        }

        var grouped = participants
            .GroupBy(p => p.MemberId)
            .Select(g => new { MemberId = g.Key, Weight = g.Sum(x => x.WeightOrExactAmount ?? 0m) })
            .Where(x => x.Weight > 0m)
            .ToList();

        if (grouped.Count == 0)
        {
            return DomainError.Validation(
                "En modo WEIGHTS debe haber al menos un participante con peso mayor que 0.",
                suggestedNextStep: "Proporciona pesos positivos por participante (ej. 60 y 40).");
        }

        var totalWeight = grouped.Sum(x => x.Weight);
        var entries = grouped
            .Select(x =>
            {
                var exact = totalCents * x.Weight / totalWeight;
                var floored = (long)Math.Floor(exact);
                var fraction = exact - floored;
                return (x.MemberId, Floored: floored, Fraction: fraction);
            })
            .ToList();

        var allocated = entries.Sum(e => e.Floored);
        var remainder = (int)(totalCents - allocated);

        var remainderOrder = entries
            .OrderByDescending(e => e.Fraction)
            .ThenBy(e => e.MemberId)
            .Take(remainder)
            .Select(e => e.MemberId)
            .ToHashSet();

        var result = entries
            .OrderBy(e => e.MemberId)
            .Select(e => new SplitShare(
                e.MemberId,
                e.Floored + (remainderOrder.Contains(e.MemberId) ? 1 : 0)))
            .ToList();

        return Result.Success<IReadOnlyList<SplitShare>>(result);
    }

    public static Result<IReadOnlyList<SplitShare>> CalculateExact(
        long totalCents,
        IReadOnlyCollection<SplitInput> participants)
    {
        if (participants.Count == 0)
        {
            return DomainError.Validation(
                "En modo EXACT debes especificar el importe exacto de cada participante.",
                suggestedNextStep: "Indica memberId y amount para cada participante.");
        }

        var shares = new List<SplitShare>(participants.Count);
        foreach (var p in participants)
        {
            if (!p.WeightOrExactAmount.HasValue || p.WeightOrExactAmount.Value <= 0m || !MoneyMath.HasValidScale(p.WeightOrExactAmount.Value))
            {
                return DomainError.Validation(
                    $"Importe exacto inválido para el miembro '{p.MemberId}'.",
                    suggestedNextStep: "Cada importe exacto debe ser positivo con hasta 2 decimales.");
            }

            shares.Add(new SplitShare(p.MemberId, MoneyMath.ToCents(p.WeightOrExactAmount.Value)));
        }

        var merged = shares
            .GroupBy(s => s.MemberId)
            .OrderBy(g => g.Key)
            .Select(g => new SplitShare(g.Key, g.Sum(x => x.AmountCents)))
            .ToList();

        var sum = merged.Sum(x => x.AmountCents);
        if (sum != totalCents)
        {
            return DomainError.Conflict(
                "EXPENSE_AMOUNT_MISMATCH",
                $"La suma de importes exactos ({MoneyMath.FromCents(sum):0.00}) no coincide con el importe de la línea ({MoneyMath.FromCents(totalCents):0.00}).",
                currentContext: $"LineAmount={MoneyMath.FromCents(totalCents):0.00}, ExactSum={MoneyMath.FromCents(sum):0.00}",
                suggestedNextStep: "Ajusta los importes exactos para que sumen exactamente el importe de la línea.");
        }

        return Result.Success<IReadOnlyList<SplitShare>>(merged);
    }
}
