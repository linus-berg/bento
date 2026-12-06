using System.Text.Json;
using Bento.Api.Json;
using Bento.Api.Oci;
using Bento.Api.Repositories;

namespace Bento.Api.Catalog;

/// <summary>What the catalog knows of one manifest.</summary>
public readonly record struct ManifestEntry(
  Digest Digest,
  int Size,
  string MediaType,
  bool Usable
);

/// <summary>A manifest that refers to another one (its subject).</summary>
public sealed class ReferrerEntry {
  public required Digest Subject { get; init; }
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public required int Size { get; init; }
  public string? ArtifactType { get; init; }

  /// <summary>The manifest's annotations as a JSON object, if any.</summary>
  public byte[]? Annotations { get; init; }
}

/// <summary>
///   One repository as the registry endpoints need it, in a compact,
///   immutable form: sorted arrays that are searched, never scanned. A
///   change replaces the whole entry.
/// </summary>
public sealed class RepositoryEntry {
  private const byte C_USABLE_ = 1;

  private readonly int[] blobs_;
  private readonly byte[] flags_;
  private readonly Digest[] manifests_;
  private readonly string[]? other_types_;
  private readonly int[] sizes_;
  private readonly int[] tag_targets_;
  private readonly string[] tags_;
  private readonly byte[] types_;

  public RepositoryEntry(RepositoryName name, long revision, string commit_id,
                         long modified_ticks, long last_arrived_ticks,
                         string? description, Digest[] manifests, int[] sizes,
                         byte[] types, string[]? other_types, byte[] flags,
                         string[] tags, int[] tag_targets, int[] blobs,
                         ReferrerEntry[] referrers, Digest[] waiting) {
    Name = name;
    Revision = revision;
    CommitId = commit_id;
    ModifiedTicks = modified_ticks;
    LastArrivedTicks = last_arrived_ticks;
    Description = description;
    manifests_ = manifests;
    sizes_ = sizes;
    types_ = types;
    other_types_ = other_types;
    flags_ = flags;
    tags_ = tags;
    tag_targets_ = tag_targets;
    blobs_ = blobs;
    Referrers = referrers;
    Waiting = waiting;
  }

  public RepositoryName Name { get; }
  public long Revision { get; }
  public string CommitId { get; }
  public long ModifiedTicks { get; }
  public long LastArrivedTicks { get; }
  public string? Description { get; }

  public int ManifestCount => manifests_.Length;
  public int TagCount => tags_.Length;

  /// <summary>Sorted by tag (ordinal), as tags/list returns them.</summary>
  public IReadOnlyList<string> Tags => tags_;

  /// <summary>Sorted by subject.</summary>
  public ReferrerEntry[] Referrers { get; }

  /// <summary>
  ///   Blobs and manifests this repository's manifests need and lack,
  ///   sorted.
  /// </summary>
  public Digest[] Waiting { get; }

  internal int[] BlobIds => blobs_;
  internal Digest[] ManifestDigests => manifests_;
  internal int[] Sizes => sizes_;
  internal byte[] Types => types_;
  internal string[]? OtherTypes => other_types_;
  internal byte[] Flags => flags_;
  internal int[] TagTargets => tag_targets_;

  public bool TryGetManifest(Digest digest, out ManifestEntry entry) {
    int index = Array.BinarySearch(manifests_, digest);
    if (index < 0) {
      entry = default;
      return false;
    }

    entry = Manifest(index);
    return true;
  }

  public bool TryGetTag(string tag, out ManifestEntry entry) {
    int index = Array.BinarySearch(tags_, tag, StringComparer.Ordinal);
    if (index < 0) {
      entry = default;
      return false;
    }

    entry = Manifest(tag_targets_[index]);
    return true;
  }

  public bool HasBlob(int id) {
    return Array.BinarySearch(blobs_, id) >= 0;
  }

  public bool IsWaitingFor(Digest digest) {
    return Array.BinarySearch(Waiting, digest) >= 0;
  }

  /// <summary>
  ///   Index of the first tag greater than <paramref name="last" />.
  /// </summary>
  public int TagsAfter(string? last) {
    if (last == null) {
      return 0;
    }

    int index = Array.BinarySearch(tags_, last, StringComparer.Ordinal);
    return index >= 0 ? index + 1 : ~index;
  }

  public IEnumerable<ReferrerEntry> ReferrersOf(Digest subject) {
    int low = 0;
    int high = Referrers.Length;
    while (low < high) {
      int middle = (low + high) / 2;
      if (Referrers[middle].Subject.CompareTo(subject) < 0) {
        low = middle + 1;
      } else {
        high = middle;
      }
    }

    for (int i = low;
         i < Referrers.Length && Referrers[i].Subject == subject;
         i++) {
      yield return Referrers[i];
    }
  }

  private ManifestEntry Manifest(int index) {
    byte code = types_[index];
    string type = MediaTypes.FromCode(code) ?? other_types_?[index] ?? "";
    return new ManifestEntry(
      manifests_[index],
      sizes_[index],
      type,
      (flags_[index] & C_USABLE_) != 0
    );
  }

  /// <summary>Builds the entry of a repository document.</summary>
  public static RepositoryEntry FromDocument(RepositoryName name,
                                             RepositoryDocument document,
                                             BlobTable blobs) {
    int count = document.Manifests.Count;
    Digest[] manifests = new Digest[count];
    int[] sizes = new int[count];
    byte[] types = new byte[count];
    byte[] flags = new byte[count];
    string[]? other = null;
    HashSet<int> blob_ids = [];
    List<ReferrerEntry> referrers = [];
    SortedSet<Digest> waiting = [];
    for (int i = 0; i < count; i++) {
      StoredManifest manifest = document.Manifests[i];
      manifests[i] = manifest.Digest;
      sizes[i] = (int)manifest.Size;
      types[i] = MediaTypes.Code(manifest.MediaType);
      if (types[i] == 0) {
        other ??= new string[count];
        other[i] = manifest.MediaType;
      }

      if (RepositoryState.IsUsable(document, manifest.Digest)) {
        flags[i] |= C_USABLE_;
      }

      foreach (BlobRef blob in manifest.Blobs) {
        if (!manifest.Missing.Contains(blob.Digest)) {
          blob_ids.Add(blobs.GetOrAdd(blob.Digest, blob.Size));
        }
      }

      waiting.UnionWith(manifest.Missing);
      if (manifest.Subject != null) {
        referrers.Add(
          new ReferrerEntry {
            Subject = manifest.Subject.Value,
            Digest = manifest.Digest,
            MediaType = manifest.MediaType,
            Size = (int)manifest.Size,
            ArtifactType = manifest.ArtifactType,
            Annotations = manifest.Annotations is { Count: > 0 }
                            ? JsonSerializer.SerializeToUtf8Bytes(
                              manifest.Annotations,
                              BentoJson.S_CONTEXT.DictionaryStringString
                            )
                            : null
          }
        );
      }
    }

    string[] tags = document.Tags.Keys.ToArray();
    int[] targets = new int[tags.Length];
    for (int i = 0; i < tags.Length; i++) {
      targets[i] = Array.BinarySearch(manifests, document.Tags[tags[i]]);
    }

    // Tags whose manifest is gone (cannot happen in a consistent document).
    if (targets.Any(t => t < 0)) {
      List<int> keep = Enumerable.Range(0, tags.Length)
                                 .Where(i => targets[i] >= 0)
                                 .ToList();
      tags = keep.Select(i => tags[i]).ToArray();
      targets = keep.Select(i => targets[i]).ToArray();
    }

    int[] blob_array = blob_ids.ToArray();
    Array.Sort(blob_array);
    referrers.Sort(
      (a, b) => a.Subject != b.Subject
                  ? a.Subject.CompareTo(b.Subject)
                  : a.Digest.CompareTo(b.Digest)
    );
    return new RepositoryEntry(
      name,
      document.Revision,
      document.CommitId,
      document.Modified.UtcTicks,
      document.LastArrived?.UtcTicks ?? 0,
      document.Description,
      manifests,
      sizes,
      types,
      other,
      flags,
      tags,
      targets,
      blob_array,
      referrers.ToArray(),
      waiting.ToArray()
    );
  }
}