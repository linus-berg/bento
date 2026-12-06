using System.Formats.Tar;
using TarReader = Bento.Api.Archives.TarReader;
using TarEntry = Bento.Api.Archives.TarEntry;
using FormatEntry = System.Formats.Tar.TarEntry;
using System.Text;
using Bento.Api.Archives;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Endpoints;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Tests;

public sealed class UnitTests {
  [Theory]
  [InlineData(TarEntryFormat.Ustar)]
  [InlineData(TarEntryFormat.Gnu)]
  [InlineData(TarEntryFormat.Pax)]
  public async Task TarReaderReadsEveryFormat(TarEntryFormat format) {
    string long_name = "blobs/sha256/" +
                       new string('a', 64) +
                       "/" +
                       new string('b', 80);
    using MemoryStream buffer = new();
    using (TarWriter writer = new(buffer, format, true)) {
      FormatEntry entry = format switch {
        TarEntryFormat.Ustar => new UstarTarEntry(
          TarEntryType.RegularFile,
          "short.txt"
        ),
        TarEntryFormat.Gnu => new GnuTarEntry(
          TarEntryType.RegularFile,
          long_name
        ),
        _ => new PaxTarEntry(TarEntryType.RegularFile, long_name)
      };
      entry.DataStream = new MemoryStream("hello"u8.ToArray());
      writer.WriteEntry(entry);
      if (format != TarEntryFormat.Ustar) {
        FormatEntry link = format == TarEntryFormat.Gnu
                             ? new GnuTarEntry(
                               TarEntryType.SymbolicLink,
                               "link"
                             )
                             : new PaxTarEntry(
                               TarEntryType.SymbolicLink,
                               "link"
                             );
        link.LinkName = "../" + new string('c', 120);
        writer.WriteEntry(link);
      }
    }

    buffer.Position = 0;
    TarReader reader = new(buffer);
    TarEntry? first =
      await reader.NextAsync(CancellationToken.None);
    Assert.NotNull(first);
    Assert.Equal(
      format == TarEntryFormat.Ustar ? "short.txt" : long_name,
      first.Path
    );
    Assert.Equal(
      "hello",
      Encoding.UTF8.GetString(
        (await reader.ReadAllAsync(100, CancellationToken.None))!
      )
    );
    if (format != TarEntryFormat.Ustar) {
      TarEntry? link =
        await reader.NextAsync(CancellationToken.None);
      Assert.Equal(TarEntryKind.SYMLINK, link!.Kind);
      Assert.Equal("../" + new string('c', 120), link.LinkTarget);
    }

    Assert.Null(await reader.NextAsync(CancellationToken.None));
  }

  [Fact]
  public async Task TarReaderNeedsTheEndMarker() {
    byte[] tar = TestArchives.Tar([("a", "x"u8.ToArray())], false);
    // Cut after the entry: valid entries, but no end-of-archive marker.
    int end = 512 * 3;
    TarReader reader = new(
      new MemoryStream(tar[..(tar.Length - (tar.Length - end))])
    );
    await Assert.ThrowsAnyAsync<InvalidTarException>(
      async () => {
        while (await reader.NextAsync(CancellationToken.None) != null) {
        }
      }
    );
  }

  [Fact]
  public async Task TarReaderReadsHugePaxEntries() {
    // A pax header with a size beyond ustar's 8 GiB, as Go and most tar
    // writers write for big layers.
    long size = 9L * 1024 * 1024 * 1024;
    string record = $" size={size}\n";
    byte[] pax = Encoding.ASCII.GetBytes($"{record.Length + 2}{record}");
    byte[] header = Header("PaxHeaders.0/big", pax.Length, 'x');
    byte[] file = Header("big", 0, '0');
    using MemoryStream stream = new();
    stream.Write(header);
    stream.Write(pax);
    stream.Write(new byte[512 - pax.Length]);
    stream.Write(file);
    stream.Position = 0;
    TarReader reader = new(stream);
    TarEntry? entry =
      await reader.NextAsync(CancellationToken.None);
    Assert.Equal(size, entry!.Size);
  }

  [Theory]
  [InlineData("nginx", "docker.io/library/nginx")]
  [InlineData("nginx:1.27", "docker.io/library/nginx:1.27")]
  [InlineData(
    "index.docker.io/library/nginx:latest",
    "docker.io/library/nginx:latest"
  )]
  [InlineData(
    "registry-1.docker.io/bitnami/redis:7",
    "docker.io/bitnami/redis:7"
  )]
  [InlineData(
    "ghcr.io/org/a_b__c.d-e/x:Tag_1.2-rc",
    "ghcr.io/org/a_b__c.d-e/x:Tag_1.2-rc"
  )]
  [InlineData("localhost:5000/app:v1", "localhost:5000/app:v1")]
  [InlineData("Quay.IO/org/app:1", "quay.io/org/app:1")]
  public void ReferencesAreNormalised(string text, string expected) {
    Assert.True(
      ImageReference.TryParse(text, out ImageReference? reference, out _)
    );
    Assert.Equal(expected, reference.ToString());
  }

  [Theory]
  [InlineData("Nginx:1")]
  [InlineData("nginx:-bad")]
  [InlineData("ghcr.io/Org/app")]
  [InlineData("a//b")]
  [InlineData("ghcr.io/org/app@sha256:abc")]
  [InlineData("ghcr.io/org/app@sha512:abc")]
  [InlineData("")]
  public void InvalidReferencesAreRejected(string text) {
    Assert.False(ImageReference.TryParse(text, out _, out _));
  }

  [Fact]
  public void DigestsRoundTrip() {
    Digest digest = Digest.Compute("hello"u8);
    Assert.Equal(
      "sha256:2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824",
      digest.ToString()
    );
    Assert.True(Digest.TryParse(digest.ToString(), out Digest parsed));
    Assert.Equal(digest, parsed);
    Assert.False(Digest.TryParse(digest.ToString().ToUpperInvariant(), out _));
    Assert.False(Digest.TryParse("sha256:" + new string('g', 64), out _));
    Assert.Equal(Digest.FromBytes(digest.ToBytes()), digest);
  }

  [Fact]
  public void ManifestsAreParsedAndChecked() {
    TestManifest image = TestArchives.Image("parse", docker: true);
    Manifest manifest = Manifest.Parse(image.Bytes);
    Assert.Equal(MediaTypes.C_DOCKER_MANIFEST, manifest.ResolveMediaType(null));
    Assert.Equal(3, manifest.Blobs.Count());
    Assert.Throws<InvalidManifestException>(
      () => manifest.ResolveMediaType(MediaTypes.C_OCI_MANIFEST)
    );
    Assert.Throws<InvalidManifestException>(() => Manifest.Parse("[1]"u8));
    Assert.Throws<InvalidManifestException>(
      () => Manifest.Parse(
        Encoding.UTF8.GetBytes(new string('[', 100) + new string(']', 100))
      )
    );
    Assert.Throws<InvalidManifestException>(
      () => Manifest.Parse("{\"config\":{\"digest\":\"md5:x\",\"size\":1}}"u8)
    );
    // No mediaType field: from the structure.
    Assert.Equal(
      MediaTypes.C_OCI_INDEX,
      Manifest.Parse("{\"schemaVersion\":2,\"manifests\":[]}"u8)
              .ResolveMediaType(null)
    );
  }

  [Theory]
  [InlineData("bytes=0-99", 1000, 0, 100)]
  [InlineData("bytes=900-", 1000, 900, 100)]
  [InlineData("bytes=-10", 1000, 990, 10)]
  [InlineData("bytes=990-5000", 1000, 990, 10)]
  [InlineData("bytes=0-9,20-29", 1000, 0, 10)]
  public void RangesAreParsed(string header, long size, long offset,
                              long length) {
    Assert.Equal((offset, length), RegistryEndpointsRange(header, size));
  }

  [Theory]
  [InlineData("bytes=1000-", 1000)]
  [InlineData("bytes=5-1", 1000)]
  [InlineData("items=0-1", 1000)]
  [InlineData("bytes=-0", 1000)]
  public void UnsatisfiableRangesAreRefused(string header, long size) {
    Assert.Null(RegistryEndpointsRange(header, size));
  }

  [Fact]
  public void PartsStayWithinTheLimit() {
    Assert.Equal(8L * 1024 * 1024, BlobReceiver.PartSize(10_000));
    foreach (long size in new[] {
               20L << 30,
               100L << 30,
               1L << 40
             }) {
      long part = BlobReceiver.PartSize(size);
      Assert.True((size + part - 1) / part <= 10_000);
      Assert.Equal(0, part % (1024 * 1024));
    }
  }

  [Fact]
  public void KeysAreSafeAndParse() {
    RepositoryName name = RepositoryName.Create(
      "registry.internal:5000",
      "team/app"
    );
    Assert.Equal(
      "repositories/registry.internal:5000/team/app/@document.json.gz",
      StorageKeys.Document(name)
    );
    Assert.Equal(
      name,
      StorageKeys.RepositoryFromDocumentKey(StorageKeys.Document(name))
    );
    (RepositoryName Repository, string RecordId)? record =
      StorageKeys.SplitRecordKey(StorageKeys.Record(name, "a-123"));
    Assert.Equal(name, record!.Value.Repository);
    Assert.Equal("a-123", record.Value.RecordId);
    // A repository nested in another one stays apart.
    RepositoryName nested = RepositoryName.Create(
      "registry.internal:5000",
      "team/app/sub"
    );
    Assert.NotEqual(StorageKeys.Document(name), StorageKeys.Document(nested));
    Assert.False(StorageKeys.IsSafeKey("blobs/../x"));
    Assert.False(StorageKeys.IsSafeKey("blobs//x"));
    Assert.False(StorageKeys.IsSafeKey("a\u0001b"));
  }

  [Fact]
  public void HostsResolveToTheirRegistry() {
    RegistryMap map = new(Options.Create(new BentoOptions()));
    Assert.Equal(
      "docker.io/library/nginx",
      map.Resolve("registry-1.docker.io", "nginx")!.ToString()
    );
    Assert.Equal(
      "docker.io/library/nginx",
      map.Resolve("index.docker.io:443", "library/nginx")!.ToString()
    );
    Assert.Equal(
      "ghcr.io/org/app",
      map.Resolve("ghcr.io", "org/app")!.ToString()
    );
    Assert.Equal(
      "nvcr.io/nvidia/pytorch",
      map.Resolve("bento.internal", "nvcr.io/nvidia/pytorch")!.ToString()
    );
    Assert.Equal(
      "docker.io/library/nginx",
      map.Resolve("bento.internal", "nginx")!.ToString()
    );
    Assert.Null(map.Resolve("ghcr.io", "Org/App"));
    Assert.Equal(AcceptHandling.STORED, map.AcceptFor("docker.io"));
    Assert.Equal(AcceptHandling.NEGOTIATE, map.AcceptFor("ghcr.io"));
  }

  [Fact]
  public void SnapshotsRoundTrip() {
    RegistryCatalog catalog = new();
    RepositoryName name = RepositoryName.Create("ghcr.io", "org/app");
    TestManifest index = TestArchives.MultiPlatform("snapshot");
    RepositoryDocument document = RepositoryState.Empty(name);
    RepositoryState.ApplyArchive(
      document,
      new RecordDocument {
        Kind = RecordDocument.C_ARCHIVE,
        Id = "a-1",
        Repository = name.ToString(),
        Arrived = DateTimeOffset.UtcNow,
        References = [
          new ReferenceRecord {
            Tag = "1",
            Digest = index.Digest
          }
        ],
        Manifests = index.Children.Select(
                           c => new ManifestRecord {
                             Digest = c.Digest,
                             MediaType = c.MediaType,
                             Size = c.Size,
                             Blobs = c.Blobs.Select(
                                        b => new BlobRef {
                                          Digest = b.Digest,
                                          Size = b.Size
                                        }
                                      )
                                      .ToList()
                           }
                         )
                         .Append(
                           new ManifestRecord {
                             Digest = index.Digest,
                             MediaType = "application/vnd.example+json",
                             Size = index.Size,
                             Children =
                               index.Children.Select(c => c.Digest).ToList()
                           }
                         )
                         .ToList()
      }
    );
    RepositoryState.Resolve(document);
    catalog.Apply(name, document);
    using MemoryStream buffer = new();
    new CatalogSnapshot {
      Created = DateTimeOffset.UtcNow,
      WatermarkTicks = 42,
      RecentChanges = ["changes/x"],
      Repositories = catalog.GetAll()
    }.Write(buffer, catalog.Blobs);
    buffer.Position = 0;
    BlobTable blobs = new();
    CatalogSnapshot read = CatalogSnapshot.Read(buffer, blobs);
    Assert.Equal(42, read.WatermarkTicks);
    RepositoryEntry entry = read.Repositories.Single();
    Assert.Equal(name, entry.Name);
    Assert.Equal(3, entry.ManifestCount);
    Assert.True(entry.TryGetManifest(index.Digest, out ManifestEntry stored));
    Assert.Equal("application/vnd.example+json", stored.MediaType);
    Assert.True(
      blobs.TryGet(index.Children[0].Blobs[1].Digest, out int id, out long size)
    );
    Assert.True(entry.HasBlob(id));
    Assert.Equal(index.Children[0].Blobs[1].Size, size);
  }

  private static (long, long)?
    RegistryEndpointsRange(string header, long size) {
    return RegistryEndpoints.ParseRange(header, size);
  }

  private static byte[] Header(string name, long size, char type) {
    byte[] header = new byte[512];
    Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
    Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
    Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\0")
            .CopyTo(header, 124);
    header[156] = (byte)type;
    "ustar\0"u8.CopyTo(header.AsSpan(257));
    "00"u8.CopyTo(header.AsSpan(263));
    header.AsSpan(148, 8).Fill((byte)' ');
    long sum = header.Sum(b => (long)b);
    Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ")
            .CopyTo(header, 148);
    return header;
  }
}