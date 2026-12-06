using System.Collections.Concurrent;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Oci;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;

namespace Bento.Api.Repositories;

public enum ChangeStatus {
  /// <summary>Something new was added.</summary>
  CREATED,

  /// <summary>Everything was there already.</summary>
  EXISTS,

  /// <summary>
  ///   Stored durably; it appears in the repository within seconds.
  /// </summary>
  ACCEPTED,

  UPDATED
}

/// <summary>What happened to one tag an archive named.</summary>
public sealed class TagOutcome {
  public required string Tag { get; init; }
  public required Digest Digest { get; init; }

  /// <summary>Where the tag points after the commit, if anywhere.</summary>
  public Digest? Current { get; init; }

  /// <summary>
  ///   <c>set</c> (the tag points here now), <c>kept</c> (it did already),
  ///   <c>newer</c> (a newer export of the tag wins), <c>pinned</c>,
  ///   <c>removed</c> (an administrator removed the tag), <c>incomplete</c>
  ///   (blobs are missing; the tag follows once they arrive) or
  ///   <c>deleted</c> (an administrator deleted the manifest).
  /// </summary>
  public required string Status { get; init; }
}

public sealed class ChangeResult {
  public required ChangeStatus Status { get; init; }
  public List<TagOutcome> Tags { get; init; } = [];
  public int NewManifests { get; init; }

  /// <summary>Manifests of the record an administrator deleted.</summary>
  public List<Digest> Deleted { get; init; } = [];

  /// <summary>Manifests that lack blobs or entries after the commit.</summary>
  public List<Digest> Incomplete { get; init; } = [];
}

/// <summary>One requested change to a repository.</summary>
public abstract class RepositoryChange {
  public TaskCompletionSource<ChangeResult> Completion { get; } =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
///   Applies a stored record (archive or administrator change).
/// </summary>
public sealed class ApplyRecord(RecordDocument record) : RepositoryChange {
  public RecordDocument Record { get; } = record;

  /// <summary>
  ///   A <c>pending/</c> marker was written for it (it is acknowledged
  ///   already).
  /// </summary>
  public bool HasMarker { get; init; }

  /// <summary>Blobs the uploader just checked or stored.</summary>
  public IReadOnlyDictionary<Digest, long>? KnownBlobs { get; init; }
}

/// <summary>
///   Looks again for the blobs and manifests a repository lacks.
/// </summary>
public sealed class Recheck : RepositoryChange;

/// <summary>Derives the document again from all its records.</summary>
public sealed class Regenerate(List<RecordDocument> records)
  : RepositoryChange {
  public List<RecordDocument> Records { get; } = records;
}

/// <summary>
///   Applies changes to repository documents. Changes to one repository are
///   queued and committed together ("group commit"): while archives of one
///   repository keep arriving, each commit takes everything that arrived
///   since the previous one. Commits are conditional writes, retried when
///   another instance got there first.
/// </summary>
public sealed class RepositoryCommitter : IAsyncDisposable {
  private readonly RegistryCatalog catalog_;
  private readonly ChangeFeed feed_;
  private readonly ILogger<RepositoryCommitter> logger_;
  private readonly IOptions<BentoOptions> options_;

  private readonly ConcurrentDictionary<string, RepositoryQueue> queues_ =
    new(StringComparer.Ordinal);

  private readonly RepositoryStore repositories_;
  private readonly ResiliencePipeline retry_;
  private readonly IObjectStore store_;
  private long commits_;
  private long conflicts_;
  private long enqueued_;

  public RepositoryCommitter(IObjectStore store, RepositoryStore repositories,
                             RegistryCatalog catalog, ChangeFeed feed,
                             IOptions<BentoOptions> options,
                             ILogger<RepositoryCommitter> logger) {
    store_ = store;
    repositories_ = repositories;
    catalog_ = catalog;
    feed_ = feed;
    options_ = options;
    logger_ = logger;
    retry_ = new ResiliencePipelineBuilder()
             .AddRetry(
               new RetryStrategyOptions {
                 ShouldHandle = new PredicateBuilder()
                   .Handle<PreconditionFailedException>(),
                 MaxRetryAttempts = 30,
                 BackoffType = DelayBackoffType.Exponential,
                 UseJitter = true,
                 Delay = TimeSpan.FromMilliseconds(25),
                 MaxDelay = TimeSpan.FromSeconds(2),
                 OnRetry = args => {
                   Interlocked.Increment(ref conflicts_);
                   logger.LogDebug(
                     "Concurrent update ({Reason}), retry {Attempt}",
                     args.Outcome.Exception?.Message,
                     args.AttemptNumber + 1
                   );
                   return ValueTask.CompletedTask;
                 }
               }
             )
             .Build();
  }

  /// <summary>Documents written.</summary>
  public long Commits => Interlocked.Read(ref commits_);

  /// <summary>Lost write races that were retried.</summary>
  public long Conflicts => Interlocked.Read(ref conflicts_);

  private TimeSpan BusyWindow =>
    TimeSpan.FromMilliseconds(
      Math.Max(0, options_.Value.Ingest.BusyWindowMilliseconds)
    );

  public async ValueTask DisposeAsync() {
    await DrainAsync(TimeSpan.FromSeconds(30));
  }

  /// <summary>
  ///   Applies a stored record. Waits for the commit unless the repository
  ///   is busy (and <paramref name="allow_deferred" />): then the record is
  ///   acknowledged right away, after writing a recovery marker, and
  ///   committed with the next batch.
  /// </summary>
  public async Task<ChangeResult> ApplyAsync(RepositoryName name,
                                             RecordDocument record,
                                             IReadOnlyDictionary<Digest, long>?
                                               known_blobs,
                                             bool allow_deferred,
                                             CancellationToken ct) {
    RepositoryQueue queue = GetQueue(name);
    if (allow_deferred && queue.IsBusy(BusyWindow)) {
      await store_.PutAsync(
        StorageKeys.Pending(name, record.Id),
        Array.Empty<byte>(),
        new PutOptions {
          ContentType = "text/plain"
        },
        ct
      );
      ApplyRecord deferred = new(record) {
        HasMarker = true,
        KnownBlobs = known_blobs
      };
      // Observe failures: recovery commits the record later.
      _ = deferred.Completion.Task.ContinueWith(
        t => t.Exception,
        TaskContinuationOptions.OnlyOnFaulted
      );
      Enqueue(name, deferred);
      return new ChangeResult {
        Status = ChangeStatus.ACCEPTED
      };
    }

    return await SubmitAsync(
             name,
             new ApplyRecord(record) {
               KnownBlobs = known_blobs
             },
             ct
           );
  }

  public async Task<ChangeResult> SubmitAsync(RepositoryName name,
                                              RepositoryChange change,
                                              CancellationToken ct) {
    Enqueue(name, change);
    return await change.Completion.Task.WaitAsync(ct);
  }

  /// <summary>Queues a recheck without waiting for it.</summary>
  public void RequestRecheck(RepositoryName name) {
    Recheck change = new();
    _ = change.Completion.Task.ContinueWith(
      t => t.Exception,
      TaskContinuationOptions.OnlyOnFaulted
    );
    Enqueue(name, change);
  }

  /// <summary>Forgets repositories that have been idle for a while.</summary>
  public void PruneIdleQueues() {
    TimeSpan window = BusyWindow;
    foreach (KeyValuePair<string, RepositoryQueue> pair in queues_) {
      if (pair.Value.TryRetire(window)) {
        queues_.TryRemove(pair);
      }
    }
  }

  /// <summary>Whether a record is queued here and not committed yet.</summary>
  public bool IsQueued(RepositoryName name, string record_id) {
    return queues_.TryGetValue(name.ToString(), out RepositoryQueue? queue) &&
           queue.Contains(record_id);
  }

  /// <summary>
  ///   Waits until all queued changes are committed (on shutdown).
  /// </summary>
  public async Task DrainAsync(TimeSpan timeout) {
    Task[] running = queues_.Values.Select(q => q.Runner)
                            .Where(t => t != null)
                            .Select(t => t!)
                            .ToArray();
    if (running.Length == 0) {
      return;
    }

    try {
      await Task.WhenAll(running).WaitAsync(timeout);
    } catch (Exception ex) when (ex is TimeoutException or
                                   OperationCanceledException) {
      logger_.LogWarning(
        "Pending repository commits did not finish; they are recovered later"
      );
    } catch (Exception ex) {
      logger_.LogWarning(ex, "Repository commits failed while shutting down");
    }
  }

  private RepositoryQueue GetQueue(RepositoryName name) {
    return queues_.GetOrAdd(name.ToString(), _ => new RepositoryQueue(name));
  }

  private void Enqueue(RepositoryName name, RepositoryChange change) {
    // (ConcurrentDictionary.Count takes every lock: count enqueues instead.)
    if (Interlocked.Increment(ref enqueued_) % 10_000 == 0) {
      PruneIdleQueues();
    }

    while (true) {
      RepositoryQueue queue = GetQueue(name);
      switch (queue.Add(change, BusyWindow)) {
        case QueueAdd.RETIRED:
          continue;
        case QueueAdd.START:
          queue.Runner = Task.Run(() => RunAsync(queue));
          break;
      }

      return;
    }
  }

  private async Task RunAsync(RepositoryQueue queue) {
    TimeSpan delay = TimeSpan.FromMilliseconds(
      Math.Max(0, options_.Value.Ingest.BatchDelayMilliseconds)
    );
    bool gather = queue.StartedBusy;
    while (true) {
      if (gather && delay > TimeSpan.Zero && queue.OnlyDeferred) {
        // More archives of this repository are on their way; take them
        // along. (Not when someone waits for the commit.)
        await Task.Delay(delay);
      }

      List<RepositoryChange>? batch = queue.TakeAll();
      if (batch == null) {
        break;
      }

      try {
        await CommitAsync(queue.Name, batch);
      } catch (Exception ex) {
        logger_.LogError(
          ex,
          "Could not commit {Count} change(s) to {Repository}",
          batch.Count,
          queue.Name
        );
        foreach (RepositoryChange change in batch) {
          change.Completion.TrySetException(ex);
        }
      } finally {
        queue.Committed(batch);
      }

      gather = true;
    }
  }

  private async Task CommitAsync(RepositoryName name,
                                 List<RepositoryChange> batch) {
    long started = System.Diagnostics.Stopwatch.GetTimestamp();
    Outcome outcome = await retry_.ExecuteAsync(
                        async token => await TryCommitAsync(name, batch, token),
                        CancellationToken.None
                      );
    List<string> marked = batch.OfType<ApplyRecord>()
                               .Where(a => a.HasMarker)
                               .Select(
                                 a => StorageKeys.Pending(name, a.Record.Id)
                               )
                               .ToList();
    if (outcome.Changed) {
      await AfterCommitAsync(name, outcome);
    }

    if (marked.Count > 0) {
      try {
        await store_.DeleteManyAsync(marked, CancellationToken.None);
      } catch (Exception ex) {
        logger_.LogWarning(
          ex,
          "Could not remove pending markers of {Name}",
          name
        );
      }
    }

    logger_.LogDebug(
      "Committed {Count} change(s) to {Repository} (revision {Revision}) " +
      "in {Elapsed:0} ms",
      batch.Count,
      name,
      outcome.Document?.Revision,
      System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds
    );
    for (int i = 0; i < batch.Count; i++) {
      batch[i].Completion.TrySetResult(outcome.Results[i]);
    }
  }

  /// <exception cref="PreconditionFailedException">
  ///   Lost against another writer.
  /// </exception>
  private async Task<Outcome> TryCommitAsync(RepositoryName name,
                                             List<RepositoryChange> batch,
                                             CancellationToken ct) {
    StoredDocument? stored = await repositories_.LoadAsync(name, ct);
    RepositoryDocument document = stored == null
                                    ? RepositoryState.Empty(name)
                                    : RepositoryStore.Copy(stored.Document);
    string before = Fingerprint(document);
    Dictionary<Digest, long> known = new();
    HashSet<Digest> added = [];
    ApplyOutcome?[] applied = new ApplyOutcome?[batch.Count];
    bool recheck = false;
    for (int i = 0; i < batch.Count; i++) {
      switch (batch[i]) {
        case ApplyRecord apply:
          foreach (KeyValuePair<Digest, long> blob in
                   apply.KnownBlobs ?? new Dictionary<Digest, long>()) {
            known[blob.Key] = blob.Value;
          }

          applied[i] = apply.Record.Kind == RecordDocument.C_ADMIN
                         ? RepositoryState.ApplyAdmin(document, apply.Record)
                         : RepositoryState.ApplyArchive(document, apply.Record);
          added.UnionWith(applied[i]!.Added);
          break;
        case Recheck:
          recheck = true;
          break;
        case Regenerate regenerate:
          document = Fold(name, document, regenerate.Records);
          added.UnionWith(document.Manifests.Select(m => m.Digest));
          break;
      }
    }

    await UpdateMissingAsync(document, added, known, recheck, ct);
    RepositoryState.Resolve(document);
    bool changed = Fingerprint(document) != before;
    ChangeResult[] results = new ChangeResult[batch.Count];
    for (int i = 0; i < batch.Count; i++) {
      results[i] = Result(batch[i], applied[i], document, changed);
    }

    if (!changed) {
      return new Outcome {
        Results = results,
        Document = stored?.Document
      };
    }

    document.Revision++;
    document.CommitId = Guid.NewGuid().ToString("N");
    document.Modified = DateTimeOffset.UtcNow;
    if (IsEmpty(document)) {
      if (stored != null) {
        await repositories_.DeleteAsync(name, ct);
      }

      return new Outcome {
        Results = results,
        Changed = true,
        Document = null
      };
    }

    await repositories_.SaveAsync(name, document, stored?.ETag, ct);
    Interlocked.Increment(ref commits_);
    return new Outcome {
      Results = results,
      Changed = true,
      Document = document
    };
  }

  /// <summary>
  ///   Derives a document from records alone: archive records in arrival
  ///   order, interleaved with administrator changes in the order they were
  ///   made, which is also the order they were applied in.
  /// </summary>
  public static RepositoryDocument Fold(RepositoryName name,
                                        RepositoryDocument? current,
                                        IEnumerable<RecordDocument> records) {
    RepositoryDocument document = RepositoryState.Empty(name);
    document.Revision = current?.Revision ?? 0;
    foreach (RecordDocument record in records.OrderBy(r => r.Arrived)
                                             .ThenBy(
                                               r => r.Id,
                                               StringComparer.Ordinal
                                             )) {
      if (record.Kind == RecordDocument.C_ADMIN) {
        RepositoryState.ApplyAdmin(document, record);
      } else {
        RepositoryState.ApplyArchive(document, record);
      }
    }

    return document;
  }

  /// <summary>
  ///   Works out which blobs and entries each manifest lacks: everything for
  ///   new manifests; for the others, whether what they lacked has arrived
  ///   (asking S3 again only when rechecking).
  /// </summary>
  private async Task UpdateMissingAsync(RepositoryDocument document,
                                        HashSet<Digest> added,
                                        Dictionary<Digest, long> known,
                                        bool recheck, CancellationToken ct) {
    Dictionary<Digest, bool> heads = new();
    foreach (StoredManifest manifest in document.Manifests) {
      bool is_new = added.Contains(manifest.Digest);
      if (!is_new && manifest.Missing.Count == 0) {
        continue;
      }

      List<Digest> missing = [];
      foreach (Digest child in manifest.Children) {
        if (document.Find(child) == null) {
          missing.Add(child);
        }
      }

      foreach (BlobRef blob in manifest.Blobs) {
        bool lacked = manifest.Missing.Contains(blob.Digest);
        if (!is_new && !lacked) {
          continue;
        }

        bool present = is_new || recheck
                         ? await IsPresentAsync(blob, known, heads, ct)
                         : IsKnown(blob, known);
        if (!present) {
          missing.Add(blob.Digest);
        }
      }

      manifest.Missing = missing;
    }
  }

  private bool IsKnown(BlobRef blob, Dictionary<Digest, long> known) {
    if (known.TryGetValue(blob.Digest, out long known_size)) {
      return known_size == blob.Size;
    }

    return catalog_.Blobs.TryGet(blob.Digest, out _, out long size) &&
           size == blob.Size;
  }

  private async Task<bool> IsPresentAsync(BlobRef blob,
                                          Dictionary<Digest, long> known,
                                          Dictionary<Digest, bool> heads,
                                          CancellationToken ct) {
    if (IsKnown(blob, known)) {
      return true;
    }

    if (heads.TryGetValue(blob.Digest, out bool present)) {
      return present;
    }

    ObjectInfo? info = await store_.HeadAsync(
                         StorageKeys.Blob(blob.Digest),
                         ct
                       );
    present = info != null && info.Size == blob.Size;
    heads[blob.Digest] = present;
    return present;
  }

  private static ChangeResult Result(RepositoryChange change,
                                     ApplyOutcome? applied,
                                     RepositoryDocument document,
                                     bool changed) {
    if (change is not ApplyRecord apply || applied == null) {
      return new ChangeResult {
        Status = changed ? ChangeStatus.UPDATED : ChangeStatus.EXISTS
      };
    }

    List<TagOutcome> tags = [];
    foreach (ReferenceRecord reference in apply.Record.References) {
      if (reference.Tag == null) {
        continue;
      }

      document.Tags.TryGetValue(reference.Tag, out Digest current);
      bool has_current = document.Tags.ContainsKey(reference.Tag);
      string status;
      if (applied.Deleted.Contains(reference.Digest)) {
        status = "deleted";
      } else if (has_current && current == reference.Digest) {
        status = changed ? "set" : "kept";
      } else if (document.Pins.ContainsKey(reference.Tag)) {
        status = "pinned";
      } else if (document.RemovedTags.ContainsKey(reference.Tag) &&
                 !has_current) {
        status = "removed";
      } else if (!RepositoryState.IsUsable(document, reference.Digest)) {
        status = "incomplete";
      } else {
        status = "newer";
      }

      tags.Add(
        new TagOutcome {
          Tag = reference.Tag,
          Digest = reference.Digest,
          Current = has_current ? current : null,
          Status = status
        }
      );
    }

    List<Digest> incomplete = apply.Record.Manifests
                                   .Select(m => document.Find(m.Digest))
                                   .Where(m => m is { Missing.Count: > 0 })
                                   .Select(m => m!.Digest)
                                   .ToList();
    return new ChangeResult {
      Status = applied.NewManifests > 0 || (changed && tags.Count > 0)
                 ? ChangeStatus.CREATED
                 : ChangeStatus.EXISTS,
      Tags = tags,
      NewManifests = applied.NewManifests,
      Deleted = applied.Deleted,
      Incomplete = incomplete
    };
  }

  private static bool IsEmpty(RepositoryDocument document) {
    return document.Manifests.Count == 0 &&
           document.Deleted.Count == 0 &&
           document.Pins.Count == 0 &&
           document.RemovedTags.Count == 0;
  }

  /// <summary>
  ///   What a document says, without the commit bookkeeping, to tell whether
  ///   a commit changed anything.
  /// </summary>
  private static string Fingerprint(RepositoryDocument document) {
    long revision = document.Revision;
    string commit = document.CommitId;
    DateTimeOffset modified = document.Modified;
    document.Revision = 0;
    document.CommitId = "";
    document.Modified = default;
    try {
      return Convert.ToBase64String(
        System.Security.Cryptography.SHA256.HashData(
          System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            document,
            Json.BentoJson.S_CONTEXT.RepositoryDocument
          )
        )
      );
    } finally {
      document.Revision = revision;
      document.CommitId = commit;
      document.Modified = modified;
    }
  }

  /// <summary>
  ///   Announces the change, updates this instance, and lets repositories
  ///   that waited for the blobs this one brought look again.
  /// </summary>
  private async Task AfterCommitAsync(RepositoryName name, Outcome outcome) {
    await feed_.AppendAsync(
      ChangeKind.REPOSITORY,
      name.ToString(),
      null,
      CancellationToken.None
    );
    catalog_.Apply(name, outcome.Document);
    if (outcome.Document == null) {
      return;
    }

    HashSet<Digest> present = [];
    foreach (StoredManifest manifest in outcome.Document.Manifests) {
      present.Add(manifest.Digest);
      foreach (BlobRef blob in manifest.Blobs) {
        if (!manifest.Missing.Contains(blob.Digest)) {
          present.Add(blob.Digest);
        }
      }
    }

    foreach (RepositoryName waiting in catalog_.WaitingFor(present)) {
      if (!waiting.Equals(name)) {
        RequestRecheck(waiting);
      }
    }
  }

  private sealed class Outcome {
    public required ChangeResult[] Results { get; init; }
    public bool Changed { get; init; }
    public RepositoryDocument? Document { get; init; }
  }

  private enum QueueAdd {
    QUEUED,
    START,
    RETIRED
  }

  /// <summary>
  ///   Changes waiting for one repository, and its committer task.
  /// </summary>
  private sealed class RepositoryQueue(RepositoryName name) {
    private readonly Lock lock_ = new();
    private readonly HashSet<string> records_ = new(StringComparer.Ordinal);
    private DateTimeOffset last_commit_ = DateTimeOffset.MinValue;
    private List<RepositoryChange> pending_ = [];
    private bool retired_;
    private bool running_;

    public RepositoryName Name { get; } = name;
    public Task? Runner { get; set; }

    /// <summary>The runner was started while the repository was busy.</summary>
    public bool StartedBusy { get; private set; }

    /// <summary>
    ///   Changes are queued, and nobody waits for them to be committed.
    /// </summary>
    public bool OnlyDeferred {
      get {
        lock (lock_) {
          return pending_.Count > 0 &&
                 pending_.All(c => c is ApplyRecord { HasMarker: true });
        }
      }
    }

    public bool IsBusy(TimeSpan window) {
      lock (lock_) {
        return running_ || DateTimeOffset.UtcNow - last_commit_ < window;
      }
    }

    public bool Contains(string record_id) {
      lock (lock_) {
        return records_.Contains(record_id);
      }
    }

    public QueueAdd Add(RepositoryChange change, TimeSpan busy_window) {
      lock (lock_) {
        if (retired_) {
          return QueueAdd.RETIRED;
        }

        pending_.Add(change);
        if (change is ApplyRecord apply) {
          records_.Add(apply.Record.Id);
        }

        if (running_) {
          return QueueAdd.QUEUED;
        }

        StartedBusy = DateTimeOffset.UtcNow - last_commit_ < busy_window;
        running_ = true;
        return QueueAdd.START;
      }
    }

    /// <summary>Retires an idle queue so it can be forgotten.</summary>
    public bool TryRetire(TimeSpan busy_window) {
      lock (lock_) {
        if (running_ ||
            pending_.Count > 0 ||
            DateTimeOffset.UtcNow - last_commit_ < busy_window) {
          return false;
        }

        retired_ = true;
        return true;
      }
    }

    /// <summary>
    ///   Takes everything queued, or stops the runner when nothing is.
    /// </summary>
    public List<RepositoryChange>? TakeAll() {
      lock (lock_) {
        if (pending_.Count == 0) {
          running_ = false;
          return null;
        }

        List<RepositoryChange> batch = pending_;
        pending_ = [];
        return batch;
      }
    }

    public void Committed(List<RepositoryChange> batch) {
      lock (lock_) {
        last_commit_ = DateTimeOffset.UtcNow;
        foreach (RepositoryChange change in batch) {
          if (change is ApplyRecord apply) {
            records_.Remove(apply.Record.Id);
          }
        }
      }
    }
  }
}