using ApiRepoKey = FiveHead.State.Api.Memory.RepoKey;
using ClientRepoKey = FiveHead.State.Client.RepoKey;

namespace FiveHead.State.Tests;

// The server and the client each normalize remotes. If they disagree, a repo writes under one key
// and reads under another, so this pins them to the same answers.
public sealed class RepoKeyParityTests
{
    [Theory]
    [InlineData("https://github.com/TillmanBuildsTech/5head.git")]
    [InlineData("https://github.com/TillmanBuildsTech/5head")]
    [InlineData("git@github.com:TillmanBuildsTech/5head.git")]
    [InlineData("ssh://git@github.com/TillmanBuildsTech/5head.git")]
    [InlineData("https://gitlab.example.com/team/sub/project.git/")]
    [InlineData("not a remote")]
    [InlineData("https://")]
    [InlineData("")]
    [InlineData(null)]
    public void ClientAndServerAgreeOnEveryRemoteForm(string? remote)
    {
        Assert.Equal(ApiRepoKey.FromRemote(remote), ClientRepoKey.FromRemote(remote));
    }
}
