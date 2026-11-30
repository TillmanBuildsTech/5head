using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FiveHead.Mcp.Core.Provenance;
using FiveHead.Mcp.Core.Storage;
using FiveHead.Mcp.Host;
using FiveHead.State.Client;

namespace FiveHead.Mcp.Tests;

public sealed class RemoteProvenanceStoreTests
{
    private const string Repo = "github.com/tillmanbuildstech/5head";

    [Fact]
    public async Task RecordAndRetract_SendsRowRetractionsAndUtcTimestamp()
    {
        var handler = new ScriptedHandler(_ => Json(HttpStatusCode.Created, """{"id":42}"""));
        var store = Store(handler);
        var row = new ProvenanceRow
        {
            Target = "MEMORY.md",
            Mode = "replace",
            SourceKind = "test-agent",
            Content = "Uses Postgres 16.",
            FactKeys = "[]",
            CreatedAt = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc),
        };

        var id = await store.RecordAndRetractAsync(row, [new FactRetraction(7, "superseded")]);

        var sent = handler.Requests.Single();
        var json = JsonDocument.Parse(sent.Body!).RootElement;
        Assert.Equal(42, id);
        Assert.Equal("MEMORY.md", json.GetProperty("target").GetString());
        Assert.Equal(7, json.GetProperty("retractions")[0].GetProperty("id").GetInt64());
        Assert.Equal("superseded", json.GetProperty("retractions")[0].GetProperty("reason").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-11-30T12:00:00Z"), json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Contains("repo=github.com%2Ftillmanbuildstech%2F5head", sent.Url);
    }

    [Fact]
    public async Task RecordAndRetract_ServerConflict_ThrowsWithTheServerMessage()
    {
        var handler = new ScriptedHandler(_ => Json(HttpStatusCode.Conflict, """{"error":"already_retracted","message":"Fact 7 is already retracted."}"""));
        var store = Store(handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RecordAndRetractAsync(new ProvenanceRow { Target = "MEMORY.md", Mode = "append", SourceKind = "x", Content = "y" }, [new FactRetraction(7, "again")]));

        Assert.Contains("already retracted", error.Message);
    }

    [Fact]
    public async Task ListAsync_ParsesRowsAndFiltersByTarget()
    {
        var handler = new ScriptedHandler(_ => Json(HttpStatusCode.OK, """
            {"rows":[{"id":1,"target":"MEMORY.md","mode":"append","sourceKind":"a","content":"c","factKeys":"[]",
                      "threadId":null,"taskId":null,"createdAt":"2026-11-30T12:00:00Z",
                      "confirmedAt":null,"retractedAt":"2026-11-30T13:00:00Z","retractsId":null}]}
            """));
        var store = Store(handler);

        var rows = await store.ListAsync("MEMORY.md");

        var row = Assert.Single(rows);
        Assert.Equal(1, row.Id);
        Assert.Equal("[]", row.FactKeys);
        Assert.NotNull(row.RetractedAt);
        Assert.Null(row.ConfirmedAt);
        Assert.Contains("target=MEMORY.md", handler.Requests.Single().Url);
    }

    [Fact]
    public async Task GetByIdAsync_NotFound_ReturnsNull()
    {
        var handler = new ScriptedHandler(_ => Json(HttpStatusCode.NotFound, """{"error":"not_found","message":"gone"}"""));
        var store = Store(handler);

        Assert.Null(await store.GetByIdAsync(99));
    }

    [Fact]
    public async Task GetHistoryAsync_FiltersOnSubjectAndPredicate()
    {
        // The app writes FactKey with default PascalCase names, so the fixture must too.
        const string facts = """[{"Subject":"db","Predicate":"engine","Object":"postgres","Scope":"repo"}]""";
        var handler = new ScriptedHandler(_ => Json(HttpStatusCode.OK, $$"""
            {"rows":[
              {"id":1,"target":"MEMORY.md","mode":"append","sourceKind":"a","content":"c","factKeys":{{JsonSerializer.Serialize(facts)}},"createdAt":"2026-11-30T12:00:00Z"},
              {"id":2,"target":"MEMORY.md","mode":"append","sourceKind":"a","content":"other","factKeys":null,"createdAt":"2026-11-30T12:01:00Z"}
            ]}
            """));
        var store = Store(handler);

        var history = await store.GetHistoryAsync("db", "engine");

        Assert.Equal(new long[] { 1 }, history.Select(r => r.Id).ToArray());
    }

    private static RemoteProvenanceStore Store(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://state.test/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        return new RemoteProvenanceStore(new StateApiClient(http, "test-agent"), Repo);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SentRequest(request.Method, request.RequestUri!.ToString(), body));
            return respond(request);
        }
    }

    private sealed record SentRequest(HttpMethod Method, string Url, string? Body);
}
