using System.ComponentModel;
using System.Diagnostics;
using FiveHead.State.Client;

namespace FiveHead.Mcp.Host;

/// <summary>Finds the repo key for a working tree from its git origin remote.</summary>
internal static class RepoIdentity
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(5);

    /// <returns>The repo key, or null when the directory is not a git checkout with an origin remote.</returns>
    public static string? Resolve(string workingDirectory)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("git")
                {
                    ArgumentList = { "-C", workingDirectory, "config", "--get", "remote.origin.url" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            process.Start();
            var stdout = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(GitTimeout))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return process.ExitCode == 0 ? RepoKey.FromRemote(stdout) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // git is not installed, or the process could not start.
            return null;
        }
    }
}
