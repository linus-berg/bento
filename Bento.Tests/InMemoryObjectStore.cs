using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Bento.Api.Storage;

namespace Bento.Tests;

/// <summary>
///   An S3 stand-in with the semantics Bento relies on: ETags, conditional
///   writes (also when completing multipart uploads) and reads, ranges, and
///   key ordered listings. Share one between several factories to simulate
///   several instances.
/// </summary>
public sealed class InMemoryObjectStore : IObjectStore {
  private readonly SortedDictionary<string, Entry> objects_ =
    new(StringComparer.Ordinal);

  private readonly ConcurrentDictionary<string, Upload> uploads_ = new();

  private int conflicts_;

  public string Description => "memory";

  public StoreCounters Counters { get; } = new();

  /// <summary>Conditional writes that were refused.</summary>
  public int ConflictCount => conflicts_;

  /// <summary>Awaited before a stream is opened (to hold up loading).</summary>
  public Func<string, Task>? BeforeOpen { get; set; }

  /// <summary>Delay before each write, to make races likely.</summary>
  public TimeSpan WriteDelay { get; set; }

  /// <summary>
  ///   Content of blobs is not kept (benchmarks of big uploads).
  /// </summary>
  public bool DiscardBlobContent { get; set; }

  /// <summary>
  ///   How many of the next streams opened break (throw an
  ///   <see cref="IOException" />) after <see cref="BrokenReadBytes" />.
  /// </summary>
  public int BrokenReads { get; set; }

  public int BrokenReadBytes { get; set; }

  public IReadOnlyList<string> Keys {
    get {
      lock (objects_) {
        return objects_.Keys.ToList();
      }
    }
  }

  public int PendingUploads => uploads_.Count;

  public Task InitializeAsync(CancellationToken ct) {
    return Task.CompletedTask;
  }

  public Task<StoredObject?> GetAsync(string key, CancellationToken ct) {
    Counters.Get();
    lock (objects_) {
      return Task.FromResult(
        objects_.TryGetValue(key, out Entry? entry)
          ? new StoredObject {
            Info = entry.Info,
            Content = entry.Content
          }
          : null
      );
    }
  }

  public async Task<ConditionalRead> GetIfChangedAsync(string key,
    string? if_none_match, CancellationToken ct) {
    StoredObject? stored = await GetAsync(key, ct);
    if (stored == null) {
      return ConditionalRead.S_MISSING;
    }

    if (if_none_match != null && stored.Info.ETag == if_none_match) {
      Counters.Unchanged();
      return ConditionalRead.S_NOT_MODIFIED;
    }

    return new ConditionalRead {
      Object = stored
    };
  }

  public async Task<ObjectReadStream?> OpenReadAsync(string key, long? offset,
    long? length, CancellationToken ct) {
    if (BeforeOpen != null) {
      await BeforeOpen(key);
    }

    StoredObject? stored = await GetAsync(key, ct);
    if (stored == null) {
      return null;
    }

    long start = offset ?? 0;
    long count = length ?? stored.Content.Length - start;
    count = Math.Min(count, stored.Content.Length - start);
    return new ObjectReadStream(
      new ObjectInfo {
        Key = key,
        Size = count,
        ETag = stored.Info.ETag,
        LastModified = stored.Info.LastModified,
        ContentType = stored.Info.ContentType,
        Metadata = stored.Info.Metadata
      },
      BrokenReads-- > 0
        ? new BreakingStream(
          new MemoryStream(stored.Content, (int)start, (int)count, false),
          BrokenReadBytes
        )
        : new MemoryStream(stored.Content, (int)start, (int)count, false),
      null,
      stored.Content.Length
    );
  }

  public Task<ObjectInfo?> HeadAsync(string key, CancellationToken ct) {
    Counters.Head();
    lock (objects_) {
      return Task.FromResult(
        objects_.TryGetValue(key, out Entry? entry) ? entry.Info : null
      );
    }
  }

  public async Task<string?> PutAsync(string key, ReadOnlyMemory<byte> content,
                                      PutOptions options,
                                      CancellationToken ct) {
    if (!StorageKeys.IsSafeKey(key)) {
      throw new ArgumentException($"Invalid object key '{key}'", nameof(key));
    }

    if (WriteDelay > TimeSpan.Zero) {
      await Task.Delay(WriteDelay, ct);
    }

    Counters.Put(content.Length);
    return Store(key, content.ToArray(), content.Length, options);
  }

  public async Task<string?> PutFileAsync(string key, string path,
                                          PutOptions options,
                                          CancellationToken ct) {
    byte[] content = await File.ReadAllBytesAsync(path, ct);
    return await PutAsync(key, content, options, ct);
  }

  public Task<IMultipartUpload> StartMultipartAsync(string key,
                                                    PutOptions options,
                                                    CancellationToken ct) {
    if (!StorageKeys.IsSafeKey(key)) {
      throw new ArgumentException($"Invalid object key '{key}'", nameof(key));
    }

    Counters.Put(0);
    Upload upload = new(this, key, options, Guid.NewGuid().ToString("N"));
    uploads_[upload.Id] = upload;
    return Task.FromResult<IMultipartUpload>(upload);
  }

  public Task DeleteAsync(string key, CancellationToken ct) {
    Counters.Delete();
    lock (objects_) {
      objects_.Remove(key);
    }

    return Task.CompletedTask;
  }

  public Task DeleteManyAsync(IReadOnlyCollection<string> keys,
                              CancellationToken ct) {
    Counters.Delete();
    lock (objects_) {
      foreach (string key in keys) {
        objects_.Remove(key);
      }
    }

    return Task.CompletedTask;
  }

  public async IAsyncEnumerable<ObjectInfo> ListAsync(string prefix,
    string? start_after,
    [EnumeratorCancellation] CancellationToken ct) {
    Counters.List();
    List<ObjectInfo> items;
    lock (objects_) {
      items = objects_.Where(
                        pair => pair.Key.StartsWith(
                                  prefix,
                                  StringComparison.Ordinal
                                ) &&
                                (start_after == null ||
                                 string.CompareOrdinal(pair.Key, start_after) >
                                 0)
                      )
                      .Select(pair => pair.Value.Info)
                      .ToList();
    }

    foreach (ObjectInfo item in items) {
      await Task.Yield();
      yield return item;
    }
  }

  public async IAsyncEnumerable<PendingUpload> ListMultipartUploadsAsync(
    string prefix, [EnumeratorCancellation] CancellationToken ct) {
    foreach (Upload upload in uploads_.Values.ToList()) {
      await Task.Yield();
      if (upload.Key.StartsWith(prefix, StringComparison.Ordinal)) {
        yield return new PendingUpload {
          Key = upload.Key,
          UploadId = upload.Id,
          Initiated = upload.Initiated
        };
      }
    }
  }

  public Task AbortMultipartAsync(string key, string upload_id,
                                  CancellationToken ct) {
    uploads_.TryRemove(upload_id, out _);
    return Task.CompletedTask;
  }

  public string? GetReadUrl(string key, TimeSpan valid_for,
                            string? content_type) {
    return $"http://s3.test/{key}?expires={valid_for.TotalSeconds}";
  }

  /// <summary>Moves an object's modification time back.</summary>
  public void Age(string key, TimeSpan by) {
    lock (objects_) {
      Entry entry = objects_[key];
      objects_[key] = entry with {
        Info = With(entry.Info, entry.Info.Size, entry.Info.LastModified - by)
      };
    }
  }

  /// <summary>Moves every object's modification time back.</summary>
  public void AgeAll(TimeSpan by) {
    lock (objects_) {
      foreach (string key in objects_.Keys.ToList()) {
        Age(key, by);
      }
    }

    foreach (Upload upload in uploads_.Values) {
      upload.Initiated -= by;
    }
  }

  public byte[]? Read(string key) {
    lock (objects_) {
      return objects_.TryGetValue(key, out Entry? entry) ? entry.Content : null;
    }
  }

  public bool Contains(string key) {
    lock (objects_) {
      return objects_.ContainsKey(key);
    }
  }

  private string Store(string key, byte[] content, long size,
                       PutOptions options) {
    lock (objects_) {
      bool exists = objects_.TryGetValue(key, out Entry? current);
      if ((options.IfNoneMatch && exists) ||
          (options.IfMatch != null && current?.Info.ETag != options.IfMatch)) {
        Interlocked.Increment(ref conflicts_);
        throw new PreconditionFailedException(key, null);
      }

      string etag = $"\"{Guid.NewGuid():N}\"";
      objects_[key] = new Entry {
        Content = DiscardBlobContent &&
                  key.StartsWith(
                    StorageKeys.C_BLOBS_PREFIX,
                    StringComparison.Ordinal
                  )
                    ? []
                    : content,
        Info = new ObjectInfo {
          Key = key,
          Size = size,
          ETag = etag,
          LastModified = DateTimeOffset.UtcNow,
          ContentType = options.ContentType,
          Metadata = new Dictionary<string, string>(
            options.Metadata ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase
          )
        }
      };
      return etag;
    }
  }

  private static ObjectInfo With(ObjectInfo info, long size,
                                 DateTimeOffset modified) {
    return new ObjectInfo {
      Key = info.Key,
      Size = size,
      ETag = $"\"{Guid.NewGuid():N}\"",
      LastModified = modified,
      ContentType = info.ContentType,
      Metadata = info.Metadata
    };
  }

  /// <summary>Fails like a dropped connection after some bytes.</summary>
  private sealed class BreakingStream(Stream inner, long after) : Stream {
    private long read_;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position {
      get => read_;
      set => throw new NotSupportedException();
    }

    public override void Flush() {
    }

    public override int Read(byte[] buffer, int offset, int count) {
      if (read_ >= after) {
        throw new IOException("The response ended prematurely (test)");
      }

      int read = inner.Read(
        buffer,
        offset,
        (int)Math.Min(count, after - read_)
      );
      read_ += read;
      return read;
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
      inner.Dispose();
      base.Dispose(disposing);
    }
  }

  private sealed record Entry {
    public required byte[] Content { get; init; }
    public required ObjectInfo Info { get; init; }
  }

  private sealed class Upload(
    InMemoryObjectStore store,
    string key,
    PutOptions options,
    string id
  )
    : IMultipartUpload {
    private readonly ConcurrentDictionary<int, byte[]> parts_ = new();
    private bool finished_;

    public string Id { get; } = id;
    public DateTimeOffset Initiated { get; set; } = DateTimeOffset.UtcNow;
    public string Key => key;

    public Task UploadPartAsync(int number, ReadOnlyMemory<byte> content,
                                CancellationToken ct) {
      store.Counters.Part(content.Length);
      parts_[number] = store.DiscardBlobContent
                         ? new byte[0]
                         : content.ToArray();
      sizes_[number] = content.Length;
      return Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<int, long> sizes_ = new();

    public Task<string?> CompleteAsync(CancellationToken ct) {
      byte[] content = parts_.OrderBy(p => p.Key)
                             .SelectMany(p => p.Value)
                             .ToArray();
      long size = sizes_.Values.Sum();
      store.uploads_.TryRemove(Id, out _);
      finished_ = true;
      return Task.FromResult<string?>(store.Store(key, content, size, options));
    }

    public Task AbortAsync() {
      if (!finished_) {
        finished_ = true;
        store.uploads_.TryRemove(Id, out _);
      }

      return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() {
      await AbortAsync();
    }
  }
}