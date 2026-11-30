using Npgsql;

namespace FiveHead.State.Api.Memory;

public sealed record ProvenanceEntry(
    long Id,
    string Target,
    string Mode,
    string SourceKind,
    string Content,
    string? FactKeys,
    string? ThreadId,
    string? TaskId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? RetractedAt,
    long? RetractsId);

/// <summary>A new write row. Its target is a canonical file name such as MEMORY.md.</summary>
public sealed record ProvenanceInsert(
    string Target,
    string Mode,
    string SourceKind,
    string Content,
    string? FactKeys,
    string? ThreadId,
    string? TaskId,
    DateTimeOffset CreatedAt);

public sealed record ProvenanceRetraction(long Id, string Reason);

/// <summary>A write row and the retractions it applies, recorded in the same transaction as a document write.</summary>
public sealed record ProvenanceCommit(ProvenanceInsert Row, IReadOnlyList<ProvenanceRetraction> Retractions);

public sealed class ProvenanceNotFoundException(long id) : Exception($"Fact {id} does not exist.");

public sealed class ProvenanceAlreadyRetractedException(long id) : Exception($"Fact {id} is already retracted.");

public sealed class MemoryProvenanceStore(NpgsqlDataSource dataSource)
{
    private const string Columns =
        "id, target, mode, source_kind, content, fact_keys, thread_id, task_id, created_at, confirmed_at, retracted_at, retracts_id";

    public async Task<IReadOnlyList<ProvenanceEntry>> ListAsync(string repo, string? target, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM memory_provenance
            WHERE repo_key = $1 AND ($2::text IS NULL OR target = $2)
            ORDER BY created_at, id;
            """,
            connection);
        command.Parameters.AddWithValue(repo);
        command.Parameters.AddWithValue((object?)target ?? DBNull.Value);
        return await ReadAsync(command, ct);
    }

    public async Task<ProvenanceEntry?> GetAsync(string repo, long id, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM memory_provenance WHERE repo_key = $1 AND id = $2;",
            connection);
        command.Parameters.AddWithValue(repo);
        command.Parameters.AddWithValue(id);
        var rows = await ReadAsync(command, ct);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Inserts the write row and applies the retractions in one transaction. A missing or already
    /// retracted fact throws and nothing is written.
    /// </summary>
    public async Task<long> InsertAndRetractAsync(
        string repo,
        ProvenanceInsert row,
        IReadOnlyList<ProvenanceRetraction> retractions,
        CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var id = await InsertInTransactionAsync(connection, tx, repo, row, retractions, ct);
        await tx.CommitAsync(ct);
        return id;
    }

    /// <summary>
    /// Inserts a write row and applies its retractions on an open transaction. The caller commits.
    /// The document store uses this so a document and its fact history land together.
    /// </summary>
    internal static async Task<long> InsertInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        string repo,
        ProvenanceInsert row,
        IReadOnlyList<ProvenanceRetraction> retractions,
        CancellationToken ct)
    {
        long id;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO memory_provenance (repo_key, target, mode, source_kind, content, fact_keys, thread_id, task_id, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            RETURNING id;
            """,
            connection,
            tx))
        {
            insert.Parameters.AddWithValue(repo);
            insert.Parameters.AddWithValue(row.Target);
            insert.Parameters.AddWithValue(row.Mode);
            insert.Parameters.AddWithValue(row.SourceKind);
            insert.Parameters.AddWithValue(row.Content);
            insert.Parameters.AddWithValue((object?)row.FactKeys ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)row.ThreadId ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)row.TaskId ?? DBNull.Value);
            insert.Parameters.AddWithValue(row.CreatedAt);
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }

        foreach (var retraction in retractions)
        {
            await RetractInTransactionAsync(connection, tx, repo, retraction.Id, retraction.Reason, row.CreatedAt, ct);
        }

        return id;
    }

    public async Task ConfirmAsync(string repo, long id, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var entry = await LockAsync(connection, tx, repo, id, ct);
        if (entry is null)
        {
            throw new ProvenanceNotFoundException(id);
        }

        if (entry.ConfirmedAt is null)
        {
            await using var update = new NpgsqlCommand(
                "UPDATE memory_provenance SET confirmed_at = now() WHERE repo_key = $1 AND id = $2;",
                connection,
                tx);
            update.Parameters.AddWithValue(repo);
            update.Parameters.AddWithValue(id);
            await update.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task RetractAsync(string repo, long id, string reason, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await RetractInTransactionAsync(connection, tx, repo, id, reason, DateTimeOffset.UtcNow, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task RetractInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        string repo,
        long id,
        string reason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var entry = await LockAsync(connection, tx, repo, id, ct)
            ?? throw new ProvenanceNotFoundException(id);
        if (entry.RetractedAt is not null)
        {
            throw new ProvenanceAlreadyRetractedException(id);
        }

        await using (var mark = new NpgsqlCommand(
            "UPDATE memory_provenance SET retracted_at = $3 WHERE repo_key = $1 AND id = $2;",
            connection,
            tx))
        {
            mark.Parameters.AddWithValue(repo);
            mark.Parameters.AddWithValue(id);
            mark.Parameters.AddWithValue(now);
            await mark.ExecuteNonQueryAsync(ct);
        }

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO memory_provenance (repo_key, target, mode, source_kind, content, created_at, retracts_id)
            VALUES ($1, $2, 'retract', 'system', $3, $4, $5);
            """,
            connection,
            tx);
        insert.Parameters.AddWithValue(repo);
        insert.Parameters.AddWithValue(entry.Target);
        insert.Parameters.AddWithValue(reason);
        insert.Parameters.AddWithValue(now);
        insert.Parameters.AddWithValue(id);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task<ProvenanceEntry?> LockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        string repo,
        long id,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM memory_provenance WHERE repo_key = $1 AND id = $2 FOR UPDATE;",
            connection,
            tx);
        command.Parameters.AddWithValue(repo);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadRow(reader) : null;
    }

    private static async Task<IReadOnlyList<ProvenanceEntry>> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var rows = new List<ProvenanceEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(ReadRow(reader));
        }

        return rows;
    }

    private static ProvenanceEntry ReadRow(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
        reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        reader.IsDBNull(11) ? null : reader.GetInt64(11));
}
