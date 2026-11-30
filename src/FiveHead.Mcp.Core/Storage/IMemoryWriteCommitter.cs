using FiveHead.Mcp.Core.Memory;
using FiveHead.Mcp.Core.Provenance;

namespace FiveHead.Mcp.Core.Storage;

/// <summary>
/// A file store that can record a write and its fact history as one step. When the file store
/// implements this, <see cref="Memory.MemoryService"/> uses it, so a crash cannot leave the file and
/// its facts out of step. Stores without it keep the separate file-then-provenance path with restore.
/// </summary>
public interface IMemoryWriteCommitter
{
    /// <summary>
    /// Applies <paramref name="mode"/> to the file, checks the caller's basis hash, and records
    /// <paramref name="row"/> with its retractions, all or nothing.
    /// </summary>
    Task<MemoryCommitResult> CommitWriteAsync(
        MemoryFile file,
        WriteMode mode,
        string content,
        ProvenanceRow row,
        IReadOnlyList<FactRetraction> retractions,
        CancellationToken ct = default);
}

public sealed record MemoryCommitResult(long ProvenanceId, string ContentHash);
