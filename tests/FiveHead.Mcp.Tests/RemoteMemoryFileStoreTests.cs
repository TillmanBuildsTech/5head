using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FiveHead.Mcp.Core.Memory;
using FiveHead.Mcp.Core.Storage;
using FiveHead.Mcp.Host;
using FiveHead.State.Client;

namespace FiveHead.Mcp.Tests;

public sealed class RemoteMemoryFileStoreTests
{
    private const string Repo = "github.com/tillmanbuildstech/5head";
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string HashC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Fact]
    public async Task Read_MissingDocument_ReturnsEmpty_AndWriteCreatesWithoutHash()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.NotFound, """{"error":"not_found","message":"none"}""")
            : Json(HttpStatusCode.OK, Document("fact", HashA)));
        var store = Store(handler);

        Assert.Equal(string.Empty, await store.ReadAsync(MemoryFile.Memory));
        await store.WriteAsync(MemoryFile.Memory, WriteMode.Append, "fact");

        var put = handler.Requests.Single(r => r.Method == HttpMethod.Put);
        Assert.DoesNotContain("expectedHash", put.Body);
        Assert.Contains("memory/document?repo=github.com%2Ftillmanbuildstech%2F5head&name=MEMORY.md", put.Url);
    }

    [Fact]
    public async Task Write_SendsHashFromTheLastRead()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, Document("old", HashA))
            : Json(HttpStatusCode.OK, Document("new", HashB)));
        var store = Store(handler);

        await store.ReadAsync(MemoryFile.Memory);
        await store.WriteAsync(MemoryFile.Memory, WriteMode.Replace, "new");

        var put = handler.Requests.Single(r => r.Method == HttpMethod.Put);
        Assert.Equal(HashA, JsonDocument.Parse(put.Body!).RootElement.GetProperty("expectedHash").GetString());
    }

    [Fact]
    public async Task Rollback_UsesTheHashFromTheWriteItJustMade()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, Document("old", HashA))
            : Json(HttpStatusCode.OK, Document("x", HashB)));
        var store = Store(handler);

        await store.ReadAsync(MemoryFile.Memory);
        await store.WriteAsync(MemoryFile.Memory, WriteMode.Replace, "new");
        await store.ReplaceAllAsync(MemoryFile.Memory, "old");

        var puts = handler.Requests.Where(r => r.Method == HttpMethod.Put).ToList();
        Assert.Equal(2, puts.Count);
        Assert.Equal(HashB, JsonDocument.Parse(puts[1].Body!).RootElement.GetProperty("expectedHash").GetString());
    }

    [Fact]
    public async Task ServerHashMismatch_ThrowsStaleWriteWithTheCurrentHash()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, Document("old", HashA))
            : Json(HttpStatusCode.Conflict,
                "{\"error\":\"hash_mismatch\",\"message\":\"changed\",\"document\":{\"contentHash\":\"" + HashC + "\"}}"));
        var store = Store(handler);

        await store.ReadAsync(MemoryFile.Memory);
        var error = await Assert.ThrowsAsync<StaleWriteException>(() =>
            store.WriteAsync(MemoryFile.Memory, WriteMode.Replace, "new"));

        Assert.Equal(HashA, error.ExpectedHash);
        Assert.Equal(HashC, error.ActualHash);
    }

    [Fact]
    public async Task OversizedWrite_IsRejectedLocallyWithoutSending()
    {
        var handler = new ScriptedHandler(_ => Json(HttpStatusCode.OK, Document("", HashA)));
        var store = Store(handler);

        await store.ReadAsync(MemoryFile.Soul);
        var sentBefore = handler.Requests.Count;
        await Assert.ThrowsAsync<SizeLimitExceededException>(() =>
            store.WriteAsync(MemoryFile.Soul, WriteMode.Replace, new string('x', MemoryLimits.Soul + 1)));

        Assert.Equal(sentBefore, handler.Requests.Count);
    }

    [Fact]
    public async Task SecretRejectedByServer_SurfacesTheServerMessage()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, Document("", HashA))
            : Json(HttpStatusCode.UnprocessableEntity, """{"error":"secret_detected","message":"Content looks like it contains a GitHub token."}"""));
        var store = Store(handler);

        await store.ReadAsync(MemoryFile.Memory);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.WriteAsync(MemoryFile.Memory, WriteMode.Append, "token"));

        Assert.Contains("GitHub token", error.Message);
    }

    [Fact]
    public async Task CommitWrite_SendsDocumentAndFactInOneRequest()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, Document("old", HashA))
            : Json(HttpStatusCode.OK, "{\"content\":\"new\",\"contentHash\":\"" + HashB + "\",\"provenanceId\":5}"));
        var store = Store(handler);
        var row = new FiveHead.Mcp.Core.Provenance.ProvenanceRow
        {
            Target = "MEMORY.md",
            Mode = "replace",
            SourceKind = "test-agent",
            Content = "new",
            CreatedAt = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc),
        };

        await store.ReadAsync(MemoryFile.Memory);
        var result = await store.CommitWriteAsync(MemoryFile.Memory, WriteMode.Replace, "new", row, [new FactRetraction(3, "superseded")]);

        var put = handler.Requests.Single(r => r.Method == HttpMethod.Put);
        var json = JsonDocument.Parse(put.Body!).RootElement;
        Assert.Equal(5, result.ProvenanceId);
        Assert.Equal(HashB, result.ContentHash);
        Assert.Equal(HashA, json.GetProperty("expectedHash").GetString());
        Assert.Equal("replace", json.GetProperty("provenance").GetProperty("mode").GetString());
        Assert.Equal(3, json.GetProperty("provenance").GetProperty("retractions")[0].GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task CommitWrite_AlreadyRetracted_IsAnErrorNotAStaleWrite()
    {
        var handler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, Document("old", HashA))
            : Json(HttpStatusCode.Conflict, """{"error":"already_retracted","message":"Fact 3 is already retracted."}"""));
        var store = Store(handler);
        var row = new FiveHead.Mcp.Core.Provenance.ProvenanceRow { Target = "MEMORY.md", Mode = "append", SourceKind = "x", Content = "y", CreatedAt = DateTime.UtcNow };

        await store.ReadAsync(MemoryFile.Memory);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CommitWriteAsync(MemoryFile.Memory, WriteMode.Append, "y", row, [new FactRetraction(3, "again")]));

        Assert.Contains("already retracted", error.Message);
    }

    private static RemoteMemoryFileStore Store(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://state.test/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        return new RemoteMemoryFileStore(new StateApiClient(http, "test-agent"), Repo, Path.GetTempPath());
    }

    private static string Document(string content, string hash) =>
        JsonSerializer.Serialize(new { repo = Repo, name = "MEMORY", content, contentHash = hash, version = 1, updatedAt = DateTimeOffset.UnixEpoch });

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
