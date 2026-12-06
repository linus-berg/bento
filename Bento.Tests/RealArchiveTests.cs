using System.Net;
using System.Text.Json;
using Bento.Api.Oci;

namespace Bento.Tests;

/// <summary>
///   Archives made by real tools (in TestData): OCI layouts of skopeo's
///   <c>dir:</c> copies (one with OCI, one with Docker media types),
///   skopeo's oci-archive, and a docker-archive of skopeo.
/// </summary>
public sealed class RealArchiveTests : IAsyncLifetime {
  private const string C_HUB_ = "registry-1.docker.io";
  private const string C_HELLO_ = "/v2/library/hello-world";
  private readonly BentoFactory factory_ = new();
  private string hello_ = "";
  private string pause_ = "";

  public async Task InitializeAsync() {
    await factory_.StartAsync();
    string[] digests =
      await File.ReadAllLinesAsync(Path.Combine("TestData", "digests.txt"));
    hello_ = digests[0];
    pause_ = digests[1];
  }

  public async Task DisposeAsync() {
    await factory_.DisposeAsync();
  }

  [Fact]
  public async Task LayoutArchivesKeepTheUpstreamDigests() {
    JsonElement hello =
      await factory_.UploadOkAsync(Read("layout-hw.oci.tar"));
    Assert.Equal(
      hello_,
      hello.GetProperty("images")[0].GetProperty("digest").GetString()
    );
    Assert.Equal(
      "annotation",
      hello.GetProperty("images")[0].GetProperty("exported_from").GetString()
    );
    using HttpResponseMessage manifest = await factory_.GetAsync(
                                           C_HUB_,
                                           $"{C_HELLO_}/manifests/{hello_}"
                                         );
    Assert.Equal(
      hello_,
      Digest.Compute(await manifest.Content.ReadAsByteArrayAsync()).ToString()
    );

    // Docker media types.
    await factory_.UploadOkAsync(Read("layout-pause.oci.tar"));
    using HttpResponseMessage pause = await factory_.GetAsync(
                                        "registry.k8s.io",
                                        $"/v2/pause/manifests/{pause_}"
                                      );
    Assert.Equal(
      MediaTypes.C_DOCKER_MANIFEST,
      pause.Content.Headers.ContentType!.MediaType
    );
    Manifest parsed =
      Manifest.Parse(await pause.Content.ReadAsByteArrayAsync());
    foreach (Descriptor blob in parsed.Blobs) {
      using HttpResponseMessage response = await factory_.GetAsync(
                                             "registry.k8s.io",
                                             $"/v2/pause/blobs/{blob.Digest}"
                                           );
      Assert.Equal(
        blob.Digest,
        Digest.Compute(await response.Content.ReadAsByteArrayAsync())
      );
    }
  }

  [Fact]
  public async Task SkopeoOciArchivesAreAccepted() {
    JsonElement result =
      await factory_.UploadOkAsync(Read("skopeo-hw.oci.tar"));
    Assert.Equal(
      "docker.io/library/hello-world:linux",
      result.GetProperty("images")[0].GetProperty("reference").GetString()
    );
    Assert.Equal(
      hello_,
      await factory_.TagAsync(C_HUB_, "library/hello-world", "linux")
    );
    // skopeo writes no export time: ordered by the image's creation time
    // (Docker Hub's manifests have it as an annotation).
    Assert.Equal(
      "created",
      result.GetProperty("images")[0].GetProperty("exported_from").GetString()
    );
  }

  [Fact]
  public async Task DockerArchivesNeedTheirTag() {
    byte[] archive = Read("docker-archive-hw.tar");
    JsonElement result = await factory_.UploadOkAsync(
                           archive,
                           "reference=docker.io/library/hello-world:linux"
                         );
    Assert.Equal(
      "docker",
      result.GetProperty("archive").GetProperty("format").GetString()
    );
    string digest = result.GetProperty("images")[0]
                          .GetProperty("digest")
                          .GetString()!;
    // New digests: the upstream manifest is not in the file.
    Assert.NotEqual(hello_, digest);
    using HttpResponseMessage response = await factory_.GetAsync(
                                           C_HUB_,
                                           $"{C_HELLO_}/manifests/{digest}"
                                         );
    Manifest manifest =
      Manifest.Parse(await response.Content.ReadAsByteArrayAsync());
    // The config is byte exact, so the image ID is upstream's.
    Assert.Equal(
      "sha256:e2ac70e7319a02c5a477f5825259bd118b94e8b02c279c67afa63adab6d8685b",
      manifest.Config!.Digest.ToString()
    );
    Assert.Equal(
      "sha256:897b3f2a7c1bc2f3d02432f7892fe31c6272c521ad4d70257df624504a3238b4",
      manifest.Layers.Single().Digest.ToString()
    );
    Assert.Equal(MediaTypes.C_OCI_LAYER, manifest.Layers.Single().MediaType);

    // ?tag= keeps the repository of RepoTags (exact) and sets the tag, as the
    // migration script does with the tag from the old S3 key.
    await using BentoFactory tagged = new();
    await tagged.StartAsync();
    JsonElement with_tag = await tagged.UploadOkAsync(archive, "tag=linux");
    Assert.Equal(
      "docker.io/library/hello-world:linux",
      with_tag.GetProperty("images")[0].GetProperty("reference").GetString()
    );

    // The same file under another tag is another record: both tags exist; the
    // same tag again is a repeat.
    await tagged.UploadOkAsync(archive, "tag=other");
    string? linux = await tagged.TagAsync(
                      C_HUB_,
                      "library/hello-world",
                      "linux"
                    );
    Assert.NotNull(linux);
    Assert.Equal(
      linux,
      await tagged.TagAsync(C_HUB_, "library/hello-world", "other")
    );
    using HttpResponseMessage repeat =
      await tagged.UploadAsync(archive, "tag=linux");
    Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);

    // Without either it would be tagged as the file says: latest.
    await using BentoFactory other = new();
    await other.StartAsync();
    JsonElement as_is = await other.UploadOkAsync(archive);
    Assert.Equal(
      "docker.io/library/hello-world:latest",
      as_is.GetProperty("images")[0].GetProperty("reference").GetString()
    );
  }

  [Fact]
  public async Task TruncatedRealArchivesAreRejected() {
    byte[] archive = Read("layout-pause.oci.tar");
    // (Cutting only the second of the two end blocks leaves a complete
    // archive, as tar sees it too.)
    foreach (int cut in new[] {
               100,
               archive.Length / 2,
               archive.Length - 1024,
               archive.Length - 1500
             }) {
      using HttpResponseMessage response =
        await factory_.UploadAsync(archive[..cut]);
      Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
  }

  private static byte[] Read(string name) {
    return File.ReadAllBytes(Path.Combine("TestData", name));
  }
}