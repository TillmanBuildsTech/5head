using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FiveHead.State.Api.Memory;

/// <summary>
/// Validation for repo keys and document names, plus the content hash used for optimistic writes.
/// Size limits match the local 5head memory files.
/// </summary>
public static partial class MemoryNames
{
    public const string GlobalRepo = "global";

    private static readonly IReadOnlyDictionary<string, int> Limits = new Dictionary<string, int>
    {
        ["SOUL"] = 1_500,
        ["MEMORY"] = 2_200,
        ["USER"] = 1_375,
    };

    public static bool TryNormalizeRepo(string? raw, out string repo)
    {
        repo = string.Empty;
        var candidate = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        if (candidate == GlobalRepo)
        {
            repo = GlobalRepo;
            return true;
        }

        if (!RepoKeyPattern().IsMatch(candidate))
        {
            return false;
        }

        repo = candidate;
        return true;
    }

    public static bool TryNormalizeDocument(string? raw, out string name)
    {
        name = string.Empty;
        var candidate = raw?.Trim().ToUpperInvariant() ?? string.Empty;
        if (candidate.EndsWith(".MD", StringComparison.Ordinal))
        {
            candidate = candidate[..^3];
        }

        if (!Limits.ContainsKey(candidate))
        {
            return false;
        }

        name = candidate;
        return true;
    }

    public static int LimitFor(string name) => Limits[name];

    public static IEnumerable<string> DocumentNames => Limits.Keys;

    public static string HashOf(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    // owner/repo style: at least two path segments after the optional leading repo key,
    // lowercase letters, digits, dots, dashes, underscores.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9.\-]*(/[a-z0-9._\-]+)+$")]
    private static partial Regex RepoKeyPattern();
}
