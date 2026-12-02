using System.Diagnostics;
using FiveHead.Mcp.Host;

namespace FiveHead.Mcp.Tests;

public sealed class RemoteModeTests
{
    [Theory]
    [InlineData(null, MemoryStoreMode.Local)]
    [InlineData("", MemoryStoreMode.Local)]
    [InlineData("local", MemoryStoreMode.Local)]
    [InlineData("remote", MemoryStoreMode.Remote)]
    [InlineData("  REMOTE ", MemoryStoreMode.Remote)]
    public void Resolve_KnownValues(string? value, MemoryStoreMode expected)
    {
        Assert.Equal(expected, MemoryStoreModeParser.Resolve(value));
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("remtoe")]
    public void Resolve_UnknownValue_Throws(string value)
    {
        Assert.Throws<InvalidOperationException>(() => MemoryStoreModeParser.Resolve(value));
    }

    [Fact]
    public void RepoIdentity_ReadsOriginRemoteFromGitCheckout()
    {
        var dir = Path.Combine(Path.GetTempPath(), "5head-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Git(dir, "init", "-q");
            Git(dir, "remote", "add", "origin", "git@github.com:TillmanBuildsTech/5head.git");

            Assert.Equal("github.com/tillmanbuildstech/5head", RepoIdentity.Resolve(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RepoIdentity_NoOriginRemote_ReturnsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), "5head-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Git(dir, "init", "-q");

            Assert.Null(RepoIdentity.Resolve(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Git(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(dir);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
