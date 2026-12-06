using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Api.Archives;

/// <summary>What became of one name an archive gave an image.</summary>
public sealed class IngestedImage {
  public required ImageReference Reference { get; init; }
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public DateTimeOffset? Exported { get; init; }
  public string? ExportedFrom { get; init; }

  /// <summary>See <see cref="TagOutcome.Status" />; null for digests.</summary>
  public string? TagStatus { get; init; }

  public Digest? Current { get; init; }
}

public sealed class IngestResult {
  public required ChangeStatus Status { get; init; }
  public required ArchiveContent Content { get; init; }
  public required string Format { get; init; }
  public required List<IngestedImage> Images { get; init; }
  public required int Manifests { get; init; }
  public required int NewManifests { get; init; }

  /// <summary>Blobs the archive's manifests use.</summary>
  public required int Blobs { get; init; }

  public required List<Digest> Incomplete { get; init; }
  public required List<Digest> Deleted { get; init; }

  /// <summary>
  ///   Every image of the archive was deleted by an administrator.
  /// </summary>
  public bool AllDeleted { get; init; }

  public List<string> Warnings { get; init; } = [];
}

/// <summary>The upload slots are all taken for too long.</summary>
public sealed class UploadsBusyException()
  : Exception("Too many uploads are running; retry later.");

/// <summary>
///   Turns an uploaded archive into images: reads it to the end (blobs go to
///   S3 on the way), checks it, stores the manifests and one record per
///   repository, and commits. Safe to repeat and to run in parallel, also
///   across instances: blobs and manifests are content addressed (the first
///   copy wins), records are immutable, and documents are written with
///   conditional writes.
/// </summary>
public sealed class ArchiveIngestor : IDisposable {
  private readonly RegistryCatalog catalog_;
  private readonly RepositoryCommitter committer_;
  private readonly ILogger<ArchiveIngestor> logger_;
  private readonly IOptions<BentoOptions> options_;
  private readonly RegistryMap registries_;
  private readonly RepositoryStore repositories_;
  private readonly SemaphoreSlim slots_;
  private readonly IObjectStore store_;
  private long active_;
  private long received_bytes_;
  private long uploads_;

  public ArchiveIngestor(IObjectStore store, RegistryCatalog catalog,
                         RepositoryStore repositories,
                         RepositoryCommitter committer, RegistryMap registries,
                         IOptions<BentoOptions> options,
                         ILogger<ArchiveIngestor> logger) {
    store_ = store;
    catalog_ = catalog;
    repositories_ = repositories;
    committer_ = committer;
    registries_ = registries;
    options_ = options;
    logger_ = logger;
    slots_ = new SemaphoreSlim(Math.Max(1, options.Value.MaxConcurrentUploads));
  }

  public long ActiveUploads => Interlocked.Read(ref active_);
  public long Uploads => Interlocked.Read(ref uploads_);
  public long ReceivedBytes => Interlocked.Read(ref received_bytes_);

  public void Dispose() {
    slots_.Dispose();
  }

  /// <exception cref="InvalidArchiveException">Damaged or unusable.</exception>
  /// <exception cref="ArchiveTooLargeException">Too large.</exception>
  /// <exception cref="UploadsBusyException">No free upload slot.</exception>
  public async Task<IngestResult> IngestAsync(Stream body,
                                              ImageReference? reference,
                                              string? tag, bool wait,
                                              CancellationToken ct) {
    TimeSpan queue = TimeSpan.FromSeconds(
      Math.Max(0, options_.Value.UploadQueueSeconds)
    );
    if (!await slots_.WaitAsync(queue, ct)) {
      throw new UploadsBusyException();
    }

    Interlocked.Increment(ref active_);
    try {
      return await IngestCoreAsync(body, reference, tag, wait, ct);
    } finally {
      Interlocked.Decrement(ref active_);
      slots_.Release();
    }
  }

  private async Task<IngestResult> IngestCoreAsync(Stream body,
                                                   ImageReference? reference,
                                                   string? tag, bool wait,
                                                   CancellationToken ct) {
    BentoOptions options = options_.Value;
    ArchiveReader reader = new(
      store_,
      catalog_,
      new ArchiveLimits {
        MaxArchiveBytes = options.MaxArchiveBytes,
        MaxUnpackedBytes = options.MaxUnpackedBytes,
        SmallBlobBudget = Math.Max(0, options.Ingest.SmallBlobMegabytes) *
                          1024L *
                          1024,
        PartParallelism = options.Ingest.PartParallelism,
        RefreshOrphansAfter = TimeSpan.FromHours(
          Math.Max(1, options.Gc.GraceHours / 2)
        )
      }
    );
    long started = System.Diagnostics.Stopwatch.GetTimestamp();
    ArchiveContent content = await reader.ReadAsync(body, ct);
    Interlocked.Add(ref received_bytes_, content.ArchiveSize);
    Interlocked.Increment(ref uploads_);
    BuiltArchive built = await new ImageBuilder(store_, registries_).BuildAsync(
                           content,
                           reference,
                           tag,
                           ct
                         );

    // The small blobs the manifests need; the rest (docker save's v1
    // metadata) is dropped.
    foreach (ArchiveBlob blob in content.Blobs.Values) {
      if (blob.Disposition == BlobDisposition.IN_MEMORY &&
          built.Blobs.Contains(blob.Digest)) {
        await reader.StoreSmallAsync(blob, content, ct);
      }
    }

    await StoreManifestsAsync(built, ct);

    Dictionary<Digest, long> known = content.Blobs.Values
                                            .Where(
                                              b => b.Disposition !=
                                                   BlobDisposition.IN_MEMORY
                                            )
                                            .ToDictionary(
                                              b => b.Digest,
                                              b => b.Size
                                            );
    Dictionary<RepositoryName, RecordDocument> records = BuildRecords(
      content,
      built
    );
    List<Task<ChangeResult>> commits = [];
    List<RepositoryName> names = records.Keys.ToList();
    foreach (RepositoryName name in names) {
      RecordDocument record = records[name];
      if (!await repositories_.PutRecordAsync(record, ct)) {
        // The same archive came before: its record (with the first arrival
        // time) is the one that counts.
        record = await repositories_.GetRecordAsync(name, record.Id, ct) ??
                 record;
        records[name] = record;
      }

      commits.Add(committer_.ApplyAsync(name, record, known, !wait, ct));
    }

    ChangeResult[] results = await Task.WhenAll(commits);
    IngestResult result = Summarise(content, built, names, results);
    foreach (string registry in names.Select(n => n.Registry).Distinct()) {
      if (!registries_.IsServed(registry)) {
        result.Warnings.Add(
          $"Bento does not answer for {registry}; the images are stored " +
          "and become available when it is added to Bento:Registries."
        );
      }
    }

    logger_.LogInformation(
      "Archive {Digest} ({Size:N0} bytes, {Format}): {Images} " +
      "{Status}, {Stored} blob(s) stored ({StoredBytes:N0} bytes), " +
      "{Existing} present already, in {Elapsed:0.0} s",
      content.ArchiveDigest,
      content.ArchiveSize,
      built.Format,
      string.Join(", ", result.Images.Select(i => i.Reference.ToString())),
      result.Status.ToString().ToLowerInvariant(),
      content.StoredBlobs,
      content.StoredBytes,
      content.ExistingBlobs,
      System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds
    );
    return result;
  }

  /// <summary>
  ///   Writes the manifests. Always, though they may be stored already: they
  ///   are small, and writing them again makes them young, so garbage
  ///   collection cannot remove a manifest this upload relies on before its
  ///   record is committed.
  /// </summary>
  private async Task StoreManifestsAsync(BuiltArchive built,
                                         CancellationToken ct) {
    await Parallel.ForEachAsync(
      built.ManifestBytes,
      new ParallelOptions {
        MaxDegreeOfParallelism = 8,
        CancellationToken = ct
      },
      async (pair, token) => {
        await store_.PutAsync(
          StorageKeys.Manifest(pair.Key),
          pair.Value,
          new PutOptions {
            ContentType = built.Manifests[pair.Key].MediaType
          },
          token
        );
      }
    );
  }

  /// <summary>One record per repository the archive names.</summary>
  private static Dictionary<RepositoryName, RecordDocument> BuildRecords(
    ArchiveContent content, BuiltArchive built) {
    Dictionary<RepositoryName, RecordDocument> records = new();
    DateTimeOffset arrived = DateTimeOffset.UtcNow;
    foreach (BuiltImage image in built.Images) {
      foreach (ImageReference reference in image.References) {
        RepositoryName name = reference.Repository;
        if (!records.TryGetValue(name, out RecordDocument? record)) {
          record = new RecordDocument {
            Kind = RecordDocument.C_ARCHIVE,
            Id = "",
            Repository = name.ToString(),
            Arrived = arrived,
            Archive = new ArchiveInfo {
              Digest = content.ArchiveDigest,
              Size = content.ArchiveSize,
              Format = built.Format
            }
          };
          records[name] = record;
        }

        record.References.Add(
          new ReferenceRecord {
            Tag = reference.Tag,
            Digest = image.Digest,
            Exported = image.Exported,
            ExportedFrom = image.ExportedFrom,
            Description = image.Description
          }
        );
        foreach (Digest digest in image.Manifests.Order()) {
          if (record.Manifests.All(m => m.Digest != digest)) {
            record.Manifests.Add(built.Manifests[digest]);
          }
        }
      }
    }

    // Named by the archive and the names it gives (known only now).
    foreach (RepositoryName name in records.Keys.ToList()) {
      RecordDocument record = records[name];
      records[name] = new RecordDocument {
        Kind = record.Kind,
        Id = RecordDocument.ArchiveId(content.ArchiveDigest, record.References),
        Repository = record.Repository,
        Arrived = record.Arrived,
        Archive = record.Archive,
        References = record.References,
        Manifests = record.Manifests
      };
    }

    return records;
  }

  private static IngestResult Summarise(ArchiveContent content,
                                        BuiltArchive built,
                                        List<RepositoryName> names,
                                        ChangeResult[] results) {
    List<IngestedImage> images = [];
    HashSet<Digest> incomplete = [];
    HashSet<Digest> deleted = [];
    int new_manifests = 0;
    bool created = false;
    bool accepted = false;
    for (int i = 0; i < names.Count; i++) {
      ChangeResult result = results[i];
      created |= result.Status == ChangeStatus.CREATED;
      accepted |= result.Status == ChangeStatus.ACCEPTED;
      new_manifests += result.NewManifests;
      incomplete.UnionWith(result.Incomplete);
      deleted.UnionWith(result.Deleted);
      foreach (BuiltImage image in built.Images) {
        foreach (ImageReference reference in image.References.Where(
                   r => r.Repository.Equals(names[i])
                 )) {
          TagOutcome? tag = result.Tags.FirstOrDefault(
            t => t.Tag == reference.Tag && t.Digest == image.Digest
          );
          images.Add(
            new IngestedImage {
              Reference = reference,
              Digest = image.Digest,
              MediaType = image.MediaType,
              Exported = image.Exported,
              ExportedFrom = image.ExportedFrom,
              TagStatus = reference.Tag == null
                            ? null
                            : tag?.Status ??
                              (result.Status == ChangeStatus.ACCEPTED
                                 ? "accepted"
                                 : null),
              Current = tag?.Current
            }
          );
        }
      }
    }

    bool all_deleted = built.Images.Count > 0 &&
                       built.Images.All(i => deleted.Contains(i.Digest));
    return new IngestResult {
      Status = accepted ? ChangeStatus.ACCEPTED :
               created || content.StoredBlobs > 0 ? ChangeStatus.CREATED :
               ChangeStatus.EXISTS,
      Content = content,
      Format = built.Format,
      Images = images,
      Manifests = built.Manifests.Count,
      NewManifests = new_manifests,
      Blobs = built.Blobs.Count,
      Incomplete = incomplete.Order().ToList(),
      Deleted = deleted.Order().ToList(),
      AllDeleted = all_deleted,
      Warnings = content.Warnings
    };
  }
}