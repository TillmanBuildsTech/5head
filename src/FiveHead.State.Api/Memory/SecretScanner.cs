using System.Text.RegularExpressions;

namespace FiveHead.State.Api.Memory;

/// <summary>
/// Rejects memory writes that look like credentials. It returns a label only, never the matched text,
/// so the error response cannot leak the secret back to the caller.
/// </summary>
public static partial class SecretScanner
{
    private static readonly (string Label, Regex Pattern)[] Rules =
    [
        ("private key block", PrivateKey()),
        ("AWS access key id", AwsKey()),
        ("GitHub token", GitHubToken()),
        ("Slack token", SlackToken()),
        ("Google API key", GoogleKey()),
        ("API key (sk-)", SkKey()),
        ("password or token assignment", Assignment()),
    ];

    /// <returns>The label of the first rule that matches, or null when the content is clean.</returns>
    public static string? FindSecretKind(string content)
    {
        foreach (var (label, pattern) in Rules)
        {
            if (pattern.IsMatch(content))
            {
                return label;
            }
        }

        return null;
    }

    [GeneratedRegex(@"-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY(?: BLOCK)?-----")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")]
    private static partial Regex AwsKey();

    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{36,}\b")]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\bxox[baprs]-[A-Za-z0-9\-]{10,}")]
    private static partial Regex SlackToken();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{35}\b")]
    private static partial Regex GoogleKey();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{20,}")]
    private static partial Regex SkKey();

    [GeneratedRegex(@"(?i)\b(?:password|passwd|secret|api[_-]?key|access[_-]?token|auth[_-]?token)\b\s*[:=]\s*[""']?[^\s""']{12,}")]
    private static partial Regex Assignment();
}
