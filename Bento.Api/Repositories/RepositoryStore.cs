using System.Runtime.CompilerServices;
using System.Text.Json;
using Bento.Api.Json;
using Bento.Api.Oci;
using Bento.Api.Storage;

namespace Bento.Api.Repositories;

/// <summary>A repository document with the ETag it was read with.</summary>
public sealed class StoredDocument {
  public required RepositoryDocument Document { get; init; }
  public required string? ETag { get; init; }
}

/// <summary>
///   Reads and writes repository documents and records. Recently used
///   documents are kept in memory and revalidated with conditional GETs, so
///   re-reading an unchanged document costs one small request.
/// </summary>
public sealed class RepositoryStore(
  IObjectStore store,
  ILogger<RepositoryStore> logger
) {
  // Memory for cached documents (estimated).
  private const long C_CACHE_BYTES_ = 256L * 1024 * 1024;

  private readonly LruCache<string, StoredDocument> cache_ =
    new(C_CACHE_BYTES_);

  /// <summary>
  ///   The current document from S3 (revalidating a cached copy). The
  ///   result is shared: copy it (<see cref="Copy" />) before changing it.
  /// </summary>
  public async Task<StoredDocument?> LoadAsync(RepositoryName name,
                                               CancellationToken ct) {
    string key = StorageKeys.Document(name);
    StoredDocument? cached = cache_.Get(key);
    ConditionalRead read = await store.GetIfChangedAsync(
                             key,
                             cached?.ETag,
                             ct
                           );
    if (read.NotModified && cached != null) {
      return cached;
    }

    if (read.Object == null) {
      cache_.Remove(key);
      return null;
    }

    RepositoryDocument document = BentoJson.DeserializeGzip(
                                    read.Object.Content,
                                    BentoJson.S_CONTEXT.RepositoryDocument
                                  ) ??
                                  throw new InvalidDataException(
                                    $"Empty repository document {key}"
                                  );
    StoredDocument loaded = new() {
      Document = document,
      ETag = read.Object.Info.ETag
    };
    cache_.Set(key, loaded, EstimateSize(read.Object.Content.Length));
    return loaded;
  }

  /// <summary>
  ///   Writes a document unless another writer changed it since
  ///   <paramref name="if_match" /> (<c>null</c>: it must not exist yet).
  /// </summary>
  /// <exception cref="PreconditionFailedException">
  ///   Lost against another writer.
  /// </exception>
  public async Task<string?> SaveAsync(RepositoryName name,
                                       RepositoryDocument document,
                                       string? if_match,
                                       CancellationToken ct) {
    string key = StorageKeys.Document(name);
    byte[] content = BentoJson.SerializeGzip(
      document,
      BentoJson.S_CONTEXT.RepositoryDocument
    );
    try {
      string? etag = await store.PutAsync(
                       key,
                       content,
                       new PutOptions {
                         ContentType = "application/gzip",
                         IfMatch = if_match,
                         IfNoneMatch = if_match == null,
                         Metadata = new Dictionary<string, string> {
                           ["revision"] = document.Revision.ToString(
                             System.Globalization.CultureInfo.InvariantCulture
                           )
                         }
                       },
                       ct
                     );
      cache_.Set(
        key,
        new StoredDocument {
          Document = document,
          ETag = etag
        },
        EstimateSize(content.Length)
      );
      return etag;
    } catch (PreconditionFailedException) {
      cache_.Remove(key);
      throw;
    }
  }

  public async Task DeleteAsync(RepositoryName name, CancellationToken ct) {
    string key = StorageKeys.Document(name);
    cache_.Remove(key);
    await store.DeleteAsync(key, ct);
  }

  /// <summary>
  ///   Writes a record unless it exists (records are immutable).
  /// </summary>
  /// <returns><c>false</c> when it was there already.</returns>
  public async Task<bool> PutRecordAsync(RecordDocument record,
                                         CancellationToken ct) {
    RepositoryName name = RepositoryName.TryParse(
                            record.Repository,
                            out RepositoryName? parsed
                          )
                            ? parsed
                            : throw new ArgumentException(
                                $"Bad repository {record.Repository}"
                              );
    try {
      await store.PutAsync(
        StorageKeys.Record(name, record.Id),
        BentoJson.SerializeGzip(record, BentoJson.S_CONTEXT.RecordDocument),
        new PutOptions {
          ContentType = "application/gzip",
          IfNoneMatch = true
        },
        ct
      );
      return true;
    } catch (PreconditionFailedException) {
      return false;
    }
  }

  public async Task<RecordDocument?> GetRecordAsync(RepositoryName name,
                                                    string id,
                                                    CancellationToken ct) {
    StoredObject? stored = await store.GetAsync(
                             StorageKeys.Record(name, id),
                             ct
                           );
    return stored == null ? null : ReadRecord(stored);
  }

  public RecordDocument? ReadRecord(StoredObject stored) {
    try {
      return BentoJson.DeserializeGzip(
        stored.Content,
        BentoJson.S_CONTEXT.RecordDocument
      );
    } catch (Exception ex) when (ex is JsonException or InvalidDataException) {
      logger.LogWarning(
        ex,
        "Ignoring unreadable record {Key}",
        stored.Info.Key
      );
      return null;
    }
  }

  /// <summary>Repositories that have a document, in key order.</summary>
  public async IAsyncEnumerable<RepositoryName> ListRepositoriesAsync(
    [EnumeratorCancellation] CancellationToken ct) {
    await foreach (ObjectInfo item in store.ListAsync(
                     StorageKeys.C_REPOSITORIES_PREFIX,
                     null,
                     ct
                   )) {
      RepositoryName? name = StorageKeys.RepositoryFromDocumentKey(item.Key);
      if (name != null) {
        yield return name;
      }
    }
  }

  /// <summary>
  ///   Record ids grouped by repository (record keys list in repository
  ///   order).
  /// </summary>
  public async IAsyncEnumerable<(RepositoryName Name, List<string> Records)>
    ListRecordGroupsAsync([EnumeratorCancellation] CancellationToken ct) {
    RepositoryName? current = null;
    List<string> ids = [];
    await foreach (ObjectInfo item in store.ListAsync(
                     StorageKeys.C_RECORDS_PREFIX,
                     null,
                     ct
                   )) {
      (RepositoryName Repository, string RecordId)? parsed =
        StorageKeys.SplitRecordKey(item.Key);
      if (parsed == null) {
        continue;
      }

      if (current != null && !current.Equals(parsed.Value.Repository)) {
        yield return (current, ids);
        ids = [];
      }

      current = parsed.Value.Repository;
      ids.Add(parsed.Value.RecordId);
    }

    if (current != null) {
      yield return (current, ids);
    }
  }

  /// <summary>A deep copy to change without touching the cached one.</summary>
  public static RepositoryDocument Copy(RepositoryDocument document) {
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(
      document,
      BentoJson.S_CONTEXT.RepositoryDocument
    );
    return JsonSerializer.Deserialize(
             json,
             BentoJson.S_CONTEXT.RepositoryDocument
           ) ??
           throw new InvalidOperationException();
  }

  /// <summary>Documents take several times their compressed size.</summary>
  private static long EstimateSize(long compressed) {
    return compressed * 10;
  }
}