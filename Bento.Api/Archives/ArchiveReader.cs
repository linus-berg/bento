using System.Buffers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Bento.Api.Catalog;
using Bento.Api.Oci;
using Bento.Api.Storage;

namespace Bento.Api.Archives;

/// <summary>Limits and settings for reading one archive.</summary>
public sealed class ArchiveLimits {
  public required long MaxArchiveBytes { get; init; }
  public required long MaxUnpackedBytes { get; init; }
  public required long SmallBlobBudget { get; init; }
  public required int PartParallelism { get; init; }

  /// <summary>
  ///   Stored blobs older than this that no manifest refers to are written
  ///   again, so that garbage collection does not remove them while this
  ///   upload still needs them.
  /// </summary>
  public required TimeSpan RefreshOrphansAfter { get; init; }
}

/// <summary>
///   Reads an archive from start to end in one pass: an OCI image layout
///   (<c>oci-layout</c>, <c>index.json</c>, <c>blobs/sha256/*</c>) or a
///   <c>docker save</c> file, optionally gzipped. Blobs are moved to S3 as
///   they stream past (unless stored already), every one checked against its
///   digest; small ones are kept in memory until the manifests are known.
///   Nothing is written to disk, except the layers of old <c>docker
///   save</c> files, whose digest is only known after reading them.
/// </summary>
public sealed partial class ArchiveReader(
  IObjectStore store,
  RegistryCatalog catalog,
  ArchiveLimits limits
) {
  public const int C_SMALL_BLOB_BYTES = Manifest.C_MAX_BYTES;
  private const int C_MAX_ENTRIES_ = 1_000_000;
  private const int C_MAX_LAYOUT_BYTES_ = 64 * 1024;

  private readonly BlobReceiver receiver_ = new(store, limits.PartParallelism);

  /// <exception cref="InvalidArchiveException">
  ///   Damaged or not an archive.
  /// </exception>
  /// <exception cref="ArchiveTooLargeException">
  ///   Over the size limit.
  /// </exception>
  public async Task<ArchiveContent> ReadAsync(Stream body,
                                              CancellationToken ct) {
    ArchiveContent content = new();
    await using BodyStream raw = new(body, limits.MaxArchiveBytes);
    byte[] head = new byte[2];
    int got = 0;
    while (got < head.Length) {
      int read = await raw.ReadAsync(head.AsMemory(got), ct);
      if (read == 0) {
        break;
      }

      got += read;
    }

    if (got == 0) {
      throw new InvalidArchiveException("The request contains no archive.");
    }

    Stream prefixed = new PrefixStream(head[..got], raw);
    CheckedGzipStream? gzip = null;
    Stream source = prefixed;
    if (got == 2 && head[0] == 0x1F && head[1] == 0x8B) {
      gzip = new CheckedGzipStream(prefixed, raw, limits.MaxUnpackedBytes);
      source = gzip;
      content.Gzipped = true;
    }

    try {
      await using BufferedStream buffered = new(source, 256 * 1024);
      TarReader tar = new(buffered);
      while (await tar.NextAsync(ct) is { } entry) {
        if (++content.Entries > C_MAX_ENTRIES_) {
          throw new InvalidArchiveException(
            "The archive has too many entries."
          );
        }

        await ReadEntryAsync(tar, entry, content, ct);
      }

      if (gzip != null) {
        await gzip.VerifyAsync(ct);
      } else {
        // Tar writers pad the file to whole records after the end marker.
        await tar.DrainAsync(ct);
      }
    } catch (InvalidTarException ex) {
      throw new InvalidArchiveException(
        $"The archive is damaged: {ex.Message}"
      );
    } finally {
      if (gzip != null) {
        await gzip.DisposeAsync();
      }
    }

    content.ArchiveDigest = raw.Digest();
    content.ArchiveSize = raw.BytesRead;
    return content;
  }

  /// <summary>
  ///   A path as used for matching: without leading <c>./</c> or
  ///   <c>/</c>; <c>null</c> for paths that leave the archive.
  /// </summary>
  public static string? NormalizePath(string path) {
    if (path.Contains('\0') || path.Contains('\\')) {
      return null;
    }

    List<string> parts = [];
    foreach (string part in path.Split('/')) {
      if (part.Length == 0 || part == ".") {
        continue;
      }

      if (part == "..") {
        if (parts.Count == 0) {
          return null;
        }

        parts.RemoveAt(parts.Count - 1);
        continue;
      }

      parts.Add(part);
    }

    return string.Join('/', parts);
  }

  private async Task ReadEntryAsync(TarReader tar, TarEntry entry,
                                    ArchiveContent content,
                                    CancellationToken ct) {
    string? path = NormalizePath(entry.Path);
    if (path == null) {
      throw new InvalidArchiveException(
        $"The archive contains an unsafe path ('{entry.Path}')."
      );
    }

    switch (entry.Kind) {
      case TarEntryKind.SYMLINK or TarEntryKind.HARDLINK:
        // docker save links layers to their files; resolved against the
        // link's folder (symbolic) or the archive (hard).
        string folder = entry.Kind == TarEntryKind.SYMLINK &&
                        path.Contains('/')
                          ? path[..path.LastIndexOf('/')] + "/"
                          : "";
        string? target = NormalizePath(folder + entry.LinkTarget);
        if (target != null) {
          content.Links[path] = target;
        }

        return;
      case TarEntryKind.FILE:
        break;
      default:
        return;
    }

    switch (path) {
      case "oci-layout":
        content.OciLayout = await ReadSmallAsync(
                              tar,
                              C_MAX_LAYOUT_BYTES_,
                              path,
                              ct
                            );
        return;
      case "index.json":
        content.IndexJson = await ReadSmallAsync(
                              tar,
                              Manifest.C_MAX_BYTES,
                              path,
                              ct
                            );
        return;
      case "manifest.json":
        content.DockerManifest = await ReadSmallAsync(
                                   tar,
                                   Manifest.C_MAX_BYTES,
                                   path,
                                   ct
                                 );
        return;
      case "repositories":
        return;
    }

    if (path.StartsWith("blobs/", StringComparison.Ordinal)) {
      string[] parts = path.Split('/');
      if (parts.Length != 3) {
        throw new InvalidArchiveException($"Unexpected blob path '{path}'.");
      }

      if (parts[1] != "sha256") {
        throw new InvalidArchiveException(
          $"'{path}' uses the digest algorithm '{parts[1]}'; only sha256 is " +
          "supported."
        );
      }

      if (!Digest.TryParse("sha256:" + parts[2], out Digest digest)) {
        throw new InvalidArchiveException($"'{path}' is not a sha256 digest.");
      }

      await ReceiveAsync(tar, entry.Size, digest, content, ct);
      return;
    }

    // The docker save format names files, not digests.
    Match named = LayerFileRegex().Match(path);
    Digest? expected = named.Success &&
                       Digest.TryParse(
                         "sha256:" + named.Groups[1].Value,
                         out Digest hinted
                       )
                         ? hinted
                         : null;
    if (entry.Size <= C_SMALL_BLOB_BYTES) {
      byte[] data = (await tar.ReadAllAsync(C_SMALL_BLOB_BYTES, ct))!;
      Digest digest = Digest.Compute(data);
      content.Files[path] = digest;
      await KeepSmallAsync(digest, data, content, ct);
      return;
    }

    if (!path.EndsWith(".tar", StringComparison.Ordinal)) {
      content.Warnings.Add($"Ignored '{path}' ({entry.Size:N0} bytes).");
      return;
    }

    if (expected != null) {
      await ReceiveAsync(tar, entry.Size, expected.Value, content, ct);
      content.Files[path] = expected.Value;
      return;
    }

    content.Files[path] = await ReceiveUnnamedAsync(
                            tar,
                            entry.Size,
                            content,
                            ct
                          );
  }

  private static async Task<byte[]> ReadSmallAsync(TarReader tar, int max,
                                                   string path,
                                                   CancellationToken ct) {
    return await tar.ReadAllAsync(max, ct) ??
           throw new InvalidArchiveException(
             $"'{path}' is larger than {max:N0} bytes."
           );
  }

  /// <summary>A blob of known digest, from <c>blobs/sha256/</c>.</summary>
  private async Task ReceiveAsync(TarReader tar, long size, Digest digest,
                                  ArchiveContent content,
                                  CancellationToken ct) {
    if (content.Blobs.ContainsKey(digest)) {
      // The same blob twice (hard links written as copies): check it only.
      await BlobReceiver.VerifyAsync(tar, digest, ct);
      return;
    }

    if (size <= C_SMALL_BLOB_BYTES) {
      byte[] data = (await tar.ReadAllAsync(C_SMALL_BLOB_BYTES, ct))!;
      if (Digest.Compute(data) != digest) {
        throw new InvalidArchiveException(
          $"The blob {digest} does not match its digest; the archive is " +
          "damaged."
        );
      }

      await KeepSmallAsync(digest, data, content, ct);
      return;
    }

    (bool upload, bool overwrite) = await DecideAsync(digest, size, ct);
    byte[] magic = [];
    if (upload) {
      await receiver_.UploadAsync(
        tar,
        size,
        digest,
        StorageKeys.Blob(digest),
        overwrite,
        ct
      );
      content.StoredBytes += size;
      content.StoredBlobs++;
    } else {
      await BlobReceiver.VerifyAsync(tar, digest, ct);
      content.ExistingBlobs++;
    }

    content.Blobs[digest] = new ArchiveBlob {
      Digest = digest,
      Size = size,
      Disposition = upload ? BlobDisposition.STORED : BlobDisposition.EXISTED,
      Magic = magic
    };
  }

  /// <summary>
  ///   A large file whose digest is not in its name (a layer of an old
  ///   <c>docker save</c> file): to a temporary file while it is hashed,
  ///   then to S3.
  /// </summary>
  private async Task<Digest> ReceiveUnnamedAsync(TarReader tar, long size,
                                                 ArchiveContent content,
                                                 CancellationToken ct) {
    string path = Path.Combine(
      Path.GetTempPath(),
      $"bento-layer-{Guid.NewGuid():N}.tar"
    );
    try {
      Digest digest;
      using (IncrementalHash hash =
             IncrementalHash.CreateHash(HashAlgorithmName.SHA256)) {
        await using FileStream file = new(
          path,
          FileMode.CreateNew,
          FileAccess.Write,
          FileShare.None,
          1024 * 1024,
          FileOptions.Asynchronous
        );
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try {
          int read;
          while ((read = await tar.ReadAsync(buffer, ct)) > 0) {
            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
          }
        } finally {
          ArrayPool<byte>.Shared.Return(buffer);
        }

        digest = Digest.FromHash(hash);
      }

      if (content.Blobs.ContainsKey(digest)) {
        return digest;
      }

      (bool upload, bool overwrite) = await DecideAsync(digest, size, ct);
      if (upload) {
        try {
          await store.PutFileAsync(
            StorageKeys.Blob(digest),
            path,
            new PutOptions {
              ContentType = MediaTypes.C_OCTET_STREAM,
              IfNoneMatch = !overwrite
            },
            ct
          );
        } catch (PreconditionFailedException) {
          // Stored by another upload meanwhile.
        }

        content.StoredBytes += size;
        content.StoredBlobs++;
      } else {
        content.ExistingBlobs++;
      }

      content.Blobs[digest] = new ArchiveBlob {
        Digest = digest,
        Size = size,
        Disposition = upload ? BlobDisposition.STORED : BlobDisposition.EXISTED
      };
      return digest;
    } finally {
      File.Delete(path);
    }
  }

  /// <summary>
  ///   Holds a small blob in memory, or stores it at once when this upload
  ///   holds too much already.
  /// </summary>
  private async Task KeepSmallAsync(Digest digest, byte[] data,
                                    ArchiveContent content,
                                    CancellationToken ct) {
    if (content.Blobs.ContainsKey(digest)) {
      return;
    }

    ArchiveBlob blob = new() {
      Digest = digest,
      Size = data.Length,
      Disposition = BlobDisposition.IN_MEMORY,
      Content = data,
      Magic = data.Length >= 2 ? data[..2] : []
    };
    content.Blobs[digest] = blob;
    if (content.MemoryBytes + data.Length <= limits.SmallBlobBudget) {
      content.MemoryBytes += data.Length;
      return;
    }

    await StoreSmallAsync(blob, content, ct);
  }

  /// <summary>
  ///   Writes a small blob (unless S3 has it) and drops its bytes.
  /// </summary>
  public async Task StoreSmallAsync(ArchiveBlob blob, ArchiveContent content,
                                    CancellationToken ct) {
    if (blob.Disposition != BlobDisposition.IN_MEMORY || blob.Content == null) {
      return;
    }

    (bool upload, bool overwrite) = await DecideAsync(
                                      blob.Digest,
                                      blob.Size,
                                      ct
                                    );
    if (upload) {
      try {
        await store.PutAsync(
          StorageKeys.Blob(blob.Digest),
          blob.Content,
          new PutOptions {
            ContentType = MediaTypes.C_OCTET_STREAM,
            IfNoneMatch = !overwrite
          },
          ct
        );
      } catch (PreconditionFailedException) {
        // Stored by another upload meanwhile.
      }

      content.StoredBytes += blob.Size;
      content.StoredBlobs++;
      blob.Disposition = BlobDisposition.STORED;
    } else {
      content.ExistingBlobs++;
      blob.Disposition = BlobDisposition.EXISTED;
    }

    if (content.MemoryBytes >= blob.Size &&
        content.MemoryBytes <= limits.SmallBlobBudget) {
      content.MemoryBytes -= blob.Size;
    }

    blob.Content = null;
  }

  /// <summary>
  ///   Whether a blob has to be written: when S3 lacks it, holds a damaged
  ///   copy, or holds an old copy no manifest refers to (which garbage
  ///   collection might remove before this upload's manifests refer to it).
  /// </summary>
  private async Task<(bool Upload, bool Overwrite)> DecideAsync(Digest digest,
    long size, CancellationToken ct) {
    if (catalog.Blobs.TryGet(digest, out _, out long known) && known == size) {
      return (false, false);
    }

    ObjectInfo? info = await store.HeadAsync(StorageKeys.Blob(digest), ct);
    if (info == null) {
      return (true, false);
    }

    if (info.Size != size) {
      return (true, true);
    }

    return DateTimeOffset.UtcNow - info.LastModified >
           limits.RefreshOrphansAfter
             ? (true, true)
             : (false, false);
  }

  /* skopeo's docker-archive names layers <diffID>.tar and configs
     <digest>.json. */
  [GeneratedRegex("^(?:.*/)?([a-f0-9]{64})(?:\\.tar|\\.json)?$")]
  private static partial Regex LayerFileRegex();
}