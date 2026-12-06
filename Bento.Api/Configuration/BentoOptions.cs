namespace Bento.Api.Configuration;

/// <summary>
///   How a registry answers a client whose <c>Accept</c> header does not
///   include the stored manifest's type.
/// </summary>
public enum AcceptHandling {
  /// <summary>
  ///   Serve what is stored, whatever the client accepts (Docker Hub).
  /// </summary>
  STORED,

  /// <summary>
  ///   The rules of the distribution registry (v3), like ghcr.io: OCI
  ///   manifests and indexes only for clients that accept them; for a
  ///   Docker manifest list fetched by tag, the <c>linux/amd64</c> image.
  /// </summary>
  NEGOTIATE
}

/// <summary>A registry Bento answers for.</summary>
public sealed class RegistryOptions {
  /// <summary>
  ///   The registry's name in image references, e.g. <c>docker.io</c> or
  ///   <c>ghcr.io</c>.
  /// </summary>
  public string Name { get; set; } = "";

  /// <summary>
  ///   Further host names that mean this registry, e.g.
  ///   <c>registry-1.docker.io</c> for <c>docker.io</c>.
  /// </summary>
  public List<string> Aliases { get; set; } = [];

  public AcceptHandling Accept { get; set; } = AcceptHandling.NEGOTIATE;
}

/// <summary>
///   General server settings (configuration section <c>Bento</c>).
/// </summary>
public sealed class BentoOptions {
  public const string C_SECTION = "Bento";

  /// <summary>
  ///   Single key accepted (via <c>Authorization: Bearer</c> or
  ///   <c>X-Api-Key</c>) for uploads and administration.
  /// </summary>
  public string? ApiKey { get; set; }

  /// <summary>Additional accepted API keys, e.g. one per uploader.</summary>
  public List<string> ApiKeys { get; set; } = [];

  /// <summary>
  ///   The registries Bento impersonates; requests are told apart by their
  ///   <c>Host</c>.
  /// </summary>
  public List<RegistryOptions> Registries { get; set; } = [];

  /// <summary>
  ///   The registry for requests to any other host name (e.g. Bento's own),
  ///   unless the repository name starts with a registry
  ///   (<c>/v2/ghcr.io/org/app/...</c>).
  /// </summary>
  public string DefaultRegistry { get; set; } = "docker.io";

  /// <summary>Largest archive an upload may send (bytes).</summary>
  public long MaxArchiveBytes { get; set; } = 256L * 1024 * 1024 * 1024;

  /// <summary>
  ///   Largest size a gzipped archive may unpack to (bytes), so that gzip
  ///   bombs are rejected.
  /// </summary>
  public long MaxUnpackedBytes { get; set; } = 512L * 1024 * 1024 * 1024;

  /// <summary>Uploads processed at the same time; others wait.</summary>
  public int MaxConcurrentUploads { get; set; } = 4;

  /// <summary>
  ///   How long an upload waits for a free slot before it is answered with
  ///   503 (seconds).
  /// </summary>
  public double UploadQueueSeconds { get; set; } = 600;

  /// <summary>
  ///   Logs every request (method, host, path, status, client).
  /// </summary>
  public bool LogRequests { get; set; } = true;

  /// <summary>Memory for cached manifests, in megabytes.</summary>
  public int ManifestCacheMegabytes { get; set; } = 256;

  /// <summary>
  ///   Memory for recently pulled small blobs (configs, small layers), in
  ///   megabytes. <c>0</c> disables it.
  /// </summary>
  public int BlobCacheMegabytes { get; set; } = 256;

  /// <summary>Blobs up to this size (kilobytes) are cached.</summary>
  public int BlobCacheMaxKilobytes { get; set; } = 1024;

  public SyncOptions Sync { get; set; } = new();

  public IngestOptions Ingest { get; set; } = new();

  public BlobOptions Blobs { get; set; } = new();

  public GcOptions Gc { get; set; } = new();

  public IReadOnlyList<string> GetApiKeys() {
    List<string> keys = ApiKeys.Where(k => !string.IsNullOrWhiteSpace(k))
                               .Select(k => k.Trim())
                               .ToList();
    if (!string.IsNullOrWhiteSpace(ApiKey)) {
      keys.Add(ApiKey.Trim());
    }

    return keys;
  }
}

/// <summary>
///   How instances share the in-memory catalog through S3 (section
///   <c>Bento:Sync</c>).
/// </summary>
public sealed class SyncOptions {
  /// <summary>
  ///   How often (seconds) the change log is polled for repositories changed
  ///   through other instances. <c>0</c> disables polling (tests only).
  /// </summary>
  public double PollIntervalSeconds { get; set; } = 5;

  /// <summary>How often (minutes) a catalog snapshot is written.</summary>
  public double SnapshotIntervalMinutes { get; set; } = 15;

  /// <summary>
  ///   How long change log entries are kept after they are included in a
  ///   snapshot. Instances that fall further behind reload the snapshot.
  /// </summary>
  public double ChangeRetentionHours { get; set; } = 24;

  /// <summary>Parallel S3 reads when the catalog is rebuilt.</summary>
  public int RebuildParallelism { get; set; } = 32;

  /// <summary>
  ///   How often (minutes) repositories that lack blobs or manifests look
  ///   for them again.
  /// </summary>
  public double RecheckIntervalMinutes { get; set; } = 10;
}

/// <summary>How uploads are committed (section <c>Bento:Ingest</c>).</summary>
public sealed class IngestOptions {
  /// <summary>
  ///   When archives of one repository keep arriving, uploads are
  ///   acknowledged as soon as their record is stored and the repository is
  ///   rewritten at most this often (milliseconds).
  /// </summary>
  public int BatchDelayMilliseconds { get; set; } = 500;

  /// <summary>
  ///   A repository counts as busy (batched) while its previous commit ended
  ///   less than this long ago (milliseconds).
  /// </summary>
  public int BusyWindowMilliseconds { get; set; } = 2000;

  /// <summary>
  ///   Acknowledged records that are still not committed after this many
  ///   seconds (the instance stopped meanwhile) are committed by whichever
  ///   instance finds them first.
  /// </summary>
  public double RecoverAfterSeconds { get; set; } = 60;

  /// <summary>
  ///   Parts of one blob uploaded to S3 at the same time. Memory per upload
  ///   is about this times the part size (8 MiB or more).
  /// </summary>
  public int PartParallelism { get; set; } = 4;

  /// <summary>
  ///   Small blobs (configs, small layers) held in memory per upload until
  ///   the archive's manifests are known, in megabytes; beyond that they go
  ///   to S3 at once.
  /// </summary>
  public int SmallBlobMegabytes { get; set; } = 64;
}

/// <summary>How blobs are served (section <c>Bento:Blobs</c>).</summary>
public sealed class BlobOptions {
  /// <summary>
  ///   Blobs of at least this size (bytes) are answered with a redirect to
  ///   a presigned S3 URL instead of being streamed through Bento.
  ///   <c>0</c> (default) streams everything; clients then need not reach
  ///   S3 at all.
  /// </summary>
  public long RedirectMinBytes { get; set; }

  /// <summary>How long a presigned URL is valid (minutes).</summary>
  public double RedirectExpiryMinutes { get; set; } = 60;
}

/// <summary>Garbage collection (section <c>Bento:Gc</c>).</summary>
public sealed class GcOptions {
  /// <summary>
  ///   Unreferenced blobs and manifests younger than this (hours) are kept:
  ///   they may belong to an upload that is still running. Must be longer
  ///   than the longest upload.
  /// </summary>
  public double GraceHours { get; set; } = 24;

  /// <summary>
  ///   Multipart uploads older than this (hours) are aborted: they were left
  ///   by uploads that broke off.
  /// </summary>
  public double AbandonedUploadHours { get; set; } = 24;
}