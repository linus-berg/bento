using System.Buffers;
using System.Globalization;
using System.Text;

namespace Bento.Api.Archives;

/// <summary>The kind of a tar entry, as far as image archives care.</summary>
public enum TarEntryKind {
  FILE,
  DIRECTORY,
  SYMLINK,
  HARDLINK,

  /// <summary>Devices, FIFOs and unknown types: skipped.</summary>
  OTHER
}

public sealed class TarEntry {
  public required string Path { get; init; }
  public required TarEntryKind Kind { get; init; }
  public required long Size { get; init; }

  /// <summary>Target of a link, as written in the archive.</summary>
  public string? LinkTarget { get; init; }
}

/// <summary>The archive is not a readable tar file.</summary>
public sealed class InvalidTarException(string message) : Exception(message);

/// <summary>
///   A forward-only, asynchronous tar reader for hostile input: ustar, GNU
///   (long names, base-256 sizes) and pax headers, with every header
///   checksum verified and the size of metadata records bounded. Nothing is
///   written to disk and nothing from the archive is executed.
/// </summary>
/// <remarks>
///   Unlike <c>tar</c> itself, a missing end-of-archive marker is an error:
///   it is how a truncated upload that happens to end between two entries
///   is told apart from a complete one.
/// </remarks>
public sealed class TarReader {
  private const int C_BLOCK_ = 512;

  // pax and GNU long-name records hold a few paths; anything larger is an
  // attempt to make us allocate.
  private const int C_MAX_META_BYTES_ = 1024 * 1024;

  private readonly byte[] block_ = new byte[C_BLOCK_];
  private readonly Stream stream_;
  private bool finished_;
  private Dictionary<string, string> global_pax_ = new(StringComparer.Ordinal);
  private string? gnu_long_link_;
  private string? gnu_long_name_;
  private long padding_;
  private Dictionary<string, string>? pax_;
  private long remaining_;

  public TarReader(Stream stream) {
    stream_ = stream;
  }


  /// <summary>
  ///   Advances to the next entry (skipping the rest of the current one), or
  ///   returns <c>null</c> at the end-of-archive marker.
  /// </summary>
  /// <exception cref="InvalidTarException">Damaged or truncated.</exception>
  public async Task<TarEntry?> NextAsync(CancellationToken ct) {
    await SkipAsync(remaining_ + padding_, ct);
    remaining_ = 0;
    padding_ = 0;
    while (!finished_) {
      if (!await ReadBlockAsync(true, ct)) {
        throw new InvalidTarException(
          "The archive ends without an end-of-archive marker (truncated?)."
        );
      }

      if (IsZeroBlock()) {
        finished_ = true;
        return null;
      }

      VerifyChecksum();
      char type = (char)block_[156];
      long size = ParseSize();
      if (size < 0) {
        throw new InvalidTarException("Invalid entry size.");
      }

      switch (type) {
        case 'L':
          gnu_long_name_ = Text(await ReadMetaAsync(size, ct)).TrimEnd('\0');
          continue;
        case 'K':
          gnu_long_link_ = Text(await ReadMetaAsync(size, ct)).TrimEnd('\0');
          continue;
        case 'x':
          pax_ = ParsePax(await ReadMetaAsync(size, ct));
          continue;
        case 'g':
          global_pax_ = new Dictionary<string, string>(
            global_pax_,
            StringComparer.Ordinal
          );
          foreach (KeyValuePair<string, string> pair in
                   ParsePax(await ReadMetaAsync(size, ct))) {
            global_pax_[pair.Key] = pair.Value;
          }

          continue;
      }

      string path = HeaderPath();
      string link = ReadField(157, 100);
      if (TryGetPax("path", out string pax_path)) {
        path = pax_path;
      }

      if (TryGetPax("linkpath", out string pax_link)) {
        link = pax_link;
      }

      if (TryGetPax("size", out string pax_size) &&
          !long.TryParse(
            pax_size,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out size
          )) {
        throw new InvalidTarException("Invalid pax size.");
      }

      path = gnu_long_name_ ?? path;
      link = gnu_long_link_ ?? link;
      gnu_long_name_ = null;
      gnu_long_link_ = null;
      pax_ = null;
      TarEntryKind kind = type switch {
        '0' or '\0' or '7' => TarEntryKind.FILE,
        '5' => TarEntryKind.DIRECTORY,
        '1' => TarEntryKind.HARDLINK,
        '2' => TarEntryKind.SYMLINK,
        _ => TarEntryKind.OTHER
      };
      // Old tar writers marked directories with a trailing slash only.
      if (kind == TarEntryKind.FILE && path.EndsWith('/')) {
        kind = TarEntryKind.DIRECTORY;
      }

      // Links and directories carry no data, whatever their size says.
      if (kind is TarEntryKind.SYMLINK or TarEntryKind.HARDLINK
          or TarEntryKind.DIRECTORY) {
        size = 0;
      }

      remaining_ = size;
      padding_ = (C_BLOCK_ - size % C_BLOCK_) % C_BLOCK_;
      return new TarEntry {
        Path = path,
        Kind = kind,
        Size = size,
        LinkTarget = kind is TarEntryKind.SYMLINK or TarEntryKind.HARDLINK
                       ? link
                       : null
      };
    }

    return null;
  }

  /// <summary>Reads (part of) the current entry's data.</summary>
  /// <exception cref="InvalidTarException">The archive ends early.</exception>
  public async ValueTask<int> ReadAsync(Memory<byte> buffer,
                                        CancellationToken ct) {
    if (remaining_ == 0 || buffer.Length == 0) {
      return 0;
    }

    int wanted = (int)Math.Min(buffer.Length, remaining_);
    int read = await stream_.ReadAsync(buffer[..wanted], ct);
    if (read == 0) {
      throw new InvalidTarException("The archive ends inside an entry.");
    }

    remaining_ -= read;
    return read;
  }

  /// <summary>
  ///   Fills <paramref name="buffer" /> from the current entry (or as much
  ///   of it as is left).
  /// </summary>
  public async ValueTask<int> ReadBlockAsync(Memory<byte> buffer,
                                             CancellationToken ct) {
    int total = 0;
    while (total < buffer.Length && remaining_ > 0) {
      total += await ReadAsync(buffer[total..], ct);
    }

    return total;
  }

  /// <summary>
  ///   Reads the whole current entry, or <c>null</c> when it is larger than
  ///   the limit.
  /// </summary>
  public async Task<byte[]?> ReadAllAsync(int max_bytes, CancellationToken ct) {
    if (remaining_ > max_bytes) {
      return null;
    }

    byte[] data = new byte[remaining_];
    await ReadBlockAsync(data, ct);
    return data;
  }

  /// <summary>
  ///   Reads what follows the end-of-archive marker (tar writers pad to
  ///   whole records) up to the end of the stream.
  /// </summary>
  public async Task<long> DrainAsync(CancellationToken ct) {
    byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
    try {
      long total = 0;
      int read;
      while ((read = await stream_.ReadAsync(buffer, ct)) > 0) {
        total += read;
      }

      return total;
    } finally {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  private bool TryGetPax(string key, out string value) {
    if (pax_ != null && pax_.TryGetValue(key, out string? local)) {
      value = local;
      return true;
    }

    if (global_pax_.TryGetValue(key, out string? global)) {
      value = global;
      return true;
    }

    value = "";
    return false;
  }

  private string HeaderPath() {
    string name = ReadField(0, 100);
    // ustar ("ustar\0") and old GNU ("ustar  ") headers; only POSIX ustar
    // has a prefix field (GNU uses those bytes for times).
    bool ustar = block_.AsSpan(257, 6).SequenceEqual("ustar\0"u8);
    if (ustar) {
      string prefix = ReadField(345, 155);
      if (prefix.Length > 0) {
        return prefix + "/" + name;
      }
    }

    return name;
  }

  private long ParseSize() {
    ReadOnlySpan<byte> field = block_.AsSpan(124, 12);
    if ((field[0] & 0x80) != 0) {
      // GNU base-256: big endian, the first byte's high bit is the marker.
      long value = field[0] & 0x7F;
      for (int i = 1; i < field.Length; i++) {
        if (value > long.MaxValue >> 8) {
          return -1;
        }

        value = (value << 8) | field[i];
      }

      return value;
    }

    return ParseOctal(field);
  }

  private static long ParseOctal(ReadOnlySpan<byte> field) {
    long value = 0;
    bool digits = false;
    foreach (byte b in field) {
      if (b is (byte)' ' or 0) {
        if (digits) {
          break;
        }

        continue;
      }

      if (b is < (byte)'0' or > (byte)'7' || value > long.MaxValue >> 3) {
        return -1;
      }

      digits = true;
      value = value * 8 + (b - '0');
    }

    return value;
  }

  private void VerifyChecksum() {
    long expected = ParseOctal(block_.AsSpan(148, 8));
    long unsigned_sum = 0;
    long signed_sum = 0;
    for (int i = 0; i < C_BLOCK_; i++) {
      // The checksum field itself counts as spaces.
      byte b = i is >= 148 and < 156 ? (byte)' ' : block_[i];
      unsigned_sum += b;
      signed_sum += (sbyte)b;
    }

    if (expected < 0 || (expected != unsigned_sum && expected != signed_sum)) {
      throw new InvalidTarException(
        "Tar header checksum mismatch (damaged or not a tar file)."
      );
    }
  }

  private bool IsZeroBlock() {
    foreach (byte b in block_) {
      if (b != 0) {
        return false;
      }
    }

    return true;
  }

  private string ReadField(int offset, int length) {
    ReadOnlySpan<byte> field = block_.AsSpan(offset, length);
    int end = field.IndexOf((byte)0);
    return Text(end < 0 ? field : field[..end]);
  }

  private static string Text(ReadOnlySpan<byte> bytes) {
    return Encoding.UTF8.GetString(bytes);
  }

  private async Task<byte[]> ReadMetaAsync(long size, CancellationToken ct) {
    if (size > C_MAX_META_BYTES_) {
      throw new InvalidTarException("Oversized tar metadata record.");
    }

    byte[] data = new byte[size];
    await ReadExactlyAsync(data, ct);
    await SkipAsync((C_BLOCK_ - size % C_BLOCK_) % C_BLOCK_, ct);
    return data;
  }

  private static Dictionary<string, string> ParsePax(ReadOnlySpan<byte> data) {
    // Records: "<length> <key>=<value>\n", length counting the whole record.
    Dictionary<string, string> result = new(StringComparer.Ordinal);
    while (data.Length > 0) {
      int space = data.IndexOf((byte)' ');
      if (space <= 0 ||
          !int.TryParse(
            data[..space],
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out int length
          ) ||
          length <= space + 1 ||
          length > data.Length) {
        throw new InvalidTarException("Invalid pax record.");
      }

      ReadOnlySpan<byte> record = data[(space + 1)..length];
      if (record.Length > 0 && record[^1] == '\n') {
        record = record[..^1];
      }

      int equals = record.IndexOf((byte)'=');
      if (equals > 0) {
        result[Text(record[..equals])] = Text(record[(equals + 1)..]);
      }

      data = data[length..];
    }

    return result;
  }

  private async Task<bool> ReadBlockAsync(bool allow_end,
                                          CancellationToken ct) {
    int offset = 0;
    while (offset < C_BLOCK_) {
      int read = await stream_.ReadAsync(
                   block_.AsMemory(offset, C_BLOCK_ - offset),
                   ct
                 );
      if (read == 0) {
        if (offset == 0 && allow_end) {
          return false;
        }

        throw new InvalidTarException("The archive ends inside a header.");
      }

      offset += read;
    }

    return true;
  }

  private async Task ReadExactlyAsync(Memory<byte> buffer,
                                      CancellationToken ct) {
    while (buffer.Length > 0) {
      int read = await stream_.ReadAsync(buffer, ct);
      if (read == 0) {
        throw new InvalidTarException("The archive ends inside an entry.");
      }

      buffer = buffer[read..];
    }
  }

  private async Task SkipAsync(long count, CancellationToken ct) {
    if (count == 0) {
      return;
    }

    byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
    try {
      while (count > 0) {
        int read = await stream_.ReadAsync(
                     buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)),
                     ct
                   );
        if (read == 0) {
          throw new InvalidTarException("The archive ends inside an entry.");
        }

        count -= read;
      }
    } finally {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }
}