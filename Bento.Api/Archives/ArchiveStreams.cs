using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using Bento.Api.Oci;

namespace Bento.Api.Archives;

/// <summary>The upload is not a usable image archive.</summary>
public sealed class InvalidArchiveException(string message)
  : Exception(message);

/// <summary>The upload is larger than allowed.</summary>
public sealed class ArchiveTooLargeException(long limit)
  : Exception($"The archive is larger than {limit:N0} bytes.");

/// <summary>
///   Reads the request body once, hashing and counting every byte, refusing
///   to go past the size limit, and remembering the last 8 bytes (a gzip
///   trailer).
/// </summary>
internal sealed class BodyStream(Stream inner, long limit) : Stream {
  private readonly IncrementalHash hash_ =
    IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

  private readonly byte[] tail_ = new byte[8];
  private long count_;

  public long BytesRead => count_;

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();

  public override long Position {
    get => count_;
    set => throw new NotSupportedException();
  }

  /// <summary>The last 8 bytes read (fewer if less was read).</summary>
  public ReadOnlySpan<byte> Tail =>
    tail_.AsSpan(0, (int)Math.Min(count_, tail_.Length));

  public Digest Digest() {
    return Oci.Digest.FromHash(hash_);
  }

  public override int Read(byte[] buffer, int offset, int count) {
    return Read(buffer.AsSpan(offset, count));
  }

  public override int Read(Span<byte> buffer) {
    int read = inner.Read(buffer);
    Account(buffer[..read]);
    return read;
  }

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                                                 CancellationToken ct =
                                                   default) {
    int read = await inner.ReadAsync(buffer, ct);
    Account(buffer.Span[..read]);
    return read;
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                                      CancellationToken ct) {
    return ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
  }

  public override void Flush() {
  }

  public override long Seek(long offset, SeekOrigin origin) {
    throw new NotSupportedException();
  }

  public override void SetLength(long value) {
    throw new NotSupportedException();
  }

  public override void Write(byte[] buffer, int offset, int count) {
    throw new NotSupportedException();
  }

  protected override void Dispose(bool disposing) {
    if (disposing) {
      hash_.Dispose();
    }

    base.Dispose(disposing);
  }

  private void Account(ReadOnlySpan<byte> data) {
    if (data.Length == 0) {
      return;
    }

    count_ += data.Length;
    if (count_ > limit) {
      throw new ArchiveTooLargeException(limit);
    }

    hash_.AppendData(data);
    if (data.Length >= tail_.Length) {
      data[^tail_.Length..].CopyTo(tail_);
    } else {
      // Shift what was kept and append the new bytes.
      int keep = tail_.Length - data.Length;
      tail_.AsSpan(data.Length, keep).CopyTo(tail_);
      data.CopyTo(tail_.AsSpan(keep));
    }
  }
}

/// <summary>
///   Hands out some bytes that were read ahead (to look at the start of the
///   file), then the rest of the stream.
/// </summary>
internal sealed class PrefixStream(byte[] prefix, Stream inner) : Stream {
  private int offset_;

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();

  public override long Position {
    get => throw new NotSupportedException();
    set => throw new NotSupportedException();
  }

  public override int Read(byte[] buffer, int offset, int count) {
    return Read(buffer.AsSpan(offset, count));
  }

  public override int Read(Span<byte> buffer) {
    if (offset_ < prefix.Length) {
      int n = Math.Min(buffer.Length, prefix.Length - offset_);
      prefix.AsSpan(offset_, n).CopyTo(buffer);
      offset_ += n;
      return n;
    }

    return inner.Read(buffer);
  }

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                                                 CancellationToken ct =
                                                   default) {
    if (offset_ < prefix.Length) {
      int n = Math.Min(buffer.Length, prefix.Length - offset_);
      prefix.AsMemory(offset_, n).CopyTo(buffer);
      offset_ += n;
      return n;
    }

    return await inner.ReadAsync(buffer, ct);
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                                      CancellationToken ct) {
    return ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
  }

  public override void Flush() {
  }

  public override long Seek(long offset, SeekOrigin origin) {
    throw new NotSupportedException();
  }

  public override void SetLength(long value) {
    throw new NotSupportedException();
  }

  public override void Write(byte[] buffer, int offset, int count) {
    throw new NotSupportedException();
  }
}

/// <summary>
///   Decompresses gzip and checks it: .NET's <see cref="GZipStream" /> ends
///   quietly when the input is cut off, so the CRC-32 and length in the gzip
///   trailer are compared with what was decompressed.
/// </summary>
internal sealed class CheckedGzipStream : Stream {
  private readonly Crc32 crc_ = new();
  private readonly GZipStream gzip_;
  private readonly long limit_;
  private readonly BodyStream raw_;
  private long count_;

  public CheckedGzipStream(Stream source, BodyStream raw, long limit) {
    gzip_ = new GZipStream(source, CompressionMode.Decompress, true);
    raw_ = raw;
    limit_ = limit;
  }

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();

  public override long Position {
    get => count_;
    set => throw new NotSupportedException();
  }

  public override int Read(byte[] buffer, int offset, int count) {
    return Read(buffer.AsSpan(offset, count));
  }

  public override int Read(Span<byte> buffer) {
    int read;
    try {
      read = gzip_.Read(buffer);
    } catch (InvalidDataException ex) {
      throw new InvalidArchiveException(
        $"The archive is damaged (gzip: {ex.Message})."
      );
    }

    Account(buffer[..read]);
    return read;
  }

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                                                 CancellationToken ct =
                                                   default) {
    int read;
    try {
      read = await gzip_.ReadAsync(buffer, ct);
    } catch (InvalidDataException ex) {
      throw new InvalidArchiveException(
        $"The archive is damaged (gzip: {ex.Message})."
      );
    }

    Account(buffer.Span[..read]);
    return read;
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                                      CancellationToken ct) {
    return ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
  }

  /// <summary>
  ///   Reads to the end and compares the trailer. Only one gzip member is
  ///   supported (every tool writes one).
  /// </summary>
  public async Task VerifyAsync(CancellationToken ct) {
    byte[] buffer = new byte[64 * 1024];
    while (await ReadAsync(buffer, ct) > 0) {
    }

    ReadOnlySpan<byte> tail = raw_.Tail;
    if (tail.Length < 8) {
      throw new InvalidArchiveException("The gzip file is truncated.");
    }

    uint crc = BinaryPrimitives.ReadUInt32LittleEndian(tail);
    uint length = BinaryPrimitives.ReadUInt32LittleEndian(tail[4..]);
    if (crc != crc_.GetCurrentHashAsUInt32() || length != (uint)count_) {
      throw new InvalidArchiveException(
        "The archive is damaged or truncated (gzip checksum mismatch)."
      );
    }
  }

  public override void Flush() {
  }

  public override long Seek(long offset, SeekOrigin origin) {
    throw new NotSupportedException();
  }

  public override void SetLength(long value) {
    throw new NotSupportedException();
  }

  public override void Write(byte[] buffer, int offset, int count) {
    throw new NotSupportedException();
  }

  protected override void Dispose(bool disposing) {
    if (disposing) {
      gzip_.Dispose();
    }

    base.Dispose(disposing);
  }

  private void Account(ReadOnlySpan<byte> data) {
    count_ += data.Length;
    if (count_ > limit_) {
      throw new InvalidArchiveException(
        $"The archive unpacks to more than {limit_:N0} bytes."
      );
    }

    crc_.Append(data);
  }
}