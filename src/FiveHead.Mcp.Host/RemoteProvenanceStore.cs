using System.Net;
using System.Text.Json;
using FiveHead.Mcp.Core.Provenance;
using FiveHead.Mcp.Core.Storage;
using FiveHead.State.Client;

namespace FiveHead.Mcp.Host;

/// <summary>
/// Fact history in the shared store, so every agent in the repo sees the same facts and the same
/// contradiction checks. Same semantics as <see cref="SqliteProvenanceStore"/>: a write and its
/// retractions are one server transaction, and a missing or already-retracted fact is an error.
/// </summary>
internal sealed class RemoteProvenanceStore(StateApiClient api, string repo) : IProvenanceStore
{
    public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<long> RecordAsync(ProvenanceRow row, CancellationToken ct = default) =>
        RecordAndRetractAsync(row, [], ct);

    public async Task<long> RecordAndRetractAsync(
        ProvenanceRow row,
        IReadOnlyList<FactRetraction> retractions,
        CancellationToken ct = default)
    {
        var request = new ProvenanceWriteRequest
        {
            Target = row.Target,
            Mode = row.Mode,
            SourceKind = row.SourceKind,
            Content = row.Content,
            FactKeys = row.FactKeys,
            ThreadId = row.ThreadId,
            TaskId = row.TaskId,
            // The server reads this as a timestamp, so it must carry an explicit UTC offset.
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc)),
            Retractions = retractions
                .Select(retraction => new ProvenanceRetractionRequest { Id = retraction.Id, Reason = retraction.Reason })
                .ToList(),
        };

        var (status, body) = await api.CreateProvenanceAsync(repo, request, ct);
        RemoteStoreErrors.EnsureSuccess(status, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    public async Task ConfirmAsync(long id, CancellationToken ct = default)
    {
        var (status, body) = await api.ConfirmProvenanceAsync(repo, id, ct);
        RemoteStoreErrors.EnsureSuccess(status, body);
    }

    public async Task RetractAsync(long id, string reason, CancellationToken ct = default)
    {
        var (status, body) = await api.RetractProvenanceAsync(repo, id, reason, ct);
        RemoteStoreErrors.EnsureSuccess(status, body);
    }

    public async Task<ProvenanceRow?> GetByIdAsync(long id, CancellationToken ct = default)
    {
        var (status, body) = await api.GetProvenanceAsync(repo, id, ct);
        if (status == HttpStatusCode.NotFound)
        {
            return null;
        }

        RemoteStoreErrors.EnsureSuccess(status, body);
        using var doc = JsonDocument.Parse(body);
        return ParseRow(doc.RootElement);
    }

    public async Task<IReadOnlyList<ProvenanceRow>> GetHistoryAsync(string subject, string predicate, CancellationToken ct = default) =>
        ProvenanceHistory.ForFact(await ListAsync(null, ct), subject, predicate);

    public async Task<IReadOnlyList<ProvenanceRow>> ListAsync(string? targetFile = null, CancellationToken ct = default)
    {
        var (status, body) = await api.ListProvenanceAsync(repo, targetFile, ct);
        RemoteStoreErrors.EnsureSuccess(status, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("rows").EnumerateArray().Select(ParseRow).ToArray();
    }

    private static ProvenanceRow ParseRow(JsonElement row) => new()
    {
        Id = row.GetProperty("id").GetInt64(),
        Target = row.GetProperty("target").GetString() ?? string.Empty,
        Mode = row.GetProperty("mode").GetString() ?? string.Empty,
        SourceKind = row.GetProperty("sourceKind").GetString() ?? string.Empty,
        Content = row.GetProperty("content").GetString() ?? string.Empty,
        FactKeys = OptionalString(row, "factKeys"),
        ThreadId = OptionalString(row, "threadId"),
        TaskId = OptionalString(row, "taskId"),
        CreatedAt = row.GetProperty("createdAt").GetDateTimeOffset().UtcDateTime,
        ConfirmedAt = OptionalTime(row, "confirmedAt"),
        RetractedAt = OptionalTime(row, "retractedAt"),
        RetractsId = row.TryGetProperty("retractsId", out var retracts) && retracts.ValueKind == JsonValueKind.Number
            ? retracts.GetInt64()
            : null,
    };

    private static string? OptionalString(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTime? OptionalTime(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetDateTimeOffset().UtcDateTime
            : null;
}
