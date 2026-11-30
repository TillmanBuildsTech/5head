using FiveHead.State.Api.Memory;

namespace FiveHead.State.Tests;

// Pure helpers. No database, so these run without the state-api fixture.
public sealed class MemoryHelpersTests
{
    [Theory]
    [InlineData("https://github.com/TillmanBuildsTech/5head.git", "github.com/tillmanbuildstech/5head")]
    [InlineData("https://github.com/TillmanBuildsTech/5head", "github.com/tillmanbuildstech/5head")]
    [InlineData("git@github.com:TillmanBuildsTech/5head.git", "github.com/tillmanbuildstech/5head")]
    [InlineData("ssh://git@github.com/TillmanBuildsTech/5head.git", "github.com/tillmanbuildstech/5head")]
    [InlineData("  git@github.com:TillmanBuildsTech/5head  ", "github.com/tillmanbuildstech/5head")]
    [InlineData("https://gitlab.example.com/team/sub/project.git/", "gitlab.example.com/team/sub/project")]
    public void RepoKey_SameRepoFromAnyRemoteForm_NormalizesToOneKey(string remote, string expected)
    {
        Assert.Equal(expected, RepoKey.FromRemote(remote));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a remote")]
    [InlineData("https://")]
    public void RepoKey_UnusableRemote_ReturnsNull(string? remote)
    {
        Assert.Null(RepoKey.FromRemote(remote));
    }

    [Theory]
    [InlineData("github.com/owner/repo", true)]
    [InlineData("global", true)]
    [InlineData("GitHub.com/Owner/Repo", true)]
    [InlineData("github.com", false)]
    [InlineData("github.com/owner/repo;drop", false)]
    [InlineData("../etc/passwd", false)]
    [InlineData("", false)]
    public void TryNormalizeRepo_AcceptsOnlyKnownShapes(string raw, bool accepted)
    {
        Assert.Equal(accepted, MemoryNames.TryNormalizeRepo(raw, out _));
    }

    [Theory]
    [InlineData("MEMORY", "MEMORY")]
    [InlineData("memory.md", "MEMORY")]
    [InlineData(" soul ", "SOUL")]
    [InlineData("USER.MD", "USER")]
    public void TryNormalizeDocument_MapsToCanonicalName(string raw, string expected)
    {
        Assert.True(MemoryNames.TryNormalizeDocument(raw, out var name));
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData("README")]
    [InlineData("MEMORY.txt")]
    [InlineData("")]
    public void TryNormalizeDocument_RejectsUnknownNames(string raw)
    {
        Assert.False(MemoryNames.TryNormalizeDocument(raw, out _));
    }

    [Fact]
    public void Limits_MatchLocalMemoryFiles()
    {
        Assert.Equal(1_500, MemoryNames.LimitFor("SOUL"));
        Assert.Equal(2_200, MemoryNames.LimitFor("MEMORY"));
        Assert.Equal(1_375, MemoryNames.LimitFor("USER"));
    }

    [Fact]
    public void HashOf_IsStableLowercaseSha256Hex()
    {
        var hash = MemoryNames.HashOf("hello");
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", hash);
    }

    [Theory]
    [InlineData("key is AKIAIOSFODNN7EXAMPLE here", "AWS access key id")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789", "GitHub token")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMII", "private key block")]
    [InlineData("api_key = sk-ant-api03-abcdefghijklmnopqrstu", "API key (sk-)")]
    [InlineData("password: correct-horse-battery", "password or token assignment")]
    public void SecretScanner_FlagsCredentialShapes(string content, string label)
    {
        Assert.Equal(label, SecretScanner.FindSecretKind(content));
    }

    [Theory]
    [InlineData("Use the Postgres 16 container. Tests need a local database.")]
    [InlineData("The password field is required on the login form.")]
    [InlineData("")]
    public void SecretScanner_LeavesOrdinaryNotesAlone(string content)
    {
        Assert.Null(SecretScanner.FindSecretKind(content));
    }
}
