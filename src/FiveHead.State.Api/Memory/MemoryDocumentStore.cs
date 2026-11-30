using Npgsql;

namespace FiveHead.State.Api.Memory;

public sealed record MemoryDocument(
    string Repo,
    string Name,
    string Content,
    string ContentHash,
    long Version,
    DateTimeOffset UpdatedAt);

public enum MemoryWriteKind
{
    Ok,
    /// <summary>The expected hash did not match the stored document. Document holds the current state, or null when none exists.</summary>
    HashMismatch,
}

public sealed record MemoryWriteResult(MemoryWriteKind Kind, MemoryDocument? Document, long? ProvenanceId = null);

public sealed class MemoryDocumentStore(NpgsqlDataSource dataSource)
{
    private const string Columns = "repo_key, doc_name, content, content_hash, version, updated_at";

    public async Task<IReadOnlyList<MemoryDocument>> ListAsync(string repo, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM memory_documents WHERE repo_key = $1 ORDER BY doc_name;",
            connection);
        command.Parameters.AddWithValue(repo);
        return await ReadAsync(command, ct);
    }

    public async Task<MemoryDocument?> GetAsync(string repo, string name, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM memory_documents WHERE repo_key = $1 AND doc_name = $2;",
            connection);
        command.Parameters.AddWithValue(repo);
        command.Parameters.AddWithValue(name);
        var rows = await ReadAsync(command, ct);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Writes a document. If it exists, expectedHash must equal the stored hash. If it does not exist,
    /// expectedHash must be null, which creates it. The row is locked for the check and the write, so two
    /// writers cannot both pass the same hash.
    /// </summary>
    public async Task<MemoryWriteResult> PutAsync(
        string repo,
        string name,
        string content,
        string? expectedHash,
        ProvenanceCommit? provenance,
        CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        string? currentHash;
        await using (var lockRow = new NpgsqlCommand(
            "SELECT content_hash FROM memory_documents WHERE repo_key = $1 AND doc_name = $2 FOR UPDATE;",
            connection,
            tx))
        {
            lockRow.Parameters.AddWithValue(repo);
            lockRow.Parameters.AddWithValue(name);
            currentHash = await lockRow.ExecuteScalarAsync(ct) as string;
        }

        if (currentHash != expectedHash)
        {
            await tx.RollbackAsync(ct);
            var current = await GetAsync(repo, name, ct);
            return new MemoryWriteResult(MemoryWriteKind.HashMismatch, current);
        }

        var hash = MemoryNames.HashOf(content);
        MemoryDocument written;
        await using (var upsert = new NpgsqlCommand(
            $"""
            INSERT INTO memory_documents (repo_key, doc_name, content, content_hash, version, updated_at)
            VALUES ($1, $2, $3, $4, 1, now())
            ON CONFLICT (repo_key, doc_name) DO UPDATE
                SET content = EXCLUDED.content,
                    content_hash = EXCLUDED.content_hash,
                    version = memory_documents.version + 1,
                    updated_at = now()
            RETURNING {Columns};
            """,
            connection,
            tx))
        {
            upsert.Parameters.AddWithValue(repo);
            upsert.Parameters.AddWithValue(name);
            upsert.Parameters.AddWithValue(content);
            upsert.Parameters.AddWithValue(hash);
            await using var reader = await upsert.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            written = ReadRow(reader);
        }

        // Same transaction as the document write. A failure here rolls the document back too.
        long? provenanceId = null;
        if (provenance is not null)
        {
            provenanceId = await MemoryProvenanceStore.InsertInTransactionAsync(
                connection, tx, repo, provenance.Row, provenance.Retractions, ct);
        }

        await tx.CommitAsync(ct);
        return new MemoryWriteResult(MemoryWriteKind.Ok, written, provenanceId);
    }

    private static async Task<IReadOnlyList<MemoryDocument>> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var rows = new List<MemoryDocument>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(ReadRow(reader));
        }

        return rows;
    }

    private static MemoryDocument ReadRow(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetInt64(4),
        reader.GetFieldValue<DateTimeOffset>(5));
}
