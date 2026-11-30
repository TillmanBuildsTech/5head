using System.Text.Json;

namespace FiveHead.State.Client;

internal sealed class CreateMatterRequest
{
    public required string Title { get; init; }
    public required string Owner { get; init; }
    public string? Status { get; init; }
    public string? NextStep { get; init; }
    public string? VectorRef { get; init; }
    public JsonElement? Metadata { get; init; }
}

internal sealed class UpdateMatterRequest
{
    public required long Version { get; init; }
    public required string Agent { get; init; }
    public string? Title { get; init; }
    public string? Status { get; init; }
    public string? Owner { get; init; }
    public string? NextStep { get; init; }
    public string? VectorRef { get; init; }
    public JsonElement? Metadata { get; init; }
}

internal sealed class AppendEventRequest
{
    public required string Agent { get; init; }
    public required string Kind { get; init; }
    public required string Summary { get; init; }
    public JsonElement? Payload { get; init; }
}

internal sealed class ClaimNextRequest
{
    public required string Agent { get; init; }
    public int TtlSeconds { get; init; }
}

internal sealed class ReleaseClaimRequest
{
    public required string Agent { get; init; }
}

internal sealed class MemoryDocumentWriteRequest
{
    public required string Content { get; init; }
    public string? ExpectedHash { get; init; }

    // Recorded in the same server transaction as the document. Its target is ignored; the document name is used.
    public ProvenanceWriteRequest? Provenance { get; init; }
}

public sealed class ProvenanceWriteRequest
{
    public required string Target { get; init; }
    public required string Mode { get; init; }
    public required string SourceKind { get; init; }
    public required string Content { get; init; }
    public string? FactKeys { get; init; }
    public string? ThreadId { get; init; }
    public string? TaskId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public List<ProvenanceRetractionRequest>? Retractions { get; init; }
}

public sealed class ProvenanceRetractionRequest
{
    public required long Id { get; init; }
    public required string Reason { get; init; }
}

internal sealed class ProvenanceReasonRequest
{
    public required string Reason { get; init; }
}

internal sealed class StateErrorBody
{
    public string? Error { get; set; }
    public string? Message { get; set; }
    public StateMatterRef? Matter { get; set; }
}

internal sealed class StateMatterRef
{
    public long? Version { get; set; }
}
