namespace FiveHead.Mcp.Host;

public enum MemoryStoreMode
{
    /// <summary>Markdown files in the repo's .agent-memory/. The default.</summary>
    Local,

    /// <summary>Memory documents in the shared store, keyed by the repo's git remote.</summary>
    Remote,
}

internal static class MemoryStoreModeParser
{
    public const string Variable = "FIVEHEAD_MEMORY_STORE";

    /// <summary>Unset or blank means local. Any other unknown value is an error, not a silent fallback.</summary>
    public static MemoryStoreMode Resolve(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "local" => MemoryStoreMode.Local,
        "remote" => MemoryStoreMode.Remote,
        _ => throw new InvalidOperationException($"{Variable} must be \"local\" or \"remote\", not \"{value}\".")
    };
}
