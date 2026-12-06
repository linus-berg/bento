using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Bento.Api.Archives;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Json;
using Bento.Api.Maintenance;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;

namespace Bento.Api.Endpoints;

/// <summary>The release version, stamped into builds.</summary>
public static class BentoVersion {
  public static readonly string S_CURRENT =
    typeof(BentoVersion).Assembly
                        .GetCustomAttribute<
                          AssemblyInformationalVersionAttribute>()
                        ?.InformationalVersion
                        .Split('+')[0] ??
    "0.0.0";
}

/// <summary>
///   Health, token endpoints (for clients that ask for one anyway) and
///   Docker Hub's search.
/// </summary>
public static class MiscEndpoints {
  private static readonly string[] S_TOKEN_PATHS_ = [
    // ("/token/", as public.ecr.aws names it, is the same route.)
    "/token", "/v2/token", "/v2/auth", "/service/token",
    "/oauth2/token"
  ];

  public static void MapMiscEndpoints(this IEndpointRouteBuilder app) {
    app.MapGet("/health", HealthAsync);
    app.MapGet("/health/ready", Ready);
    foreach (string path in S_TOKEN_PATHS_) {
      app.MapMethods(
        path,
        [
          HttpMethods.Get,
          HttpMethods.Post
        ],
        Token
      );
    }

    app.MapGet("/v1/search", Search);
    app.MapGet("/v1/_ping", () => Results.Text("true", "application/json"));
  }

  /// <summary>
  ///   Pulls are anonymous, but a client that already holds credentials or
  ///   asks for a token anyway (as some do for auth.docker.io) gets one.
  ///   It is not checked.
  /// </summary>
  private static IResult Token() {
    string issued = DateTimeOffset.UtcNow.ToString(
      "yyyy-MM-ddTHH:mm:ss.fffZ",
      CultureInfo.InvariantCulture
    );
    return Results.Text(
      $"{{\"token\":\"anonymous\",\"access_token\":\"anonymous\"," +
      $"\"expires_in\":3600,\"issued_at\":\"{issued}\"}}\n",
      "application/json"
    );
  }

  /// <summary>
  ///   <c>docker search</c>: Docker Hub's repositories in Bento, by name.
  ///   Stars and pull counts are not known offline and are 0.
  /// </summary>
  private static IResult Search(HttpContext context, RegistryMap registries,
                                RegistryCatalog catalog) {
    RegistryOptions? host = registries.FindHost(context.Request.Host.Host);
    string registry = host?.Name ?? registries.DefaultRegistry;
    string query = (context.Request.Query["q"].FirstOrDefault() ?? "").Trim();
    int size = Math.Clamp(
      Number(context.Request.Query["n"].FirstOrDefault(), 25),
      1,
      100
    );
    int page = Math.Max(
      1,
      Number(context.Request.Query["page"].FirstOrDefault(), 1)
    );
    string needle = query.ToLowerInvariant();
    List<string> hits = catalog.List(registry)
                               .Where(
                                 p => p.Contains(
                                   needle,
                                   StringComparison.Ordinal
                                 )
                               )
                               .Select(
                                 p => p.StartsWith(
                                        "library/",
                                        StringComparison.Ordinal
                                      )
                                        ? p[8..]
                                        : p
                               )
                               .OrderBy(p => p == needle ? 0 : 1)
                               .ThenBy(p => p.Contains('/') ? 1 : 0)
                               .ThenBy(p => p, StringComparer.Ordinal)
                               .ToList();
    using MemoryStream buffer = new();
    using (Utf8JsonWriter writer = new(buffer, OciJson.S_WRITER)) {
      writer.WriteStartObject();
      writer.WriteNumber("num_pages", (hits.Count + size - 1) / size);
      writer.WriteNumber("num_results", hits.Count);
      writer.WriteNumber("page_size", size);
      writer.WriteNumber("page", page);
      writer.WriteString("query", query);
      writer.WriteStartArray("results");
      foreach (string name in hits.Skip((page - 1) * size).Take(size)) {
        string path = name.Contains('/') ? name : "library/" + name;
        RepositoryEntry? entry = RepositoryName.TryCreate(
                                   registry,
                                   path,
                                   out RepositoryName? repository
                                 )
                                   ? catalog.Find(repository)
                                   : null;
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("description", entry?.Description ?? "");
        writer.WriteNumber("pull_count", 0);
        writer.WriteNumber("star_count", 0);
        writer.WriteBoolean("is_trusted", false);
        writer.WriteBoolean("is_automated", false);
        writer.WriteBoolean("is_official", !name.Contains('/'));
        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    return Results.Bytes(buffer.ToArray(), "application/json");
  }

  private static async Task<IResult> HealthAsync(RegistryCatalog catalog,
                                                 CatalogSynchronizer
                                                   synchronizer,
                                                 RepositoryCommitter committer,
                                                 ArchiveIngestor ingestor,
                                                 ManifestCache manifests,
                                                 BlobCache blobs,
                                                 GarbageCollector gc,
                                                 IObjectStore store,
                                                 CancellationToken ct) {
    StoreCounters counters = store.Counters;
    GcReport? last_gc = null;
    try {
      last_gc = await gc.LoadLastAsync(ct);
    } catch (Exception) {
      // Health must answer even when S3 does not.
    }

    return Results.Json(
      new HealthResponse {
        Status = catalog.IsReady ? "ok" : "loading",
        Version = BentoVersion.S_CURRENT,
        Repositories = catalog.IsReady ? catalog.RepositoryCount : null,
        Manifests = catalog.IsReady ? catalog.ManifestCount : null,
        Tags = catalog.IsReady ? catalog.TagCount : null,
        Blobs = catalog.IsReady ? catalog.Blobs.Count : null,
        Waiting = catalog.IsReady ? catalog.Waiting().Count : null,
        Rebuild = synchronizer.RebuildStatus,
        LastGc = last_gc,
        Stats = new StatisticsView {
          Commits = committer.Commits,
          Conflicts = committer.Conflicts,
          Uploads = ingestor.Uploads,
          ActiveUploads = ingestor.ActiveUploads,
          ReceivedBytes = ingestor.ReceivedBytes,
          ManifestCacheHits = manifests.Hits,
          ManifestCacheMisses = manifests.Misses,
          ManifestCacheBytes = manifests.Size,
          BlobCacheHits = blobs.Hits,
          BlobCacheMisses = blobs.Misses,
          BlobCacheBytes = blobs.Size,
          StorageGets = counters.Gets,
          StorageNotModified = counters.NotModified,
          StorageHeads = counters.Heads,
          StoragePuts = counters.Puts,
          StorageParts = counters.Parts,
          StorageDeletes = counters.Deletes,
          StorageLists = counters.Lists,
          StorageReadBytes = counters.ReadBytes,
          StorageWrittenBytes = counters.WrittenBytes
        }
      },
      BentoJson.S_CONTEXT.HealthResponse
    );
  }

  private static IResult Ready(RegistryCatalog catalog) {
    return Results.Json(
      new HealthResponse {
        Status = catalog.IsReady ? "ok" : "loading",
        Repositories = catalog.IsReady ? catalog.RepositoryCount : null
      },
      BentoJson.S_CONTEXT.HealthResponse,
      "application/json",
      catalog.IsReady
        ? StatusCodes.Status200OK
        : StatusCodes.Status503ServiceUnavailable
    );
  }

  private static int Number(string? text, int fallback) {
    return int.TryParse(
             text,
             NumberStyles.None,
             CultureInfo.InvariantCulture,
             out int value
           )
             ? value
             : fallback;
  }
}