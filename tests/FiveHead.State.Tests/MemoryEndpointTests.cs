using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace FiveHead.State.Tests;

// Needs the Postgres fixture (STATE_API_TEST_CONNECTION or localhost:5432 state/state).
[Collection("state-api")]
public sealed class MemoryEndpointTests(StateApiFixture fixture)
{
    private const string Repo = "github.com/tillmanbuildstech/5head";

    [Fact]
    public async Task FirstWrite_CreatesDocumentWithVersionOne()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var response = await PutDocument(client, Repo, "MEMORY", "Uses .NET 10.", expectedHash: null);
        var body = await Read(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, body.GetProperty("version").GetInt64());
        Assert.Equal(MemoryHash("Uses .NET 10."), body.GetProperty("contentHash").GetString());
    }

    [Fact]
    public async Task Update_WithCurrentHash_BumpsVersion()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var first = await Read(await PutDocument(client, Repo, "MEMORY", "v1", null));
        var hash = first.GetProperty("contentHash").GetString();

        var response = await PutDocument(client, Repo, "MEMORY", "v2", hash);
        var body = await Read(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.GetProperty("version").GetInt64());
        Assert.Equal("v2", body.GetProperty("content").GetString());
    }

    [Fact]
    public async Task StaleHash_Returns409WithCurrentDocument()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var first = await Read(await PutDocument(client, Repo, "MEMORY", "v1", null));
        var staleHash = first.GetProperty("contentHash").GetString();
        await PutDocument(client, Repo, "MEMORY", "v2 by another agent", staleHash);

        var response = await PutDocument(client, Repo, "MEMORY", "v2 from a stale reader", staleHash);
        var body = await Read(response);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("hash_mismatch", body.GetProperty("error").GetString());
        Assert.Equal("v2 by another agent", body.GetProperty("document").GetProperty("content").GetString());
        Assert.Equal(2, body.GetProperty("document").GetProperty("version").GetInt64());
    }

    [Fact]
    public async Task ExistingDocument_WithoutHash_Returns409()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        await PutDocument(client, Repo, "MEMORY", "v1", null);

        var response = await PutDocument(client, Repo, "MEMORY", "blind overwrite", expectedHash: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task NewDocument_WithHash_Returns409WithNullDocument()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var response = await PutDocument(client, Repo, "USER", "hi", expectedHash: "not-a-real-hash");
        var body = await Read(response);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("document").ValueKind);
    }

    [Fact]
    public async Task SecretInContent_Returns422AndDoesNotEchoIt()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        const string secret = "AKIAIOSFODNN7EXAMPLE";

        var response = await PutDocument(client, Repo, "MEMORY", $"deploy key {secret}", null);
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.DoesNotContain(secret, raw);
    }

    [Fact]
    public async Task OversizedContent_Returns413()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var response = await PutDocument(client, Repo, "SOUL", new string('x', 1_501), null);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task GlobalNamespace_IsSeparateFromRepos()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        await PutDocument(client, "global", "USER", "prefers short answers", null);

        var repoDocs = await Read(await client.GetAsync($"/memory?repo={Uri.EscapeDataString(Repo)}"));
        var globalDocs = await Read(await client.GetAsync("/memory?repo=global"));

        Assert.Empty(repoDocs.GetProperty("documents").EnumerateArray());
        Assert.Single(globalDocs.GetProperty("documents").EnumerateArray());
    }

    [Fact]
    public async Task Resolve_MapsRemoteToRepoKey()
    {
        using var client = fixture.CreateClient();
        var remote = Uri.EscapeDataString("git@github.com:TillmanBuildsTech/5head.git");

        var body = await Read(await client.GetAsync($"/memory/resolve?remote={remote}"));

        Assert.Equal(Repo, body.GetProperty("repo").GetString());
    }

    [Fact]
    public async Task RequestWithoutToken_Returns401()
    {
        using var client = fixture.CreateClient(authenticate: false);

        var response = await client.GetAsync($"/memory?repo={Uri.EscapeDataString(Repo)}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static Task<HttpResponseMessage> PutDocument(HttpClient client, string repo, string name, string content, string? expectedHash) =>
        client.PutAsJsonAsync(
            $"/memory/document?repo={Uri.EscapeDataString(repo)}&name={name}",
            new { content, expectedHash });

    private static string MemoryHash(string content) => FiveHead.State.Api.Memory.MemoryNames.HashOf(content);

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
}
