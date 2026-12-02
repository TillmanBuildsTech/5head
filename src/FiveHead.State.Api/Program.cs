using System.Reflection;
using System.Text.Json;
using FiveHead.State.Api;
using FiveHead.State.Api.Memory;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var databaseUrl = builder.Configuration["STATE_DATABASE_URL"];
var authToken = builder.Configuration["STATE_AUTH_TOKEN"];
if (string.IsNullOrWhiteSpace(databaseUrl))
{
    throw new InvalidOperationException("STATE_DATABASE_URL is required.");
}

if (string.IsNullOrWhiteSpace(authToken) || authToken.Length < 8)
{
    throw new InvalidOperationException("STATE_AUTH_TOKEN is required and must be at least 8 characters.");
}

var claimTtl = int.TryParse(builder.Configuration["STATE_CLAIM_TTL_SECONDS"], out var configuredTtl)
    ? Math.Clamp(configuredTtl, 1, 86_400)
    : 300;
var adminEnabled = AdminGate.IsEnabled(builder.Configuration);
var adminToken = adminEnabled ? AdminGate.ResolveToken(builder.Configuration, authToken) : string.Empty;

builder.Services.AddOpenApi();
builder.Services.AddSingleton(NpgsqlDataSource.Create(ConnectionStrings.ToNpgsql(databaseUrl)));
builder.Services.AddSingleton<MatterRepository>();
builder.Services.AddSingleton<MemoryDocumentStore>();
builder.Services.AddSingleton<MemoryProvenanceStore>();

var app = builder.Build();
await MigrationRunner.ApplyAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapOpenApi();
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (path.StartsWithSegments("/health") || path.StartsWithSegments("/openapi"))
    {
        await next();
        return;
    }

    if (path.StartsWithSegments("/admin"))
    {
        if (!adminEnabled)
        {
            await ApiResults.NotFoundBody().ExecuteAsync(context);
            return;
        }

        if (string.Equals(path.Value, "/admin/", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.Path = "/admin";
        }

        context.Response.OnStarting(static state =>
        {
            var response = ((HttpContext)state!).Response;
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Frame-Options"] = "DENY";
            response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
            response.Headers["Cache-Control"] = "no-store";
            return Task.CompletedTask;
        }, context);

        if (AdminGate.IsAnonymous(path, context.Request.Method) || AdminGate.IsAuthorized(context, adminToken))
        {
            await next();
            return;
        }

        await ApiResults.Unauthorized().ExecuteAsync(context);
        return;
    }

    if (!BearerToken.Matches(PresentedBearer(context), authToken))
    {
        await ApiResults.Unauthorized().ExecuteAsync(context);
        return;
    }

    await next();
});

app.MapGet("/health", async (MatterRepository store, CancellationToken ct) =>
{
    var version = GetAppVersion();
    var ok = await store.PingAsync(ct);
    return ok
        ? Results.Ok(new { status = "ok", version = version, claimTtlSeconds = claimTtl })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
})
.WithName("health")
.WithTags("ops")
.WithSummary("Liveness and database ping. Unauthenticated.");

app.MapGet("/matters", async (string? status, string? owner, int? limit, MatterRepository store, CancellationToken ct) =>
{
    var rows = await store.ListAsync(status, owner, Math.Clamp(limit ?? 100, 1, 200), ct);
    return Results.Ok(rows.Select(row => row.ToResponse()));
})
.WithName("list_matters")
.WithTags("matters");

app.MapPost("/matters", async (HttpRequest request, MatterRepository store, CancellationToken ct) =>
{
    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!TryRequiredString(body.Value, "title", out var title)
        || !TryRequiredString(body.Value, "owner", out var owner))
    {
        return Results.BadRequest(new { error = "bad_request", message = "title and owner are required." });
    }

    var status = TryOptionalString(body.Value, "status", out var parsedStatus) && !string.IsNullOrWhiteSpace(parsedStatus)
        ? parsedStatus!
        : "open";
    TryOptionalString(body.Value, "nextStep", out var nextStep);
    var metadata = TryMetadata(body.Value, "metadata", out var metadataJson, out var metadataError);
    if (!metadata)
    {
        return Results.BadRequest(new { error = "bad_request", message = metadataError });
    }

    TryOptionalString(body.Value, "vectorRef", out var vectorRef);
    var matter = await store.CreateAsync(Guid.NewGuid(), title!, owner!, status, EmptyToNull(nextStep), metadataJson ?? "{}", EmptyToNull(vectorRef), ct);
    return Results.Created($"/matters/{matter.Id}", matter.ToResponse());
})
.WithName("create_matter")
.WithTags("matters");

app.MapGet("/matters/{id:guid}", async (Guid id, MatterRepository store, CancellationToken ct) =>
{
    var matter = await store.GetAsync(id, ct);
    if (matter is null)
    {
        return Results.NotFound(new { error = "not_found", message = $"Matter {id} does not exist." });
    }

    var events = await store.ListEventsAsync(id, ct);
    return Results.Ok(matter.ToResponse(events));
})
.WithName("get_matter")
.WithTags("matters");

app.MapPatch("/matters/{id:guid}", async (Guid id, HttpRequest request, MatterRepository store, CancellationToken ct) =>
{
    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!body.Value.TryGetProperty("version", out var versionElement) || !versionElement.TryGetInt64(out var version))
    {
        return Results.BadRequest(new { error = "bad_request", message = "version is required." });
    }

    if (!TryRequiredString(body.Value, "agent", out var agent))
    {
        return Results.BadRequest(new { error = "bad_request", message = "agent is required." });
    }

    var hasTitle = body.Value.TryGetProperty("title", out var titleElement);
    var hasStatus = body.Value.TryGetProperty("status", out var statusElement);
    var hasOwner = body.Value.TryGetProperty("owner", out var ownerElement);
    var hasNext = body.Value.TryGetProperty("nextStep", out var nextElement);
    var hasVector = body.Value.TryGetProperty("vectorRef", out var vectorElement);
    var hasMetadata = body.Value.TryGetProperty("metadata", out _);
    string? metadataJson = null;
    if (hasMetadata && !TryMetadata(body.Value, "metadata", out metadataJson, out var metadataError))
    {
        return Results.BadRequest(new { error = "bad_request", message = metadataError });
    }

    if (hasTitle && string.IsNullOrWhiteSpace(Text(titleElement)))
    {
        return Results.BadRequest(new { error = "bad_request", message = "title cannot be empty." });
    }

    if (hasStatus && string.IsNullOrWhiteSpace(Text(statusElement)))
    {
        return Results.BadRequest(new { error = "bad_request", message = "status cannot be empty." });
    }

    if (hasOwner && string.IsNullOrWhiteSpace(Text(ownerElement)))
    {
        return Results.BadRequest(new { error = "bad_request", message = "owner cannot be empty." });
    }

    var result = await store.UpdateAsync(id, new MatterPatch(
        version,
        agent!,
        hasTitle,
        Text(titleElement),
        hasStatus,
        Text(statusElement),
        hasOwner,
        Text(ownerElement),
        hasNext,
        EmptyToNull(Text(nextElement)),
        hasMetadata,
        metadataJson,
        hasVector,
        EmptyToNull(Text(vectorElement))), ct);
    return ApiResults.From(result);
})
.WithName("update_matter")
.WithTags("matters")
.WithSummary("Version-checked update. Only the owner may change status or owner. Conflict is HTTP 409 with the current row.");

app.MapPost("/matters/{id:guid}/events", async (Guid id, HttpRequest request, MatterRepository store, CancellationToken ct) =>
{
    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!TryRequiredString(body.Value, "agent", out var agent)
        || !TryRequiredString(body.Value, "kind", out var kind)
        || !TryRequiredString(body.Value, "summary", out var summary))
    {
        return Results.BadRequest(new { error = "bad_request", message = "agent, kind, and summary are required." });
    }

    var payload = "{}";
    if (body.Value.TryGetProperty("payload", out _))
    {
        if (!TryMetadata(body.Value, "payload", out var parsed, out var error))
        {
            return Results.BadRequest(new { error = "bad_request", message = error });
        }

        payload = parsed ?? "{}";
    }

    var created = await store.AppendEventAsync(id, agent!, kind!, summary!, payload, ct);
    return created is null
        ? Results.NotFound(new { error = "not_found", message = $"Matter {id} does not exist." })
        : Results.Created($"/matters/{id}/events/{created.Id}", created.ToResponse());
})
.WithName("append_event")
.WithTags("events")
.WithSummary("Append-only. Any authenticated agent may append. Does not change the matter version.");

app.MapPost("/claims/next", async (HttpRequest request, MatterRepository store, CancellationToken ct) =>
{
    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!TryRequiredString(body.Value, "agent", out var agent))
    {
        return Results.BadRequest(new { error = "bad_request", message = "agent is required." });
    }

    var ttl = claimTtl;
    if (body.Value.TryGetProperty("ttlSeconds", out var ttlElement) && ttlElement.TryGetInt32(out var requested))
    {
        ttl = Math.Clamp(requested, 1, 86_400);
    }

    var claimed = await store.ClaimNextAsync(agent!, ttl, ct);
    return claimed is null ? Results.NoContent() : Results.Ok(claimed.ToResponse());
})
.WithName("claim_next")
.WithTags("claims")
.WithSummary("Claims the next available matter with FOR UPDATE SKIP LOCKED. Expired claims are available again.");

// Shared memory documents. Repo is a normalized remote key or "global"; name is SOUL, MEMORY, or USER.
// Auth is enforced by the middleware above, so these routes need the bearer token like the matter routes.
app.MapGet("/memory/resolve", (string? remote) =>
{
    var repo = RepoKey.FromRemote(remote);
    return repo is null
        ? Results.BadRequest(new { error = "bad_request", message = "remote must be a git remote URL or scp-style path." })
        : Results.Ok(new { repo });
})
.WithName("resolve_memory_repo")
.WithTags("memory");

app.MapGet("/memory", async (string? repo, MemoryDocumentStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    var docs = await store.ListAsync(key, ct);
    return Results.Ok(new { repo = key, documents = docs.Select(doc => ToMemoryResponse(doc)) });
})
.WithName("list_memory")
.WithTags("memory");

app.MapGet("/memory/document", async (string? repo, string? name, MemoryDocumentStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    if (!MemoryNames.TryNormalizeDocument(name, out var doc))
    {
        return MemoryBadDocument();
    }

    var found = await store.GetAsync(key, doc, ct);
    return found is null
        ? Results.NotFound(new { error = "not_found", message = $"{doc} has not been written for {key}." })
        : Results.Ok(ToMemoryResponse(found));
})
.WithName("get_memory_document")
.WithTags("memory");

app.MapPut("/memory/document", async (string? repo, string? name, HttpRequest request, MemoryDocumentStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    if (!MemoryNames.TryNormalizeDocument(name, out var doc))
    {
        return MemoryBadDocument();
    }

    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!body.Value.TryGetProperty("content", out var contentElement) || contentElement.ValueKind != JsonValueKind.String)
    {
        return Results.BadRequest(new { error = "bad_request", message = "content must be a string." });
    }

    var content = contentElement.GetString() ?? string.Empty;
    var expectedHash = TryOptionalString(body.Value, "expectedHash", out var hash) && !string.IsNullOrWhiteSpace(hash)
        ? hash
        : null;

    if (content.Length > MemoryNames.LimitFor(doc))
    {
        return Results.Json(
            new { error = "too_large", message = $"{doc} is limited to {MemoryNames.LimitFor(doc)} characters." },
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    // The label is the only thing echoed back. The matched text is never returned.
    var secretKind = SecretScanner.FindSecretKind(content);
    if (secretKind is not null)
    {
        return Results.Json(
            new { error = "secret_detected", message = $"Content looks like it contains a {secretKind}. Remove it and retry." },
            statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    // An optional provenance object records the fact history in the same transaction as the document.
    // Either both land or neither does, so a crash cannot leave the document and its facts out of step.
    ProvenanceCommit? provenance = null;
    if (body.Value.TryGetProperty("provenance", out var provenanceElement) && provenanceElement.ValueKind == JsonValueKind.Object)
    {
        var parseError = ParseProvenance(provenanceElement, doc + ".md", out provenance);
        if (parseError is not null)
        {
            return parseError;
        }
    }

    MemoryWriteResult result;
    try
    {
        result = await store.PutAsync(key, doc, content, expectedHash, provenance, ct);
    }
    catch (ProvenanceNotFoundException ex)
    {
        return Results.NotFound(new { error = "not_found", message = ex.Message });
    }
    catch (ProvenanceAlreadyRetractedException ex)
    {
        return Results.Json(new { error = "already_retracted", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
    }

    if (result.Kind == MemoryWriteKind.HashMismatch)
    {
        return Results.Json(
            new
            {
                error = "hash_mismatch",
                message = "The document changed since expectedHash was read. Re-read it and retry.",
                document = result.Document is null ? null : ToMemoryResponse(result.Document)
            },
            statusCode: StatusCodes.Status409Conflict);
    }

    return Results.Ok(ToMemoryResponse(result.Document!, result.ProvenanceId));
})
.WithName("put_memory_document")
.WithTags("memory");

// Fact history for the same repo. Rows and retractions never cross repos: every lookup is scoped by repo.
app.MapGet("/memory/provenance", async (string? repo, string? target, MemoryProvenanceStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    string? fileName = null;
    if (!string.IsNullOrWhiteSpace(target))
    {
        if (!MemoryNames.TryNormalizeDocument(target, out var doc))
        {
            return MemoryBadDocument();
        }

        fileName = doc + ".md";
    }

    var rows = await store.ListAsync(key, fileName, ct);
    return Results.Ok(new { rows = rows.Select(ToProvenanceResponse) });
})
.WithName("list_memory_provenance")
.WithTags("memory");

app.MapGet("/memory/provenance/item", async (string? repo, long id, MemoryProvenanceStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    var entry = await store.GetAsync(key, id, ct);
    return entry is null
        ? Results.NotFound(new { error = "not_found", message = $"Fact {id} does not exist." })
        : Results.Ok(ToProvenanceResponse(entry));
})
.WithName("get_memory_provenance")
.WithTags("memory");

app.MapPost("/memory/provenance", async (string? repo, HttpRequest request, MemoryProvenanceStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    var root = body.Value;
    if (!TryRequiredString(root, "target", out var targetRaw) || !MemoryNames.TryNormalizeDocument(targetRaw, out var targetDoc))
    {
        return MemoryBadDocument();
    }

    var parseError = ParseProvenance(root, targetDoc + ".md", out var commit);
    if (parseError is not null)
    {
        return parseError;
    }

    try
    {
        var id = await store.InsertAndRetractAsync(key, commit!.Row, commit.Retractions, ct);
        return Results.Created($"/memory/provenance/item?repo={Uri.EscapeDataString(key)}&id={id}", new { id });
    }
    catch (ProvenanceNotFoundException ex)
    {
        return Results.NotFound(new { error = "not_found", message = ex.Message });
    }
    catch (ProvenanceAlreadyRetractedException ex)
    {
        return Results.Json(new { error = "already_retracted", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
    }
})
.WithName("create_memory_provenance")
.WithTags("memory");

app.MapPost("/memory/provenance/confirm", async (string? repo, long id, MemoryProvenanceStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    try
    {
        await store.ConfirmAsync(key, id, ct);
        return Results.Ok(new { id });
    }
    catch (ProvenanceNotFoundException ex)
    {
        return Results.NotFound(new { error = "not_found", message = ex.Message });
    }
})
.WithName("confirm_memory_provenance")
.WithTags("memory");

app.MapPost("/memory/provenance/retract", async (string? repo, long id, HttpRequest request, MemoryProvenanceStore store, CancellationToken ct) =>
{
    if (!MemoryNames.TryNormalizeRepo(repo, out var key))
    {
        return MemoryBadRepo();
    }

    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!TryRequiredString(body.Value, "reason", out var reason))
    {
        return Results.BadRequest(new { error = "bad_request", message = "reason is required." });
    }

    try
    {
        await store.RetractAsync(key, id, reason!, ct);
        return Results.Ok(new { id });
    }
    catch (ProvenanceNotFoundException ex)
    {
        return Results.NotFound(new { error = "not_found", message = ex.Message });
    }
    catch (ProvenanceAlreadyRetractedException ex)
    {
        return Results.Json(new { error = "already_retracted", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
    }
})
.WithName("retract_memory_provenance")
.WithTags("memory");

app.MapPost("/matters/{id:guid}/release", async (Guid id, HttpRequest request, MatterRepository store, CancellationToken ct) =>
{
    var body = await ReadBodyAsync(request, ct);
    if (body is null)
    {
        return ApiResults.BadJson();
    }

    if (!TryRequiredString(body.Value, "agent", out var agent))
    {
        return Results.BadRequest(new { error = "bad_request", message = "agent is required." });
    }

    return ApiResults.From(await store.ReleaseAsync(id, agent!, ct));
})
.WithName("release_claim")
.WithTags("claims");

if (adminEnabled)
{
    AdminEndpoints.Map(app, adminToken);
}

app.Run();

static string PresentedBearer(HttpContext context)
{
    var header = context.Request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? header["Bearer ".Length..].Trim()
        : string.Empty;
}

static async Task<JsonElement?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
{
    try
    {
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: ct);
        return body.ValueKind == JsonValueKind.Object ? body : null;
    }
    catch (JsonException)
    {
        return null;
    }
}

static bool TryRequiredString(JsonElement body, string name, out string? value)
{
    value = null;
    if (!body.TryGetProperty(name, out var element))
    {
        return false;
    }

    value = Text(element);
    return !string.IsNullOrWhiteSpace(value);
}

static bool TryOptionalString(JsonElement body, string name, out string? value)
{
    value = null;
    if (!body.TryGetProperty(name, out var element))
    {
        return false;
    }

    value = Text(element);
    return true;
}

static bool TryMetadata(JsonElement body, string name, out string? json, out string? error)
{
    json = null;
    error = null;
    if (!body.TryGetProperty(name, out var element) || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
        json = "{}";
        return true;
    }

    if (element.ValueKind != JsonValueKind.Object)
    {
        error = $"{name} must be a JSON object.";
        return false;
    }

    json = element.GetRawText();
    return true;
}

static string? Text(JsonElement element) =>
    element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => element.ToString()
    };

static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

static IResult MemoryBadRepo() =>
    Results.BadRequest(new { error = "bad_request", message = "repo must be \"global\" or a normalized remote key like github.com/owner/repo." });

static IResult MemoryBadDocument() =>
    Results.BadRequest(new { error = "bad_request", message = "name must be SOUL, MEMORY, or USER." });

static bool IsProvenanceMode(string mode) => mode is "append" or "replace" or "remove" or "retract";

// Reads the provenance fields shared by POST /memory/provenance and the document PUT.
// Returns an error result, or null with the row and retractions to record in commit.
static IResult? ParseProvenance(JsonElement root, string target, out ProvenanceCommit? commit)
{
    commit = null;
    if (!TryRequiredString(root, "mode", out var mode) || !IsProvenanceMode(mode!))
    {
        return Results.BadRequest(new { error = "bad_request", message = "mode must be append, replace, remove, or retract." });
    }

    if (!TryRequiredString(root, "sourceKind", out var sourceKind))
    {
        return Results.BadRequest(new { error = "bad_request", message = "sourceKind is required." });
    }

    if (!root.TryGetProperty("content", out var contentElement) || contentElement.ValueKind != JsonValueKind.String)
    {
        return Results.BadRequest(new { error = "bad_request", message = "content must be a string." });
    }

    TryOptionalString(root, "factKeys", out var factKeys);
    TryOptionalString(root, "threadId", out var threadId);
    TryOptionalString(root, "taskId", out var taskId);
    var createdAt = DateTimeOffset.UtcNow;
    if (root.TryGetProperty("createdAt", out var createdElement)
        && createdElement.ValueKind == JsonValueKind.String
        && !DateTimeOffset.TryParse(createdElement.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out createdAt))
    {
        return Results.BadRequest(new { error = "bad_request", message = "createdAt must be an ISO 8601 timestamp." });
    }

    var retractions = new List<ProvenanceRetraction>();
    if (root.TryGetProperty("retractions", out var retractionsElement) && retractionsElement.ValueKind == JsonValueKind.Array)
    {
        foreach (var item in retractionsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
                || !item.TryGetProperty("reason", out var reasonElement) || reasonElement.ValueKind != JsonValueKind.String)
            {
                return Results.BadRequest(new { error = "bad_request", message = "retractions must be objects with a numeric id and a string reason." });
            }

            retractions.Add(new ProvenanceRetraction(idElement.GetInt64(), reasonElement.GetString() ?? string.Empty));
        }
    }

    commit = new ProvenanceCommit(
        new ProvenanceInsert(target, mode!, sourceKind!, contentElement.GetString() ?? string.Empty,
            EmptyToNull(factKeys), EmptyToNull(threadId), EmptyToNull(taskId), createdAt),
        retractions);
    return null;
}

static object ToProvenanceResponse(ProvenanceEntry entry) => new
{
    id = entry.Id,
    target = entry.Target,
    mode = entry.Mode,
    sourceKind = entry.SourceKind,
    content = entry.Content,
    factKeys = entry.FactKeys,
    threadId = entry.ThreadId,
    taskId = entry.TaskId,
    createdAt = entry.CreatedAt,
    confirmedAt = entry.ConfirmedAt,
    retractedAt = entry.RetractedAt,
    retractsId = entry.RetractsId,
};

static object ToMemoryResponse(MemoryDocument doc, long? provenanceId = null) => new
{
    repo = doc.Repo,
    name = doc.Name,
    content = doc.Content,
    contentHash = doc.ContentHash,
    version = doc.Version,
    updatedAt = doc.UpdatedAt,
    provenanceId,
};

static string GetAppVersion()
{
    var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
    
    // Gets <Version> / <InformationalVersion> (supports SemVer)
    var infoVersion = assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion;

    // Strip the "+commitHash" suffix if SourceLink/Git metadata is enabled
    if (!string.IsNullOrEmpty(infoVersion))
    {
        return infoVersion.Split('+')[0];
    }

    // Fallback to standard 4-part AssemblyVersion (e.g., 1.2.0.0)
    return assembly.GetName().Version?.ToString() ?? "0.0.0";
}

public partial class Program;
