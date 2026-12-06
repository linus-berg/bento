using Bento.Api.Oci;

namespace Bento.Api.Repositories;

/// <summary>A manifest of a repository.</summary>
public sealed class StoredManifest {
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public required long Size { get; init; }
  public List<Digest> Children { get; init; } = [];
  public List<BlobRef> Blobs { get; init; } = [];
  public Digest? Subject { get; init; }
  public string? ArtifactType { get; init; }
  public Dictionary<string, string>? Annotations { get; init; }

  /// <summary>When an archive first brought it.</summary>
  public required DateTimeOffset Arrived { get; set; }

  /// <summary>
  ///   Blobs and child manifests that are not there (yet); a later archive
  ///   may bring them.
  /// </summary>
  public List<Digest> Missing { get; set; } = [];

  public static StoredManifest FromRecord(ManifestRecord record,
                                          DateTimeOffset arrived) {
    return new StoredManifest {
      Digest = record.Digest,
      MediaType = record.MediaType,
      Size = record.Size,
      Children = record.Children,
      Blobs = record.Blobs,
      Subject = record.Subject,
      ArtifactType = record.ArtifactType,
      Annotations = record.Annotations,
      Arrived = arrived,
      Missing = []
    };
  }
}

/// <summary>
///   That archives named <see cref="Tag" /> for <see cref="Digest" />:
///   the earliest and latest export times and arrival times seen. Merging
///   observations takes minimums and maximums, so the result does not depend
///   on the order archives arrive in, or on how often.
/// </summary>
public sealed class Observation {
  public required string Tag { get; init; }
  public required Digest Digest { get; init; }
  public DateTimeOffset? FirstExported { get; set; }
  public DateTimeOffset? LastExported { get; set; }
  public required DateTimeOffset FirstArrived { get; set; }
  public required DateTimeOffset LastArrived { get; set; }
  public string? Description { get; set; }
}

public sealed class Pin {
  public required Digest Digest { get; init; }
  public required DateTimeOffset At { get; init; }
}

public sealed class TagRemoval {
  /// <summary>Exports up to this time stay hidden.</summary>
  public DateTimeOffset? Until { get; init; }

  public required DateTimeOffset At { get; init; }
}

public sealed class Deletion {
  public required DateTimeOffset At { get; init; }

  /// <summary>
  ///   The manifest whose deletion took this one along (an index's
  ///   entries), so that forgetting the deletion forgets them too.
  /// </summary>
  public Digest? Root { get; init; }
}

/// <summary>
///   Everything about one repository, in
///   <c>repositories/{registry}/{repository}/@document.json.gz</c>. It is
///   derived from the repository's records and is the commit point: an
///   archive's images exist once the document lists them.
/// </summary>
public sealed class RepositoryDocument {
  public required string Repository { get; init; }
  public long Revision { get; set; }

  /// <summary>
  ///   New for every commit; caches use it with the revision (revisions
  ///   start again when a repository is deleted and created again).
  /// </summary>
  public string CommitId { get; set; } = "";

  public DateTimeOffset Modified { get; set; }

  /// <summary>Sorted by digest.</summary>
  public List<StoredManifest> Manifests { get; set; } = [];

  /// <summary>Sorted by tag, then digest.</summary>
  public List<Observation> Observations { get; set; } = [];

  public SortedDictionary<string, Pin> Pins { get; set; } =
    new(StringComparer.Ordinal);

  public SortedDictionary<string, TagRemoval> RemovedTags { get; set; } =
    new(StringComparer.Ordinal);

  /// <summary>
  ///   Manifests an administrator deleted and that stay deleted.
  /// </summary>
  public SortedDictionary<string, Deletion> Deleted { get; set; } =
    new(StringComparer.Ordinal);

  /// <summary>The tags as resolved from the rest (derived).</summary>
  public SortedDictionary<string, Digest> Tags { get; set; } =
    new(StringComparer.Ordinal);

  public string? Description { get; set; }

  /// <summary>When an archive last brought something.</summary>
  public DateTimeOffset? LastArrived { get; set; }

  public StoredManifest? Find(Digest digest) {
    int index = Manifests.BinarySearch(
      new StoredManifest {
        Digest = digest,
        MediaType = "",
        Size = 0,
        Arrived = default
      },
      S_BY_DIGEST
    );
    return index >= 0 ? Manifests[index] : null;
  }

  public static readonly IComparer<StoredManifest> S_BY_DIGEST =
    Comparer<StoredManifest>.Create((a, b) => a.Digest.CompareTo(b.Digest));
}