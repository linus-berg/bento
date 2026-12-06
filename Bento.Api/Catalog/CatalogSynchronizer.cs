using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Bento.Api.Configuration;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Api.Catalog;

/// <summary>What a rebuild re-derives.</summary>
public enum RebuildScope {
  /// <summary>The catalog, from the repository documents.</summary>
  CATALOG,

  /// <summary>Also the repository documents, from the records.</summary>
  DOCUMENTS
}

/// <summary>
///   Keeps this instance's catalog in step with S3: loads the snapshot (or
///   rebuilds it from the repository documents), applies the change log,
///   writes snapshots, and commits records that were acknowledged by an
///   instance that stopped before committing them.
/// </summary>
public sealed class CatalogSynchronizer(
  IObjectStore store,
  RepositoryStore repositories,
  RepositoryCommitter committer,
  RegistryCatalog catalog,
  ChangeFeed feed,
  IOptions<BentoOptions> options,
  ILogger<CatalogSynchronizer> logger
) {
  private const string C_WATERMARK_METADATA_ = "watermark";
  private const int C_POLL_PARALLELISM_ = 16;

  private readonly SemaphoreSlim gate_ = new(1, 1);
  private DateTimeOffset last_snapshot_ = DateTimeOffset.MinValue;
  private volatile string? rebuild_status_;

  // After a rebuild the documents already contain every change older than
  // this.
  private long rebuilt_at_ticks_;
  private bool snapshot_due_;
  private long snapshot_generation_ = -1;

  private SyncOptions Sync => options.Value.Sync;

  /// <summary>Progress of a running (or the last) rebuild.</summary>
  public string? RebuildStatus => rebuild_status_;

  public async Task InitializeAsync(CancellationToken ct) {
    await gate_.WaitAsync(ct);
    try {
      logger.LogInformation("Storage: {Storage}", store.Description);
      await store.InitializeAsync(ct);
      await LoadCoreAsync(ct);
      catalog.MarkReady();
      logger.LogInformation(
        "Catalog ready: {Repositories:N0} repositories, {Manifests:N0} " +
        "manifests, {Tags:N0} tags, {Blobs:N0} blobs",
        catalog.RepositoryCount,
        catalog.ManifestCount,
        catalog.TagCount,
        catalog.Blobs.Count
      );
    } finally {
      gate_.Release();
    }

    if (snapshot_due_) {
      await WriteSnapshotAsync(ct);
    }
  }

  /// <summary>Applies changes made by other instances.</summary>
  public async Task PollAsync(CancellationToken ct) {
    await gate_.WaitAsync(ct);
    try {
      await ApplyChangesAsync(ct);
    } finally {
      gate_.Release();
    }
  }

  /// <summary>
  ///   Commits records whose upload was acknowledged but never committed
  ///   (the instance stopped first). Any instance may do it; committing a
  ///   record twice changes nothing.
  /// </summary>
  public async Task<int> RecoverPendingAsync(CancellationToken ct) {
    TimeSpan age = TimeSpan.FromSeconds(
      Math.Max(1, options.Value.Ingest.RecoverAfterSeconds)
    );
    List<(RepositoryName Name, string Id, string Key)> stale = [];
    await foreach (ObjectInfo item in store.ListAsync(
                     StorageKeys.C_PENDING_PREFIX,
                     null,
                     ct
                   )) {
      if (DateTimeOffset.UtcNow - item.LastModified < age) {
        continue;
      }

      (RepositoryName Repository, string RecordId)? parsed =
        StorageKeys.SplitPendingKey(item.Key);
      if (parsed != null &&
          !committer.IsQueued(parsed.Value.Repository, parsed.Value.RecordId)) {
        stale.Add((parsed.Value.Repository, parsed.Value.RecordId, item.Key));
      }
    }

    int recovered = 0;
    foreach ((RepositoryName name, string id, string key) in stale) {
      RecordDocument? record = await repositories.GetRecordAsync(name, id, ct);
      if (record != null) {
        ChangeResult result =
          await committer.ApplyAsync(name, record, null, false, ct);
        if (result.Status == ChangeStatus.CREATED) {
          recovered++;
        }
      }

      await store.DeleteAsync(key, ct);
    }

    if (recovered > 0) {
      logger.LogInformation(
        "Committed {Count} acknowledged archive(s) another instance left " +
        "behind",
        recovered
      );
    }

    return recovered;
  }

  /// <summary>
  ///   Lets repositories that lack blobs or manifests look for them again
  ///   (they may have arrived through another instance, or a repository of
  ///   another registry).
  /// </summary>
  public int RecheckWaiting() {
    int count = 0;
    foreach (RepositoryEntry entry in catalog.Waiting()) {
      committer.RequestRecheck(entry.Name);
      count++;
    }

    return count;
  }

  /// <summary>
  ///   Writes a snapshot when one is due and no other instance wrote one
  ///   recently. Also notices when this instance fell so far behind that
  ///   the change log no longer covers the gap, and reloads.
  /// </summary>
  public async Task<bool> MaybeWriteSnapshotAsync(CancellationToken ct) {
    TimeSpan interval = TimeSpan.FromMinutes(Sync.SnapshotIntervalMinutes);
    DateTimeOffset now = DateTimeOffset.UtcNow;
    if (!snapshot_due_ && now - last_snapshot_ < interval) {
      return false;
    }

    if (!snapshot_due_ && catalog.Generation == snapshot_generation_) {
      last_snapshot_ = now;
      return false;
    }

    ObjectInfo? current = await store.HeadAsync(StorageKeys.C_SNAPSHOT, ct);
    if (current != null && await ReloadIfBehindAsync(current, ct)) {
      return false;
    }

    if (!snapshot_due_ &&
        current != null &&
        now - current.LastModified < interval) {
      last_snapshot_ = current.LastModified;
      return false;
    }

    await WriteSnapshotAsync(ct);
    return true;
  }

  public async Task WriteSnapshotAsync(CancellationToken ct) {
    await gate_.WaitAsync(ct);
    string path = Path.Combine(
      Path.GetTempPath(),
      $"bento-snapshot-{Guid.NewGuid():N}.bin.gz"
    );
    try {
      long generation = catalog.Generation;
      (long watermark, List<string> recent) = feed.GetCheckpoint();
      CatalogSnapshot snapshot = new() {
        Created = DateTimeOffset.UtcNow,
        WatermarkTicks = watermark,
        RecentChanges = recent,
        Repositories = catalog.GetAll()
      };
      await using (FileStream file = File.Create(path)) {
        snapshot.Write(file, catalog.Blobs);
      }

      long size = new FileInfo(path).Length;
      await store.PutFileAsync(
        StorageKeys.C_SNAPSHOT,
        path,
        new PutOptions {
          ContentType = "application/gzip",
          Metadata = new Dictionary<string, string> {
            [C_WATERMARK_METADATA_] =
              watermark.ToString(CultureInfo.InvariantCulture)
          }
        },
        ct
      );
      last_snapshot_ = snapshot.Created;
      snapshot_generation_ = generation;
      snapshot_due_ = false;
      long cutoff = watermark -
                    TimeSpan.FromHours(Sync.ChangeRetentionHours).Ticks;
      int removed = await feed.DeleteOlderThanAsync(cutoff, ct);
      logger.LogInformation(
        "Wrote catalog snapshot: {Repositories:N0} repositories, " +
        "{Size:N0} bytes; removed {Removed} old change(s)",
        snapshot.Repositories.Count,
        size,
        removed
      );
    } finally {
      gate_.Release();
      File.Delete(path);
    }
  }

  /// <summary>
  ///   Rebuilds from the source of truth and writes a new snapshot
  ///   (recovery after a lost or damaged snapshot or documents).
  /// </summary>
  public async Task RebuildAsync(RebuildScope scope, CancellationToken ct) {
    rebuild_status_ = $"running ({scope.ToString().ToLowerInvariant()})";
    try {
      if (scope == RebuildScope.DOCUMENTS) {
        await RegenerateDocumentsAsync(ct);
      }

      await gate_.WaitAsync(ct);
      try {
        long started = DateTime.UtcNow.Ticks;
        await RebuildCoreAsync(false, ct);
        await ApplyChangesAsync(ct);
        await ReapplyChangesAsync(started, ct);
      } finally {
        gate_.Release();
      }

      await WriteSnapshotAsync(ct);
      rebuild_status_ = $"done at {DateTimeOffset.UtcNow:u} " +
                        $"({catalog.RepositoryCount:N0} repositories)";
    } catch (Exception ex) {
      rebuild_status_ = $"failed: {ex.Message}";
      throw;
    }
  }

  /// <summary>
  ///   Derives every repository document again from its records.
  /// </summary>
  private async Task RegenerateDocumentsAsync(CancellationToken ct) {
    logger.LogInformation("Regenerating repository documents from records");
    int done = 0;
    ConcurrentBag<Exception> failures = [];
    await Parallel.ForEachAsync(
      repositories.ListRecordGroupsAsync(ct),
      new ParallelOptions {
        MaxDegreeOfParallelism = Math.Max(1, Sync.RebuildParallelism / 4),
        CancellationToken = ct
      },
      async (group, token) => {
        try {
          List<RecordDocument> records = [];
          foreach (string id in group.Records) {
            RecordDocument? record =
              await repositories.GetRecordAsync(group.Name, id, token);
            if (record != null) {
              records.Add(record);
            }
          }

          await committer.SubmitAsync(
            group.Name,
            new Regenerate(records),
            token
          );
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          failures.Add(ex);
          logger.LogWarning(
            ex,
            "Could not regenerate {Repository}",
            group.Name
          );
        }

        int count = Interlocked.Increment(ref done);
        if (count % 1000 == 0) {
          rebuild_status_ = $"running: {count:N0} repositories regenerated";
        }
      }
    );
    logger.LogInformation(
      "Regenerated {Count:N0} repositories, {Failed} failed",
      done,
      failures.Count
    );
  }

  private async Task LoadCoreAsync(CancellationToken ct) {
    long started = DateTime.UtcNow.Ticks;
    if (!await TryLoadSnapshotAsync(ct)) {
      await RebuildCoreAsync(true, ct);
    }

    await ApplyChangesAsync(ct);
    await ReapplyChangesAsync(started, ct);
  }

  /// <param name="fresh">
  ///   There is no snapshot: start the change log anew.
  /// </param>
  /// <param name="ct">Cancellation.</param>
  private async Task RebuildCoreAsync(bool fresh, CancellationToken ct) {
    logger.LogInformation("Rebuilding the catalog from repository documents");
    DateTime started = DateTime.UtcNow;
    if (fresh) {
      rebuilt_at_ticks_ = started.Ticks - ChangeFeed.S_WINDOW.Ticks;
      feed.Reset(0, []);
    }

    List<RepositoryName> names = [];
    await foreach (RepositoryName name in
                   repositories.ListRepositoriesAsync(ct)) {
      names.Add(name);
    }

    ConcurrentBag<RepositoryEntry> entries = [];
    int loaded = 0;
    await Parallel.ForEachAsync(
      names,
      new ParallelOptions {
        MaxDegreeOfParallelism = Math.Max(1, Sync.RebuildParallelism),
        CancellationToken = ct
      },
      async (name, token) => {
        RepositoryDocument? document = await ReadDocumentAsync(name, token);
        if (document is { Manifests.Count: > 0 }) {
          entries.Add(
            RepositoryEntry.FromDocument(name, document, catalog.Blobs)
          );
        }

        int count = Interlocked.Increment(ref loaded);
        if (count % 10_000 == 0) {
          rebuild_status_ =
            $"running: {count:N0} of {names.Count:N0} repositories loaded";
          logger.LogInformation(
            "Loaded {Count:N0} of {Total:N0} repositories",
            count,
            names.Count
          );
        }
      }
    );
    catalog.Load(entries);
    snapshot_due_ = true;
    logger.LogInformation(
      "Rebuilt the catalog with {Count:N0} repositories in {Elapsed:0.0} s",
      entries.Count,
      (DateTime.UtcNow - started).TotalSeconds
    );
  }

  /// <summary>Reads a document without filling the document cache.</summary>
  private async Task<RepositoryDocument?> ReadDocumentAsync(RepositoryName name,
    CancellationToken ct) {
    StoredObject? stored = await store.GetAsync(StorageKeys.Document(name), ct);
    if (stored == null) {
      return null;
    }

    try {
      return Json.BentoJson.DeserializeGzip(
        stored.Content,
        Json.BentoJson.S_CONTEXT.RepositoryDocument
      );
    } catch (Exception ex) when (ex is JsonException or InvalidDataException) {
      logger.LogWarning(ex, "Ignoring unreadable document of {Name}", name);
      return null;
    }
  }

  private async Task<bool> TryLoadSnapshotAsync(CancellationToken ct) {
    string path = Path.Combine(
      Path.GetTempPath(),
      $"bento-snapshot-{Guid.NewGuid():N}.bin.gz"
    );
    try {
      DateTimeOffset modified;
      await using (ObjectReadStream? stream = await store.OpenReadAsync(
                                                StorageKeys.C_SNAPSHOT,
                                                null,
                                                null,
                                                ct
                                              )) {
        if (stream == null) {
          return false;
        }

        modified = stream.Info.LastModified;
        await using FileStream file = File.Create(path);
        await stream.Stream.CopyToAsync(file, ct);
      }

      DateTime started = DateTime.UtcNow;
      CatalogSnapshot snapshot;
      try {
        await using FileStream file = File.OpenRead(path);
        snapshot = CatalogSnapshot.Read(file, catalog.Blobs);
      } catch (InvalidDataException ex) {
        logger.LogWarning(ex, "The catalog snapshot is unreadable; rebuilding");
        return false;
      }

      catalog.Load(snapshot.Repositories);
      feed.Reset(snapshot.WatermarkTicks, snapshot.RecentChanges);
      rebuilt_at_ticks_ = 0;
      last_snapshot_ = modified;
      snapshot_generation_ = catalog.Generation;
      logger.LogInformation(
        "Loaded catalog snapshot from {Created:u} with {Count:N0} " +
        "repositories in {Elapsed:0.0} s",
        snapshot.Created,
        snapshot.Repositories.Count,
        (DateTime.UtcNow - started).TotalSeconds
      );
      return true;
    } finally {
      File.Delete(path);
    }
  }

  private async Task<bool> ReloadIfBehindAsync(ObjectInfo snapshot,
                                               CancellationToken ct) {
    if (!snapshot.Metadata.TryGetValue(
          C_WATERMARK_METADATA_,
          out string? value
        ) ||
        !long.TryParse(
          value,
          NumberStyles.None,
          CultureInfo.InvariantCulture,
          out long watermark
        )) {
      return false;
    }

    long retention = TimeSpan.FromHours(Sync.ChangeRetentionHours).Ticks;
    if (feed.CursorTicks >= watermark - retention / 2) {
      return false;
    }

    logger.LogWarning(
      "This instance is too far behind the change log; reloading the snapshot"
    );
    await gate_.WaitAsync(ct);
    try {
      await LoadCoreAsync(ct);
    } finally {
      gate_.Release();
    }

    return true;
  }

  /// <summary>
  ///   Loading replaces the whole catalog, which can undo repositories this
  ///   instance changed while it was loading (their changes are already
  ///   marked as seen). Re-reading every repository changed since the load
  ///   started puts them back; applying a change twice is harmless.
  /// </summary>
  private async Task ReapplyChangesAsync(long since_ticks,
                                         CancellationToken ct) {
    IReadOnlyList<ChangeEntry> changes = await feed.ListSinceAsync(
                                           since_ticks -
                                           ChangeFeed.S_WINDOW.Ticks,
                                           ct
                                         );
    await RefreshAsync(
      changes.Where(c => c.Kind == ChangeKind.REPOSITORY)
             .Select(c => c.Subject)
             .ToHashSet(StringComparer.Ordinal),
      ct
    );
  }

  private async Task RefreshAsync(IReadOnlyCollection<string> names,
                                  CancellationToken ct) {
    ConcurrentBag<Digest> present = [];
    await Parallel.ForEachAsync(
      names,
      new ParallelOptions {
        MaxDegreeOfParallelism = C_POLL_PARALLELISM_,
        CancellationToken = ct
      },
      async (text, token) => {
        if (!RepositoryName.TryParse(text, out RepositoryName? name)) {
          return;
        }

        StoredDocument? stored = await repositories.LoadAsync(name, token);
        RepositoryEntry? entry = catalog.Apply(name, stored?.Document);
        if (entry != null && stored != null) {
          foreach (StoredManifest manifest in stored.Document.Manifests) {
            present.Add(manifest.Digest);
            foreach (BlobRef blob in manifest.Blobs) {
              present.Add(blob.Digest);
            }
          }
        }
      }
    );

    // Repositories here may have waited for what another instance stored.
    foreach (RepositoryName waiting in
             catalog.WaitingFor(present.ToHashSet())) {
      committer.RequestRecheck(waiting);
    }
  }

  private async Task ApplyChangesAsync(CancellationToken ct) {
    IReadOnlyList<ChangeEntry> changes = await feed.ReadNewAsync(ct);
    if (changes.Count == 0) {
      return;
    }

    HashSet<string> names = new(StringComparer.Ordinal);
    foreach (ChangeEntry change in changes) {
      if (change.Kind == ChangeKind.REPOSITORY &&
          change.Ticks >= rebuilt_at_ticks_) {
        names.Add(change.Subject);
      }
    }

    await RefreshAsync(names, ct);
    if (names.Count > 0) {
      logger.LogDebug("Applied {Count} repository change(s)", names.Count);
    }
  }
}