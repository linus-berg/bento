using System.Buffers;
using System.Security.Cryptography;
using Bento.Api.Oci;
using Bento.Api.Storage;

namespace Bento.Api.Archives;

/// <summary>How a blob of an archive was handled.</summary>
public enum BlobDisposition {
  /// <summary>Written to S3 by this upload.</summary>
  STORED,

  /// <summary>Was in S3 already; only read and checked.</summary>
  EXISTED,

  /// <summary>Kept in memory until the archive's manifests are known.</summary>
  IN_MEMORY
}

/// <summary>
///   Moves one blob from the archive to S3 under its content address,
///   hashing it on the way. Large blobs go up as multipart uploads whose part
///   size follows from the blob's size, several parts at a time; the upload
///   is completed only when the digest matches and aborted otherwise, so S3
///   never holds a blob under a wrong digest.
/// </summary>
public sealed class BlobReceiver(IObjectStore store, int part_parallelism) {
  /// <summary>S3's smallest part (except the last).</summary>
  public const long C_MIN_PART_ = 8L * 1024 * 1024;

  /// <summary>Leaves room below S3's limit of 10,000 parts.</summary>
  private const int C_MAX_PARTS_ = 9000;

  private const int C_READ_BUFFER_ = 1024 * 1024;

  /// <summary>Part size for a blob: at least 8 MiB, whole MiB.</summary>
  public static long PartSize(long size) {
    long part = Math.Max(C_MIN_PART_, (size + C_MAX_PARTS_ - 1) / C_MAX_PARTS_);
    const long MIB = 1024 * 1024;
    return (part + MIB - 1) / MIB * MIB;
  }

  /// <summary>
  ///   Reads the current entry and checks it against
  ///   <paramref name="expected" /> without storing it.
  /// </summary>
  /// <exception cref="InvalidArchiveException">The digest differs.</exception>
  public static async Task VerifyAsync(TarReader tar, Digest expected,
                                       CancellationToken ct) {
    using IncrementalHash hash =
      IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    byte[] buffer = ArrayPool<byte>.Shared.Rent(C_READ_BUFFER_);
    try {
      int read;
      while ((read = await tar.ReadAsync(buffer, ct)) > 0) {
        hash.AppendData(buffer, 0, read);
      }
    } finally {
      ArrayPool<byte>.Shared.Return(buffer);
    }

    Check(Digest.FromHash(hash), expected);
  }

  /// <summary>
  ///   Uploads the current entry (of <paramref name="size" /> bytes) as
  ///   <paramref name="key" />.
  /// </summary>
  /// <param name="tar">Positioned at the entry's data.</param>
  /// <param name="size">The entry's size.</param>
  /// <param name="expected">
  ///   The digest the content must have, or <c>null</c> to accept any (it is
  ///   returned).
  /// </param>
  /// <param name="key">Where to store it.</param>
  /// <param name="overwrite">
  ///   Write even when the object exists (refreshes its age, or replaces a
  ///   damaged copy).
  /// </param>
  /// <param name="ct">Cancellation.</param>
  /// <returns>The digest of what was read.</returns>
  /// <exception cref="InvalidArchiveException">The digest differs.</exception>
  public async Task<Digest> UploadAsync(TarReader tar, long size,
                                        Digest? expected, string key,
                                        bool overwrite, CancellationToken ct) {
    long part_size = PartSize(size);
    PutOptions options = new() {
      ContentType = MediaTypes.C_OCTET_STREAM,
      IfNoneMatch = !overwrite
    };
    using IncrementalHash hash =
      IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    if (size <= part_size) {
      byte[] content = new byte[size];
      await tar.ReadBlockAsync(content, ct);
      hash.AppendData(content);
      Digest digest = Digest.FromHash(hash);
      if (expected != null) {
        Check(digest, expected.Value);
      }

      try {
        await store.PutAsync(key, content, options, ct);
      } catch (PreconditionFailedException) {
        // Another upload stored the same content first.
      }

      return digest;
    }

    await using IMultipartUpload upload =
      await store.StartMultipartAsync(key, options, ct);
    using SemaphoreSlim window = new(Math.Max(1, part_parallelism));
    List<Task> parts = [];
    using CancellationTokenSource failed =
      CancellationTokenSource.CreateLinkedTokenSource(ct);
    try {
      int number = 0;
      long remaining = size;
      while (remaining > 0) {
        int length = (int)Math.Min(part_size, remaining);
        await window.WaitAsync(failed.Token);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        bool handed_over = false;
        try {
          int read = await tar.ReadBlockAsync(buffer.AsMemory(0, length), ct);
          if (read != length) {
            throw new InvalidTarException("The archive ends inside a blob.");
          }

          hash.AppendData(buffer, 0, length);
          remaining -= length;
          int part = ++number;
          parts.Add(SendAsync(upload, part, buffer, length, window, failed));
          handed_over = true;
        } finally {
          if (!handed_over) {
            ArrayPool<byte>.Shared.Return(buffer);
            window.Release();
          }
        }

        // Surface a failed part early instead of reading on.
        Task? broken = parts.FirstOrDefault(t => t.IsFaulted);
        if (broken != null) {
          await broken;
        }
      }

      await Task.WhenAll(parts);
      Digest digest = Digest.FromHash(hash);
      if (expected != null) {
        Check(digest, expected.Value);
      }

      try {
        await upload.CompleteAsync(ct);
      } catch (PreconditionFailedException) {
        // Another upload stored the same content first.
      }

      return digest;
    } catch {
      await failed.CancelAsync();
      try {
        await Task.WhenAll(parts);
      } catch {
        // The first failure is the one reported.
      }

      await upload.AbortAsync();
      throw;
    }
  }

  private static async Task SendAsync(IMultipartUpload upload, int number,
                                      byte[] buffer, int length,
                                      SemaphoreSlim window,
                                      CancellationTokenSource failed) {
    try {
      await upload.UploadPartAsync(
        number,
        buffer.AsMemory(0, length),
        failed.Token
      );
    } catch {
      await failed.CancelAsync();
      throw;
    } finally {
      ArrayPool<byte>.Shared.Return(buffer);
      window.Release();
    }
  }

  private static void Check(Digest actual, Digest expected) {
    if (actual != expected) {
      throw new InvalidArchiveException(
        $"The blob {expected} does not match its digest (its content has " +
        $"{actual}); the archive is damaged."
      );
    }
  }
}