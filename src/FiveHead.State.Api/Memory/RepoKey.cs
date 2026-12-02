using System.Text.RegularExpressions;

namespace FiveHead.State.Api.Memory;

/// <summary>
/// Turns a git remote into a stable repo key, so the same repo keys identically
/// whether it was cloned over HTTPS, SSH, or the scp-style "git@host:path" form.
/// </summary>
public static partial class RepoKey
{
    /// <returns>A key like "github.com/owner/repo", or null when the remote has no host or path.</returns>
    public static string? FromRemote(string? remote)
    {
        var raw = remote?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        string host;
        string path;
        if (raw.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            host = uri.Host;
            path = uri.AbsolutePath;
        }
        else
        {
            var match = ScpStyle().Match(raw);
            if (!match.Success)
            {
                return null;
            }

            host = match.Groups["host"].Value;
            path = match.Groups["path"].Value;
        }

        path = path.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        path = path.Trim('/');
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(path))
        {
            return null;
        }

        return $"{host}/{path}".ToLowerInvariant();
    }

    // [user@]host:path, where the host part has no slash and the path is not an absolute URL.
    [GeneratedRegex(@"^(?:[^@/\s]+@)?(?<host>[^:/\s]+):(?<path>[^\s]+)$")]
    private static partial Regex ScpStyle();
}
