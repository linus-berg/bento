using Bento.Api.Oci;

namespace Bento.Api.Repositories;

/// <summary>What applying one record changed.</summary>
public sealed class ApplyOutcome {
  public int NewManifests => Added.Count;

  /// <summary>Manifests the record added to the repository.</summary>
  public List<Digest> Added { get; } = [];

  /// <summary>Manifests of the record an administrator had deleted.</summary>
  public List<Digest> Deleted { get; } = [];

  public bool Changed { get; set; }
}

/// <summary>
///   The rules that turn records into a repository: pure functions of the
///   document and the record, so every instance, every arrival order and
///   every rebuild gives the same repository.
/// </summary>
/// <remarks>
///   A tag points to the newest usable manifest any archive named it for:
///   newest by export time, ties (and unknown times) broken by the larger
///   digest. Pins override that; a removed tag stays hidden until an export
///   newer than the removal arrives. A manifest is usable when its blobs are
///   all there, an index when at least one of its entries is usable.
/// </remarks>
public static class RepositoryState {
  public static RepositoryDocument Empty(RepositoryName repository) {
    return new RepositoryDocument {
      Repository = repository.ToString()
    };
  }

  public static ApplyOutcome ApplyArchive(RepositoryDocument document,
                                          RecordDocument record) {
    ApplyOutcome outcome = new();
    foreach (ManifestRecord manifest in record.Manifests) {
      if (document.Deleted.ContainsKey(manifest.Digest.ToString())) {
        outcome.Deleted.Add(manifest.Digest);
        continue;
      }

      StoredManifest? existing = document.Find(manifest.Digest);
      if (existing != null) {
        if (record.Arrived < existing.Arrived) {
          existing.Arrived = record.Arrived;
          outcome.Changed = true;
        }

        continue;
      }

      Insert(document, StoredManifest.FromRecord(manifest, record.Arrived));
      outcome.Added.Add(manifest.Digest);
      outcome.Changed = true;
    }

    foreach (ReferenceRecord reference in record.References) {
      if (reference.Tag == null ||
          document.Deleted.ContainsKey(reference.Digest.ToString()) ||
          document.Find(reference.Digest) == null) {
        continue;
      }

      outcome.Changed |= Observe(document, reference, record.Arrived);
    }

    if (document.LastArrived == null || record.Arrived > document.LastArrived) {
      document.LastArrived = record.Arrived;
      outcome.Changed = true;
    }

    return outcome;
  }

  public static ApplyOutcome ApplyAdmin(RepositoryDocument document,
                                        RecordDocument record) {
    AdminAction action = record.Admin ??
                         throw new ArgumentException("Not an admin record");
    ApplyOutcome outcome = new() {
      Changed = true
    };
    switch (action.Action) {
      case AdminAction.C_PIN:
        if (action.Tag != null && action.Digest != null) {
          document.Pins[action.Tag] = new Pin {
            Digest = action.Digest.Value,
            At = record.Arrived
          };
        }

        break;
      case AdminAction.C_UNPIN:
        if (action.Tag != null) {
          outcome.Changed = document.Pins.Remove(action.Tag);
        }

        break;
      case AdminAction.C_REMOVE_TAG:
        if (action.Tag != null) {
          document.Pins.Remove(action.Tag);
          document.RemovedTags[action.Tag] = new TagRemoval {
            Until = action.Until,
            At = record.Arrived
          };
        }

        break;
      case AdminAction.C_DELETE_MANIFEST:
        if (action.Digest != null) {
          DeleteManifest(
            document,
            action.Digest.Value,
            action.Remember,
            record.Arrived
          );
        }

        break;
    }

    return outcome;
  }

  /// <summary>
  ///   Recomputes the tags (and the description) from observations, pins
  ///   and removals.
  /// </summary>
  public static void Resolve(RepositoryDocument document) {
    Dictionary<Digest, bool> usable = new();
    SortedDictionary<string, Digest> tags = new(StringComparer.Ordinal);
    Observation? newest = null;
    foreach (IGrouping<string, Observation> group in
             document.Observations.GroupBy(o => o.Tag)) {
      Observation? best = null;
      document.RemovedTags.TryGetValue(group.Key, out TagRemoval? removal);
      foreach (Observation observation in group) {
        if (removal != null &&
            !IsAfter(observation.LastExported, removal.Until)) {
          continue;
        }

        if (!IsUsable(document, observation.Digest, usable, 0)) {
          continue;
        }

        if (best == null || IsNewer(observation, best)) {
          best = observation;
        }
      }

      if (best != null) {
        tags[group.Key] = best.Digest;
        if (newest == null ||
            group.Key == "latest" ||
            (newest.Tag != "latest" && IsNewer(best, newest))) {
          newest = best;
        }
      }
    }

    foreach (KeyValuePair<string, Pin> pin in document.Pins) {
      if (document.Find(pin.Value.Digest) != null) {
        tags[pin.Key] = pin.Value.Digest;
      }
    }

    document.Tags = tags;
    document.Description = newest?.Description ?? document.Description;
  }

  /// <summary>
  ///   Whether a manifest can be pulled: its blobs are there, and for an
  ///   index at least one entry is usable.
  /// </summary>
  public static bool IsUsable(RepositoryDocument document, Digest digest) {
    return IsUsable(document, digest, new Dictionary<Digest, bool>(), 0);
  }

  /// <summary>The newest export time any archive recorded for a tag.</summary>
  public static DateTimeOffset? NewestExport(RepositoryDocument document,
                                             string tag) {
    DateTimeOffset? newest = null;
    foreach (Observation observation in document.Observations) {
      if (observation.Tag == tag && IsAfter(observation.LastExported, newest)) {
        newest = observation.LastExported;
      }
    }

    return newest;
  }

  /// <summary>Which of two observations of a tag wins.</summary>
  public static bool IsNewer(Observation candidate, Observation current) {
    if (candidate.LastExported != current.LastExported) {
      return IsAfter(candidate.LastExported, current.LastExported);
    }

    return candidate.Digest.CompareTo(current.Digest) > 0;
  }

  private static bool IsUsable(RepositoryDocument document, Digest digest,
                               Dictionary<Digest, bool> memo, int depth) {
    if (memo.TryGetValue(digest, out bool known)) {
      return known;
    }

    StoredManifest? manifest = document.Find(digest);
    bool result;
    if (manifest == null || depth > 16) {
      result = false;
    } else if (MediaTypes.IsIndex(manifest.MediaType)) {
      memo[digest] = false;
      result = manifest.Blobs.All(b => !manifest.Missing.Contains(b.Digest)) &&
               manifest.Children.Any(
                 c => IsUsable(document, c, memo, depth + 1)
               );
    } else {
      result = manifest.Missing.Count == 0;
    }

    memo[digest] = result;
    return result;
  }

  /// <summary><c>null</c> (unknown) is earlier than any time.</summary>
  private static bool IsAfter(DateTimeOffset? a, DateTimeOffset? b) {
    if (a == null) {
      return false;
    }

    return b == null || a.Value > b.Value;
  }

  private static bool Observe(RepositoryDocument document,
                              ReferenceRecord reference,
                              DateTimeOffset arrived) {
    int index = document.Observations.FindIndex(
      o => o.Tag == reference.Tag && o.Digest == reference.Digest
    );
    if (index < 0) {
      Observation observation = new() {
        Tag = reference.Tag!,
        Digest = reference.Digest,
        FirstExported = reference.Exported,
        LastExported = reference.Exported,
        FirstArrived = arrived,
        LastArrived = arrived,
        Description = reference.Description
      };
      int position = document.Observations.FindIndex(
        o => Compare(o, observation) > 0
      );
      document.Observations.Insert(
        position < 0 ? document.Observations.Count : position,
        observation
      );
      return true;
    }

    Observation current = document.Observations[index];
    bool changed = false;
    // The earliest known time; unknown times do not count.
    if (reference.Exported != null &&
        (current.FirstExported == null ||
         reference.Exported < current.FirstExported)) {
      current.FirstExported = reference.Exported;
      changed = true;
    }

    // The description of the newest export; among equally new ones the
    // larger text, so that the order of arrival does not matter.
    if (IsAfter(reference.Exported, current.LastExported) ||
        (reference.Exported == current.LastExported &&
         string.CompareOrdinal(reference.Description, current.Description) >
         0)) {
      current.Description = reference.Description;
      changed = true;
    }

    if (IsAfter(reference.Exported, current.LastExported)) {
      current.LastExported = reference.Exported;
      changed = true;
    }

    if (arrived < current.FirstArrived) {
      current.FirstArrived = arrived;
      changed = true;
    }

    if (arrived > current.LastArrived) {
      current.LastArrived = arrived;
      changed = true;
    }

    return changed;
  }

  private static int Compare(Observation a, Observation b) {
    int result = string.CompareOrdinal(a.Tag, b.Tag);
    return result != 0 ? result : a.Digest.CompareTo(b.Digest);
  }

  private static void Insert(RepositoryDocument document,
                             StoredManifest manifest) {
    int index = document.Manifests.BinarySearch(
      manifest,
      RepositoryDocument.S_BY_DIGEST
    );
    if (index < 0) {
      document.Manifests.Insert(~index, manifest);
    }
  }

  /// <summary>
  ///   Removes a manifest, the index entries nothing else in the repository
  ///   refers to, and every tag pointing at them.
  /// </summary>
  private static void DeleteManifest(RepositoryDocument document,
                                     Digest digest, bool remember,
                                     DateTimeOffset at) {
    HashSet<Digest> removed = [];
    Stack<Digest> pending = new();
    pending.Push(digest);
    while (pending.Count > 0) {
      Digest next = pending.Pop();
      StoredManifest? manifest = document.Find(next);
      if (!removed.Add(next)) {
        continue;
      }

      if (manifest == null) {
        continue;
      }

      document.Manifests.Remove(manifest);
      foreach (Digest child in manifest.Children) {
        bool shared = document.Manifests.Any(
          m => !removed.Contains(m.Digest) && m.Children.Contains(child)
        );
        if (!shared) {
          pending.Push(child);
        }
      }
    }

    document.Observations.RemoveAll(o => removed.Contains(o.Digest));
    foreach (string tag in document.Pins
                                   .Where(p => removed.Contains(p.Value.Digest))
                                   .Select(p => p.Key)
                                   .ToList()) {
      document.Pins.Remove(tag);
    }

    if (remember) {
      foreach (Digest gone in removed) {
        document.Deleted[gone.ToString()] = new Deletion {
          At = at,
          Root = gone == digest ? null : digest
        };
      }

      return;
    }

    // Forget the deletion, with everything it took along.
    foreach (string key in document.Deleted
                                   .Where(
                                     d => removed.Contains(
                                            Digest.Parse(d.Key)
                                          ) ||
                                          d.Value.Root == digest
                                   )
                                   .Select(d => d.Key)
                                   .ToList()) {
      document.Deleted.Remove(key);
    }
  }
}