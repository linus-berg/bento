using Bento.Api.Oci;

namespace Bento.Api.Storage;

/// <summary>
///   Bucket layout. Blobs and manifests are content addressed and shared by
///   every repository of every registry; everything else belongs to one
///   repository (<c>{registry}/{repository}</c>, e.g.
///   <c>docker.io/library/nginx</c>). <c>@</c> cannot occur in repository
///   names, so it separates a repository's own objects from those of
///   repositories nested below it.
/// </summary>
/// <remarks>
///   <code>
///   blobs/sha256/{hex}                     layers and configs, as received
///   manifests/sha256/{hex}                 manifests and indexes, as received
///   records/{repo}/@a-{id}.json.gz         what an archive brought
///   records/{repo}/@m-{ticks}-{id}.json.gz an administrator's change
///   repositories/{repo}/@document.json.gz  the repository (commit point)
///   pending/{repo}/@{record}               acknowledged, not committed
///   catalog/snapshot.bin.gz                compact catalog of everything
///   changes/{ticks}-{instance}-{kind}-{subject}  change log
///   gc/lock, gc/report.json                garbage collection
///   </code>
/// </remarks>
public static class StorageKeys {
  public const string C_BLOBS_PREFIX = "blobs/sha256/";
  public const string C_MANIFESTS_PREFIX = "manifests/sha256/";
  public const string C_RECORDS_PREFIX = "records/";
  public const string C_REPOSITORIES_PREFIX = "repositories/";
  public const string C_PENDING_PREFIX = "pending/";
  public const string C_CHANGES_PREFIX = "changes/";
  public const string C_SNAPSHOT = "catalog/snapshot.bin.gz";
  public const string C_GC_LOCK = "gc/lock";
  public const string C_GC_REPORT = "gc/report.json";

  private const string C_DOCUMENT_ = "/@document.json.gz";
  private const string C_RECORD_SUFFIX_ = ".json.gz";

  public static string Blob(Digest digest) {
    return C_BLOBS_PREFIX + digest.Hex;
  }

  public static string Manifest(Digest digest) {
    return C_MANIFESTS_PREFIX + digest.Hex;
  }

  public static string Document(RepositoryName repository) {
    return C_REPOSITORIES_PREFIX + repository + C_DOCUMENT_;
  }

  public static string RecordPrefix(RepositoryName repository) {
    return C_RECORDS_PREFIX + repository + "/@";
  }

  public static string Record(RepositoryName repository, string record_id) {
    return RecordPrefix(repository) + record_id + C_RECORD_SUFFIX_;
  }

  public static string Pending(RepositoryName repository, string record_id) {
    return C_PENDING_PREFIX + repository + "/@" + record_id;
  }

  /// <summary>The digest of a blob or manifest key, or <c>null</c>.</summary>
  public static Digest? DigestFromKey(string key, string prefix) {
    if (!key.StartsWith(prefix, StringComparison.Ordinal)) {
      return null;
    }

    return Digest.TryParse(
             "sha256:" + key[prefix.Length..],
             out Digest digest
           )
             ? digest
             : null;
  }

  /// <summary>
  ///   The repository of a document key, or <c>null</c>.
  /// </summary>
  public static RepositoryName? RepositoryFromDocumentKey(string key) {
    if (!key.StartsWith(C_REPOSITORIES_PREFIX, StringComparison.Ordinal) ||
        !key.EndsWith(C_DOCUMENT_, StringComparison.Ordinal)) {
      return null;
    }

    return RepositoryName.TryParse(
             key[C_REPOSITORIES_PREFIX.Length..^C_DOCUMENT_.Length],
             out RepositoryName? name
           )
             ? name
             : null;
  }

  /// <summary>
  ///   Splits a record key (or a pending marker without suffix) into
  ///   repository and record id.
  /// </summary>
  public static (RepositoryName Repository, string RecordId)? SplitRecordKey(
    string key, string prefix, string suffix) {
    if (!key.StartsWith(prefix, StringComparison.Ordinal) ||
        !key.EndsWith(suffix, StringComparison.Ordinal)) {
      return null;
    }

    string rest = key[prefix.Length..^suffix.Length];
    int at = rest.LastIndexOf("/@", StringComparison.Ordinal);
    if (at <= 0 ||
        !RepositoryName.TryParse(rest[..at], out RepositoryName? name)) {
      return null;
    }

    string id = rest[(at + 2)..];
    return id.Length == 0 ? null : (name, id);
  }

  public static (RepositoryName Repository, string RecordId)?
    SplitRecordKey(string key) {
    return SplitRecordKey(key, C_RECORDS_PREFIX, C_RECORD_SUFFIX_);
  }

  public static (RepositoryName Repository, string RecordId)?
    SplitPendingKey(string key) {
    return SplitRecordKey(key, C_PENDING_PREFIX, "");
  }

  /// <summary>
  ///   Whether a key is safe to send to S3: no empty, <c>.</c> or <c>..</c>
  ///   segments, no backslashes or control characters.
  /// </summary>
  public static bool IsSafeKey(string key) {
    if (key.Length == 0 || key.Length > 900) {
      return false;
    }

    foreach (char c in key) {
      if (c < 0x20 || c == 0x7F || c == '\\') {
        return false;
      }
    }

    foreach (string segment in key.Split('/')) {
      if (segment.Length == 0 || segment == "." || segment == "..") {
        return false;
      }
    }

    return true;
  }
}