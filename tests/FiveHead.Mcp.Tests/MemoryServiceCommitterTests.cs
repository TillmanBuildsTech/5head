using FiveHead.Mcp.Core.Memory;
using FiveHead.Mcp.Core.Provenance;
using FiveHead.Mcp.Core.Storage;

namespace FiveHead.Mcp.Tests;

// MemoryService should use a file store's atomic commit when it has one, and never make the separate
// file write and provenance calls. Fakes only: no disk, no network.
public sealed class MemoryServiceCommitterTests
{
    [Fact]
    public async Task WhenFileStoreCommits_MemoryServiceMakesOneCallAndSkipsSeparateWrites()
    {
        var files = new CommittingFileStore(Path.Combine(Path.GetTempPath(), "5head-commit-" + Guid.NewGuid().ToString("N")));
        var provenance = new FailingProvenanceStore();
        var service = new MemoryService(files, provenance);

        var result = await service.WriteMemoryAsync(MemoryFile.Memory, WriteMode.Append, "- language: Rust", "test");

        Assert.Equal(1, files.CommitCalls);
        Assert.Equal(0, files.PlainWriteCalls);
        Assert.Equal(77, result.ProvenanceId);
        Assert.Equal("committed-hash", result.ContentHash);
        Assert.Equal("MEMORY.md", files.LastCommitRow?.Target);
    }

    private sealed class CommittingFileStore(string root) : IMemoryWriteCommitter, IMemoryFileStore
    {
        public int CommitCalls { get; private set; }
        public int PlainWriteCalls { get; private set; }
        public ProvenanceRow? LastCommitRow { get; private set; }

        public string RootPath { get; } = root;

        public Task<string> ReadAsync(MemoryFile file, CancellationToken ct = default) => Task.FromResult(string.Empty);

        public Task WriteAsync(MemoryFile file, WriteMode mode, string content, CancellationToken ct = default)
        {
            PlainWriteCalls++;
            return Task.CompletedTask;
        }

        public Task ReplaceAllAsync(MemoryFile file, string content, CancellationToken ct = default)
        {
            PlainWriteCalls++;
            return Task.CompletedTask;
        }

        public Task EnsureInitializedAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<MemoryCommitResult> CommitWriteAsync(
            MemoryFile file,
            WriteMode mode,
            string content,
            ProvenanceRow row,
            IReadOnlyList<FactRetraction> retractions,
            CancellationToken ct = default)
        {
            CommitCalls++;
            LastCommitRow = row;
            return Task.FromResult(new MemoryCommitResult(77, "committed-hash"));
        }
    }

    // Any call except the reads MemoryService makes before writing is a test failure.
    private sealed class FailingProvenanceStore : IProvenanceStore
    {
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ProvenanceRow>> ListAsync(string? targetFile = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProvenanceRow>>([]);

        public Task<long> RecordAsync(ProvenanceRow row, CancellationToken ct = default) => throw Unexpected();
        public Task<long> RecordAndRetractAsync(ProvenanceRow row, IReadOnlyList<FactRetraction> retractions, CancellationToken ct = default) => throw Unexpected();
        public Task ConfirmAsync(long id, CancellationToken ct = default) => throw Unexpected();
        public Task RetractAsync(long id, string reason, CancellationToken ct = default) => throw Unexpected();
        public Task<ProvenanceRow?> GetByIdAsync(long id, CancellationToken ct = default) => throw Unexpected();
        public Task<IReadOnlyList<ProvenanceRow>> GetHistoryAsync(string subject, string predicate, CancellationToken ct = default) => throw Unexpected();

        private static InvalidOperationException Unexpected() =>
            new("The separate provenance path must not run when the file store commits atomically.");
    }
}
