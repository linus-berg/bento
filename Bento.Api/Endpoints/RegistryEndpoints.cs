using System.Globalization;
using System.Text.Json;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Json;
using Bento.Api.Oci;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Api.Endpoints;

/// <summary>
///   The read side of the OCI distribution API (and Docker's registry API
///   V2): <c>/v2/</c>, manifests, blobs, tags, referrers and the catalog,
///   answered for the repository namespace of the request's host. Pushes
///   and deletes are refused: images arrive as archives.
/// </summary>
public static class RegistryEndpoints {
  private const string C_BLOB_CACHE_ = "max-age=31536000";

  private static readonly string[] S_READ_ = [
    HttpMethods.Get,
    HttpMethods.Head
  ];

  private static readonly string[] S_WRITE_ = [
    HttpMethods.Post,
    HttpMethods.Put,
    HttpMethods.Patch,
    HttpMethods.Delete
  ];

  public static void MapRegistryEndpoints(this IEndpointRouteBuilder app) {
    // One route for /v2, /v2/ and everything below: routing does not tell
    // the first two apart.
    app.MapMethods("/v2/{**path}", S_READ_, HandleReadAsync);
    app.MapMethods("/v2/{**path}", S_WRITE_, HandleWrite);
  }

  /// <summary>
  ///   The API base: anonymous and open, like a registry without
  ///   authentication. Clients therefore never ask for tokens, and those
  ///   with credentials stored for the real registry never send them.
  /// </summary>
  private static IResult Base(HttpContext context) {
    context.Response.Headers[HttpHelpers.C_API_VERSION_HEADER] =
      HttpHelpers.C_API_VERSION;
    return Results.Text("{}", "application/json");
  }

  private static async Task<IResult> HandleReadAsync(HttpContext context,
    RegistryMap registries, RepositoryLookup lookup, RegistryCatalog catalog,
    ManifestCache manifests, BlobCache blobs, IObjectStore store,
    IOptions<BentoOptions> options, ILoggerFactory logger_factory,
    CancellationToken ct) {
    string path = context.Request.Path.Value ?? "";
    context.Response.Headers[HttpHelpers.C_API_VERSION_HEADER] =
      HttpHelpers.C_API_VERSION;
    if (path == "/v2") {
      return Results.Redirect("/v2/", true);
    }

    if (path == "/v2/") {
      return Base(context);
    }

    Route? route = Route.Parse(path);
    if (route == null) {
      return Unhandled(context, logger_factory);
    }

    if (route.Kind == RouteKind.CATALOG) {
      return ListCatalog(context, registries, catalog);
    }

    if (route.Kind == RouteKind.UPLOAD) {
      return ReadOnly();
    }

    RepositoryName? name = registries.Resolve(
      context.Request.Host.Host,
      route.Name
    );
    if (name == null) {
      return HttpHelpers.Oci(
        StatusCodes.Status400BadRequest,
        OciError.C_NAME_INVALID,
        "invalid repository name",
        route.Name
      );
    }

    RepositoryEntry? entry = await lookup.FindAsync(name, ct);
    if (entry == null) {
      return HttpHelpers.Oci(
        StatusCodes.Status404NotFound,
        OciError.C_NAME_UNKNOWN,
        "repository name not known to registry",
        new Dictionary<string, string> {
          ["name"] = route.Name
        }
      );
    }

    return route.Kind switch {
      RouteKind.MANIFEST => await GetManifestAsync(
                              context,
                              route,
                              entry,
                              registries.AcceptFor(name.Registry),
                              manifests,
                              ct
                            ),
      RouteKind.BLOB => await GetBlobAsync(
                          context,
                          route,
                          entry,
                          catalog,
                          blobs,
                          store,
                          options.Value.Blobs,
                          logger_factory,
                          ct
                        ),
      RouteKind.TAGS => ListTags(context, route, entry),
      RouteKind.REFERRERS => ListReferrers(context, route, entry),
      _ => Unhandled(context, logger_factory)
    };
  }

  private static IResult HandleWrite(HttpContext context,
                                     ILoggerFactory logger_factory) {
    context.Response.Headers[HttpHelpers.C_API_VERSION_HEADER] =
      HttpHelpers.C_API_VERSION;
    Route? route = Route.Parse(context.Request.Path.Value ?? "");
    return route == null ? Unhandled(context, logger_factory) : ReadOnly();
  }

  /// <summary>Pushes, deletes and blob uploads.</summary>
  private static IResult ReadOnly() {
    return HttpHelpers.Oci(
      StatusCodes.Status403Forbidden,
      OciError.C_DENIED,
      "requested access to the resource is denied: this registry is a " +
      "read-only mirror; images are added by uploading archives"
    );
  }

  private static async Task<IResult> GetManifestAsync(HttpContext context,
    Route route, RepositoryEntry entry, AcceptHandling accept,
    ManifestCache cache, CancellationToken ct) {
    ManifestEntry manifest;
    bool by_tag = !Digest.LooksLikeDigest(route.Reference!);
    if (by_tag) {
      if (!RepositoryName.IsValidTag(route.Reference!) ||
          !entry.TryGetTag(route.Reference!, out manifest)) {
        return HttpHelpers.Oci(
          StatusCodes.Status404NotFound,
          OciError.C_MANIFEST_UNKNOWN,
          "manifest unknown",
          $"unknown tag={route.Reference}"
        );
      }
    } else {
      IResult? invalid = ParseDigest(route.Reference!, out Digest digest);
      if (invalid != null) {
        return invalid;
      }

      if (!entry.TryGetManifest(digest, out manifest)) {
        return HttpHelpers.Oci(
          StatusCodes.Status404NotFound,
          OciError.C_MANIFEST_UNKNOWN,
          "manifest unknown",
          $"unknown manifest name={route.Name} revision={digest}"
        );
      }
    }

    string etag = $"\"{manifest.Digest}\"";
    if (HttpHelpers.IfNoneMatch(context.Request, etag)) {
      return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    if (accept == AcceptHandling.NEGOTIATE) {
      AcceptedTypes accepted = AcceptedTypes.Parse(context.Request);
      if (manifest.MediaType == MediaTypes.C_OCI_MANIFEST &&
          !accepted.OciManifest) {
        return HttpHelpers.Oci(
          StatusCodes.Status404NotFound,
          OciError.C_MANIFEST_UNKNOWN,
          "OCI manifest found, but accept header does not support OCI " +
          "manifests"
        );
      }

      if (manifest.MediaType == MediaTypes.C_OCI_INDEX && !accepted.OciIndex) {
        return HttpHelpers.Oci(
          StatusCodes.Status404NotFound,
          OciError.C_MANIFEST_UNKNOWN,
          "OCI index found, but accept header does not support OCI indexes"
        );
      }

      if (manifest.MediaType == MediaTypes.C_DOCKER_LIST &&
          by_tag &&
          !accepted.DockerList) {
        // distribution's fallback for old clients: the linux/amd64 image.
        // Another stored manifest is served; nothing is converted.
        byte[]? list = await cache.GetAsync(manifest.Digest, ct);
        Digest? child = list == null ? null : FindLinuxAmd64(list);
        if (child == null ||
            !entry.TryGetManifest(child.Value, out ManifestEntry image)) {
          return HttpHelpers.Oci(
            StatusCodes.Status404NotFound,
            OciError.C_MANIFEST_UNKNOWN,
            "manifest unknown",
            "no linux/amd64 image in the manifest list"
          );
        }

        if (image.MediaType == MediaTypes.C_DOCKER_MANIFEST &&
            !accepted.DockerManifest) {
          return HttpHelpers.Oci(
            StatusCodes.Status400BadRequest,
            OciError.C_MANIFEST_INVALID,
            "manifest invalid",
            "Schema 2 manifest not supported by client"
          );
        }

        manifest = image;
        etag = $"\"{manifest.Digest}\"";
      }
    }

    HttpResponse response = context.Response;
    response.Headers.ContentType = manifest.MediaType;
    response.Headers[HttpHelpers.C_DIGEST_HEADER] = manifest.Digest.ToString();
    response.Headers.ETag = etag;
    HttpHelpers.SetSafeContentHeaders(response);
    if (HttpMethods.IsHead(context.Request.Method)) {
      response.ContentLength = manifest.Size;
      return Results.Empty;
    }

    byte[]? bytes = await cache.GetAsync(manifest.Digest, ct);
    if (bytes == null) {
      response.Headers.Remove(HttpHelpers.C_DIGEST_HEADER);
      response.Headers.Remove("ETag");
      return HttpHelpers.Oci(
        StatusCodes.Status404NotFound,
        OciError.C_MANIFEST_UNKNOWN,
        "manifest unknown",
        $"the manifest {manifest.Digest} is not in storage"
      );
    }

    return Results.Bytes(bytes, manifest.MediaType);
  }

  /// <summary>The first <c>linux/amd64</c> entry of a manifest list.</summary>
  private static Digest? FindLinuxAmd64(byte[] list) {
    try {
      Manifest parsed = Manifest.Parse(list);
      return parsed.Manifests
                   .FirstOrDefault(
                     m => m.Platform is { Os: "linux", Architecture: "amd64" }
                   )
                   ?.Digest;
    } catch (InvalidManifestException) {
      return null;
    }
  }

  private static async Task<IResult> GetBlobAsync(HttpContext context,
                                                  Route route,
                                                  RepositoryEntry entry,
                                                  RegistryCatalog catalog,
                                                  BlobCache cache,
                                                  IObjectStore store,
                                                  BlobOptions options,
                                                  ILoggerFactory logger_factory,
                                                  CancellationToken ct) {
    IResult? invalid = ParseDigest(route.Reference!, out Digest digest);
    if (invalid != null) {
      return invalid;
    }

    // Like the registries: a blob is only served under a repository whose
    // manifests refer to it.
    if (!catalog.Blobs.TryGet(digest, out int id, out long size) ||
        !entry.HasBlob(id)) {
      return HttpHelpers.Oci(
        StatusCodes.Status404NotFound,
        OciError.C_BLOB_UNKNOWN,
        "blob unknown to registry",
        digest.ToString()
      );
    }

    HttpResponse response = context.Response;
    string etag = $"\"{digest}\"";
    response.Headers[HttpHelpers.C_DIGEST_HEADER] = digest.ToString();
    response.Headers.ETag = etag;
    response.Headers.CacheControl = C_BLOB_CACHE_;
    response.Headers.AcceptRanges = "bytes";
    HttpHelpers.SetSafeContentHeaders(response);
    if (HttpHelpers.IfNoneMatch(context.Request, etag)) {
      return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    (long offset, long length)? range = null;
    string range_header = context.Request.Headers.Range.ToString();
    if (range_header.Length > 0) {
      range = ParseRange(range_header, size);
      if (range == null) {
        response.Headers.ContentRange = $"bytes */{size}";
        return HttpHelpers.Oci(
          StatusCodes.Status416RangeNotSatisfiable,
          OciError.C_RANGE_INVALID,
          "invalid content range",
          range_header
        );
      }

      // A range covering everything is the whole blob.
      if (range.Value.offset == 0 && range.Value.length == size) {
        range = null;
      }
    }

    response.ContentType = MediaTypes.C_OCTET_STREAM;
    if (range != null) {
      response.StatusCode = StatusCodes.Status206PartialContent;
      response.Headers.ContentRange =
        $"bytes {range.Value.offset}-" +
        $"{range.Value.offset + range.Value.length - 1}/{size}";
      response.ContentLength = range.Value.length;
    } else {
      response.ContentLength = size;
    }

    if (HttpMethods.IsHead(context.Request.Method)) {
      return Results.Empty;
    }

    if (options.RedirectMinBytes > 0 && size >= options.RedirectMinBytes) {
      string? url = store.GetReadUrl(
        StorageKeys.Blob(digest),
        TimeSpan.FromMinutes(Math.Max(1, options.RedirectExpiryMinutes)),
        MediaTypes.C_OCTET_STREAM
      );
      if (url != null) {
        response.ContentLength = null;
        response.Headers.ContentRange = default;
        response.StatusCode = StatusCodes.Status307TemporaryRedirect;
        response.Headers.Location = url;
        return Results.Empty;
      }
    }

    if (size <= cache.MaxBytes) {
      byte[]? bytes = await cache.GetAsync(digest, ct);
      if (bytes != null) {
        ReadOnlyMemory<byte> body = range == null
                                      ? bytes
                                      : bytes.AsMemory(
                                        (int)range.Value.offset,
                                        (int)range.Value.length
                                      );
        await response.Body.WriteAsync(body, ct);
        return Results.Empty;
      }
    }

    await using ObjectReadStream? stream = await store.OpenReadAsync(
                                             StorageKeys.Blob(digest),
                                             range?.offset,
                                             range?.length,
                                             ct
                                           );
    if (stream == null) {
      logger_factory.CreateLogger(typeof(RegistryEndpoints))
                    .LogError(
                      "The blob {Digest} of {Repository} is not in storage",
                      digest,
                      entry.Name
                    );
      response.ContentLength = null;
      response.Headers.ContentRange = default;
      response.StatusCode = StatusCodes.Status200OK;
      return HttpHelpers.Oci(
        StatusCodes.Status404NotFound,
        OciError.C_BLOB_UNKNOWN,
        "blob unknown to registry",
        digest.ToString()
      );
    }

    await response.StartAsync(ct);
    await ResumingCopy.CopyAsync(
      store,
      StorageKeys.Blob(digest),
      range?.offset ?? 0,
      range?.length ?? size,
      stream,
      response.Body,
      logger_factory.CreateLogger(typeof(RegistryEndpoints)),
      ct
    );
    return Results.Empty;
  }

  /// <summary>
  ///   One range (<c>bytes=a-b</c>, <c>bytes=a-</c>, <c>bytes=-n</c>);
  ///   several ranges are answered with the first, like most registries'
  ///   storage. <c>null</c> when not satisfiable.
  /// </summary>
  public static (long Offset, long Length)? ParseRange(string header,
    long size) {
    if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) {
      return null;
    }

    string spec = header[6..].Split(',')[0].Trim();
    int dash = spec.IndexOf('-');
    if (dash < 0) {
      return null;
    }

    string first = spec[..dash].Trim();
    string last = spec[(dash + 1)..].Trim();
    if (first.Length == 0) {
      // The last n bytes.
      if (!long.TryParse(
            last,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out long suffix
          ) ||
          suffix == 0) {
        return null;
      }

      suffix = Math.Min(suffix, size);
      return (size - suffix, suffix);
    }

    if (!long.TryParse(
          first,
          NumberStyles.None,
          CultureInfo.InvariantCulture,
          out long start
        ) ||
        start >= size) {
      return null;
    }

    long end = size - 1;
    if (last.Length > 0) {
      if (!long.TryParse(
            last,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out end
          ) ||
          end < start) {
        return null;
      }

      end = Math.Min(end, size - 1);
    }

    return (start, end - start + 1);
  }

  private static IResult ListTags(HttpContext context, Route route,
                                  RepositoryEntry entry) {
    IResult? invalid = ParsePage(context.Request, out int? n, out string? last);
    if (invalid != null) {
      return invalid;
    }

    int start = entry.TagsAfter(last);
    int count = Math.Max(
      0,
      Math.Min(n ?? int.MaxValue, entry.TagCount - start)
    );
    if (n == 0) {
      count = 0;
    }

    if (n != null && start + count < entry.TagCount && count > 0) {
      context.Response.Headers.Link =
        $"</v2/{route.Name}/tags/list?last=" +
        $"{Uri.EscapeDataString(entry.Tags[start + count - 1])}&n={n}>; " +
        "rel=\"next\"";
    }

    return Json(
      writer => {
        writer.WriteString("name", route.Name);
        writer.WriteStartArray("tags");
        for (int i = start; i < start + count; i++) {
          writer.WriteStringValue(entry.Tags[i]);
        }

        writer.WriteEndArray();
      },
      "application/json"
    );
  }

  private static IResult ListReferrers(HttpContext context, Route route,
                                       RepositoryEntry entry) {
    IResult? invalid = ParseDigest(route.Reference!, out Digest digest);
    if (invalid != null) {
      return invalid;
    }

    string? filter = context.Request.Query["artifactType"].FirstOrDefault();
    if (!string.IsNullOrEmpty(filter)) {
      context.Response.Headers["OCI-Filters-Applied"] = "artifactType";
    }

    List<ReferrerEntry> referrers = entry.ReferrersOf(digest)
                                         .Where(
                                           r => string.IsNullOrEmpty(filter) ||
                                                r.ArtifactType == filter
                                         )
                                         .ToList();
    return Json(
      writer => {
        writer.WriteNumber("schemaVersion", 2);
        writer.WriteString("mediaType", MediaTypes.C_OCI_INDEX);
        writer.WriteStartArray("manifests");
        foreach (ReferrerEntry referrer in referrers) {
          writer.WriteStartObject();
          writer.WriteString("mediaType", referrer.MediaType);
          writer.WriteString("digest", referrer.Digest.ToString());
          writer.WriteNumber("size", referrer.Size);
          if (referrer.ArtifactType != null) {
            writer.WriteString("artifactType", referrer.ArtifactType);
          }

          if (referrer.Annotations != null) {
            writer.WritePropertyName("annotations");
            writer.WriteRawValue(referrer.Annotations);
          }

          writer.WriteEndObject();
        }

        writer.WriteEndArray();
      },
      MediaTypes.C_OCI_INDEX
    );
  }

  /// <summary>
  ///   <c>_catalog</c>: the repositories of the host's registry; on other
  ///   host names every repository with its registry in front.
  /// </summary>
  private static IResult ListCatalog(HttpContext context,
                                     RegistryMap registries,
                                     RegistryCatalog catalog) {
    IResult? invalid = ParsePage(context.Request, out int? n, out string? last);
    if (invalid != null) {
      return invalid;
    }

    RegistryOptions? host = registries.FindHost(context.Request.Host.Host);
    IReadOnlyList<string> names = host != null
                                    ? catalog.List(host.Name)
                                    : catalog.Registries()
                                             .Order(StringComparer.Ordinal)
                                             .SelectMany(
                                               r => catalog.List(r)
                                                 .Select(p => r + "/" + p)
                                             )
                                             .ToList();
    int start = 0;
    if (last != null) {
      start = names is List<string> list
                ? list.BinarySearch(last, StringComparer.Ordinal)
                : -1;
      start = start >= 0 ? start + 1 : ~start;
      if (start < 0) {
        start = names.Count;
      }
    }

    int count = Math.Max(0, Math.Min(n ?? int.MaxValue, names.Count - start));
    if (n != null && start + count < names.Count && count > 0) {
      context.Response.Headers.Link =
        $"</v2/_catalog?last={Uri.EscapeDataString(names[start + count - 1])}" +
        $"&n={n}>; rel=\"next\"";
    }

    return Json(
      writer => {
        writer.WriteStartArray("repositories");
        for (int i = start; i < start + count; i++) {
          writer.WriteStringValue(names[i]);
        }

        writer.WriteEndArray();
      },
      "application/json"
    );
  }

  private static IResult? ParsePage(HttpRequest request, out int? n,
                                    out string? last) {
    n = null;
    last = request.Query["last"].FirstOrDefault();
    string? text = request.Query["n"].FirstOrDefault();
    if (text == null) {
      return null;
    }

    if (!int.TryParse(
          text,
          NumberStyles.AllowLeadingSign,
          CultureInfo.InvariantCulture,
          out int value
        ) ||
        value < 0) {
      return HttpHelpers.Oci(
        StatusCodes.Status400BadRequest,
        OciError.C_PAGINATION_NUMBER_INVALID,
        "invalid number of results requested",
        new Dictionary<string, string> {
          ["n"] = text
        }
      );
    }

    n = value;
    return null;
  }

  private static IResult? ParseDigest(string text, out Digest digest) {
    if (Digest.TryParse(text, out digest)) {
      return null;
    }

    return HttpHelpers.Oci(
      StatusCodes.Status400BadRequest,
      OciError.C_DIGEST_INVALID,
      "provided digest did not match uploaded content",
      text.StartsWith(Digest.C_PREFIX, StringComparison.Ordinal)
        ? "invalid checksum digest format"
        : "unsupported digest algorithm"
    );
  }

  private static IResult Json(Action<Utf8JsonWriter> body, string type) {
    using MemoryStream buffer = new();
    using (Utf8JsonWriter writer = new(buffer, OciJson.S_WRITER)) {
      writer.WriteStartObject();
      body(writer);
      writer.WriteEndObject();
    }

    buffer.WriteByte((byte)'\n');
    return Results.Bytes(buffer.ToArray(), type);
  }

  /// <summary>
  ///   Paths no endpoint handles: logged, so that missing endpoints show up
  ///   when real clients are pointed at Bento.
  /// </summary>
  public static IResult Unhandled(HttpContext context,
                                  ILoggerFactory logger_factory) {
    logger_factory.CreateLogger("Bento.Unhandled")
                  .LogWarning(
                    "No endpoint for {Method} {Host}{Path}{Query} " +
                    "({UserAgent})",
                    context.Request.Method,
                    context.Request.Host.Value,
                    context.Request.Path,
                    context.Request.QueryString,
                    context.Request.Headers.UserAgent.ToString()
                  );
    return Results.Text(
      "404 page not found\n",
      "text/plain; charset=utf-8",
      statusCode: StatusCodes.Status404NotFound
    );
  }

  /// <summary>What a client accepts, as distribution reads it.</summary>
  private readonly record struct AcceptedTypes(
    bool OciManifest,
    bool OciIndex,
    bool DockerManifest,
    bool DockerList
  ) {
    /// <summary>
    ///   Media types of every <c>Accept</c> header; parameters and q-values
    ///   are ignored, and <c>*/*</c> does not count as accepting these.
    /// </summary>
    public static AcceptedTypes Parse(HttpRequest request) {
      bool oci_manifest = false;
      bool oci_index = false;
      bool docker_manifest = false;
      bool docker_list = false;
      foreach (string? value in request.Headers.Accept) {
        foreach (string part in (value ?? "").Split(',')) {
          string type = part.Split(';')[0].Trim().ToLowerInvariant();
          switch (type) {
            case MediaTypes.C_OCI_MANIFEST:
              oci_manifest = true;
              break;
            case MediaTypes.C_OCI_INDEX:
              oci_index = true;
              break;
            case MediaTypes.C_DOCKER_MANIFEST:
              docker_manifest = true;
              break;
            case MediaTypes.C_DOCKER_LIST:
              docker_list = true;
              break;
          }
        }
      }

      return new AcceptedTypes(
        oci_manifest,
        oci_index,
        docker_manifest,
        docker_list
      );
    }
  }

  private enum RouteKind {
    MANIFEST,
    BLOB,
    UPLOAD,
    TAGS,
    REFERRERS,
    CATALOG
  }

  /// <summary>
  ///   A <c>/v2/</c> path split into repository name and the rest. Names
  ///   contain slashes, so the path is read from the end.
  /// </summary>
  private sealed class Route {
    public required RouteKind Kind { get; init; }
    public required string Name { get; init; }
    public string? Reference { get; init; }

    public static Route? Parse(string path) {
      if (!path.StartsWith("/v2/", StringComparison.Ordinal)) {
        return null;
      }

      string rest = path[4..];
      if (rest is "_catalog" or "_catalog/") {
        return new Route {
          Kind = RouteKind.CATALOG,
          Name = ""
        };
      }

      if (rest.EndsWith("/tags/list", StringComparison.Ordinal)) {
        return Named(RouteKind.TAGS, rest[..^"/tags/list".Length], null);
      }

      int uploads = rest.LastIndexOf(
        "/blobs/uploads",
        StringComparison.Ordinal
      );
      if (uploads > 0) {
        return Named(RouteKind.UPLOAD, rest[..uploads], null);
      }

      foreach ((string marker, RouteKind kind) in new[] {
                 ("/manifests/", RouteKind.MANIFEST),
                 ("/blobs/", RouteKind.BLOB),
                 ("/referrers/", RouteKind.REFERRERS)
               }) {
        int at = rest.LastIndexOf(marker, StringComparison.Ordinal);
        if (at > 0) {
          string reference = rest[(at + marker.Length)..];
          if (reference.Length > 0 && !reference.Contains('/')) {
            return Named(kind, rest[..at], reference);
          }
        }
      }

      return null;
    }

    private static Route? Named(RouteKind kind, string name,
                                string? reference) {
      return name.Length == 0 || name.Contains("//")
               ? null
               : new Route {
                 Kind = kind,
                 Name = name,
                 Reference = reference
               };
    }
  }
}