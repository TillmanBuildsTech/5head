using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FiveHead.Mcp.Core.Memory;
using FiveHead.Mcp.Core.Storage;
using FiveHead.State.Client;

namespace FiveHead.Mcp.Host;

/// <summary>
/// Keeps memory documents in the shared store instead of local files. Every read remembers the
/// content and hash it saw. The next write sends that hash, so the server rejects the write when
/// another agent changed the document in between. That is the same check the local files get
/// from <c>expectedContentHash</c>, now enforced across machines.
/// </summary>
internal sealed class RemoteMemoryFileStore(StateApiClient api, string repo, string rootPath) : IMemoryFileStore
{
    private readonly ConcurrentDictionary<MemoryFile, Snapshot> _snapshots = new();

    /// <summary>Local root. The write lock is named from it, so same-machine writers still serialize.</summary>
    public string RootPath { get; } = rootPath;

    public async Task<string> ReadAsync(MemoryFile file, CancellationToken ct = default)
    {
        var snapshot = await FetchAsync(file, ct);
        _snapshots[file] = snapshot;
        return snapshot.Content;
    }

    public async Task WriteAsync(MemoryFile file, WriteMode mode, string content, CancellationToken ct = default)
    {
        var basis = await BasisAsync(file, ct);
        var next = MemoryFileStore.ApplyMode(basis.Content, mode, content);
        await PutAsync(file, basis, next, ct);
    }

    public async Task ReplaceAllAsync(MemoryFile file, string content, CancellationToken ct = default)
    {
        var basis = await BasisAsync(file, ct);
        await PutAsync(file, basis, content ?? string.Empty, ct);
    }

    public Task EnsureInitializedAsync(CancellationToken ct = default) => Task.CompletedTask;

    // The snapshot from the most recent read. MemoryService always reads before it writes, so this is
    // the hash it checked the caller's expectation against. Fetch only when nothing was read yet.
    private async Task<Snapshot> BasisAsync(MemoryFile file, CancellationToken ct) =>
        _snapshots.TryGetValue(file, out var known) ? known : await ReadSnapshotAsync(file, ct);

    private async Task<Snapshot> ReadSnapshotAsync(MemoryFile file, CancellationToken ct)
    {
        var snapshot = await FetchAsync(file, ct);
        _snapshots[file] = snapshot;
        return snapshot;
    }

    private async Task<Snapshot> FetchAsync(MemoryFile file, CancellationToken ct)
    {
        var (status, body) = await api.GetMemoryDocumentAsync(repo, MemoryLimits.FileName(file), ct);
        if (status == HttpStatusCode.NotFound)
        {
            return new Snapshot(string.Empty, null);
        }

        if (status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException(RemoteStoreErrors.Message(body, status));
        }

        using var doc = JsonDocument.Parse(body);
        return new Snapshot(
            doc.RootElement.GetProperty("content").GetString() ?? string.Empty,
            doc.RootElement.GetProperty("contentHash").GetString());
    }

    private async Task PutAsync(MemoryFile file, Snapshot basis, string next, CancellationToken ct)
    {
        var limit = MemoryLimits.For(file);
        if (next.Length > limit)
        {
            throw new SizeLimitExceededException(file, next.Length, limit);
        }

        var name = MemoryLimits.FileName(file);
        var (status, body) = await api.PutMemoryDocumentAsync(repo, name, next, basis.Hash, ct);
        switch (status)
        {
            case HttpStatusCode.OK:
                using (var doc = JsonDocument.Parse(body))
                {
                    _snapshots[file] = new Snapshot(next, doc.RootElement.GetProperty("contentHash").GetString());
                }

                return;

            case HttpStatusCode.Conflict:
                throw new StaleWriteException(file, basis.Hash ?? "(absent)", CurrentHash(body) ?? "(absent)");

            case HttpStatusCode.RequestEntityTooLarge:
                throw new SizeLimitExceededException(file, next.Length, limit);

            default:
                throw new InvalidOperationException(RemoteStoreErrors.Message(body, status));
        }
    }

    private static string? CurrentHash(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("document", out var document) && document.ValueKind == JsonValueKind.Object
            && document.TryGetProperty("contentHash", out var hash)
            ? hash.GetString()
            : null;
    }

    private sealed record Snapshot(string Content, string? Hash);
}
