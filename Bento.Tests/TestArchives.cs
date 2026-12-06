using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Bento.Api.Oci;

namespace Bento.Tests;

/// <summary>A blob of a test image.</summary>
public sealed record TestBlob(string MediaType, byte[] Content) {
  public Digest Digest => Digest.Compute(Content);
  public long Size => Content.Length;
}

/// <summary>A manifest (or index) of a test image, with its bytes.</summary>
public sealed class TestManifest {
  public required string MediaType { get; init; }
  public required byte[] Bytes { get; init; }
  public List<TestBlob> Blobs { get; init; } = [];
  public List<TestManifest> Children { get; init; } = [];
  public Digest Digest => Digest.Compute(Bytes);
  public long Size => Bytes.Length;

  /// <summary>Every manifest and blob, this one first.</summary>
  public IEnumerable<(Digest Digest, byte[] Content)> All() {
    yield return (Digest, Bytes);
    foreach (TestManifest child in Children) {
      foreach ((Digest digest, byte[] content) in child.All()) {
        yield return (digest, content);
      }
    }

    foreach (TestBlob blob in Blobs) {
      yield return (blob.Digest, blob.Content);
    }
  }
}

/// <summary>How the tar is laid out.</summary>
public enum ArchiveStyle {
  /// <summary>index.json first, then manifests, then blobs.</summary>
  INDEX_FIRST,

  /// <summary>blobs first, index.json last (as skopeo writes it).</summary>
  INDEX_LAST
}

/// <summary>Builds images and archives for tests, deterministically.</summary>
public static class TestArchives {
  public const string C_REFERENCE = "io.github.linus-berg.bento.reference";
  public const string C_EXPORTED = "io.github.linus-berg.bento.exported";
  public const string C_REF_NAME = "org.opencontainers.image.ref.name";

  /* docker save names layer directories by 64 hex digits. */
  private static readonly string S_LAYER_DIR_ = new('a', 62);

  /// <summary>Bytes that differ per seed (incompressible).</summary>
  public static byte[] Random(string seed, int size) {
    byte[] result = new byte[size];
    byte[] block = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
    for (int offset = 0; offset < size; offset += block.Length) {
      block = SHA256.HashData(block);
      Array.Copy(
        block,
        0,
        result,
        offset,
        Math.Min(block.Length, size - offset)
      );
    }

    return result;
  }

  /// <summary>An image manifest with a config and layers.</summary>
  public static TestManifest Image(string seed, int layers = 2,
                                   int layer_size = 2048,
                                   string platform = "linux/amd64",
                                   bool docker = false,
                                   DateTimeOffset? created = null,
                                   IEnumerable<TestBlob>? shared = null,
                                   string? artifact_type = null,
                                   Digest? subject = null,
                                   long subject_size = 0,
                                   string? subject_type = null) {
    string[] parts = platform.Split('/');
    List<TestBlob> layer_blobs = (shared ?? []).ToList();
    for (int i = 0; i < layers; i++) {
      layer_blobs.Add(
        new TestBlob(
          docker
            ? "application/vnd.docker.image.rootfs.diff.tar.gzip"
            : MediaTypes.C_OCI_LAYER_GZIP,
          Random($"{seed}-layer-{i}", layer_size)
        )
      );
    }

    string config_json =
      "{\"architecture\":\"" +
      parts[1] +
      "\",\"os\":\"" +
      parts[0] +
      "\"," +
      "\"created\":\"" +
      (created ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
      .UtcDateTime.ToString(
        "yyyy-MM-ddTHH:mm:ssZ",
        CultureInfo.InvariantCulture
      ) +
      "\",\"config\":{\"Labels\":{\"seed\":\"" +
      seed +
      "\"}}," +
      "\"rootfs\":{\"type\":\"layers\",\"diff_ids\":[" +
      string.Join(",", layer_blobs.Select(l => $"\"{l.Digest}\"")) +
      "]}}";
    TestBlob config = new(
      docker ? MediaTypes.C_DOCKER_CONFIG : MediaTypes.C_OCI_CONFIG,
      Encoding.UTF8.GetBytes(config_json)
    );
    string media_type = docker
                          ? MediaTypes.C_DOCKER_MANIFEST
                          : MediaTypes.C_OCI_MANIFEST;
    StringBuilder json = new();
    json.Append($"{{\"schemaVersion\":2,\"mediaType\":\"{media_type}\",");
    if (artifact_type != null) {
      json.Append($"\"artifactType\":\"{artifact_type}\",");
    }

    json.Append($"\"config\":{Descriptor(config)},\"layers\":[");
    json.Append(string.Join(",", layer_blobs.Select(Descriptor)));
    json.Append(']');
    if (subject != null) {
      json.Append(
        ",\"subject\":{\"mediaType\":\"" +
        (subject_type ?? MediaTypes.C_OCI_MANIFEST) +
        "\"," +
        $"\"digest\":\"{subject}\",\"size\":{subject_size}}}"
      );
      json.Append(
        ",\"annotations\":{" +
        "\"org.opencontainers.image.created\":\"2026-01-01T00:00:00Z\"}"
      );
    }

    json.Append('}');
    return new TestManifest {
      MediaType = media_type,
      Bytes = Encoding.UTF8.GetBytes(json.ToString()),
      Blobs = [config, .. layer_blobs]
    };
  }

  /// <summary>An index (or Docker manifest list) of images.</summary>
  public static TestManifest Index(
    IEnumerable<(TestManifest Image, string Platform)> images,
    bool docker = false) {
    List<(TestManifest Image, string Platform)> list = images.ToList();
    string media_type =
      docker ? MediaTypes.C_DOCKER_LIST : MediaTypes.C_OCI_INDEX;
    StringBuilder json = new();
    json.Append(
      $"{{\"schemaVersion\":2,\"mediaType\":\"{media_type}\",\"manifests\":["
    );
    json.Append(
      string.Join(
        ",",
        list.Select(
          i => {
            string[] parts = i.Platform.Split('/');
            return
              $"{{\"mediaType\":\"{i.Image.MediaType}\"," +
              $"\"digest\":\"{i.Image.Digest}\",\"size\":{i.Image.Size}," +
              $"\"platform\":{{\"architecture\":\"{parts[1]}\"," +
              $"\"os\":\"{parts[0]}\"}}}}";
          }
        )
      )
    );
    json.Append("]}");
    return new TestManifest {
      MediaType = media_type,
      Bytes = Encoding.UTF8.GetBytes(json.ToString()),
      Children = list.Select(i => i.Image).ToList()
    };
  }

  /// <summary>A two platform index (linux/amd64, linux/arm64).</summary>
  public static TestManifest MultiPlatform(string seed, bool docker = false,
                                           IEnumerable<TestBlob>? shared = null,
                                           DateTimeOffset? created = null) {
    return Index(
      [
        (Image(
           seed + "-amd64",
           docker: docker,
           shared: shared,
           created: created
         ), "linux/amd64"),
        (Image(
           seed + "-arm64",
           platform: "linux/arm64",
           docker: docker,
           shared: shared,
           created: created
         ), "linux/arm64")
      ],
      docker
    );
  }

  /// <summary>An OCI image layout tar of one image.</summary>
  public static byte[] Oci(TestManifest top, string? reference,
                           DateTimeOffset? exported = null,
                           ArchiveStyle style = ArchiveStyle.INDEX_FIRST,
                           bool gzip = false,
                           IReadOnlyDictionary<string, string>? annotations =
                             null,
                           IEnumerable<Digest>? omit = null) {
    Dictionary<string, string> notes = new(
      annotations ?? new Dictionary<string, string>()
    );
    if (reference != null) {
      notes[C_REFERENCE] = reference;
      notes[C_REF_NAME] = reference;
    }

    if (exported != null) {
      notes[C_EXPORTED] = exported.Value.UtcDateTime.ToString(
        "yyyy-MM-ddTHH:mm:ss.fffZ",
        CultureInfo.InvariantCulture
      );
    }

    return Layout([(top, notes)], style, gzip, omit);
  }

  /// <summary>An OCI image layout tar with several images.</summary>
  public static byte[] Layout(
    IEnumerable<(TestManifest Top, IReadOnlyDictionary<string, string>
      Annotations)> images,
    ArchiveStyle style = ArchiveStyle.INDEX_FIRST, bool gzip = false,
    IEnumerable<Digest>? omit = null) {
    List<(TestManifest Top, IReadOnlyDictionary<string, string> Annotations)>
      list =
        images.ToList();
    HashSet<Digest> skip = (omit ?? []).ToHashSet();
    StringBuilder index = new();
    index.Append(
      "{\"schemaVersion\":2,\"mediaType\":\"" +
      MediaTypes.C_OCI_INDEX +
      "\",\"manifests\":["
    );
    index.Append(
      string.Join(
        ",",
        list.Select(
          i =>
            $"{{\"mediaType\":\"{i.Top.MediaType}\"," +
            $"\"digest\":\"{i.Top.Digest}\"," +
            $"\"size\":{i.Top.Size}" +
            (i.Annotations.Count == 0
               ? ""
               : ",\"annotations\":{" +
                 string.Join(
                   ",",
                   i.Annotations.Select(a => $"\"{a.Key}\":\"{a.Value}\"")
                 ) +
                 "}") +
            "}"
        )
      )
    );
    index.Append("]}");
    List<(string Name, byte[] Content)> files = [];
    Dictionary<Digest, byte[]> blobs = new();
    foreach ((TestManifest top, _) in list) {
      foreach ((Digest digest, byte[] content) in top.All()) {
        if (!skip.Contains(digest)) {
          blobs.TryAdd(digest, content);
        }
      }
    }

    List<(string, byte[])> blob_files = blobs
                                        .Select(
                                          b => ($"blobs/sha256/{b.Key.Hex}",
                                                b.Value)
                                        )
                                        .ToList();
    (string, byte[]) layout = ("oci-layout",
                               Encoding.UTF8.GetBytes(
                                 "{\"imageLayoutVersion\":\"1.0.0\"}"
                               ));
    (string, byte[]) index_file =
      ("index.json", Encoding.UTF8.GetBytes(index.ToString()));
    if (style == ArchiveStyle.INDEX_FIRST) {
      files.Add(layout);
      files.Add(index_file);
      files.AddRange(blob_files);
    } else {
      files.AddRange(blob_files);
      files.Add(layout);
      files.Add(index_file);
    }

    return Tar(files, gzip, directories: ["blobs/", "blobs/sha256/"]);
  }

  /// <summary>
  ///   A <c>docker save</c> file as <c>skopeo copy ... docker-archive:</c>
  ///   writes it: layers as <c>&lt;diffID&gt;.tar</c> (uncompressed), the
  ///   config as <c>&lt;digest&gt;.json</c>, <c>manifest.json</c> with
  ///   <c>RepoTags</c>, plus <c>repositories</c>.
  /// </summary>
  public static (byte[] Archive, TestBlob Config, List<TestBlob> Layers)
    DockerSave(string seed, IEnumerable<string> repo_tags, int layers = 2,
               int layer_size = 4096, bool links = true,
               DateTimeOffset? created = null) {
    List<TestBlob> layer_blobs = Enumerable.Range(0, layers)
                                           .Select(
                                             i => new TestBlob(
                                               MediaTypes.C_OCI_LAYER,
                                               Random(
                                                 $"{seed}-plain-{i}",
                                                 layer_size
                                               )
                                             )
                                           )
                                           .ToList();
    string config_json =
      "{\"architecture\":\"amd64\",\"os\":\"linux\",\"created\":\"" +
      (created ?? new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero))
      .UtcDateTime.ToString(
        "yyyy-MM-ddTHH:mm:ssZ",
        CultureInfo.InvariantCulture
      ) +
      "\",\"rootfs\":{\"type\":\"layers\",\"diff_ids\":[" +
      string.Join(",", layer_blobs.Select(l => $"\"{l.Digest}\"")) +
      "]}}";
    TestBlob config = new(
      MediaTypes.C_DOCKER_CONFIG,
      Encoding.UTF8.GetBytes(config_json)
    );
    List<string> tags = repo_tags.ToList();
    string manifest =
      "[{\"Config\":\"" +
      config.Digest.Hex +
      ".json\",\"RepoTags\":[" +
      string.Join(",", tags.Select(t => $"\"{t}\"")) +
      "],\"Layers\":[" +
      string.Join(",", layer_blobs.Select(l => $"\"{l.Digest.Hex}.tar\"")) +
      "]}]";
    List<(string, byte[])> files = [];
    foreach (TestBlob layer in layer_blobs) {
      files.Add(($"{layer.Digest.Hex}.tar", layer.Content));
    }

    files.Add(($"{config.Digest.Hex}.json", config.Content));
    files.Add(("manifest.json", Encoding.UTF8.GetBytes(manifest)));
    files.Add(("repositories", Encoding.UTF8.GetBytes("{}")));
    List<(string, string)> symlinks = [];
    if (links) {
      for (int i = 0; i < layer_blobs.Count; i++) {
        symlinks.Add(
          (
            $"{i:D2}{S_LAYER_DIR_}/layer.tar",
            $"../{layer_blobs[i].Digest.Hex}.tar"
          )
        );
      }
    }

    return (Tar(files, false, symlinks: symlinks), config, layer_blobs);
  }

  /// <summary>
  ///   Writes a tar (PAX headers, as Go and skopeo write them).
  /// </summary>
  public static byte[] Tar(IEnumerable<(string Name, byte[] Content)> files,
                           bool gzip,
                           IEnumerable<string>? directories = null,
                           IEnumerable<(string Name, string Target)>? symlinks =
                             null) {
    using MemoryStream buffer = new();
    using (Stream target = gzip
                             ? new GZipStream(
                               buffer,
                               CompressionLevel.Fastest,
                               true
                             )
                             : new NonClosing(buffer)) {
      using TarWriter writer = new(target, TarEntryFormat.Pax, false);
      foreach (string directory in directories ?? []) {
        writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, directory));
      }

      foreach ((string name, byte[] content) in files) {
        PaxTarEntry entry = new(TarEntryType.RegularFile, name) {
          DataStream = new MemoryStream(content)
        };
        writer.WriteEntry(entry);
      }

      foreach ((string name, string link) in symlinks ?? []) {
        writer.WriteEntry(
          new PaxTarEntry(TarEntryType.SymbolicLink, name) {
            LinkName = link
          }
        );
      }
    }

    return buffer.ToArray();
  }

  private static string Descriptor(TestBlob blob) {
    return
      $"{{\"mediaType\":\"{blob.MediaType}\"," +
      $"\"digest\":\"{blob.Digest}\",\"size\":{blob.Size}}}";
  }

  /// <summary>Keeps the buffer open when the tar writer is disposed.</summary>
  private sealed class NonClosing(Stream inner) : Stream {
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;

    public override long Position {
      get => inner.Position;
      set => inner.Position = value;
    }

    public override void Flush() {
      inner.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count) {
      throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) {
      throw new NotSupportedException();
    }

    public override void SetLength(long value) {
      throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
      inner.Write(buffer, offset, count);
    }
  }
}