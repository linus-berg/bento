using System.Text.Json;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Endpoints;
using Bento.Api.Json;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Api.Maintenance;

/// <summary>Another instance is collecting garbage.</summary>
public sealed class GcRunningException()
  : Exception("Garbage collection is already running.");

/// <summary>
///   Removes blobs and manifests no repository refers to, mark and sweep
///   over S3.
/// </summary>
/// <remarks>
///   Safe against uploads that run meanwhile, on any instance: objects
///   younger than the grace period are kept (an upload stores its blobs
///   before the manifests that refer to them are committed, and refreshes
///   old unreferenced blobs it relies on); repositories committed while the
///   collection ran are read again before anything is deleted; and
///   acknowledged records that are not committed yet count as references.
///   A lock object keeps two instances from collecting at once.
/// </remarks>
public sealed class GarbageCollector(
  IObjectStore store,
  RepositoryStore repositories,
  ChangeFeed feed,
  IOptions<BentoOptions> options,
  ILogger<GarbageCollector> logger
) {
  private static readonly TimeSpan S_LOCK_EXPIRY_ = TimeSpan.FromHours(6);
  private GcReport? last_;
  private volatile GcReport? running_;

  public GcReport? Last => running_ ?? last_;

  /// <exception cref="GcRunningException">Another collection runs.</exception>
  public async Task<GcReport> RunAsync(bool dry_run, CancellationToken ct) {
    string? lock_etag = await LockAsync(ct);
    GcReport report = new() {
      Started = DateTimeOffset.UtcNow,
      DryRun = dry_run
    };
    running_ = report;
    try {
      await CollectAsync(report, ct);
      report.Status = dry_run ? "dry run done" : "done";
    } catch (Exception ex) {
      report.Status = "failed";
      report.Error = ex.Message;
      logger.LogError(ex, "Garbage collection failed");
      throw;
    } finally {
      report.Finished = DateTimeOffset.UtcNow;
      last_ = report;
      running_ = null;
      try {
        await store.PutAsync(
          StorageKeys.C_GC_REPORT,
          JsonSerializer.SerializeToUtf8Bytes(
            report,
            BentoJson.S_CONTEXT.GcReport
          ),
          new PutOptions {
            ContentType = "application/json"
          },
          CancellationToken.None
        );
        await store.DeleteAsync(StorageKeys.C_GC_LOCK, CancellationToken.None);
      } catch (Exception ex) {
        logger.LogWarning(
          ex,
          "Could not finish garbage collection ({Lock})",
          lock_etag
        );
      }
    }

    return report;
  }

  /// <summary>The last report written by any instance.</summary>
  public async Task<GcReport?> LoadLastAsync(CancellationToken ct) {
    if (Last != null) {
      return Last;
    }

    StoredObject? stored = await store.GetAsync(StorageKeys.C_GC_REPORT, ct);
    if (stored == null) {
      return null;
    }

    try {
      return JsonSerializer.Deserialize(
        stored.Content,
        BentoJson.S_CONTEXT.GcReport
      );
    } catch (JsonException) {
      return null;
    }
  }

  private async Task<string?> LockAsync(CancellationToken ct) {
    byte[] body = JsonSerializer.SerializeToUtf8Bytes(
      new OperationResponse {
        Status = "running",
        Message = $"since {DateTimeOffset.UtcNow:u}, instance {feed.InstanceId}"
      },
      BentoJson.S_CONTEXT.OperationResponse
    );
    try {
      return await store.PutAsync(
               StorageKeys.C_GC_LOCK,
               body,
               new PutOptions {
                 ContentType = "application/json",
                 IfNoneMatch = true
               },
               ct
             );
    } catch (PreconditionFailedException) {
      ObjectInfo? current = await store.HeadAsync(StorageKeys.C_GC_LOCK, ct);
      if (current == null ||
          DateTimeOffset.UtcNow - current.LastModified < S_LOCK_EXPIRY_) {
        throw new GcRunningException();
      }

      // Left by an instance that stopped while collecting.
      try {
        return await store.PutAsync(
                 StorageKeys.C_GC_LOCK,
                 body,
                 new PutOptions {
                   ContentType = "application/json",
                   IfMatch = current.ETag
                 },
                 ct
               );
      } catch (PreconditionFailedException) {
        throw new GcRunningException();
      }
    }
  }

  private async Task CollectAsync(GcReport report, CancellationToken ct) {
    GcOptions gc = options.Value.Gc;
    DateTimeOffset now = DateTimeOffset.UtcNow;
    DateTimeOffset young = now - TimeSpan.FromHours(Math.Max(0, gc.GraceHours));
    long started_ticks = now.UtcTicks;
    logger.LogInformation(
      "Garbage collection started ({Mode})",
      report.DryRun ? "dry run" : "deleting"
    );

    // Mark.
    HashSet<Digest> blobs = [];
    HashSet<Digest> manifests = [];
    await foreach (RepositoryName name in
                   repositories.ListRepositoriesAsync(ct)) {
      StoredDocument? stored = await repositories.LoadAsync(name, ct);
      if (stored != null) {
        report.Repositories++;
        Mark(stored.Document.Manifests, blobs, manifests);
      }
    }

    await foreach (ObjectInfo item in store.ListAsync(
                     StorageKeys.C_PENDING_PREFIX,
                     null,
                     ct
                   )) {
      (RepositoryName Repository, string RecordId)? pending =
        StorageKeys.SplitPendingKey(item.Key);
      if (pending == null) {
        continue;
      }

      RecordDocument? record = await repositories.GetRecordAsync(
                                 pending.Value.Repository,
                                 pending.Value.RecordId,
                                 ct
                               );
      foreach (ManifestRecord manifest in record?.Manifests ?? []) {
        manifests.Add(manifest.Digest);
        blobs.UnionWith(manifest.Blobs.Select(b => b.Digest));
      }
    }

    report.ReferencedBlobs = blobs.Count;
    report.ReferencedManifests = manifests.Count;

    // Sweep.
    Dictionary<Digest, long> blob_candidates = new();
    HashSet<Digest> seen_blobs = [];
    await foreach (ObjectInfo item in store.ListAsync(
                     StorageKeys.C_BLOBS_PREFIX,
                     null,
                     ct
                   )) {
      Digest? digest = StorageKeys.DigestFromKey(
        item.Key,
        StorageKeys.C_BLOBS_PREFIX
      );
      if (digest == null) {
        continue;
      }

      report.ScannedBlobs++;
      seen_blobs.Add(digest.Value);
      if (blobs.Contains(digest.Value)) {
        continue;
      }

      if (item.LastModified > young) {
        report.KeptYoung++;
        continue;
      }

      blob_candidates[digest.Value] = item.Size;
    }

    HashSet<Digest> manifest_candidates = [];
    await foreach (ObjectInfo item in store.ListAsync(
                     StorageKeys.C_MANIFESTS_PREFIX,
                     null,
                     ct
                   )) {
      Digest? digest = StorageKeys.DigestFromKey(
        item.Key,
        StorageKeys
          .C_MANIFESTS_PREFIX
      );
      if (digest == null) {
        continue;
      }

      report.ScannedManifests++;
      if (manifests.Contains(digest.Value)) {
        continue;
      }

      if (item.LastModified > young) {
        report.KeptYoung++;
        continue;
      }

      manifest_candidates.Add(digest.Value);
    }

    report.MissingBlobs = blobs.Where(b => !seen_blobs.Contains(b))
                               .Take(100)
                               .ToList();

    // Repositories committed meanwhile may refer to candidates now.
    long checked_ticks = started_ticks;

    async Task ForgetReferencedAsync() {
      long now_ticks = DateTimeOffset.UtcNow.UtcTicks;
      IReadOnlyList<ChangeEntry> changes =
        await feed.ListSinceAsync(
          checked_ticks - ChangeFeed.S_WINDOW.Ticks,
          ct
        );
      checked_ticks = now_ticks;
      foreach (string text in changes
                              .Where(c => c.Kind == ChangeKind.REPOSITORY)
                              .Select(c => c.Subject)
                              .Distinct(StringComparer.Ordinal)) {
        if (!RepositoryName.TryParse(text, out RepositoryName? name)) {
          continue;
        }

        StoredDocument? stored = await repositories.LoadAsync(name, ct);
        if (stored == null) {
          continue;
        }

        HashSet<Digest> late_blobs = [];
        HashSet<Digest> late_manifests = [];
        Mark(stored.Document.Manifests, late_blobs, late_manifests);
        foreach (Digest digest in late_blobs) {
          blob_candidates.Remove(digest);
        }

        manifest_candidates.ExceptWith(late_manifests);
      }
    }

    await ForgetReferencedAsync();
    report.UnreferencedBlobs = blob_candidates.Count;
    report.UnreferencedBytes = blob_candidates.Values.Sum();
    report.UnreferencedManifests = manifest_candidates.Count;
    if (!report.DryRun) {
      // An upload may have written a candidate again since it was listed
      // (it refreshes old blobs it needs): look once more, just before.
      foreach (KeyValuePair<Digest, long>[] batch in
               blob_candidates.ToList().Chunk(500)) {
        List<(Digest Digest, long Size)> old = [];
        foreach (KeyValuePair<Digest, long> candidate in batch) {
          ObjectInfo? info =
            await store.HeadAsync(StorageKeys.Blob(candidate.Key), ct);
          if (info != null && info.LastModified <= young) {
            old.Add((candidate.Key, candidate.Value));
          }
        }

        await ForgetReferencedAsync();
        List<string> keys = [];
        foreach ((Digest digest, long size) in old) {
          if (blob_candidates.ContainsKey(digest)) {
            keys.Add(StorageKeys.Blob(digest));
            report.DeletedBytes += size;
          }
        }

        await store.DeleteManyAsync(keys, ct);
        report.DeletedBlobs += keys.Count;
      }

      foreach (Digest[] batch in manifest_candidates.ToList().Chunk(500)) {
        List<Digest> old = [];
        foreach (Digest candidate in batch) {
          ObjectInfo? info =
            await store.HeadAsync(StorageKeys.Manifest(candidate), ct);
          if (info != null && info.LastModified <= young) {
            old.Add(candidate);
          }
        }

        await ForgetReferencedAsync();
        List<string> keys = old.Where(manifest_candidates.Contains)
                               .Select(StorageKeys.Manifest)
                               .ToList();
        await store.DeleteManyAsync(keys, ct);
        report.DeletedManifests += keys.Count;
      }
    }

    // Multipart uploads of uploads that broke off.
    DateTimeOffset abandoned =
      now - TimeSpan.FromHours(Math.Max(1, gc.AbandonedUploadHours));
    await foreach (PendingUpload upload in
                   store.ListMultipartUploadsAsync("", ct)) {
      if (upload.Initiated >= abandoned) {
        continue;
      }

      report.AbortedUploads++;
      if (!report.DryRun) {
        await store.AbortMultipartAsync(upload.Key, upload.UploadId, ct);
      }
    }

    logger.LogInformation(
      "Garbage collection: {Repositories:N0} repositories, " +
      "{Blobs:N0} of {Scanned:N0} blobs ({Bytes:N0} bytes) and " +
      "{Manifests:N0} manifests unreferenced, {Young:N0} kept (young), " +
      "{Aborted} abandoned uploads; {Mode}",
      report.Repositories,
      report.UnreferencedBlobs,
      report.ScannedBlobs,
      report.UnreferencedBytes,
      report.UnreferencedManifests,
      report.KeptYoung,
      report.AbortedUploads,
      report.DryRun ? "nothing deleted (dry run)" : "deleted"
    );
  }

  private static void Mark(IEnumerable<StoredManifest> manifests,
                           HashSet<Digest> blobs, HashSet<Digest> marked) {
    foreach (StoredManifest manifest in manifests) {
      marked.Add(manifest.Digest);
      foreach (BlobRef blob in manifest.Blobs) {
        blobs.Add(blob.Digest);
      }
    }
  }
}