using Bento.Api.Oci;

namespace Bento.Api.Repositories;

/// <summary>A blob a manifest needs.</summary>
public sealed class BlobRef {
  public required Digest Digest { get; init; }
  public required long Size { get; init; }
}

/// <summary>What Bento knows of one manifest or index.</summary>
public sealed class ManifestRecord {
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public required long Size { get; init; }

  /// <summary>
  ///   Entries of an index (each a manifest of this repository).
  /// </summary>
  public List<Digest> Children { get; init; } = [];

  /// <summary>Config and layers (without non-distributable layers).</summary>
  public List<BlobRef> Blobs { get; init; } = [];

  /// <summary>The manifest a signature, SBOM or attestation is about.</summary>
  public Digest? Subject { get; init; }

  /// <summary>
  ///   For the referrers API: the manifest's <c>artifactType</c>, else its
  ///   config's media type.
  /// </summary>
  public string? ArtifactType { get; init; }

  /// <summary>
  ///   The manifest's annotations (shown by the referrers API).
  /// </summary>
  public Dictionary<string, string>? Annotations { get; init; }
}

/// <summary>A tag (or a bare digest) an archive named.</summary>
public sealed class ReferenceRecord {
  /// <summary><c>null</c> for an image named by digest only.</summary>
  public string? Tag { get; init; }

  public required Digest Digest { get; init; }

  /// <summary>
  ///   When the image was taken from its registry; orders several exports
  ///   of one tag. <c>null</c> when the archive does not say.
  /// </summary>
  public DateTimeOffset? Exported { get; init; }

  /// <summary>Where <see cref="Exported" /> came from.</summary>
  public string? ExportedFrom { get; init; }

  public string? Description { get; init; }
}

/// <summary>Facts about the archive a record came from.</summary>
public sealed class ArchiveInfo {
  public required Digest Digest { get; init; }
  public required long Size { get; init; }

  /// <summary>
  ///   <c>oci</c> or <c>docker</c> (the <c>docker save</c> format).
  /// </summary>
  public required string Format { get; init; }
}

/// <summary>An administrator's change to a repository.</summary>
public sealed class AdminAction {
  public const string C_PIN = "pin";
  public const string C_UNPIN = "unpin";
  public const string C_REMOVE_TAG = "remove-tag";
  public const string C_DELETE_MANIFEST = "delete-manifest";

  public required string Action { get; init; }
  public string? Tag { get; init; }
  public Digest? Digest { get; init; }

  /// <summary>
  ///   For <see cref="C_REMOVE_TAG" />: exports of the tag up to this time
  ///   stay hidden; newer ones bring it back.
  /// </summary>
  public DateTimeOffset? Until { get; init; }

  /// <summary>
  ///   For <see cref="C_DELETE_MANIFEST" />: remember the deletion, so a
  ///   repeated upload of the same archive does not bring it back.
  /// </summary>
  public bool Remember { get; init; }
}

/// <summary>
///   An immutable record of one change to a repository: what an archive
///   brought, or what an administrator did. A repository document is a pure
///   function of its records (archive records in any order, administrator
///   changes in the order they were made), so it can always be rebuilt.
/// </summary>
public sealed class RecordDocument {
  public const string C_ARCHIVE = "archive";
  public const string C_ADMIN = "admin";

  public required string Kind { get; init; }

  /// <summary>
  ///   <c>a-{hash of archive and names}</c> or <c>m-{ticks}-{guid}</c>; the
  ///   key in <c>records/</c>.
  /// </summary>
  public required string Id { get; init; }

  public required string Repository { get; init; }
  public required DateTimeOffset Arrived { get; init; }
  public ArchiveInfo? Archive { get; init; }
  public List<ReferenceRecord> References { get; init; } = [];
  public List<ManifestRecord> Manifests { get; init; } = [];
  public AdminAction? Admin { get; init; }

  /// <summary>
  ///   The id of an archive's record for one repository: the same archive
  ///   with the same names gives the same id (repeated uploads are
  ///   recognised), the same archive named differently (an upload with
  ///   <c>?tag=</c>) another one.
  /// </summary>
  public static string ArchiveId(Digest archive,
                                 IEnumerable<ReferenceRecord> references) {
    string names = string.Join(
      "\n",
      references.Select(r => $"{r.Tag}@{r.Digest}")
                .Order(StringComparer.Ordinal)
    );
    return "a-" +
           Digest.Compute(
                   System.Text.Encoding.UTF8.GetBytes($"{archive}\n{names}")
                 )
                 .Hex;
  }

  public static string AdminId(DateTimeOffset at) {
    return $"m-{at.UtcTicks:D19}-{Guid.NewGuid():N}";
  }
}