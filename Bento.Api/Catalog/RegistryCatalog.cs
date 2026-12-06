using System.Collections.Concurrent;
using Bento.Api.Oci;
using Bento.Api.Repositories;

namespace Bento.Api.Catalog;

/// <summary>
///   The in-memory catalog of every repository of every registry, so that
///   tags, manifests, blob permissions and unknown names are answered
///   without asking S3.
/// </summary>
public sealed class RegistryCatalog {
  private readonly ConcurrentDictionary<string, RepositoryEntry> entries_ =
    new(StringComparer.Ordinal);

  private readonly TaskCompletionSource ready_ =
    new(TaskCreationOptions.RunContinuationsAsynchronously);

  // Repositories that lack blobs or manifests (normally none or few).
  private readonly ConcurrentDictionary<string, RepositoryEntry> waiting_ =
    new(StringComparer.Ordinal);

  // Counts kept by hand: ConcurrentDictionary.Count takes every lock.
  private long count_;
  private long generation_;
  private long manifests_;
  private Listing? listing_;
  private long tags_;

  public BlobTable Blobs { get; } = new();

  public bool IsReady => ready_.Task.IsCompleted;
  public Task WhenReady => ready_.Task;

  /// <summary>Changes with every applied document (for snapshots).</summary>
  public long Generation => Interlocked.Read(ref generation_);

  public long RepositoryCount => Interlocked.Read(ref count_);
  public long ManifestCount => Interlocked.Read(ref manifests_);
  public long TagCount => Interlocked.Read(ref tags_);

  public void MarkReady() {
    ready_.TrySetResult();
  }

  /// <summary>Replaces everything (snapshot load or rebuild).</summary>
  public void Load(IEnumerable<RepositoryEntry> entries) {
    entries_.Clear();
    waiting_.Clear();
    long count = 0;
    long manifests = 0;
    long tags = 0;
    foreach (RepositoryEntry entry in entries) {
      string key = entry.Name.ToString();
      entries_[key] = entry;
      if (entry.Waiting.Length > 0) {
        waiting_[key] = entry;
      }

      count++;
      manifests += entry.ManifestCount;
      tags += entry.TagCount;
    }

    Interlocked.Exchange(ref count_, count);
    Interlocked.Exchange(ref manifests_, manifests);
    Interlocked.Exchange(ref tags_, tags);
    Interlocked.Increment(ref generation_);
    listing_ = null;
  }

  /// <summary>
  ///   Applies a repository's current document (<c>null</c>: deleted).
  /// </summary>
  public RepositoryEntry? Apply(RepositoryName name,
                                RepositoryDocument? document) {
    string key = name.ToString();
    RepositoryEntry? entry = document == null || document.Manifests.Count == 0
                               ? null
                               : RepositoryEntry.FromDocument(
                                 name,
                                 document,
                                 Blobs
                               );
    return Put(key, entry);
  }

  /// <summary>Puts an entry built elsewhere (or removes one).</summary>
  public RepositoryEntry? Put(string key, RepositoryEntry? entry) {
    while (true) {
      if (!entries_.TryGetValue(key, out RepositoryEntry? previous)) {
        if (entry == null) {
          return null;
        }

        if (!entries_.TryAdd(key, entry)) {
          continue;
        }

        Interlocked.Increment(ref count_);
      } else if (entry != null && IsOlder(entry, previous)) {
        // A slower writer with an older document lost the race.
        return previous;
      } else if (entry == null) {
        if (!entries_.TryRemove(
              new KeyValuePair<string, RepositoryEntry>(
                key,
                previous
              )
            )) {
          continue;
        }

        Interlocked.Decrement(ref count_);
      } else if (!entries_.TryUpdate(key, entry, previous)) {
        continue;
      }

      Interlocked.Add(
        ref manifests_,
        (entry?.ManifestCount ?? 0) - (previous?.ManifestCount ?? 0)
      );
      Interlocked.Add(
        ref tags_,
        (entry?.TagCount ?? 0) - (previous?.TagCount ?? 0)
      );
      if (entry is { Waiting.Length: > 0 }) {
        waiting_[key] = entry;
      } else {
        waiting_.TryRemove(key, out _);
      }

      Interlocked.Increment(ref generation_);
      listing_ = null;
      return entry;
    }
  }

  public RepositoryEntry? Find(RepositoryName name) {
    return entries_.TryGetValue(name.ToString(), out RepositoryEntry? entry)
             ? entry
             : null;
  }

  public IReadOnlyCollection<RepositoryEntry> GetAll() {
    return entries_.Values.ToList();
  }

  /// <summary>Repositories that wait for one of these digests.</summary>
  public List<RepositoryName> WaitingFor(IReadOnlyCollection<Digest> digests) {
    List<RepositoryName> result = [];
    if (digests.Count == 0) {
      return result;
    }

    foreach (RepositoryEntry entry in waiting_.Values) {
      if (digests.Any(entry.IsWaitingFor)) {
        result.Add(entry.Name);
      }
    }

    return result;
  }

  public IReadOnlyCollection<RepositoryEntry> Waiting() {
    return waiting_.Values.ToList();
  }

  /// <summary>Repository paths of a registry, sorted (for _catalog).</summary>
  public IReadOnlyList<string> List(string registry) {
    Listing listing = GetListing();
    return listing.ByRegistry.TryGetValue(registry, out List<string>? names)
             ? names
             : [];
  }

  /// <summary>The registries that have repositories.</summary>
  public IReadOnlyCollection<string> Registries() {
    return GetListing().ByRegistry.Keys;
  }

  private Listing GetListing() {
    Listing? listing = listing_;
    if (listing != null) {
      return listing;
    }

    Dictionary<string, List<string>> by_registry =
      new(StringComparer.Ordinal);
    foreach (RepositoryEntry entry in entries_.Values) {
      if (!by_registry.TryGetValue(
            entry.Name.Registry,
            out List<string>? names
          )) {
        names = [];
        by_registry[entry.Name.Registry] = names;
      }

      names.Add(entry.Name.Path);
    }

    foreach (List<string> names in by_registry.Values) {
      names.Sort(StringComparer.Ordinal);
    }

    listing = new Listing(by_registry);
    listing_ = listing;
    return listing;
  }

  private static bool IsOlder(RepositoryEntry candidate,
                              RepositoryEntry current) {
    return candidate.CommitId == current.CommitId ||
           (candidate.Revision < current.Revision &&
            candidate.ModifiedTicks <= current.ModifiedTicks);
  }

  private sealed record Listing(Dictionary<string, List<string>> ByRegistry);
}