using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Bento.Api.Oci;

/// <summary>
///   A repository of a registry, e.g. <c>docker.io</c> +
///   <c>library/nginx</c>. Both parts are validated against the grammar of
///   the distribution spec before they get anywhere near an S3 key.
/// </summary>
public sealed partial class RepositoryName : IEquatable<RepositoryName>,
                                             IComparable<RepositoryName> {
  /* distribution: NameTotalLengthMax. */
  public const int C_MAX_LENGTH = 255;

  private readonly string text_;

  private RepositoryName(string registry, string path) {
    Registry = registry;
    Path = path;
    text_ = registry + "/" + path;
  }

  /// <summary>Registry host (lower case, with <c>:port</c> if any).</summary>
  public string Registry { get; }

  /// <summary>Repository path within the registry.</summary>
  public string Path { get; }

  public static bool IsValidRegistry(string registry) {
    return registry.Length <= C_MAX_LENGTH && RegistryRegex().IsMatch(registry);
  }

  public static bool IsValidPath(string path) {
    return path.Length <= C_MAX_LENGTH && PathRegex().IsMatch(path);
  }

  public static bool IsValidTag(string tag) {
    return TagRegex().IsMatch(tag);
  }

  public static bool TryCreate(string registry, string path,
                               [NotNullWhen(true)] out RepositoryName? name) {
    name = null;
    if (!IsValidRegistry(registry) ||
        !IsValidPath(path) ||
        registry.Length + 1 + path.Length > C_MAX_LENGTH) {
      return false;
    }

    name = new RepositoryName(registry, path);
    return true;
  }

  public static RepositoryName Create(string registry, string path) {
    return TryCreate(registry, path, out RepositoryName? name)
             ? name
             : throw new FormatException(
                 $"'{registry}/{path}' is not a valid repository name"
               );
  }

  /// <summary>
  ///   Parses <c>registry/path</c> as written by <see cref="ToString" />.
  /// </summary>
  public static bool TryParse(string text,
                              [NotNullWhen(true)] out RepositoryName? name) {
    name = null;
    int slash = text.IndexOf('/');
    return slash > 0 &&
           TryCreate(text[..slash], text[(slash + 1)..], out name);
  }

  public override string ToString() {
    return text_;
  }

  public bool Equals(RepositoryName? other) {
    return other != null && text_ == other.text_;
  }

  public override bool Equals(object? obj) {
    return obj is RepositoryName other && Equals(other);
  }

  public override int GetHashCode() {
    return text_.GetHashCode(StringComparison.Ordinal);
  }

  public int CompareTo(RepositoryName? other) {
    return string.CompareOrdinal(text_, other?.text_);
  }

  /* distribution's domain: dot separated components of letters, digits and
     inner dashes, and an optional port. Stored lower case. */
  private const string C_LABEL_ = "(?:[a-z0-9]|[a-z0-9][a-z0-9-]*[a-z0-9])";

  /* distribution's path components: [a-z0-9] separated by '.', '_', '__'
     or dashes. */
  private const string C_COMPONENT_ = "[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*";

  [GeneratedRegex("^" + C_LABEL_ + @"(?:\." + C_LABEL_ + ")*(?::[0-9]{1,5})?$")]
  private static partial Regex RegistryRegex();

  [GeneratedRegex("^" + C_COMPONENT_ + "(?:/" + C_COMPONENT_ + ")*$")]
  private static partial Regex PathRegex();

  [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$")]
  private static partial Regex TagRegex();
}

/// <summary>
///   An image reference, <c>[registry[:port]/]path[:tag][@digest]</c>,
///   normalised the way Docker does it: no registry means
///   <c>docker.io</c>, <c>index.docker.io</c> and
///   <c>registry-1.docker.io</c> are <c>docker.io</c>, and single component
///   Docker Hub names get <c>library/</c>.
/// </summary>
public sealed class ImageReference {
  public const string C_DOCKER_HUB = "docker.io";

  private static readonly HashSet<string> S_DOCKER_HUB_ALIASES_ =
    new(StringComparer.Ordinal) {
      "docker.io",
      "index.docker.io",
      "registry-1.docker.io"
    };

  private ImageReference(RepositoryName repository, string? tag,
                         Digest? digest) {
    Repository = repository;
    Tag = tag;
    Digest = digest;
  }

  public RepositoryName Repository { get; }
  public string? Tag { get; }
  public Digest? Digest { get; }

  public static ImageReference Create(RepositoryName repository, string? tag,
                                      Digest? digest) {
    if (tag != null && !RepositoryName.IsValidTag(tag)) {
      throw new FormatException($"'{tag}' is not a valid tag");
    }

    return new ImageReference(repository, tag, digest);
  }

  /// <summary>
  ///   Parses and normalises a reference. A registry is only recognised as
  ///   such when the first component looks like a host (contains a dot or a
  ///   port, is <c>localhost</c>, or has upper case letters).
  /// </summary>
  public static bool TryParse(string? text,
                              [NotNullWhen(true)] out ImageReference? reference,
                              [NotNullWhen(false)] out string? problem) {
    reference = null;
    if (string.IsNullOrWhiteSpace(text) || text.Length > 512) {
      problem = "it is empty or too long";
      return false;
    }

    string rest = text;
    Digest? digest = null;
    int at = rest.IndexOf('@');
    if (at >= 0) {
      if (!Oci.Digest.TryParse(rest[(at + 1)..], out Digest parsed)) {
        problem = $"'{rest[(at + 1)..]}' is not a sha256 digest";
        return false;
      }

      digest = parsed;
      rest = rest[..at];
    }

    string? tag = null;
    int colon = rest.LastIndexOf(':');
    if (colon > rest.LastIndexOf('/')) {
      tag = rest[(colon + 1)..];
      rest = rest[..colon];
      if (!RepositoryName.IsValidTag(tag)) {
        problem = $"'{tag}' is not a valid tag";
        return false;
      }
    }

    string registry = C_DOCKER_HUB;
    string path = rest;
    int slash = rest.IndexOf('/');
    if (slash > 0) {
      string first = rest[..slash];
      if (first.Contains('.') ||
          first.Contains(':') ||
          first == "localhost" ||
          first.Any(char.IsUpper)) {
        registry = first.ToLowerInvariant();
        path = rest[(slash + 1)..];
      }
    }

    if (S_DOCKER_HUB_ALIASES_.Contains(registry)) {
      registry = C_DOCKER_HUB;
      if (!path.Contains('/')) {
        path = "library/" + path;
      }
    }

    if (!RepositoryName.TryCreate(registry, path, out RepositoryName? name)) {
      problem = $"'{registry}/{path}' is not a valid repository name";
      return false;
    }

    reference = new ImageReference(name, tag, digest);
    problem = null;
    return true;
  }

  public ImageReference WithRegistry(string registry) {
    return new ImageReference(
      RepositoryName.Create(registry, Repository.Path),
      Tag,
      Digest
    );
  }

  public override string ToString() {
    string text = Repository.ToString();
    if (Tag != null) {
      text += ":" + Tag;
    }

    if (Digest != null) {
      text += "@" + Digest;
    }

    return text;
  }
}