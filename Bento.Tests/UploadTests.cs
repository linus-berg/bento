using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Bento.Api.Oci;
using Bento.Api.Storage;

namespace Bento.Tests;

public sealed class UploadTests : IAsyncLifetime {
  private const string C_HUB_ = "registry-1.docker.io";
  private const string C_PARTIAL_ = "/v2/library/partial";
  private readonly BentoFactory factory_ = new();

  public async Task InitializeAsync() {
    await factory_.StartAsync();
  }

  public async Task DisposeAsync() {
    await factory_.DisposeAsync();
  }

  [Theory]
  [InlineData(ArchiveStyle.INDEX_FIRST, false)]
  [InlineData(ArchiveStyle.INDEX_LAST, false)]
  [InlineData(ArchiveStyle.INDEX_FIRST, true)]
  public async Task OciLayoutsAreAccepted(ArchiveStyle style, bool gzip) {
    TestManifest index = TestArchives.MultiPlatform("busybox");
    JsonElement result = await factory_.UploadOkAsync(
                           TestArchives.Oci(
                             index,
                             "docker.io/library/busybox:1.37",
                             style: style,
                             gzip: gzip
                           )
                         );
    Assert.Equal("created", result.GetProperty("status").GetString());
    Assert.Equal(
      gzip,
      result.GetProperty("archive").GetProperty("gzip").GetBoolean()
    );
    JsonElement image = result.GetProperty("images")[0];
    Assert.Equal(
      "docker.io/library/busybox:1.37",
      image.GetProperty("reference").GetString()
    );
    Assert.Equal(
      index.Digest.ToString(),
      image.GetProperty("digest").GetString()
    );
    Assert.Equal("set", image.GetProperty("tag_status").GetString());
    Assert.Equal(
      3,
      result.GetProperty("manifests").GetProperty("total").GetInt32()
    );
    Assert.Equal(
      index.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "library/busybox", "1.37")
    );
    foreach (TestBlob blob in index.Children.SelectMany(c => c.Blobs)) {
      Assert.Equal(
        blob.Content,
        factory_.Store.Read(StorageKeys.Blob(blob.Digest))
      );
    }

    foreach (TestManifest manifest in index.Children.Prepend(index)) {
      Assert.Equal(
        manifest.Bytes,
        factory_.Store.Read(StorageKeys.Manifest(manifest.Digest))
      );
    }
  }

  [Fact]
  public async Task DockerMediaTypesAreKept() {
    TestManifest list = TestArchives.MultiPlatform("pause", docker: true);
    await factory_.UploadOkAsync(
      TestArchives.Oci(list, "registry.k8s.io/pause:3.9")
    );
    using HttpResponseMessage response = await factory_.GetAsync(
                                           "registry.k8s.io",
                                           "/v2/pause/manifests/3.9"
                                         );
    Assert.Equal(
      MediaTypes.C_DOCKER_LIST,
      response.Content.Headers.ContentType!.MediaType
    );
    Assert.Equal(list.Bytes, await response.Content.ReadAsByteArrayAsync());
  }

  [Fact]
  public async Task ReferencesComeFromTheCommonAnnotations() {
    // skopeo: ref.name with the full reference.
    TestManifest a = TestArchives.Image("a");
    await factory_.UploadOkAsync(
      TestArchives.Layout(
        [
          (a, new Dictionary<string, string> {
              [TestArchives.C_REF_NAME] = "quay.io/org/a:1"
            })
        ]
      )
    );
    Assert.Equal(
      a.Digest.ToString(),
      await factory_.TagAsync("quay.io", "org/a", "1")
    );

    // containerd / docker save: the name and the tag in ref.name.
    TestManifest b = TestArchives.Image("b");
    await factory_.UploadOkAsync(
      TestArchives.Layout(
        [
          (b, new Dictionary<string, string> {
              ["io.containerd.image.name"] = "docker.io/library/b:2",
              [TestArchives.C_REF_NAME] = "2"
            })
        ]
      )
    );
    Assert.Equal(
      b.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "library/b", "2")
    );

    // A tag only: needs ?reference=.
    TestManifest c = TestArchives.Image("c");
    byte[] tag_only = TestArchives.Layout(
      [
        (c, new Dictionary<string, string> {
            [TestArchives.C_REF_NAME] = "3"
          })
      ]
    );
    using HttpResponseMessage refused = await factory_.UploadAsync(tag_only);
    Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    Assert.Contains(
      "names no reference",
      await refused.Content.ReadAsStringAsync()
    );
    await factory_.UploadOkAsync(tag_only, "reference=ghcr.io/org/c:3");
    Assert.Equal(
      c.Digest.ToString(),
      await factory_.TagAsync("ghcr.io", "org/c", "3")
    );

    // By digest only: pullable by digest, no tag.
    TestManifest d = TestArchives.Image("d");
    await factory_.UploadOkAsync(
      TestArchives.Oci(d, $"ghcr.io/org/d@{d.Digest}")
    );
    using HttpResponseMessage by_digest = await factory_.GetAsync(
                                            "ghcr.io",
                                            $"/v2/org/d/manifests/{d.Digest}"
                                          );
    Assert.Equal(HttpStatusCode.OK, by_digest.StatusCode);

    // A reference whose digest is another one.
    byte[] lying = TestArchives.Oci(d, $"ghcr.io/org/d@{a.Digest}");
    using HttpResponseMessage mismatch = await factory_.UploadAsync(lying);
    Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
  }

  [Fact]
  public async Task DockerArchivesAreAcceptedWithTheirTagGiven() {
    // As skopeo's docker-archive writes them: RepoTags says :latest, layers
    // are decompressed, linked from <id>/layer.tar.
    (byte[] archive, TestBlob config, List<TestBlob> layers) =
      TestArchives.DockerSave("old", ["docker.io/library/old:latest"]);
    JsonElement result = await factory_.UploadOkAsync(
                           archive,
                           "reference=docker.io/library/old:1.2"
                         );
    Assert.Equal(
      "docker",
      result.GetProperty("archive").GetProperty("format").GetString()
    );
    string digest = result.GetProperty("images")[0]
                          .GetProperty("digest")
                          .GetString()!;
    Assert.Equal(digest, await factory_.TagAsync(C_HUB_, "library/old", "1.2"));
    Assert.Null(await factory_.TagAsync(C_HUB_, "library/old", "latest"));

    // The manifest Bento builds: OCI, uncompressed layers, config unchanged.
    using HttpResponseMessage manifest =
      await factory_.GetAsync(C_HUB_, $"/v2/library/old/manifests/{digest}");
    Manifest parsed =
      Manifest.Parse(await manifest.Content.ReadAsByteArrayAsync());
    Assert.Equal(config.Digest, parsed.Config!.Digest);
    Assert.Equal(
      layers.Select(l => l.Digest),
      parsed.Layers.Select(l => l.Digest)
    );
    Assert.All(
      parsed.Layers,
      l => Assert.Equal(MediaTypes.C_OCI_LAYER, l.MediaType)
    );

    // The same file gives the same digests again (deterministic).
    BentoFactory other = new();
    await other.StartAsync();
    JsonElement again = await other.UploadOkAsync(
                          archive,
                          "reference=docker.io/library/old:1.2"
                        );
    Assert.Equal(
      digest,
      again.GetProperty("images")[0].GetProperty("digest").GetString()
    );
    await other.DisposeAsync();

    // Without ?reference= the RepoTags are used.
    (byte[] tagged, _, _) = TestArchives.DockerSave(
      "new",
      ["nginx:9", "nginx:latest"],
      links: false
    );
    JsonElement both = await factory_.UploadOkAsync(tagged);
    Assert.Equal(2, both.GetProperty("images").GetArrayLength());
    Assert.NotNull(await factory_.TagAsync(C_HUB_, "library/nginx", "9"));
  }

  [Fact]
  public async Task RepeatedUploadsAddNothing() {
    TestManifest index = TestArchives.MultiPlatform("repeat");
    byte[] archive = TestArchives.Oci(index, "docker.io/library/repeat:1");
    await factory_.UploadOkAsync(archive);
    long writes = factory_.Store.Counters.WrittenBytes;
    using HttpResponseMessage again = await factory_.UploadAsync(archive);
    Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    JsonElement result = JsonDocument
                         .Parse(await again.Content.ReadAsStringAsync())
                         .RootElement;
    Assert.Equal("exists", result.GetProperty("status").GetString());
    Assert.Equal(0, result.GetProperty("blobs").GetProperty("new").GetInt32());
    // Only the (small) manifests are written again.
    Assert.True(factory_.Store.Counters.WrittenBytes - writes < 10_000);
  }

  [Fact]
  public async Task SharedLayersAreStoredOnce() {
    TestBlob base_layer = new(
      MediaTypes.C_OCI_LAYER_GZIP,
      TestArchives.Random("debian", 10_000_000)
    );
    TestManifest one = TestArchives.Image("python", shared: [base_layer]);
    TestManifest two = TestArchives.Image("node", shared: [base_layer]);
    await factory_.UploadOkAsync(
      TestArchives.Oci(one, "docker.io/library/python:3")
    );
    long parts = factory_.Store.Counters.Parts;
    JsonElement second = await factory_.UploadOkAsync(
                           TestArchives.Oci(two, "docker.io/library/node:22")
                         );
    Assert.Equal(parts, factory_.Store.Counters.Parts);
    Assert.True(
      second.GetProperty("blobs").GetProperty("stored_bytes").GetInt64() <
      1_000_000
    );

    // Large blobs went up in parts.
    Assert.True(parts >= 2);
    Assert.Equal(
      base_layer.Content,
      factory_.Store.Read(StorageKeys.Blob(base_layer.Digest))
    );
  }

  [Fact]
  public async Task DamagedArchivesAreRejected() {
    TestManifest image = TestArchives.Image("damaged", layer_size: 8192);
    byte[] archive = TestArchives.Oci(image, "docker.io/library/damaged:1");

    // Truncated anywhere: inside an entry, between entries, before the end
    // marker.
    foreach (int cut in new[] {
               archive.Length / 3,
               archive.Length - 1024,
               archive.Length - 1536
             }) {
      using HttpResponseMessage response =
        await factory_.UploadAsync(archive[..cut]);
      Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // A flipped byte in a blob.
    byte[] flipped = (byte[])archive.Clone();
    int at = IndexOf(flipped, image.Blobs[1].Content[..64]);
    flipped[at + 10] ^= 0xFF;
    using HttpResponseMessage bad_blob = await factory_.UploadAsync(flipped);
    Assert.Equal(HttpStatusCode.BadRequest, bad_blob.StatusCode);
    Assert.Contains(
      "does not match its digest",
      await bad_blob.Content.ReadAsStringAsync()
    );

    // A flipped byte in a header (the mode field of the first one).
    byte[] header = (byte[])archive.Clone();
    header[100] ^= 0x01;
    using HttpResponseMessage bad_header = await factory_.UploadAsync(header);
    Assert.Equal(HttpStatusCode.BadRequest, bad_header.StatusCode);

    // A truncated gzip file.
    byte[] gzip = TestArchives.Oci(
      image,
      "docker.io/library/damaged:1",
      gzip: true
    );
    using HttpResponseMessage cut_gzip = await factory_.UploadAsync(gzip[..^4]);
    Assert.Equal(HttpStatusCode.BadRequest, cut_gzip.StatusCode);

    // Not a tar at all, and nothing.
    using HttpResponseMessage text =
      await factory_.UploadAsync(Encoding.UTF8.GetBytes(new string('x', 2000)));
    Assert.Equal(HttpStatusCode.BadRequest, text.StatusCode);
    using HttpResponseMessage empty = await factory_.UploadAsync([]);
    Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

    Assert.Null(await factory_.TagAsync(C_HUB_, "library/damaged", "1"));
    Assert.Equal(0, factory_.Store.PendingUploads);
  }

  [Fact]
  public async Task ManifestsMustMatchWhatTheySayAboutBlobs() {
    // A layer whose size differs from its descriptor.
    TestManifest image = TestArchives.Image("sizes");
    TestBlob layer = image.Blobs[1];
    TestManifest lying = new() {
      MediaType = image.MediaType,
      Bytes = Encoding.UTF8.GetBytes(
        Encoding.UTF8.GetString(image.Bytes)
                .Replace($"\"size\":{layer.Size}", $"\"size\":{layer.Size + 1}")
      ),
      Blobs = image.Blobs
    };
    using HttpResponseMessage size = await factory_.UploadAsync(
                                       TestArchives.Oci(
                                         lying,
                                         "docker.io/library/sizes:1"
                                       )
                                     );
    Assert.Equal(HttpStatusCode.BadRequest, size.StatusCode);

    // A manifest whose own media type contradicts its descriptor.
    TestManifest typed = new() {
      MediaType = MediaTypes.C_DOCKER_MANIFEST,
      Bytes = image.Bytes,
      Blobs = image.Blobs
    };
    using HttpResponseMessage type = await factory_.UploadAsync(
                                       TestArchives.Oci(
                                         typed,
                                         "docker.io/library/sizes:2"
                                       )
                                     );
    Assert.Equal(HttpStatusCode.BadRequest, type.StatusCode);
    Assert.Contains("says it is", await type.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task HostileArchivesAreRejected() {
    // A gzip bomb.
    BentoFactory small = new BentoFactory().WithSetting(
      "Bento:MaxUnpackedBytes",
      "1000000"
    );
    await small.StartAsync();
    byte[] zeros = new byte[20_000_000];
    using MemoryStream buffer = new();
    using (GZipStream gzip = new(buffer, CompressionLevel.SmallestSize, true)) {
      gzip.Write(
        TestArchives.Tar(
          [("blobs/sha256/" + Digest.Compute(zeros).Hex, zeros)],
          false
        )
      );
    }

    using HttpResponseMessage bomb = await small.UploadAsync(buffer.ToArray());
    Assert.Equal(HttpStatusCode.BadRequest, bomb.StatusCode);
    Assert.Contains(
      "unpacks to more than",
      await bomb.Content.ReadAsStringAsync()
    );

    // Too large.
    BentoFactory tiny = new BentoFactory().WithSetting(
      "Bento:MaxArchiveBytes",
      "10000"
    );
    await tiny.StartAsync();
    using HttpResponseMessage large = await tiny.UploadAsync(
                                        TestArchives.Oci(
                                          TestArchives.Image(
                                            "large",
                                            layer_size: 20000
                                          ),
                                          "docker.io/library/large:1"
                                        )
                                      );
    Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
    await small.DisposeAsync();
    await tiny.DisposeAsync();

    // Paths that leave the archive, other digest algorithms.
    byte[] escape = TestArchives.Tar(
      [("../../etc/passwd", "x"u8.ToArray())],
      false
    );
    using HttpResponseMessage path = await factory_.UploadAsync(escape);
    Assert.Equal(HttpStatusCode.BadRequest, path.StatusCode);
    byte[] sha512 = TestArchives.Tar(
      [("blobs/sha512/" + new string('a', 128), "x"u8.ToArray())],
      false
    );
    using HttpResponseMessage algorithm = await factory_.UploadAsync(sha512);
    Assert.Contains("only sha256", await algorithm.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task KeysAreRequired() {
    byte[] archive = TestArchives.Oci(
      TestArchives.Image("keys"),
      "docker.io/library/keys:1"
    );
    using HttpResponseMessage none =
      await factory_.UploadAsync(archive, api_key: null);
    Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
    using HttpResponseMessage wrong =
      await factory_.UploadAsync(archive, api_key: "wrong");
    Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

    BentoFactory closed = new BentoFactory().WithSetting("Bento:ApiKey", "");
    await closed.StartAsync();
    using HttpResponseMessage disabled = await closed.UploadAsync(archive);
    Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
    await closed.DisposeAsync();
  }

  [Fact]
  public async Task PartialIndexesAreCompletedLater() {
    // Like docker save from Docker's containerd store: the index of every
    // platform, but only the local platform's content.
    TestManifest index = TestArchives.MultiPlatform("partial");
    TestManifest arm64 = index.Children[1];
    byte[] partial = TestArchives.Oci(
      index,
      "docker.io/library/partial:1",
      omit: arm64.All().Select(a => a.Digest)
    );
    JsonElement result = await factory_.UploadOkAsync(partial);
    Assert.Equal(
      index.Digest.ToString(),
      result.GetProperty("incomplete")[0].GetString()
    );
    Assert.Equal(
      index.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "library/partial", "1")
    );
    using HttpResponseMessage missing =
      await factory_.GetAsync(
        C_HUB_,
        $"{C_PARTIAL_}/manifests/{arm64.Digest}"
      );
    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

    // An image whose blobs arrive later is only tagged once they are there.
    TestManifest later = TestArchives.Image("later");
    byte[] without_layers = TestArchives.Oci(
      later,
      "docker.io/library/later:1",
      omit: later.Blobs.Skip(1).Select(b => b.Digest)
    );
    JsonElement incomplete = await factory_.UploadOkAsync(without_layers);
    Assert.Equal(
      "incomplete",
      incomplete.GetProperty("images")[0].GetProperty("tag_status").GetString()
    );
    Assert.Null(await factory_.TagAsync(C_HUB_, "library/later", "1"));

    // The missing content arrives with another archive (here: the whole
    // image under another name).
    await factory_.UploadOkAsync(
      TestArchives.Oci(later, "docker.io/library/other:1")
    );
    await factory_.UploadOkAsync(
      TestArchives.Oci(index, "docker.io/library/partial:2")
    );
    await WaitForAsync(
      async () => await factory_.TagAsync(C_HUB_, "library/later", "1") != null
    );
    Assert.Equal(
      later.Digest.ToString(),
      await factory_.TagAsync(C_HUB_, "library/later", "1")
    );
    using HttpResponseMessage completed =
      await factory_.GetAsync(
        C_HUB_,
        $"{C_PARTIAL_}/manifests/{arm64.Digest}"
      );
    Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
  }

  [Fact]
  public async Task UnknownRegistriesAreStoredWithAWarning() {
    JsonElement result = await factory_.UploadOkAsync(
                           TestArchives.Oci(
                             TestArchives.Image("elastic"),
                             "docker.elastic.co/elasticsearch/elasticsearch:8"
                           )
                         );
    Assert.Contains(
      "does not answer for docker.elastic.co",
      result.GetProperty("warnings")[0].GetString()
    );
    Assert.NotNull(
      await factory_.TagAsync(
        "bento.internal",
        "docker.elastic.co/elasticsearch/elasticsearch",
        "8"
      )
    );
  }

  private static async Task WaitForAsync(Func<Task<bool>> condition) {
    for (int i = 0; i < 100; i++) {
      if (await condition()) {
        return;
      }

      await Task.Delay(50);
    }
  }

  private static int IndexOf(byte[] haystack, byte[] needle) {
    for (int i = 0; i <= haystack.Length - needle.Length; i++) {
      if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) {
        return i;
      }
    }

    return -1;
  }
}