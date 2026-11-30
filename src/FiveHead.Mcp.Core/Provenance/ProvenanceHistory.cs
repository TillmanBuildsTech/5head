using FiveHead.Mcp.Core.Serialization;

namespace FiveHead.Mcp.Core.Provenance;

/// <summary>
/// Shared rules for reading a fact's history out of a list of provenance rows. Every provenance store
/// uses these, so the local SQLite store and the shared store answer the same way.
/// </summary>
public static class ProvenanceHistory
{
    /// <summary>
    /// Rows that mention the subject and predicate, plus the retraction rows that point at them,
    /// in creation order.
    /// </summary>
    public static IReadOnlyList<ProvenanceRow> ForFact(IEnumerable<ProvenanceRow> rows, string subject, string predicate)
    {
        var all = rows.ToArray();
        var matchingIds = all
            .Where(row => ContainsFact(row, subject, predicate))
            .Select(row => row.Id)
            .ToHashSet();

        return all
            .Where(row => matchingIds.Contains(row.Id) || (row.RetractsId is long retractsId && matchingIds.Contains(retractsId)))
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToArray();
    }

    public static bool ContainsFact(ProvenanceRow row, string subject, string predicate)
    {
        if (string.IsNullOrWhiteSpace(row.FactKeys))
        {
            return false;
        }

        var facts = System.Text.Json.JsonSerializer.Deserialize(row.FactKeys, CoreJsonSerializerContext.Default.FactKeyArray) ?? [];
        return facts.Any(fact =>
            string.Equals(fact.Subject, subject, StringComparison.OrdinalIgnoreCase)
            && string.Equals(fact.Predicate, predicate, StringComparison.OrdinalIgnoreCase));
    }
}
