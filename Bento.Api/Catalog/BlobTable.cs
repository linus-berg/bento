using System.Collections.Concurrent;
using Bento.Api.Oci;

namespace Bento.Api.Catalog;

/// <summary>
///   Every blob some manifest refers to (and that is stored), with its size,
///   under a small number that repositories use to say which blobs are
///   theirs. Numbers stay valid for the life of the process; they are not
///   persisted (snapshots write digests).
/// </summary>
public sealed class BlobTable {
  private readonly ConcurrentDictionary<Digest, int> ids_ = new();
  private readonly Lock lock_ = new();
  private int count_;
  private Slot[] slots_ = new Slot[4096];

  public int Count => Volatile.Read(ref count_);

  public int GetOrAdd(Digest digest, long size) {
    if (ids_.TryGetValue(digest, out int id)) {
      return id;
    }

    lock (lock_) {
      if (ids_.TryGetValue(digest, out id)) {
        return id;
      }

      id = count_;
      Slot[] slots = slots_;
      if (id == slots.Length) {
        Slot[] grown = new Slot[slots.Length * 2];
        slots.CopyTo(grown, 0);
        slots = grown;
      }

      slots[id] = new Slot(digest, size);
      Volatile.Write(ref slots_, slots);
      Volatile.Write(ref count_, id + 1);
      ids_[digest] = id;
      return id;
    }
  }

  public bool TryGet(Digest digest, out int id, out long size) {
    if (ids_.TryGetValue(digest, out id)) {
      size = Volatile.Read(ref slots_)[id].Size;
      return true;
    }

    size = 0;
    return false;
  }

  public (Digest Digest, long Size) Get(int id) {
    Slot slot = Volatile.Read(ref slots_)[id];
    return (slot.Digest, slot.Size);
  }

  private readonly record struct Slot(Digest Digest, long Size);
}