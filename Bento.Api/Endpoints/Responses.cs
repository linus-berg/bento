using Bento.Api.Oci;

namespace Bento.Api.Endpoints;

public sealed class ErrorResponse {
  public required string Error { get; init; }
}

public sealed class OperationResponse {
  public required string Status { get; init; }
  public string? Repository { get; init; }
  public string? Tag { get; init; }
  public Digest? Digest { get; init; }
  public string? Message { get; init; }
}

public sealed class UploadedArchive {
  public required Digest Digest { get; init; }
  public required long Size { get; init; }
  public required string Format { get; init; }
  public bool Gzip { get; init; }
}

public sealed class UploadedImage {
  public required string Reference { get; init; }
  public required string Repository { get; init; }
  public string? Tag { get; init; }
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public DateTimeOffset? Exported { get; init; }
  public string? ExportedFrom { get; init; }
  public string? TagStatus { get; init; }

  /// <summary>Where the tag points now (when not to this digest).</summary>
  public Digest? Current { get; init; }
}

public sealed class UploadCounts {
  public required int Total { get; init; }
  public required int New { get; init; }
  public long? StoredBytes { get; init; }
}

public sealed class UploadResponse {
  /// <summary>
  ///   <c>created</c>, <c>exists</c>, <c>accepted</c> or <c>deleted</c>.
  /// </summary>
  public required string Status { get; init; }

  public required UploadedArchive Archive { get; init; }
  public required List<UploadedImage> Images { get; init; }
  public required UploadCounts Manifests { get; init; }
  public required UploadCounts Blobs { get; init; }

  /// <summary>
  ///   Manifests that lack blobs or entries; later archives may bring them.
  /// </summary>
  public List<Digest>? Incomplete { get; init; }

  /// <summary>Manifests an administrator deleted (not added again).</summary>
  public List<Digest>? Deleted { get; init; }

  public List<string>? Warnings { get; init; }
}

public sealed class TagView {
  public required string Tag { get; init; }
  public Digest? Digest { get; init; }
  public bool Pinned { get; init; }
  public bool Removed { get; init; }
  public List<TagHistoryEntry> History { get; init; } = [];
}

/// <summary>
///   One digest a tag was exported with. Arrival times are when the
///   archives reached Bento: the only push dates it knows.
/// </summary>
public sealed class TagHistoryEntry {
  public required Digest Digest { get; init; }
  public DateTimeOffset? FirstExported { get; init; }
  public DateTimeOffset? LastExported { get; init; }
  public required DateTimeOffset FirstArrived { get; init; }
  public required DateTimeOffset LastArrived { get; init; }
}

public sealed class ManifestView {
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public required long Size { get; init; }
  public required DateTimeOffset Arrived { get; init; }
  public required bool Usable { get; init; }
  public List<Digest>? Children { get; init; }
  public List<Digest>? Missing { get; init; }
  public Digest? Subject { get; init; }
}

public sealed class RepositoryResponse {
  public required string Repository { get; init; }
  public required long Revision { get; init; }
  public required DateTimeOffset Modified { get; init; }
  public DateTimeOffset? LastArrived { get; init; }
  public string? Description { get; init; }
  public required List<TagView> Tags { get; init; }
  public required List<ManifestView> Manifests { get; init; }
  public List<Digest>? Deleted { get; init; }
}

public sealed class GcReport {
  public required DateTimeOffset Started { get; init; }
  public DateTimeOffset? Finished { get; set; }
  public required bool DryRun { get; init; }
  public string Status { get; set; } = "running";
  public long Repositories { get; set; }
  public long ReferencedBlobs { get; set; }
  public long ReferencedManifests { get; set; }
  public long ScannedBlobs { get; set; }
  public long ScannedManifests { get; set; }
  public long UnreferencedBlobs { get; set; }
  public long UnreferencedBytes { get; set; }
  public long UnreferencedManifests { get; set; }

  /// <summary>Unreferenced, but too young to remove (grace period).</summary>
  public long KeptYoung { get; set; }

  public long DeletedBlobs { get; set; }
  public long DeletedBytes { get; set; }
  public long DeletedManifests { get; set; }
  public long AbortedUploads { get; set; }

  /// <summary>Referenced blobs that are not in storage.</summary>
  public List<Digest> MissingBlobs { get; set; } = [];

  public string? Error { get; set; }
}

public sealed class StatisticsView {
  public long Commits { get; init; }
  public long Conflicts { get; init; }
  public long Uploads { get; init; }
  public long ActiveUploads { get; init; }
  public long ReceivedBytes { get; init; }
  public long ManifestCacheHits { get; init; }
  public long ManifestCacheMisses { get; init; }
  public long ManifestCacheBytes { get; init; }
  public long BlobCacheHits { get; init; }
  public long BlobCacheMisses { get; init; }
  public long BlobCacheBytes { get; init; }
  public long StorageGets { get; init; }
  public long StorageNotModified { get; init; }
  public long StorageHeads { get; init; }
  public long StoragePuts { get; init; }
  public long StorageParts { get; init; }
  public long StorageDeletes { get; init; }
  public long StorageLists { get; init; }
  public long StorageReadBytes { get; init; }
  public long StorageWrittenBytes { get; init; }
}

public sealed class HealthResponse {
  public required string Status { get; init; }
  public string? Version { get; init; }
  public long? Repositories { get; init; }
  public long? Manifests { get; init; }
  public long? Tags { get; init; }
  public long? Blobs { get; init; }
  public long? Waiting { get; init; }
  public string? Rebuild { get; init; }
  public GcReport? LastGc { get; init; }
  public StatisticsView? Stats { get; init; }
}