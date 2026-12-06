using System.Net;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;

namespace Bento.Tests;

public sealed class SyncTests {
  private const string C_HUB_ = "registry-1.docker.io";

  [Fact]
  public async Task InstancesSeeEachOthersUploads() {
    InMemoryObjectStore store = new();
    await using BentoFactory one = new(store);
    await using BentoFactory two = new(store);
    await one.StartAsync();
    await two.StartAsync();
    TestManifest image = TestArchives.MultiPlatform("shared");
    await one.UploadOkAsync(
      TestArchives.Oci(image, "docker.io/library/shared:1")
    );
    Assert.Null(await two.TagAsync(C_HUB_, "library/shared", "1"));
    await two.Synchronizer.PollAsync(CancellationToken.None);
    Assert.Equal(
      image.Digest.ToString(),
      await two.TagAsync(C_HUB_, "library/shared", "1")
    );

    // Blobs too.
    TestBlob layer = image.Children[0].Blobs[1];
    using HttpResponseMessage blob =
      await two.GetAsync(
        C_HUB_,
        $"/v2/library/shared/blobs/{layer.Digest}"
      );
    Assert.Equal(layer.Content, await blob.Content.ReadAsByteArrayAsync());
  }

  [Fact]
  public async Task SnapshotsCarryTheCatalog() {
    InMemoryObjectStore store = new();
    TestManifest image = TestArchives.MultiPlatform("snap");
    TestManifest signature = TestArchives.Image(
      "snap-sig",
      layers: 1,
      artifact_type: "application/vnd.dev.sig",
      subject: image.Children[0].Digest,
      subject_size: image.Children[0].Size
    );
    await using (BentoFactory writer = new(store)) {
      await writer.StartAsync();
      await writer.UploadOkAsync(TestArchives.Oci(image, "ghcr.io/org/snap:1"));
      await writer.UploadOkAsync(
        TestArchives.Oci(signature, $"ghcr.io/org/snap@{signature.Digest}")
      );
      await writer.Synchronizer.WriteSnapshotAsync(CancellationToken.None);
    }

    Assert.True(store.Contains(StorageKeys.C_SNAPSHOT));
    long gets = store.Counters.Gets;
    await using BentoFactory reader = new(store);
    await reader.StartAsync();
    // Loaded from the snapshot, not from every document.
    Assert.True(
      store.Counters.Gets - gets < 5,
      $"{store.Counters.Gets - gets} reads"
    );
    Assert.Equal(
      image.Digest.ToString(),
      await reader.TagAsync("ghcr.io", "org/snap", "1")
    );
    using HttpResponseMessage referrers =
      await reader.GetAsync(
        "ghcr.io",
        $"/v2/org/snap/referrers/{image.Children[0].Digest}"
      );
    Assert.Contains(
      signature.Digest.ToString(),
      await referrers.Content.ReadAsStringAsync()
    );
    TestBlob layer = image.Children[1].Blobs[1];
    using HttpResponseMessage blob = await reader.SendAsync(
                                       HttpMethod.Head,
                                       "ghcr.io",
                                       $"/v2/org/snap/blobs/{layer.Digest}"
                                     );
    Assert.Equal(HttpStatusCode.OK, blob.StatusCode);
  }

  [Fact]
  public async Task PullsWorkWhileTheCatalogLoads() {
    InMemoryObjectStore store = new();
    TestManifest image = TestArchives.MultiPlatform("early");
    await using (BentoFactory writer = new(store)) {
      await writer.StartAsync();
      await writer.UploadOkAsync(
        TestArchives.Oci(image, "docker.io/library/early:1")
      );
      await writer.Synchronizer.WriteSnapshotAsync(CancellationToken.None);
    }

    TaskCompletionSource release = new();
    store.BeforeOpen = key =>
      key == StorageKeys.C_SNAPSHOT ? release.Task : Task.CompletedTask;
    await using BentoFactory loading = new(store);
    _ = loading.Server;
    Assert.False(loading.Catalog.IsReady);
    using HttpResponseMessage ready =
      await loading.GetAsync(C_HUB_, "/health/ready");
    Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
    Assert.Equal(
      image.Digest.ToString(),
      await loading.TagAsync(C_HUB_, "library/early", "1")
    );
    TestBlob layer = image.Children[0].Blobs[1];
    using HttpResponseMessage blob = await loading.GetAsync(
                                       C_HUB_,
                                       $"/v2/library/early/blobs/{layer.Digest}"
                                     );
    Assert.Equal(layer.Content, await blob.Content.ReadAsByteArrayAsync());
    using HttpResponseMessage unknown =
      await loading.GetAsync(C_HUB_, "/v2/library/nope/manifests/1");
    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    release.SetResult();
    await loading.Catalog.WhenReady.WaitAsync(TimeSpan.FromSeconds(10));
  }

  [Fact]
  public async Task AcknowledgedRecordsAreRecovered() {
    InMemoryObjectStore store = new();
    TestManifest image = TestArchives.Image("recover");
    await using BentoFactory factory = new(store);
    await factory.StartAsync();
    // Simulate an instance that stored the record and its marker, then
    // stopped before committing.
    await factory.UploadOkAsync(
      TestArchives.Oci(image, "docker.io/library/other:1")
    );
    RepositoryStore repositories = new(
      store,
      new Microsoft.Extensions.Logging.Abstractions.NullLogger<
        RepositoryStore>()
    );
    RepositoryName name =
      RepositoryName.Create("docker.io", "library/recover");
    RecordDocument record = new() {
      Kind = RecordDocument.C_ARCHIVE,
      Id = "a-" + new string('1', 64),
      Repository = name.ToString(),
      Arrived = DateTimeOffset.UtcNow,
      References = [
        new ReferenceRecord {
          Tag = "1",
          Digest = image.Digest
        }
      ],
      Manifests = [
        new ManifestRecord {
          Digest = image.Digest,
          MediaType = image.MediaType,
          Size = image.Size,
          Blobs = image.Blobs.Select(
                         b => new BlobRef {
                           Digest = b.Digest,
                           Size = b.Size
                         }
                       )
                       .ToList()
        }
      ]
    };
    await repositories.PutRecordAsync(record, CancellationToken.None);
    await store.PutAsync(
      StorageKeys.Pending(name, record.Id),
      Array.Empty<byte>(),
      new PutOptions(),
      CancellationToken.None
    );
    store.Age(StorageKeys.Pending(name, record.Id), TimeSpan.FromMinutes(5));

    Assert.Equal(
      1,
      await factory.Synchronizer.RecoverPendingAsync(CancellationToken.None)
    );
    Assert.Equal(
      image.Digest.ToString(),
      await factory.TagAsync(C_HUB_, "library/recover", "1")
    );
    Assert.False(store.Contains(StorageKeys.Pending(name, record.Id)));
  }

  [Fact]
  public async Task LostWriteRacesAreRetried() {
    InMemoryObjectStore store = new() {
      WriteDelay = TimeSpan.FromMilliseconds(5)
    };
    await using BentoFactory one = new(store);
    await using BentoFactory two = new(store);
    await one.StartAsync();
    await two.StartAsync();
    List<byte[]> archives = Enumerable.Range(0, 24)
                                      .Select(
                                        i => TestArchives.Oci(
                                          TestArchives.Image($"race-{i}"),
                                          $"docker.io/library/race:{i}"
                                        )
                                      )
                                      .ToList();
    await Parallel.ForEachAsync(
      archives.Select((a, i) => (a, i)),
      new ParallelOptions {
        MaxDegreeOfParallelism = 12
      },
      async (item, _) =>
        await (item.i % 2 == 0 ? one : two).UploadOkAsync(item.a)
    );
    Assert.True(store.ConflictCount > 0, "no write race happened");
    Assert.True(one.Committer.Conflicts + two.Committer.Conflicts > 0);
    await one.Synchronizer.PollAsync(CancellationToken.None);
    for (int i = 0; i < archives.Count; i++) {
      Assert.NotNull(await one.TagAsync(C_HUB_, "library/race", i.ToString()));
    }
  }

  [Fact]
  public async Task OldChangesAreRemovedWithSnapshots() {
    InMemoryObjectStore store = new();
    await using BentoFactory factory = new BentoFactory(store)
      .WithSetting("Bento:Sync:ChangeRetentionHours", "0");
    await factory.StartAsync();
    for (int i = 0; i < 3; i++) {
      await factory.UploadOkAsync(
        TestArchives.Oci(
          TestArchives.Image($"retention-{i}"),
          $"docker.io/library/retention:{i}"
        )
      );
    }

    // A change entry from two days ago (entries are ordered by the ticks in
    // their keys).
    string old =
      StorageKeys.C_CHANGES_PREFIX +
      $"{DateTime.UtcNow.AddDays(-2).Ticks:D19}-" +
      "0123456789abcdef0123456789abcdef-r-docker.io%2Flibrary%2Fold";
    await store.PutAsync(
      old,
      Array.Empty<byte>(),
      new PutOptions(),
      CancellationToken.None
    );
    int recent =
      store.Keys.Count(k => k.StartsWith(StorageKeys.C_CHANGES_PREFIX)) - 1;
    Assert.Equal(3, recent);

    await factory.Synchronizer.WriteSnapshotAsync(CancellationToken.None);
    Assert.False(store.Contains(old));
    // Recent ones stay (instances that poll may not have seen them yet).
    Assert.Equal(
      3,
      store.Keys.Count(k => k.StartsWith(StorageKeys.C_CHANGES_PREFIX))
    );
    // A new instance still sees everything (from the snapshot).
    await using BentoFactory other = new(store);
    await other.StartAsync();
    Assert.NotNull(await other.TagAsync(C_HUB_, "library/retention", "2"));
  }

  [Fact]
  public async Task BulkUploadsAreBatched() {
    await using BentoFactory factory = new BentoFactory()
                                       .WithSetting(
                                         "Bento:Ingest:BusyWindowMilliseconds",
                                         "5000"
                                       )
                                       .WithSetting(
                                         "Bento:Ingest:BatchDelayMilliseconds",
                                         "200"
                                       );
    await factory.StartAsync();
    for (int i = 0; i < 10; i++) {
      await factory.UploadOkAsync(
        TestArchives.Oci(
          TestArchives.Image($"bulk-{i}"),
          $"docker.io/library/bulk:{i}"
        ),
        "wait=false"
      );
    }

    await factory.Committer.DrainAsync(TimeSpan.FromSeconds(10));
    for (int i = 0; i < 10; i++) {
      Assert.NotNull(
        await factory.TagAsync(C_HUB_, "library/bulk", i.ToString())
      );
    }

    Assert.True(
      factory.Committer.Commits < 10,
      $"{factory.Committer.Commits} commits"
    );
    Assert.DoesNotContain(
      factory.Store.Keys,
      k => k.StartsWith(StorageKeys.C_PENDING_PREFIX)
    );
  }
}