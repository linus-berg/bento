using System.Text.Json;
using Bento.Api.Archives;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Json;
using Bento.Api.Maintenance;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Options;

namespace Bento.Api.Endpoints;

/// <summary>
///   Bento's own API under <c>/bento/v1/</c>: archive uploads, and the
///   administration of tags, manifests, garbage collection and rebuilds.
///   Everything but reading a repository needs an API key.
/// </summary>
public static class AdminEndpoints {
  private const string C_PREFIX_ = "/bento/v1";

  public static void MapAdminEndpoints(this IEndpointRouteBuilder app) {
    app.MapMethods(
         C_PREFIX_ + "/archives",
         [
           HttpMethods.Put,
           HttpMethods.Post
         ],
         UploadAsync
       )
       .RequireApiKey();
    app.MapGet(C_PREFIX_ + "/repositories", ListRepositories);
    app.MapGet(C_PREFIX_ + "/repositories/{**path}", GetRepositoryAsync);
    app.MapPut(C_PREFIX_ + "/repositories/{**path}", PinAsync)
       .RequireApiKey();
    app.MapDelete(C_PREFIX_ + "/repositories/{**path}", DeleteAsync)
       .RequireApiKey();
    app.MapPost(C_PREFIX_ + "/gc", StartGc).RequireApiKey();
    app.MapGet(C_PREFIX_ + "/gc", GetGcAsync);
    app.MapPost(C_PREFIX_ + "/rebuild", Rebuild).RequireApiKey();
    app.MapPost(C_PREFIX_ + "/recheck", Recheck).RequireApiKey();
  }

  /// <summary>
  ///   Uploads one archive as the raw request body. <c>?reference=</c>
  ///   names the image for archives that do not (one image only);
  ///   <c>?tag=</c> keeps the archive's repository and gives the image this
  ///   tag (for <c>docker save</c> files whose tag was lost);
  ///   <c>?wait=false</c> lets bulk uploads of one repository be committed
  ///   together.
  /// </summary>
  private static async Task<IResult> UploadAsync(HttpContext context,
                                                 ArchiveIngestor ingestor,
                                                 IOptions<BentoOptions> options,
                                                 ILoggerFactory logger_factory,
                                                 CancellationToken ct) {
    long max_bytes = options.Value.MaxArchiveBytes;
    IHttpMaxRequestBodySizeFeature? limit =
      context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) {
      limit.MaxRequestBodySize = max_bytes;
    }

    // The body is read as fast as S3 takes the blobs; a slow store must not
    // look like a slow client.
    IHttpMinRequestBodyDataRateFeature? rate =
      context.Features.Get<IHttpMinRequestBodyDataRateFeature>();
    if (rate != null) {
      rate.MinDataRate = null;
    }

    if (context.Request.ContentLength > max_bytes) {
      return TooLarge(max_bytes);
    }

    ImageReference? reference = null;
    string? named = context.Request.Query["reference"].FirstOrDefault();
    if (!string.IsNullOrEmpty(named)) {
      if (!ImageReference.TryParse(named, out reference, out string? problem)) {
        return HttpHelpers.Error(
          StatusCodes.Status400BadRequest,
          $"'{named}' is not a valid image reference: {problem}."
        );
      }
    }

    string? tag = context.Request.Query["tag"].FirstOrDefault();
    if (!string.IsNullOrEmpty(tag) &&
        (reference != null || !RepositoryName.IsValidTag(tag))) {
      return HttpHelpers.Error(
        StatusCodes.Status400BadRequest,
        reference != null
          ? "Give either reference or tag."
          : $"'{tag}' is not a valid tag."
      );
    }

    bool wait = context.Request.Query["wait"].FirstOrDefault() is not
                  ("false" or "0");
    ILogger logger = logger_factory.CreateLogger(typeof(AdminEndpoints));
    try {
      IngestResult result = await ingestor.IngestAsync(
                              context.Request.Body,
                              reference,
                              string.IsNullOrEmpty(tag) ? null : tag,
                              wait,
                              ct
                            );
      (int status, string text) = result switch {
        { AllDeleted: true } => (StatusCodes.Status409Conflict, "deleted"),
        { Status: ChangeStatus.CREATED } =>
          (StatusCodes.Status201Created, "created"),
        { Status: ChangeStatus.ACCEPTED } =>
          (StatusCodes.Status201Created, "accepted"),
        _ => (StatusCodes.Status200OK, "exists")
      };
      return Results.Json(
        ToResponse(result, text),
        BentoJson.S_CONTEXT.UploadResponse,
        "application/json",
        status
      );
    } catch (InvalidArchiveException ex) {
      logger.LogWarning("Rejected archive: {Reason}", ex.Message);
      return HttpHelpers.Error(StatusCodes.Status400BadRequest, ex.Message);
    } catch (ArchiveTooLargeException) {
      return TooLarge(max_bytes);
    } catch (BadHttpRequestException ex) when (
      ex.StatusCode == StatusCodes.Status413PayloadTooLarge) {
      return TooLarge(max_bytes);
    } catch (UploadsBusyException ex) {
      context.Response.Headers.RetryAfter = "60";
      return HttpHelpers.Error(
        StatusCodes.Status503ServiceUnavailable,
        ex.Message
      );
    }
  }

  private static UploadResponse ToResponse(IngestResult result,
                                           string status) {
    ArchiveContent content = result.Content;
    return new UploadResponse {
      Status = status,
      Archive = new UploadedArchive {
        Digest = content.ArchiveDigest,
        Size = content.ArchiveSize,
        Format = result.Format,
        Gzip = content.Gzipped
      },
      Images = result.Images
                     .Select(
                       i => new UploadedImage {
                         Reference = i.Reference.ToString(),
                         Repository = i.Reference.Repository.ToString(),
                         Tag = i.Reference.Tag,
                         Digest = i.Digest,
                         MediaType = i.MediaType,
                         Exported = i.Exported,
                         ExportedFrom = i.ExportedFrom,
                         TagStatus = i.TagStatus,
                         Current = i.Current == i.Digest ? null : i.Current
                       }
                     )
                     .ToList(),
      Manifests = new UploadCounts {
        Total = result.Manifests,
        New = result.NewManifests
      },
      Blobs = new UploadCounts {
        Total = result.Blobs,
        New = content.StoredBlobs,
        StoredBytes = content.StoredBytes
      },
      Incomplete = result.Incomplete.Count > 0 ? result.Incomplete : null,
      Deleted = result.Deleted.Count > 0 ? result.Deleted : null,
      Warnings = result.Warnings.Count > 0 ? result.Warnings : null
    };
  }

  private static IResult TooLarge(long max_bytes) {
    return HttpHelpers.Error(
      StatusCodes.Status413PayloadTooLarge,
      $"The archive is larger than {max_bytes:N0} bytes " +
      "(Bento:MaxArchiveBytes)."
    );
  }

  private static IResult ListRepositories(HttpContext context,
                                          RegistryCatalog catalog) {
    string? registry = context.Request.Query["registry"].FirstOrDefault();
    List<object> list = [];
    using MemoryStream buffer = new();
    using (Utf8JsonWriter writer = new(buffer, OciJson.S_WRITER)) {
      writer.WriteStartObject();
      writer.WriteStartArray("repositories");
      foreach (RepositoryEntry entry in catalog.GetAll()
                                               .Where(
                                                 e => registry == null ||
                                                   e.Name.Registry ==
                                                   registry
                                               )
                                               .OrderBy(e => e.Name)) {
        writer.WriteStartObject();
        writer.WriteString("repository", entry.Name.ToString());
        writer.WriteNumber("tags", entry.TagCount);
        writer.WriteNumber("manifests", entry.ManifestCount);
        writer.WriteNumber("waiting", entry.Waiting.Length);
        if (entry.LastArrivedTicks > 0) {
          writer.WriteString(
            "last_arrived",
            new DateTimeOffset(entry.LastArrivedTicks, TimeSpan.Zero)
          );
        }

        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    _ = list;
    return Results.Bytes(buffer.ToArray(), "application/json");
  }

  /// <summary>A repository with its tags' history and its manifests.</summary>
  private static async Task<IResult> GetRepositoryAsync(string path,
    RepositoryStore repositories, CancellationToken ct) {
    if (!RepositoryName.TryParse(path, out RepositoryName? name)) {
      return HttpHelpers.Error(
        StatusCodes.Status404NotFound,
        "No such repository."
      );
    }

    StoredDocument? stored = await repositories.LoadAsync(name, ct);
    if (stored == null) {
      return HttpHelpers.Error(
        StatusCodes.Status404NotFound,
        "No such repository."
      );
    }

    RepositoryDocument document = stored.Document;
    HashSet<string> tags = new(StringComparer.Ordinal);
    tags.UnionWith(document.Observations.Select(o => o.Tag));
    tags.UnionWith(document.Pins.Keys);
    tags.UnionWith(document.RemovedTags.Keys);
    RepositoryResponse response = new() {
      Repository = document.Repository,
      Revision = document.Revision,
      Modified = document.Modified,
      LastArrived = document.LastArrived,
      Description = document.Description,
      Tags = tags.Order(StringComparer.Ordinal)
                 .Select(
                   t => new TagView {
                     Tag = t,
                     Digest = document.Tags.TryGetValue(t, out Digest d)
                                ? d
                                : null,
                     Pinned = document.Pins.ContainsKey(t),
                     Removed = document.RemovedTags.ContainsKey(t) &&
                               !document.Tags.ContainsKey(t),
                     History = document.Observations
                                       .Where(o => o.Tag == t)
                                       .OrderByDescending(o => o.LastExported)
                                       .ThenByDescending(o => o.LastArrived)
                                       .Select(
                                         o => new TagHistoryEntry {
                                           Digest = o.Digest,
                                           FirstExported = o.FirstExported,
                                           LastExported = o.LastExported,
                                           FirstArrived = o.FirstArrived,
                                           LastArrived = o.LastArrived
                                         }
                                       )
                                       .ToList()
                   }
                 )
                 .ToList(),
      Manifests = document.Manifests
                          .Select(
                            m => new ManifestView {
                              Digest = m.Digest,
                              MediaType = m.MediaType,
                              Size = m.Size,
                              Arrived = m.Arrived,
                              Usable = RepositoryState.IsUsable(
                                document,
                                m.Digest
                              ),
                              Children = m.Children.Count > 0
                                           ? m.Children
                                           : null,
                              Missing = m.Missing.Count > 0 ? m.Missing : null,
                              Subject = m.Subject
                            }
                          )
                          .ToList(),
      Deleted = document.Deleted.Count > 0
                  ? document.Deleted.Keys.Select(Digest.Parse).ToList()
                  : null
    };
    return Results.Json(response, BentoJson.S_CONTEXT.RepositoryResponse);
  }

  /// <summary>
  ///   <c>PUT .../{repository}/tags/{tag}</c> with <c>{"digest": ...}</c>:
  ///   pins the tag to a manifest of the repository.
  /// </summary>
  private static async Task<IResult> PinAsync(string path,
                                              HttpContext context,
                                              RepositoryStore repositories,
                                              RepositoryCommitter committer,
                                              CancellationToken ct) {
    AdminPath? target = AdminPath.Parse(path);
    if (target is not { Tag: not null, Pin: false }) {
      return HttpHelpers.Error(
        StatusCodes.Status404NotFound,
        "Use PUT /bento/v1/repositories/{registry}/{repository}/tags/{tag}."
      );
    }

    Digest digest;
    try {
      using JsonDocument body =
        await JsonDocument.ParseAsync(
          context.Request.Body,
          cancellationToken: ct
        );
      if (!body.RootElement.TryGetProperty("digest", out JsonElement value) ||
          !Digest.TryParse(value.GetString(), out digest)) {
        return HttpHelpers.Error(
          StatusCodes.Status400BadRequest,
          "The body must be {\"digest\":\"sha256:...\"}."
        );
      }
    } catch (JsonException) {
      return HttpHelpers.Error(
        StatusCodes.Status400BadRequest,
        "The body must be {\"digest\":\"sha256:...\"}."
      );
    }

    StoredDocument? stored = await repositories.LoadAsync(target.Name, ct);
    if (stored?.Document.Find(digest) == null) {
      return HttpHelpers.Error(
        StatusCodes.Status404NotFound,
        $"The repository has no manifest {digest}."
      );
    }

    await ApplyAdminAsync(
      target.Name,
      new AdminAction {
        Action = AdminAction.C_PIN,
        Tag = target.Tag,
        Digest = digest
      },
      repositories,
      committer,
      ct
    );
    return Operation("pinned", target.Name, target.Tag, digest);
  }

  /// <summary>
  ///   <c>DELETE .../tags/{tag}</c> removes a tag (until a newer export of
  ///   it arrives); <c>.../tags/{tag}/pin</c> removes only the pin;
  ///   <c>.../manifests/{digest}</c> deletes a manifest (and with
  ///   <c>?remember=false</c> forgets that it was deleted).
  /// </summary>
  private static async Task<IResult> DeleteAsync(string path,
                                                 HttpContext context,
                                                 RepositoryStore repositories,
                                                 RepositoryCommitter committer,
                                                 CancellationToken ct) {
    AdminPath? target = AdminPath.Parse(path);
    if (target == null) {
      return HttpHelpers.Error(
        StatusCodes.Status404NotFound,
        "Unknown repository path."
      );
    }

    StoredDocument? stored = await repositories.LoadAsync(target.Name, ct);
    if (stored == null) {
      return HttpHelpers.Error(
        StatusCodes.Status404NotFound,
        "No such repository."
      );
    }

    RepositoryDocument document = stored.Document;
    if (target.Tag != null) {
      bool known = document.Tags.ContainsKey(target.Tag) ||
                   document.Pins.ContainsKey(target.Tag);
      if (!known) {
        return HttpHelpers.Error(
          StatusCodes.Status404NotFound,
          "No such tag."
        );
      }

      await ApplyAdminAsync(
        target.Name,
        target.Pin
          ? new AdminAction {
            Action = AdminAction.C_UNPIN,
            Tag = target.Tag
          }
          : new AdminAction {
            Action = AdminAction.C_REMOVE_TAG,
            Tag = target.Tag,
            Until = RepositoryState.NewestExport(document, target.Tag)
          },
        repositories,
        committer,
        ct
      );
      return Operation(
        target.Pin ? "unpinned" : "removed",
        target.Name,
        target.Tag,
        null
      );
    }

    if (target.Digest != null) {
      bool remember = context.Request.Query["remember"].FirstOrDefault() is not
                        ("false" or "0");
      if (document.Find(target.Digest.Value) == null && remember) {
        return HttpHelpers.Error(
          StatusCodes.Status404NotFound,
          "No such manifest."
        );
      }

      await ApplyAdminAsync(
        target.Name,
        new AdminAction {
          Action = AdminAction.C_DELETE_MANIFEST,
          Digest = target.Digest,
          Remember = remember
        },
        repositories,
        committer,
        ct
      );
      return Operation("deleted", target.Name, null, target.Digest);
    }

    return HttpHelpers.Error(
      StatusCodes.Status400BadRequest,
      "Delete a tag (.../tags/{tag}) or a manifest (.../manifests/{digest})."
    );
  }

  private static async Task ApplyAdminAsync(RepositoryName name,
                                            AdminAction action,
                                            RepositoryStore repositories,
                                            RepositoryCommitter committer,
                                            CancellationToken ct) {
    DateTimeOffset now = DateTimeOffset.UtcNow;
    RecordDocument record = new() {
      Kind = RecordDocument.C_ADMIN,
      Id = RecordDocument.AdminId(now),
      Repository = name.ToString(),
      Arrived = now,
      Admin = action
    };
    // The record first: rebuilds derive documents from records.
    await repositories.PutRecordAsync(record, ct);
    await committer.ApplyAsync(name, record, null, false, ct);
  }

  private static IResult StartGc(HttpContext context, GarbageCollector gc,
                                 IHostApplicationLifetime lifetime,
                                 ILoggerFactory logger_factory) {
    bool dry_run = context.Request.Query["dry_run"].FirstOrDefault() is not
                     ("false" or "0");
    if (gc.Last is { Finished: null }) {
      return HttpHelpers.Error(
        StatusCodes.Status409Conflict,
        "Garbage collection is already running."
      );
    }

    ILogger logger = logger_factory.CreateLogger(typeof(GarbageCollector));
    _ = Task.Run(
      async () => {
        try {
          await gc.RunAsync(dry_run, lifetime.ApplicationStopping);
        } catch (GcRunningException ex) {
          logger.LogWarning("{Message}", ex.Message);
        } catch (Exception ex) {
          logger.LogError(ex, "Garbage collection failed");
        }
      }
    );
    return Results.Json(
      new OperationResponse {
        Status = "started",
        Message = dry_run
                    ? "Dry run: nothing is deleted. GET /bento/v1/gc for the " +
                      "report; POST /bento/v1/gc?dry_run=false to delete."
                    : "Deleting unreferenced blobs. GET /bento/v1/gc for the " +
                      "report."
      },
      BentoJson.S_CONTEXT.OperationResponse,
      "application/json",
      StatusCodes.Status202Accepted
    );
  }

  private static async Task<IResult> GetGcAsync(GarbageCollector gc,
                                                CancellationToken ct) {
    GcReport? report = await gc.LoadLastAsync(ct);
    return report == null
             ? HttpHelpers.Error(
               StatusCodes.Status404NotFound,
               "No garbage collection has run yet."
             )
             : Results.Json(report, BentoJson.S_CONTEXT.GcReport);
  }

  /// <summary>
  ///   <c>?scope=catalog</c> (from the documents) or <c>documents</c> (the
  ///   documents again from the records, then the catalog).
  /// </summary>
  private static IResult Rebuild(HttpContext context,
                                 CatalogSynchronizer synchronizer,
                                 IHostApplicationLifetime lifetime,
                                 ILoggerFactory logger_factory) {
    string scope_text = context.Request.Query["scope"].FirstOrDefault() ??
                        "catalog";
    RebuildScope? scope = scope_text.ToLowerInvariant() switch {
      "catalog" => RebuildScope.CATALOG,
      "documents" => RebuildScope.DOCUMENTS,
      _ => null
    };
    if (scope == null) {
      return HttpHelpers.Error(
        StatusCodes.Status400BadRequest,
        "scope must be catalog or documents."
      );
    }

    ILogger logger = logger_factory.CreateLogger(typeof(CatalogSynchronizer));
    _ = Task.Run(
      async () => {
        try {
          await synchronizer.RebuildAsync(
            scope.Value,
            lifetime.ApplicationStopping
          );
        } catch (Exception ex) {
          logger.LogError(ex, "Rebuild failed");
        }
      }
    );
    return Results.Json(
      new OperationResponse {
        Status = "started",
        Message = "GET /health shows the progress (rebuild)."
      },
      BentoJson.S_CONTEXT.OperationResponse,
      "application/json",
      StatusCodes.Status202Accepted
    );
  }

  private static IResult Recheck(CatalogSynchronizer synchronizer) {
    int count = synchronizer.RecheckWaiting();
    return Results.Json(
      new OperationResponse {
        Status = "started",
        Message = $"{count} repositories look for missing content again."
      },
      BentoJson.S_CONTEXT.OperationResponse,
      "application/json",
      StatusCodes.Status202Accepted
    );
  }

  private static IResult Operation(string status, RepositoryName name,
                                   string? tag, Digest? digest) {
    return Results.Json(
      new OperationResponse {
        Status = status,
        Repository = name.ToString(),
        Tag = tag,
        Digest = digest
      },
      BentoJson.S_CONTEXT.OperationResponse
    );
  }

  /// <summary>
  ///   <c>{registry}/{repository}/tags/{tag}[/pin]</c> or
  ///   <c>{registry}/{repository}/manifests/{digest}</c>, read from the end
  ///   (repository names contain slashes).
  /// </summary>
  private sealed class AdminPath {
    public required RepositoryName Name { get; init; }
    public string? Tag { get; init; }
    public bool Pin { get; init; }
    public Digest? Digest { get; init; }

    public static AdminPath? Parse(string path) {
      string[] parts = path.Trim('/').Split('/');
      if (parts.Length >= 5 && parts[^3] == "tags" && parts[^1] == "pin") {
        return Make(parts[..^3], parts[^2], true, null);
      }

      if (parts.Length >= 4 && parts[^2] == "tags") {
        return Make(parts[..^2], parts[^1], false, null);
      }

      if (parts.Length >= 4 && parts[^2] == "manifests") {
        return Oci.Digest.TryParse(parts[^1], out Digest digest)
                 ? Make(parts[..^2], null, false, digest)
                 : null;
      }

      return null;
    }

    private static AdminPath? Make(string[] name, string? tag, bool pin,
                                   Digest? digest) {
      if (!RepositoryName.TryParse(
            string.Join('/', name),
            out RepositoryName? parsed
          ) ||
          (tag != null && !RepositoryName.IsValidTag(tag))) {
        return null;
      }

      return new AdminPath {
        Name = parsed,
        Tag = tag,
        Pin = pin,
        Digest = digest
      };
    }
  }
}