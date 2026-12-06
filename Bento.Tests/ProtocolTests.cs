using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Bento.Api.Oci;

namespace Bento.Tests;

public sealed class ProtocolTests : IAsyncLifetime {
  private const string C_HUB_ = "registry-1.docker.io";
  private const string C_NGINX_ = "/v2/library/nginx";
  private readonly BentoFactory factory_ = new();
  private TestManifest index_ = null!;
  private TestManifest docker_list_ = null!;

  public async Task InitializeAsync() {
    await factory_.StartAsync();
    index_ = TestArchives.MultiPlatform("nginx");
    await factory_.UploadOkAsync(
      TestArchives.Oci(
        index_,
        "docker.io/library/nginx:1.27",
        DateTimeOffset.Parse("2026-03-01T00:00:00Z")
      )
    );
    docker_list_ = TestArchives.MultiPlatform("pause", docker: true);
    await factory_.UploadOkAsync(
      TestArchives.Oci(docker_list_, "registry.k8s.io/pause:3.9")
    );
  }

  public async Task DisposeAsync() {
    await factory_.DisposeAsync();
  }

  [Fact]
  public async Task BaseAnswersOpenWithApiVersion() {
    using HttpResponseMessage
      response = await factory_.GetAsync(C_HUB_, "/v2/");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(
      "registry/2.0",
      response.Headers.GetValues("Docker-Distribution-API-Version").Single()
    );
    Assert.Equal("{}", await response.Content.ReadAsStringAsync());
    Assert.False(response.Headers.Contains("WWW-Authenticate"));

    // Credentials a client stored for the real registry are ignored.
    using HttpResponseMessage with_auth = await factory_.SendAsync(
                                            HttpMethod.Get,
                                            C_HUB_,
                                            C_NGINX_ + "/manifests/1.27",
                                            setup: r =>
                                              r.Headers.TryAddWithoutValidation(
                                                "Authorization",
                                                "Bearer some.jwt.token"
                                              )
                                          );
    Assert.Equal(HttpStatusCode.OK, with_auth.StatusCode);

    using HttpResponseMessage redirect = await factory_.GetAsync(C_HUB_, "/v2");
    Assert.Equal(HttpStatusCode.MovedPermanently, redirect.StatusCode);
  }

  [Fact]
  public async Task ManifestByTagAndDigestIsServedByteForByte() {
    using HttpResponseMessage response = await factory_.GetAsync(
                                           C_HUB_,
                                           C_NGINX_ + "/manifests/1.27"
                                         );
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(index_.Bytes, await response.Content.ReadAsByteArrayAsync());
    Assert.Equal(
      MediaTypes.C_OCI_INDEX,
      response.Content.Headers.ContentType!.MediaType
    );
    Assert.Equal(
      index_.Digest.ToString(),
      response.Headers.GetValues("Docker-Content-Digest").Single()
    );
    Assert.Equal($"\"{index_.Digest}\"", response.Headers.ETag!.Tag);
    Assert.Equal(index_.Size, response.Content.Headers.ContentLength);

    using HttpResponseMessage by_digest =
      await factory_.GetAsync(
        C_HUB_,
        $"{C_NGINX_}/manifests/{index_.Digest}"
      );
    Assert.Equal(index_.Bytes, await by_digest.Content.ReadAsByteArrayAsync());

    // Children are pullable by digest.
    TestManifest child = index_.Children[1];
    using HttpResponseMessage image = await factory_.GetAsync(
                                        C_HUB_,
                                        $"{C_NGINX_}/manifests/{child.Digest}"
                                      );
    Assert.Equal(child.Bytes, await image.Content.ReadAsByteArrayAsync());
  }

  [Fact]
  public async Task HeadAnswersFromMemoryWithTheSameHeaders() {
    long gets = factory_.Store.Counters.Gets;
    using HttpResponseMessage head = await factory_.SendAsync(
                                       HttpMethod.Head,
                                       C_HUB_,
                                       C_NGINX_ + "/manifests/1.27"
                                     );
    Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    Assert.Equal(index_.Size, head.Content.Headers.ContentLength);
    Assert.Equal(
      index_.Digest.ToString(),
      head.Headers.GetValues("Docker-Content-Digest").Single()
    );
    Assert.Equal(
      MediaTypes.C_OCI_INDEX,
      head.Content.Headers.ContentType!.MediaType
    );
    Assert.Empty(await head.Content.ReadAsByteArrayAsync());
    Assert.Equal(gets, factory_.Store.Counters.Gets);
  }

  [Fact]
  public async Task IfNoneMatchGivesNotModified() {
    using HttpResponseMessage response = await factory_.SendAsync(
                                           HttpMethod.Get,
                                           C_HUB_,
                                           C_NGINX_ + "/manifests/1.27",
                                           setup: r =>
                                             r.Headers.TryAddWithoutValidation(
                                               "If-None-Match",
                                               $"\"{index_.Digest}\""
                                             )
                                         );
    Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
  }

  [Fact]
  public async Task DockerHubServesWhatIsStoredWhateverTheAccept() {
    foreach (string? accept in new[] {
               null,
               "*/*",
               MediaTypes.C_DOCKER_MANIFEST,
               MediaTypes.C_OCI_MANIFEST
             }) {
      using HttpResponseMessage response = await factory_.GetAsync(
                                             C_HUB_,
                                             C_NGINX_ + "/manifests/1.27",
                                             accept
                                           );
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal(
        index_.Digest.ToString(),
        response.Headers.GetValues("Docker-Content-Digest").Single()
      );
    }
  }

  [Fact]
  public async Task OtherRegistriesNegotiateLikeDistribution() {
    await factory_.UploadOkAsync(TestArchives.Oci(index_, "ghcr.io/org/app:1"));

    // An OCI index for a client that does not accept one: 404, as ghcr.io.
    using HttpResponseMessage refused = await factory_.GetAsync(
                                          "ghcr.io",
                                          "/v2/org/app/manifests/1",
                                          MediaTypes.C_DOCKER_MANIFEST
                                        );
    Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    Assert.Contains(
      "OCI index found, but accept header does not support OCI indexes",
      await refused.Content.ReadAsStringAsync()
    );

    using HttpResponseMessage accepted = await factory_.GetAsync(
                                           "ghcr.io",
                                           "/v2/org/app/manifests/1",
                                           MediaTypes.C_OCI_INDEX + ";q=0.5"
                                         );
    Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

    // A Docker manifest list by tag for a client that does not accept lists:
    // its linux/amd64 image (stored, not converted).
    using HttpResponseMessage fallback = await factory_.GetAsync(
                                           "registry.k8s.io",
                                           "/v2/pause/manifests/3.9",
                                           MediaTypes.C_DOCKER_MANIFEST
                                         );
    Assert.Equal(HttpStatusCode.OK, fallback.StatusCode);
    TestManifest amd64 = docker_list_.Children[0];
    Assert.Equal(
      amd64.Digest.ToString(),
      fallback.Headers.GetValues("Docker-Content-Digest").Single()
    );
    Assert.Equal(amd64.Bytes, await fallback.Content.ReadAsByteArrayAsync());

    // By digest there is no fallback.
    using HttpResponseMessage by_digest =
      await factory_.GetAsync(
        "registry.k8s.io",
        $"/v2/pause/manifests/{docker_list_.Digest}",
        MediaTypes.C_DOCKER_MANIFEST
      );
    Assert.Equal(
      docker_list_.Digest.ToString(),
      by_digest.Headers.GetValues("Docker-Content-Digest").Single()
    );
  }

  [Fact]
  public async Task BlobsAreStreamedWithRanges() {
    TestBlob layer = index_.Children[0].Blobs[1];
    string path = $"{C_NGINX_}/blobs/{layer.Digest}";
    using HttpResponseMessage head =
      await factory_.SendAsync(HttpMethod.Head, C_HUB_, path);
    Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    Assert.Equal(layer.Size, head.Content.Headers.ContentLength);
    Assert.Equal("bytes", head.Headers.AcceptRanges.Single());
    Assert.Equal("max-age=31536000", head.Headers.CacheControl!.ToString());
    Assert.Equal(
      "application/octet-stream",
      head.Content.Headers.ContentType!.MediaType
    );

    using HttpResponseMessage whole = await factory_.GetAsync(C_HUB_, path);
    Assert.Equal(layer.Content, await whole.Content.ReadAsByteArrayAsync());

    using HttpResponseMessage part = await factory_.SendAsync(
                                       HttpMethod.Get,
                                       C_HUB_,
                                       path,
                                       setup: r =>
                                         r.Headers.TryAddWithoutValidation(
                                           "Range",
                                           "bytes=100-199"
                                         )
                                     );
    Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
    Assert.Equal(
      $"bytes 100-199/{layer.Size}",
      part.Content.Headers.ContentRange!.ToString()
    );
    Assert.Equal(
      layer.Content[100..200],
      await part.Content.ReadAsByteArrayAsync()
    );

    using HttpResponseMessage tail = await factory_.SendAsync(
                                       HttpMethod.Get,
                                       C_HUB_,
                                       path,
                                       setup: r =>
                                         r.Headers.TryAddWithoutValidation(
                                           "Range",
                                           "bytes=-10"
                                         )
                                     );
    Assert.Equal(
      layer.Content[^10..],
      await tail.Content.ReadAsByteArrayAsync()
    );

    using HttpResponseMessage beyond = await factory_.SendAsync(
                                         HttpMethod.Get,
                                         C_HUB_,
                                         path,
                                         setup: r =>
                                           r.Headers.TryAddWithoutValidation(
                                             "Range",
                                             $"bytes={layer.Size}-"
                                           )
                                       );
    Assert.Equal(
      HttpStatusCode.RequestedRangeNotSatisfiable,
      beyond.StatusCode
    );
  }

  [Fact]
  public async Task BlobsAreOnlyServedUnderRepositoriesThatReferToThem() {
    TestBlob layer = index_.Children[0].Blobs[1];
    using HttpResponseMessage other = await factory_.GetAsync(
                                        "registry.k8s.io",
                                        $"/v2/pause/blobs/{layer.Digest}"
                                      );
    Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    Assert.Contains("BLOB_UNKNOWN", await other.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task ErrorsHaveTheRegistriesShape() {
    using HttpResponseMessage name =
      await factory_.GetAsync(C_HUB_, "/v2/library/nope/manifests/1");
    Assert.Equal(HttpStatusCode.NotFound, name.StatusCode);
    JsonElement error = JsonDocument
                        .Parse(await name.Content.ReadAsStringAsync())
                        .RootElement.GetProperty("errors")[0];
    Assert.Equal("NAME_UNKNOWN", error.GetProperty("code").GetString());

    using HttpResponseMessage tag = await factory_.GetAsync(
                                      C_HUB_,
                                      C_NGINX_ + "/manifests/nope"
                                    );
    string body = await tag.Content.ReadAsStringAsync();
    Assert.Equal(HttpStatusCode.NotFound, tag.StatusCode);
    Assert.Equal(
      "{\"errors\":[{\"code\":\"MANIFEST_UNKNOWN\"," +
      "\"message\":\"manifest unknown\"," +
      "\"detail\":\"unknown tag=nope\"}]}\n",
      body
    );

    using HttpResponseMessage digest = await factory_.GetAsync(
                                         C_HUB_,
                                         C_NGINX_ + "/blobs/sha256:abc"
                                       );
    Assert.Equal(HttpStatusCode.BadRequest, digest.StatusCode);
    Assert.Contains("DIGEST_INVALID", await digest.Content.ReadAsStringAsync());

    using HttpResponseMessage md5 = await factory_.GetAsync(
                                      C_HUB_,
                                      C_NGINX_ + "/manifests/md5:abc"
                                    );
    Assert.Contains(
      "unsupported digest algorithm",
      await md5.Content.ReadAsStringAsync()
    );

    using HttpResponseMessage blob =
      await factory_.GetAsync(
        C_HUB_,
        $"{C_NGINX_}/blobs/{Digest.Compute([1, 2, 3])}"
      );
    Assert.Equal(HttpStatusCode.NotFound, blob.StatusCode);

    using HttpResponseMessage invalid =
      await factory_.GetAsync(C_HUB_, "/v2/Bad_Name/manifests/1");
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    Assert.Contains("NAME_INVALID", await invalid.Content.ReadAsStringAsync());

    using HttpResponseMessage unknown =
      await factory_.GetAsync(C_HUB_, C_NGINX_ + "/whatever");
    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
  }

  [Fact]
  public async Task NamesAreNormalisedAndHostsAreSeparateNamespaces() {
    // Docker Hub aliases and single component names.
    foreach (string host in new[] {
               "registry-1.docker.io",
               "index.docker.io",
               "docker.io"
             }) {
      Assert.Equal(
        index_.Digest.ToString(),
        await factory_.TagAsync(host, "library/nginx", "1.27")
      );
    }

    Assert.Equal(
      index_.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "nginx", "1.27")
    );

    // The same name on another registry is another repository.
    Assert.Null(await factory_.TagAsync("quay.io", "library/nginx", "1.27"));

    // Bento's own host name: registry in the path, else Docker Hub.
    Assert.Equal(
      docker_list_.Digest.ToString(),
      await factory_.TagAsync("bento.internal", "registry.k8s.io/pause", "3.9")
    );
    Assert.Equal(
      index_.Digest.ToString(),
      await factory_.TagAsync("bento.internal", "library/nginx", "1.27")
    );
  }

  [Fact]
  public async Task TagsListIsSortedAndPaged() {
    foreach (string tag in new[] {
               "1.28",
               "latest",
               "alpine",
               "1.26"
             }) {
      await factory_.UploadOkAsync(
        TestArchives.Oci(index_, $"docker.io/library/nginx:{tag}")
      );
    }

    JsonElement all = await factory_.JsonAsync(
                        C_HUB_,
                        C_NGINX_ + "/tags/list"
                      );
    Assert.Equal("library/nginx", all.GetProperty("name").GetString());
    Assert.Equal(
      new[] {
        "1.26",
        "1.27",
        "1.28",
        "alpine",
        "latest"
      },
      all.GetProperty("tags").EnumerateArray().Select(t => t.GetString())
    );

    using HttpResponseMessage first =
      await factory_.GetAsync(C_HUB_, C_NGINX_ + "/tags/list?n=2");
    Assert.Equal(
      "</v2/library/nginx/tags/list?last=1.27&n=2>; rel=\"next\"",
      first.Headers.GetValues("Link").Single()
    );
    JsonElement page = await factory_.JsonAsync(
                         C_HUB_,
                         C_NGINX_ + "/tags/list?n=2&last=1.27"
                       );
    Assert.Equal(
      new[] {
        "1.28",
        "alpine"
      },
      page.GetProperty("tags").EnumerateArray().Select(t => t.GetString())
    );
    using HttpResponseMessage end = await factory_.GetAsync(
                                      C_HUB_,
                                      C_NGINX_ + "/tags/list?n=2&last=alpine"
                                    );
    Assert.False(end.Headers.Contains("Link"));

    JsonElement none = await factory_.JsonAsync(
                         C_HUB_,
                         C_NGINX_ + "/tags/list?n=0"
                       );
    Assert.Equal(0, none.GetProperty("tags").GetArrayLength());
    using HttpResponseMessage bad = await factory_.GetAsync(
                                      C_HUB_,
                                      C_NGINX_ + "/tags/list?n=-1"
                                    );
    Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    Assert.Contains(
      "PAGINATION_NUMBER_INVALID",
      await bad.Content.ReadAsStringAsync()
    );
  }

  [Fact]
  public async Task CatalogListsTheHostsRepositories() {
    JsonElement hub = await factory_.JsonAsync(C_HUB_, "/v2/_catalog");
    Assert.Equal(
      new[] {
        "library/nginx"
      },
      hub.GetProperty("repositories")
         .EnumerateArray()
         .Select(r => r.GetString())
    );
    JsonElement own = await factory_.JsonAsync(
                        "bento.internal",
                        "/v2/_catalog"
                      );
    Assert.Contains(
      "registry.k8s.io/pause",
      own.GetProperty("repositories")
         .EnumerateArray()
         .Select(r => r.GetString())
    );
  }

  [Fact]
  public async Task ReferrersAreFoundBySubject() {
    TestManifest image = index_.Children[0];
    TestManifest signature = TestArchives.Image(
      "sig",
      layers: 1,
      artifact_type: "application/vnd.dev.cosign.artifact.sig.v1+json",
      subject: image.Digest,
      subject_size: image.Size
    );
    TestManifest sbom = TestArchives.Image(
      "sbom",
      layers: 1,
      artifact_type: "application/spdx+json",
      subject: image.Digest,
      subject_size: image.Size
    );
    await factory_.UploadOkAsync(
      TestArchives.Oci(signature, $"docker.io/library/nginx@{signature.Digest}")
    );
    await factory_.UploadOkAsync(
      TestArchives.Oci(
        sbom,
        $"docker.io/library/nginx:sha256-{image.Digest.Hex}.sbom"
      )
    );

    using HttpResponseMessage response =
      await factory_.GetAsync(
        C_HUB_,
        $"{C_NGINX_}/referrers/{image.Digest}"
      );
    Assert.Equal(
      MediaTypes.C_OCI_INDEX,
      response.Content.Headers.ContentType!.MediaType
    );
    JsonElement referrers = JsonDocument
                            .Parse(await response.Content.ReadAsStringAsync())
                            .RootElement;
    Assert.Equal(2, referrers.GetProperty("manifests").GetArrayLength());

    using HttpResponseMessage filtered =
      await factory_.GetAsync(
        C_HUB_,
        $"{C_NGINX_}/referrers/{image.Digest}" +
        "?artifactType=application/spdx%2Bjson"
      );
    Assert.Equal(
      "artifactType",
      filtered.Headers.GetValues("OCI-Filters-Applied").Single()
    );
    JsonElement only = JsonDocument
                       .Parse(await filtered.Content.ReadAsStringAsync())
                       .RootElement;
    Assert.Equal(
      sbom.Digest.ToString(),
      only.GetProperty("manifests")[0].GetProperty("digest").GetString()
    );
    Assert.Equal(
      "application/spdx+json",
      only.GetProperty("manifests")[0].GetProperty("artifactType").GetString()
    );

    JsonElement empty = await factory_.JsonAsync(
                          C_HUB_,
                          $"{C_NGINX_}/referrers/{index_.Digest}"
                        );
    Assert.Equal(0, empty.GetProperty("manifests").GetArrayLength());

    // The tag schema (cosign's tags) works as ordinary tags.
    Assert.Equal(
      sbom.Digest.ToString(),
      await factory_.TagAsync(
        C_HUB_,
        "library/nginx",
        $"sha256-{image.Digest.Hex}.sbom"
      )
    );
  }

  [Fact]
  public async Task PushesAndDeletesAreRefused() {
    foreach ((HttpMethod method, string path) in new[] {
               (HttpMethod.Post, C_NGINX_ + "/blobs/uploads/"),
               (HttpMethod.Patch, C_NGINX_ + "/blobs/uploads/abc"),
               (HttpMethod.Put, C_NGINX_ + "/manifests/1.27"),
               (HttpMethod.Delete,
                $"{C_NGINX_}/manifests/{index_.Digest}")
             }) {
      using HttpResponseMessage response =
        await factory_.SendAsync(method, C_HUB_, path);
      Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
      Assert.Contains("DENIED", await response.Content.ReadAsStringAsync());
    }

    Assert.Equal(
      index_.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "library/nginx", "1.27")
    );
  }

  [Fact]
  public async Task TokenAndSearchEndpointsAnswer() {
    JsonElement token = await factory_.JsonAsync(
                          "auth.docker.io",
                          "/token?service=registry.docker.io"
                        );
    Assert.True(token.TryGetProperty("token", out _));
    Assert.True(token.TryGetProperty("access_token", out _));

    JsonElement search = await factory_.JsonAsync(
                           "index.docker.io",
                           "/v1/search?q=ngi&n=10"
                         );
    Assert.Equal(1, search.GetProperty("num_results").GetInt32());
    JsonElement hit = search.GetProperty("results")[0];
    Assert.Equal("nginx", hit.GetProperty("name").GetString());
    Assert.True(hit.GetProperty("is_official").GetBoolean());
  }

  [Fact]
  public async Task LargeBlobsCanBeRedirectedToPresignedUrls() {
    await using BentoFactory redirecting = new BentoFactory(factory_.Store)
      .WithSetting("Bento:Blobs:RedirectMinBytes", "1000");
    await redirecting.StartAsync();
    TestBlob layer = index_.Children[0].Blobs[1];
    using HttpResponseMessage response = await redirecting.GetAsync(
                                           C_HUB_,
                                           $"{C_NGINX_}/blobs/{layer.Digest}"
                                         );
    Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
    Assert.StartsWith(
      $"http://s3.test/blobs/sha256/{layer.Digest.Hex}",
      response.Headers.Location!.ToString()
    );
    // HEAD and small blobs (the config) are answered directly.
    using HttpResponseMessage head = await redirecting.SendAsync(
                                       HttpMethod.Head,
                                       C_HUB_,
                                       $"{C_NGINX_}/blobs/{layer.Digest}"
                                     );
    Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    TestBlob config = index_.Children[0].Blobs[0];
    using HttpResponseMessage small = await redirecting.GetAsync(
                                        C_HUB_,
                                        $"{C_NGINX_}/blobs/{config.Digest}"
                                      );
    Assert.Equal(config.Content, await small.Content.ReadAsByteArrayAsync());
  }

  [Fact]
  public async Task BrokenStorageReadsAreResumed() {
    await using BentoFactory uncached = new BentoFactory(factory_.Store)
      .WithSetting("Bento:BlobCacheMegabytes", "0");
    await uncached.StartAsync();
    TestManifest image = TestArchives.Image("broken", 1, 1536 * 1024);
    await uncached.UploadOkAsync(
      TestArchives.Oci(image, "docker.io/library/broken:1")
    );
    TestBlob layer = image.Blobs[1];
    string path = $"/v2/library/broken/blobs/{layer.Digest}";

    // Two connections to the store drop; the client does not notice.
    factory_.Store.BrokenReadBytes = 300 * 1024;
    factory_.Store.BrokenReads = 2;
    using (HttpResponseMessage response =
           await uncached.GetAsync(C_HUB_, path)) {
      Assert.Equal(
        layer.Content,
        await response.Content.ReadAsByteArrayAsync()
      );
    }

    factory_.Store.BrokenReads = 2;
    using (HttpResponseMessage response = await uncached.SendAsync(
                                            HttpMethod.Get,
                                            C_HUB_,
                                            path,
                                            setup: r =>
                                              r.Headers.Range =
                                                new RangeHeaderValue(
                                                  1000,
                                                  1_000_000
                                                )
                                          )) {
      Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
      Assert.Equal(
        layer.Content[1000..1_000_001],
        await response.Content.ReadAsByteArrayAsync()
      );
    }

    // A store that keeps failing ends the response early, so the client
    // sees a broken download rather than a short blob.
    factory_.Store.BrokenReadBytes = 0;
    factory_.Store.BrokenReads = 100;
    await Assert.ThrowsAnyAsync<Exception>(
      async () => {
        using HttpResponseMessage response =
          await uncached.GetAsync(C_HUB_, path);
        await response.Content.ReadAsByteArrayAsync();
      }
    );
    factory_.Store.BrokenReads = 0;
  }

  [Fact]
  public async Task UnknownPathsAreNotFound() {
    using HttpResponseMessage response =
      await factory_.GetAsync(C_HUB_, "/somewhere/else");
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }
}