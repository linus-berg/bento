using Bento.Api.Oci;

namespace Bento.Api.Archives;

/// <summary>A blob found in an archive.</summary>
public sealed class ArchiveBlob {
  public required Digest Digest { get; init; }
  public required long Size { get; init; }
  public required BlobDisposition Disposition { get; set; }

  /// <summary>The bytes, for small blobs held until the end.</summary>
  public byte[]? Content { get; set; }

  /// <summary>The first bytes (to recognise gzip layers).</summary>
  public byte[] Magic { get; init; } = [];
}

/// <summary>Everything read from an archive.</summary>
public sealed class ArchiveContent {
  public Digest ArchiveDigest { get; set; }
  public long ArchiveSize { get; set; }
  public bool Gzipped { get; set; }

  public byte[]? OciLayout { get; set; }
  public byte[]? IndexJson { get; set; }

  /// <summary><c>manifest.json</c> of the <c>docker save</c> format.</summary>
  public byte[]? DockerManifest { get; set; }

  public Dictionary<Digest, ArchiveBlob> Blobs { get; } = new();

  /// <summary>
  ///   Digests of the regular files outside <c>blobs/</c>, by path (for the
  ///   <c>docker save</c> format, which names files, not digests).
  /// </summary>
  public Dictionary<string, Digest> Files { get; } =
    new(StringComparer.Ordinal);

  /// <summary>
  ///   Link targets by path (resolved relative to the archive).
  /// </summary>
  public Dictionary<string, string> Links { get; } =
    new(StringComparer.Ordinal);

  public long MemoryBytes { get; set; }
  public long StoredBytes { get; set; }
  public int StoredBlobs { get; set; }
  public int ExistingBlobs { get; set; }
  public int Entries { get; set; }
  public List<string> Warnings { get; } = [];

  /// <summary>
  ///   The digest of a file named in <c>manifest.json</c>, following links.
  /// </summary>
  public Digest? ResolveFile(string path) {
    string current = ArchiveReader.NormalizePath(path) ?? path;
    for (int i = 0; i < 16; i++) {
      if (Files.TryGetValue(current, out Digest digest)) {
        return digest;
      }

      if (current.StartsWith("blobs/sha256/", StringComparison.Ordinal) &&
          Digest.TryParse(
            "sha256:" + current["blobs/sha256/".Length..],
            out Digest blob
          ) &&
          Blobs.ContainsKey(blob)) {
        return blob;
      }

      if (!Links.TryGetValue(current, out string? target)) {
        return null;
      }

      current = target;
    }

    return null;
  }
}