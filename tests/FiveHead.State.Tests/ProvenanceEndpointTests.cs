using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace FiveHead.State.Tests;

// Needs the Postgres fixture, like the other state tests.
[Collection("state-api")]
public sealed class ProvenanceEndpointTests(StateApiFixture fixture)
{
    private const string Repo = "github.com/tillmanbuildstech/5head";

    [Fact]
    public async Task Create_RecordsAFactAndListsIt()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var created = await Create(client, Repo, "MEMORY.md", "append", "Uses Postgres 16.", factKeys: "[{\"subject\":\"db\",\"predicate\":\"engine\",\"object\":\"postgres\",\"scope\":\"repo\"}]");
        var rows = await List(client, Repo, target: null);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Single(rows);
        Assert.Equal("Uses Postgres 16.", rows[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task List_FiltersByFileAndAcceptsShortNames()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        await Create(client, Repo, "MEMORY.md", "append", "a");
        await Create(client, Repo, "USER.md", "append", "b");

        var memoryOnly = await List(client, Repo, target: "memory");

        Assert.Single(memoryOnly);
        Assert.Equal("MEMORY.md", memoryOnly[0].GetProperty("target").GetString());
    }

    [Fact]
    public async Task CreateWithRetraction_MarksOldFactAndWritesRetractionRowAtomically()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var first = await Create(client, Repo, "MEMORY.md", "append", "old");
        var oldId = (await Read(first)).GetProperty("id").GetInt64();

        var second = await Create(client, Repo, "MEMORY.md", "replace", "new", retractions: [new { id = oldId, reason = "superseded" }]);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        var rows = await List(client, Repo, target: null);
        var old = rows.Single(r => r.GetProperty("id").GetInt64() == oldId);
        Assert.Equal(JsonValueKind.String, old.GetProperty("retractedAt").ValueKind);
        var retraction = rows.Single(r => r.GetProperty("mode").GetString() == "retract");
        Assert.Equal(oldId, retraction.GetProperty("retractsId").GetInt64());
        Assert.Equal("superseded", retraction.GetProperty("content").GetString());
    }

    [Fact]
    public async Task CreateWithMissingRetraction_WritesNothing()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var response = await Create(client, Repo, "MEMORY.md", "append", "new", retractions: [new { id = 999_999L, reason = "gone" }]);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await List(client, Repo, target: null));
    }

    [Fact]
    public async Task CreateWithAlreadyRetractedFact_Returns409AndWritesNothing()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var oldId = (await Read(await Create(client, Repo, "MEMORY.md", "append", "old"))).GetProperty("id").GetInt64();
        await client.PostAsJsonAsync($"/memory/provenance/retract?repo={Uri.EscapeDataString(Repo)}&id={oldId}", new { reason = "first" });
        var before = (await List(client, Repo, target: null)).Count;

        var response = await Create(client, Repo, "MEMORY.md", "append", "new", retractions: [new { id = oldId, reason = "again" }]);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(before, (await List(client, Repo, target: null)).Count);
    }

    [Fact]
    public async Task Retract_TwiceReturns409()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var id = (await Read(await Create(client, Repo, "MEMORY.md", "append", "fact"))).GetProperty("id").GetInt64();
        var url = $"/memory/provenance/retract?repo={Uri.EscapeDataString(Repo)}&id={id}";

        var first = await client.PostAsJsonAsync(url, new { reason = "stale" });
        var second = await client.PostAsJsonAsync(url, new { reason = "stale" });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Confirm_SetsConfirmedAt()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var id = (await Read(await Create(client, Repo, "MEMORY.md", "append", "fact"))).GetProperty("id").GetInt64();

        var response = await client.PostAsync($"/memory/provenance/confirm?repo={Uri.EscapeDataString(Repo)}&id={id}", null);
        var item = await client.GetAsync($"/memory/provenance/item?repo={Uri.EscapeDataString(Repo)}&id={id}");
        var body = await Read(item);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonValueKind.String, body.GetProperty("confirmedAt").ValueKind);
    }

    [Fact]
    public async Task OtherRepo_CannotSeeOrRetractAFact()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();
        var id = (await Read(await Create(client, Repo, "MEMORY.md", "append", "private"))).GetProperty("id").GetInt64();
        const string other = "github.com/someone/else";

        var seen = await client.GetAsync($"/memory/provenance/item?repo={Uri.EscapeDataString(other)}&id={id}");
        var retracted = await client.PostAsJsonAsync($"/memory/provenance/retract?repo={Uri.EscapeDataString(other)}&id={id}", new { reason = "x" });

        Assert.Equal(HttpStatusCode.NotFound, seen.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, retracted.StatusCode);
        Assert.Empty(await List(client, other, target: null));
    }

    [Fact]
    public async Task Create_UnknownMode_Returns400()
    {
        await fixture.ResetAsync();
        using var client = fixture.CreateClient();

        var response = await Create(client, Repo, "MEMORY.md", "overwrite", "x");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static Task<HttpResponseMessage> Create(
        HttpClient client,
        string repo,
        string target,
        string mode,
        string content,
        string? factKeys = null,
        object[]? retractions = null) =>
        client.PostAsJsonAsync(
            $"/memory/provenance?repo={Uri.EscapeDataString(repo)}",
            new
            {
                target,
                mode,
                sourceKind = "test",
                content,
                factKeys,
                createdAt = DateTimeOffset.UtcNow.ToString("O"),
                retractions = retractions ?? [],
            });

    private static async Task<List<JsonElement>> List(HttpClient client, string repo, string? target)
    {
        var url = $"/memory/provenance?repo={Uri.EscapeDataString(repo)}" + (target is null ? "" : "&target=" + target);
        var body = await Read(await client.GetAsync(url));
        return body.GetProperty("rows").EnumerateArray().Select(r => r.Clone()).ToList();
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
}
