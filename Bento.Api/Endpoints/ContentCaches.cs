using System.Collections.Concurrent;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Api.Endpoints;

/// <summary>
///   Manifests by digest. Content addressed, so cached copies never need
///   revalidating; concurrent misses for one digest share one S3 read (500
///   nodes pulling the same new image ask for the same few manifests).
/// </summary>
public sealed class ManifestCache(
  IObjectStore store,
  IOptions<BentoOptions> options,
  ILogger<ManifestCache> logger
) {
  private readonly LruCache<Digest, byte[]> cache_ =
    new(Math.Max(1, options.Value.ManifestCacheMegabytes) * 1024L * 1024);

  private readonly ConcurrentDictionary<Digest, Lazy<Task<byte[]?>>> loading_ =
    new();

  private long hits_;
  private long misses_;

  public long Hits => Interlocked.Read(ref hits_);
  public long Misses => Interlocked.Read(ref misses_);
  public long Size => cache_.Size;

  public async Task<byte[]?> GetAsync(Digest digest, CancellationToken ct) {
    byte[]? cached = cache_.Get(digest);
    if (cached != null) {
      Interlocked.Increment(ref hits_);
      return cached;
    }

    Interlocked.Increment(ref misses_);
    Lazy<Task<byte[]?>> load = loading_.GetOrAdd(
      digest,
      d => new Lazy<Task<byte[]?>>(() => LoadAsync(d))
    );
    try {
      return await load.Value.WaitAsync(ct);
    } finally {
      loading_.TryRemove(
        new KeyValuePair<Digest, Lazy<Task<byte[]?>>>(digest, load)
      );
    }
  }

  private async Task<byte[]?> LoadAsync(Digest digest) {
    StoredObject? stored = await store.GetAsync(
                             StorageKeys.Manifest(digest),
                             CancellationToken.None
                           );
    if (stored == null) {
      return null;
    }

    if (Digest.Compute(stored.Content) != digest) {
      logger.LogError("The stored manifest {Digest} is damaged", digest);
      return null;
    }

    cache_.Set(digest, stored.Content, stored.Content.Length + 64);
    return stored.Content;
  }
}

/// <summary>Small blobs (configs, small layers) recently pulled.</summary>
public sealed class BlobCache(
  IObjectStore store,
  IOptions<BentoOptions> options
) {
  private readonly LruCache<Digest, byte[]> cache_ =
    new(Math.Max(0, options.Value.BlobCacheMegabytes) * 1024L * 1024);

  private readonly ConcurrentDictionary<Digest, Lazy<Task<byte[]?>>> loading_ =
    new();

  private long hits_;
  private long misses_;

  public long MaxBytes =>
    options.Value.BlobCacheMegabytes <= 0
      ? 0
      : Math.Max(0, options.Value.BlobCacheMaxKilobytes) * 1024L;

  public long Hits => Interlocked.Read(ref hits_);
  public long Misses => Interlocked.Read(ref misses_);
  public long Size => cache_.Size;

  public async Task<byte[]?> GetAsync(Digest digest, CancellationToken ct) {
    byte[]? cached = cache_.Get(digest);
    if (cached != null) {
      Interlocked.Increment(ref hits_);
      return cached;
    }

    Interlocked.Increment(ref misses_);
    Lazy<Task<byte[]?>> load = loading_.GetOrAdd(
      digest,
      d => new Lazy<Task<byte[]?>>(() => LoadAsync(d))
    );
    try {
      return await load.Value.WaitAsync(ct);
    } finally {
      loading_.TryRemove(
        new KeyValuePair<Digest, Lazy<Task<byte[]?>>>(digest, load)
      );
    }
  }

  private async Task<byte[]?> LoadAsync(Digest digest) {
    StoredObject? stored = await store.GetAsync(
                             StorageKeys.Blob(digest),
                             CancellationToken.None
                           );
    if (stored == null || Digest.Compute(stored.Content) != digest) {
      return null;
    }

    cache_.Set(digest, stored.Content, stored.Content.Length + 64);
    return stored.Content;
  }
}

/// <summary>
///   Finds a repository: in the catalog once it is loaded, before that in
///   its document, so that pulls work while an instance starts.
/// </summary>
public sealed class RepositoryLookup(
  RegistryCatalog catalog,
  RepositoryStore repositories
) {
  private readonly LruCache<string, Loaded> loading_ = new(64L * 1024 * 1024);

  public async ValueTask<RepositoryEntry?> FindAsync(RepositoryName name,
    CancellationToken ct) {
    if (catalog.IsReady) {
      return catalog.Find(name);
    }

    StoredDocument? stored = await repositories.LoadAsync(name, ct);
    if (stored == null || stored.Document.Manifests.Count == 0) {
      return null;
    }

    string key = name.ToString();
    Loaded? cached = loading_.Get(key);
    if (cached != null && cached.ETag == stored.ETag) {
      return cached.Entry;
    }

    RepositoryEntry entry = RepositoryEntry.FromDocument(
      name,
      stored.Document,
      catalog.Blobs
    );
    loading_.Set(
      key,
      new Loaded(stored.ETag, entry),
      1024 + entry.ManifestCount * 64L
    );
    return entry;
  }

  private sealed record Loaded(string? ETag, RepositoryEntry Entry);
}