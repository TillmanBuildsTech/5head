using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace FiveHead.State.Tests;

// A document write that carries a provenance object commits both in one transaction.
// Needs the Postgres fixture.
[Collection("state-api")]
public sealed class MemoryAtomicCommitTests(StateApiFixture fixture)
{
    private const string Repo = "github.com/tillmanbuildstech/5head";

    [Fact]
    public async Task PutWithProvenance_WritesDocumentAndFactTogether()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var response = await Put(client, "fact one", expectedHash: null, provenance: Provenance(retractions: []));
        var body = await Read(response);
        var fact = await client.GetAsync($"/memory/provenance/item?repo={Uri.EscapeDataString(Repo)}&id={body.GetProperty("provenanceId").GetInt64()}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, fact.StatusCode);
        Assert.Equal("MEMORY.md", (await Read(fact)).GetProperty("target").GetString());
    }

    [Fact]
    public async Task PutWithMissingRetraction_RollsBackTheDocument()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var first = await Read(await Put(client, "v1", expectedHash: null, provenance: null));
        var hash = first.GetProperty("contentHash").GetString();

        var response = await Put(client, "v2", expectedHash: hash, provenance: Provenance(retractions: [new { id = 999_999L, reason = "gone" }]));
        var current = await Read(await client.GetAsync($"/memory/document?repo={Uri.EscapeDataString(Repo)}&name=MEMORY"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("v1", current.GetProperty("content").GetString());
        Assert.Equal(1, current.GetProperty("version").GetInt64());
    }

    [Fact]
    public async Task PutWithAlreadyRetractedFact_RollsBackTheDocument()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var first = await Read(await Put(client, "v1", null, Provenance(retractions: [])));
        var factId = first.GetProperty("provenanceId").GetInt64();
        await client.PostAsJsonAsync($"/memory/provenance/retract?repo={Uri.EscapeDataString(Repo)}&id={factId}", new { reason = "first" });
        var hash = first.GetProperty("contentHash").GetString();

        var response = await Put(client, "v2", hash, Provenance(retractions: [new { id = factId, reason = "again" }]));
        var current = await Read(await client.GetAsync($"/memory/document?repo={Uri.EscapeDataString(Repo)}&name=MEMORY"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("already_retracted", (await Read(response)).GetProperty("error").GetString());
        Assert.Equal("v1", current.GetProperty("content").GetString());
        Assert.Equal(1, current.GetProperty("version").GetInt64());
    }

    private static Task<HttpResponseMessage> Put(HttpClient client, string content, string? expectedHash, object? provenance) =>
        client.PutAsJsonAsync(
            $"/memory/document?repo={Uri.EscapeDataString(Repo)}&name=MEMORY",
            new { content, expectedHash, provenance });

    private static object Provenance(object[] retractions) => new
    {
        mode = "append",
        sourceKind = "test",
        content = "fact",
        createdAt = DateTimeOffset.UtcNow.ToString("O"),
        retractions,
    };

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
}
