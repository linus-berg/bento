using System.IO.Compression;
using System.Text;
using Bento.Api.Oci;

namespace Bento.Api.Catalog;

/// <summary>
///   The catalog as stored in <c>catalog/snapshot.bin.gz</c>: a compact
///   binary format, versioned so a newer release can still read it or
///   rebuild instead.
/// </summary>
public sealed class CatalogSnapshot {
  private const string C_MAGIC_ = "BENTO-CATALOG";
  private const int C_FORMAT_ = 1;

  public DateTimeOffset Created { get; init; }

  /// <summary>
  ///   Changes up to here (and <see cref="RecentChanges" />) are included.
  /// </summary>
  public long WatermarkTicks { get; init; }

  public List<string> RecentChanges { get; init; } = [];
  public IReadOnlyCollection<RepositoryEntry> Repositories { get; init; } = [];

  public void Write(Stream output, BlobTable blobs) {
    using GZipStream gzip = new(output, CompressionLevel.Fastest, true);
    using BufferedStream buffered = new(gzip, 1024 * 1024);
    using BinaryWriter writer = new(buffered, Encoding.UTF8, true);
    writer.Write(C_MAGIC_);
    writer.Write(C_FORMAT_);
    writer.Write(Created.UtcTicks);
    writer.Write(WatermarkTicks);
    writer.Write(RecentChanges.Count);
    foreach (string key in RecentChanges) {
      writer.Write(key);
    }

    // Blobs renumbered densely, in the order repositories use them.
    Dictionary<int, int> numbers = new();
    List<int> order = [];
    foreach (RepositoryEntry entry in Repositories) {
      foreach (int id in entry.BlobIds) {
        if (numbers.TryAdd(id, order.Count)) {
          order.Add(id);
        }
      }
    }

    writer.Write(order.Count);
    Span<byte> digest = stackalloc byte[Digest.C_BYTES];
    foreach (int id in order) {
      (Digest blob, long size) = blobs.Get(id);
      blob.WriteTo(digest);
      writer.Write(digest);
      writer.Write(size);
    }

    writer.Write(Repositories.Count);
    foreach (RepositoryEntry entry in Repositories) {
      writer.Write(entry.Name.ToString());
      writer.Write(entry.Revision);
      writer.Write(entry.CommitId);
      writer.Write(entry.ModifiedTicks);
      writer.Write(entry.LastArrivedTicks);
      WriteOptional(writer, entry.Description);
      Digest[] manifests = entry.ManifestDigests;
      writer.Write(manifests.Length);
      for (int i = 0; i < manifests.Length; i++) {
        manifests[i].WriteTo(digest);
        writer.Write(digest);
        writer.Write(entry.Sizes[i]);
        writer.Write(entry.Types[i]);
        if (entry.Types[i] == 0) {
          writer.Write(entry.OtherTypes?[i] ?? "");
        }

        writer.Write(entry.Flags[i]);
      }

      writer.Write(entry.TagCount);
      for (int i = 0; i < entry.TagCount; i++) {
        writer.Write(entry.Tags[i]);
        writer.Write(entry.TagTargets[i]);
      }

      writer.Write(entry.BlobIds.Length);
      foreach (int id in entry.BlobIds) {
        writer.Write(numbers[id]);
      }

      writer.Write(entry.Referrers.Length);
      foreach (ReferrerEntry referrer in entry.Referrers) {
        referrer.Subject.WriteTo(digest);
        writer.Write(digest);
        referrer.Digest.WriteTo(digest);
        writer.Write(digest);
        writer.Write(referrer.MediaType);
        writer.Write(referrer.Size);
        WriteOptional(writer, referrer.ArtifactType);
        writer.Write(referrer.Annotations?.Length ?? -1);
        if (referrer.Annotations != null) {
          writer.Write(referrer.Annotations);
        }
      }

      writer.Write(entry.Waiting.Length);
      foreach (Digest waiting in entry.Waiting) {
        waiting.WriteTo(digest);
        writer.Write(digest);
      }
    }
  }

  /// <exception cref="InvalidDataException">
  ///   Not a snapshot this release can read.
  /// </exception>
  public static CatalogSnapshot Read(Stream input, BlobTable blobs) {
    using GZipStream gzip = new(input, CompressionMode.Decompress, true);
    using BufferedStream buffered = new(gzip, 1024 * 1024);
    using BinaryReader reader = new(buffered, Encoding.UTF8, true);
    try {
      if (reader.ReadString() != C_MAGIC_ || reader.ReadInt32() != C_FORMAT_) {
        throw new InvalidDataException("Not a Bento catalog snapshot.");
      }

      DateTimeOffset created = new(reader.ReadInt64(), TimeSpan.Zero);
      long watermark = reader.ReadInt64();
      int recent_count = reader.ReadInt32();
      List<string> recent = new(recent_count);
      for (int i = 0; i < recent_count; i++) {
        recent.Add(reader.ReadString());
      }

      Span<byte> digest = stackalloc byte[Digest.C_BYTES];
      int blob_count = reader.ReadInt32();
      int[] ids = new int[blob_count];
      for (int i = 0; i < blob_count; i++) {
        ReadExactly(reader, digest);
        long size = reader.ReadInt64();
        ids[i] = blobs.GetOrAdd(Digest.FromBytes(digest), size);
      }

      int count = reader.ReadInt32();
      List<RepositoryEntry> repositories = new(count);
      for (int r = 0; r < count; r++) {
        if (!RepositoryName.TryParse(
              reader.ReadString(),
              out RepositoryName? name
            )) {
          throw new InvalidDataException("Bad repository name in snapshot.");
        }

        long revision = reader.ReadInt64();
        string commit = reader.ReadString();
        long modified = reader.ReadInt64();
        long arrived = reader.ReadInt64();
        string? description = ReadOptional(reader);
        int manifest_count = reader.ReadInt32();
        Digest[] manifests = new Digest[manifest_count];
        int[] sizes = new int[manifest_count];
        byte[] types = new byte[manifest_count];
        byte[] flags = new byte[manifest_count];
        string[]? other = null;
        for (int i = 0; i < manifest_count; i++) {
          ReadExactly(reader, digest);
          manifests[i] = Digest.FromBytes(digest);
          sizes[i] = reader.ReadInt32();
          types[i] = reader.ReadByte();
          if (types[i] == 0) {
            other ??= new string[manifest_count];
            other[i] = reader.ReadString();
          }

          flags[i] = reader.ReadByte();
        }

        int tag_count = reader.ReadInt32();
        string[] tags = new string[tag_count];
        int[] targets = new int[tag_count];
        for (int i = 0; i < tag_count; i++) {
          tags[i] = reader.ReadString();
          targets[i] = reader.ReadInt32();
        }

        int blob_refs = reader.ReadInt32();
        int[] repository_blobs = new int[blob_refs];
        for (int i = 0; i < blob_refs; i++) {
          repository_blobs[i] = ids[reader.ReadInt32()];
        }

        Array.Sort(repository_blobs);
        int referrer_count = reader.ReadInt32();
        ReferrerEntry[] referrers = new ReferrerEntry[referrer_count];
        for (int i = 0; i < referrer_count; i++) {
          ReadExactly(reader, digest);
          Digest subject = Digest.FromBytes(digest);
          ReadExactly(reader, digest);
          Digest referrer = Digest.FromBytes(digest);
          string media_type = reader.ReadString();
          int size = reader.ReadInt32();
          string? artifact = ReadOptional(reader);
          int length = reader.ReadInt32();
          byte[]? annotations = length < 0 ? null : reader.ReadBytes(length);
          referrers[i] = new ReferrerEntry {
            Subject = subject,
            Digest = referrer,
            MediaType = media_type,
            Size = size,
            ArtifactType = artifact,
            Annotations = annotations
          };
        }

        int waiting_count = reader.ReadInt32();
        Digest[] waiting = new Digest[waiting_count];
        for (int i = 0; i < waiting_count; i++) {
          ReadExactly(reader, digest);
          waiting[i] = Digest.FromBytes(digest);
        }

        repositories.Add(
          new RepositoryEntry(
            name,
            revision,
            commit,
            modified,
            arrived,
            description,
            manifests,
            sizes,
            types,
            other,
            flags,
            tags,
            targets,
            repository_blobs,
            referrers,
            waiting
          )
        );
      }

      return new CatalogSnapshot {
        Created = created,
        WatermarkTicks = watermark,
        RecentChanges = recent,
        Repositories = repositories
      };
    } catch (EndOfStreamException ex) {
      throw new InvalidDataException("The snapshot is truncated.", ex);
    }
  }

  /// <summary>
  ///   Reads through the reader (not its stream), so nothing it buffered is
  ///   skipped.
  /// </summary>
  private static void ReadExactly(BinaryReader reader, Span<byte> buffer) {
    while (buffer.Length > 0) {
      int read = reader.Read(buffer);
      if (read == 0) {
        throw new EndOfStreamException();
      }

      buffer = buffer[read..];
    }
  }

  private static void WriteOptional(BinaryWriter writer, string? value) {
    writer.Write(value != null);
    if (value != null) {
      writer.Write(value);
    }
  }

  private static string? ReadOptional(BinaryReader reader) {
    return reader.ReadBoolean() ? reader.ReadString() : null;
  }
}