using System.Net;
using System.Text;
using System.Text.Json;
using Bento.Api.Catalog;
using Bento.Api.Endpoints;
using Bento.Api.Storage;

namespace Bento.Tests;

public sealed class AdminTests : IAsyncLifetime {
  private const string C_HUB_ = "registry-1.docker.io";
  private const string C_V2_ = "/v2/library/app";

  private const string C_ADMIN_ =
    "/bento/v1/repositories/docker.io/library/app";

  private static readonly DateTimeOffset S_T0_ = new(
    2026,
    1,
    1,
    0,
    0,
    0,
    TimeSpan.Zero
  );

  private readonly BentoFactory factory_ = new();
  private TestManifest old_ = null!;
  private TestManifest new_ = null!;

  public async Task InitializeAsync() {
    await factory_.StartAsync();
    old_ = TestArchives.MultiPlatform("old");
    new_ = TestArchives.MultiPlatform("new");
    await factory_.UploadOkAsync(
      TestArchives.Oci(old_, "docker.io/library/app:latest", S_T0_)
    );
    await factory_.UploadOkAsync(
      TestArchives.Oci(new_, "docker.io/library/app:latest", S_T0_.AddDays(1))
    );
  }

  public async Task DisposeAsync() {
    await factory_.DisposeAsync();
  }

  [Fact]
  public async Task TagsCanBePinnedAndUnpinned() {
    Assert.Equal(new_.Digest.ToString(), await Latest());
    using HttpResponseMessage pin = await factory_.AdminAsync(
                                      HttpMethod.Put,
                                      C_ADMIN_ + "/tags/latest",
                                      Body($"{{\"digest\":\"{old_.Digest}\"}}")
                                    );
    Assert.Equal(HttpStatusCode.OK, pin.StatusCode);
    Assert.Equal(old_.Digest.ToString(), await Latest());

    // A newer export does not move a pinned tag.
    TestManifest newest = TestArchives.MultiPlatform("newest");
    JsonElement result = await factory_.UploadOkAsync(
                           TestArchives.Oci(
                             newest,
                             "docker.io/library/app:latest",
                             S_T0_.AddDays(2)
                           )
                         );
    Assert.Equal(
      "pinned",
      result.GetProperty("images")[0].GetProperty("tag_status").GetString()
    );
    Assert.Equal(old_.Digest.ToString(), await Latest());

    using HttpResponseMessage unpin = await factory_.AdminAsync(
                                        HttpMethod.Delete,
                                        C_ADMIN_ + "/tags/latest/pin"
                                      );
    Assert.Equal(HttpStatusCode.OK, unpin.StatusCode);
    Assert.Equal(newest.Digest.ToString(), await Latest());

    // Unknown digests are refused.
    string unknown_body =
      $"{{\"digest\":\"{TestArchives.Image("nope").Digest}\"}}";
    using HttpResponseMessage unknown = await factory_.AdminAsync(
                                          HttpMethod.Put,
                                          C_ADMIN_ + "/tags/x",
                                          Body(unknown_body)
                                        );
    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
  }

  [Fact]
  public async Task RemovedTagsComeBackOnlyWithNewerExports() {
    using HttpResponseMessage remove = await factory_.AdminAsync(
                                         HttpMethod.Delete,
                                         C_ADMIN_ + "/tags/latest"
                                       );
    Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
    Assert.Null(await Latest());

    // The manifests stay pullable by digest.
    using HttpResponseMessage by_digest = await factory_.GetAsync(
                                            C_HUB_,
                                            $"{C_V2_}/manifests/{new_.Digest}"
                                          );
    Assert.Equal(HttpStatusCode.OK, by_digest.StatusCode);

    // An older export arriving (again) does not bring it back.
    await factory_.UploadOkAsync(
      TestArchives.Oci(old_, "docker.io/library/app:latest", S_T0_.AddHours(12))
    );
    Assert.Null(await Latest());

    // A newer one does.
    TestManifest newest = TestArchives.MultiPlatform("newest");
    await factory_.UploadOkAsync(
      TestArchives.Oci(newest, "docker.io/library/app:latest", S_T0_.AddDays(3))
    );
    Assert.Equal(newest.Digest.ToString(), await Latest());
  }

  [Fact]
  public async Task DeletedManifestsStayDeletedUnlessForgotten() {
    using HttpResponseMessage delete = await factory_.AdminAsync(
                                         HttpMethod.Delete,
                                         $"{C_ADMIN_}/manifests/{new_.Digest}"
                                       );
    Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
    // The tag falls back to the older export; the index and its entries are
    // gone.
    Assert.Equal(old_.Digest.ToString(), await Latest());
    foreach (TestManifest manifest in new_.Children.Prepend(new_)) {
      using HttpResponseMessage gone = await factory_.GetAsync(
                                         C_HUB_,
                                         $"{C_V2_}/manifests/{manifest.Digest}"
                                       );
      Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    // Uploading the same archive again does not bring it back: 409.
    byte[] again = TestArchives.Oci(
      new_,
      "docker.io/library/app:latest",
      S_T0_.AddDays(1)
    );
    using HttpResponseMessage refused = await factory_.UploadAsync(again);
    Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    Assert.Equal(old_.Digest.ToString(), await Latest());

    // Forgetting the deletion lets it be uploaded again.
    using HttpResponseMessage forget =
      await factory_.AdminAsync(
        HttpMethod.Delete,
        $"{C_ADMIN_}/manifests/{new_.Digest}?remember=false"
      );
    Assert.Equal(HttpStatusCode.OK, forget.StatusCode);
    await factory_.UploadOkAsync(again);
    Assert.Equal(new_.Digest.ToString(), await Latest());
  }

  [Fact]
  public async Task GarbageCollectionRemovesOnlyOldUnreferencedContent() {
    TestBlob unique = new_.Children[0].Blobs[1];
    using (HttpResponseMessage delete = await factory_.AdminAsync(
                                          HttpMethod.Delete,
                                          $"{C_ADMIN_}/manifests/{new_.Digest}"
                                        )) {
      Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
    }

    // Young objects are kept (an upload may still need them).
    GcReport young = await factory_.Gc.RunAsync(false, CancellationToken.None);
    Assert.Equal(0, young.DeletedBlobs);
    Assert.True(young.KeptYoung > 0);
    Assert.True(factory_.Store.Contains(StorageKeys.Blob(unique.Digest)));

    factory_.Store.AgeAll(TimeSpan.FromDays(2));
    GcReport dry = await factory_.Gc.RunAsync(true, CancellationToken.None);
    Assert.True(dry.UnreferencedBlobs >= 6);
    Assert.Equal(0, dry.DeletedBlobs);
    Assert.True(factory_.Store.Contains(StorageKeys.Blob(unique.Digest)));

    GcReport report = await factory_.Gc.RunAsync(false, CancellationToken.None);
    Assert.Equal(dry.UnreferencedBlobs, report.DeletedBlobs);
    Assert.Equal(3, report.DeletedManifests);
    Assert.False(factory_.Store.Contains(StorageKeys.Blob(unique.Digest)));
    Assert.False(factory_.Store.Contains(StorageKeys.Manifest(new_.Digest)));

    // What is referenced still pulls.
    foreach (TestBlob blob in old_.Children.SelectMany(c => c.Blobs)) {
      using HttpResponseMessage response = await factory_.GetAsync(
                                             C_HUB_,
                                             $"{C_V2_}/blobs/{blob.Digest}"
                                           );
      Assert.Equal(blob.Content, await response.Content.ReadAsByteArrayAsync());
    }

    Assert.Empty(report.MissingBlobs);
  }

  [Fact]
  public async Task GarbageCollectionAbortsAbandonedUploads() {
    await using IMultipartUpload upload =
      await factory_.Store.StartMultipartAsync(
        StorageKeys.Blob(TestArchives.Image("abandoned").Digest),
        new PutOptions(),
        CancellationToken.None
      );
    factory_.Store.AgeAll(TimeSpan.FromDays(2));
    GcReport report = await factory_.Gc.RunAsync(false, CancellationToken.None);
    Assert.Equal(1, report.AbortedUploads);
    Assert.Equal(0, factory_.Store.PendingUploads);
  }

  [Fact]
  public async Task DocumentsAndTheCatalogAreRebuiltFromRecords() {
    using (HttpResponseMessage pin = await factory_.AdminAsync(
                                       HttpMethod.Put,
                                       C_ADMIN_ + "/tags/stable",
                                       Body($"{{\"digest\":\"{old_.Digest}\"}}")
                                     )) {
      Assert.Equal(HttpStatusCode.OK, pin.StatusCode);
    }

    string before = await RepositoryAsync();

    // Lose every document and the snapshot.
    foreach (string key in factory_.Store.Keys.Where(
               k => k.StartsWith(
                      StorageKeys.C_REPOSITORIES_PREFIX,
                      StringComparison.Ordinal
                    ) ||
                    k == StorageKeys.C_SNAPSHOT
             )) {
      await factory_.Store.DeleteAsync(key, CancellationToken.None);
    }

    await factory_.Synchronizer.RebuildAsync(
      RebuildScope.DOCUMENTS,
      CancellationToken.None
    );
    Assert.Equal(before, await RepositoryAsync());
    Assert.Equal(new_.Digest.ToString(), await Latest());
    Assert.Equal(
      old_.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "library/app", "stable")
    );

    // A fresh instance loads the snapshot the rebuild wrote.
    await using BentoFactory other = new(factory_.Store);
    await other.StartAsync();
    Assert.Equal(
      new_.Digest.ToString(),
      await other.TagAsync(C_HUB_, "library/app", "latest")
    );
  }

  private async Task<string> RepositoryAsync() {
    using HttpResponseMessage response = await factory_.AdminAsync(
                                           HttpMethod.Get,
                                           C_ADMIN_
                                         );
    JsonElement document = JsonDocument
                           .Parse(await response.Content.ReadAsStringAsync())
                           .RootElement;
    return document.GetProperty("tags").GetRawText() +
           document.GetProperty("manifests").GetRawText();
  }

  private Task<string?> Latest() {
    return factory_.TagAsync(C_HUB_, "library/app", "latest");
  }

  private static StringContent Body(string json) {
    return new StringContent(json, Encoding.UTF8, "application/json");
  }
}