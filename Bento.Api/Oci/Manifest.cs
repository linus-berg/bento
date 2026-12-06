using System.Text.Json;

namespace Bento.Api.Oci;

/// <summary>A manifest or index that cannot be used.</summary>
public sealed class InvalidManifestException(string message)
  : Exception(message);

/// <summary>A platform of an index entry.</summary>
public sealed class Platform {
  public required string Os { get; init; }
  public required string Architecture { get; init; }
  public string? Variant { get; init; }

  public override string ToString() {
    return Variant == null
             ? $"{Os}/{Architecture}"
             : $"{Os}/{Architecture}/{Variant}";
  }
}

/// <summary>A content descriptor: what a manifest says about a blob.</summary>
public sealed class Descriptor {
  public string? MediaType { get; init; }
  public required Digest Digest { get; init; }
  public required long Size { get; init; }
  public string? ArtifactType { get; init; }
  public Platform? Platform { get; init; }
  public IReadOnlyDictionary<string, string>? Annotations { get; init; }
}

/// <summary>
///   What Bento reads from a manifest or index. The bytes themselves are
///   never re-serialized.
/// </summary>
public sealed class Manifest {
  /// <summary>The OCI spec's limit; Bento stores nothing larger.</summary>
  public const int C_MAX_BYTES = 4 * 1024 * 1024;

  private const int C_MAX_DEPTH_ = 64;

  /// <summary>The manifest's own <c>mediaType</c> field, if any.</summary>
  public string? DeclaredMediaType { get; private init; }

  public int SchemaVersion { get; private init; }

  /// <summary>Entries of an index or manifest list.</summary>
  public IReadOnlyList<Descriptor> Manifests { get; private init; } = [];

  public Descriptor? Config { get; private init; }
  public IReadOnlyList<Descriptor> Layers { get; private init; } = [];

  /// <summary>Layers of a schema 1 manifest (sizes unknown).</summary>
  public IReadOnlyList<Digest> Schema1Layers { get; private init; } = [];

  /// <summary>
  ///   The manifest this one refers to (signatures, SBOMs, ...).
  /// </summary>
  public Descriptor? Subject { get; private init; }

  public string? ArtifactType { get; private init; }
  public IReadOnlyDictionary<string, string>? Annotations { get; private init; }

  public bool HasManifests { get; private init; }

  /// <summary>
  ///   Every blob the manifest needs (config and layers), without
  ///   non-distributable layers.
  /// </summary>
  public IEnumerable<Descriptor> Blobs {
    get {
      if (Config != null) {
        yield return Config;
      }

      foreach (Descriptor layer in Layers) {
        if (!MediaTypes.IsNonDistributable(layer.MediaType)) {
          yield return layer;
        }
      }
    }
  }

  /// <exception cref="InvalidManifestException">
  ///   Not a usable manifest.
  /// </exception>
  public static Manifest Parse(ReadOnlySpan<byte> content) {
    if (content.Length > C_MAX_BYTES) {
      throw new InvalidManifestException("The manifest is larger than 4 MiB.");
    }

    try {
      Utf8JsonReader probe = new(
        content,
        new JsonReaderOptions {
          MaxDepth = C_MAX_DEPTH_
        }
      );
      using JsonDocument document = JsonDocument.ParseValue(ref probe);
      JsonElement root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object) {
        throw new InvalidManifestException(
          "The manifest is not a JSON object."
        );
      }

      int version = root.TryGetProperty("schemaVersion", out JsonElement v) &&
                    v.ValueKind == JsonValueKind.Number &&
                    v.TryGetInt32(out int number)
                      ? number
                      : 0;
      bool has_manifests =
        root.TryGetProperty("manifests", out JsonElement list);
      return new Manifest {
        DeclaredMediaType = String(root, "mediaType"),
        SchemaVersion = version,
        HasManifests = has_manifests,
        Manifests = has_manifests ? ReadList(list) : [],
        Config = root.TryGetProperty("config", out JsonElement config)
                   ? ReadDescriptor(config)
                   : null,
        Layers = root.TryGetProperty("layers", out JsonElement layers)
                   ? ReadList(layers)
                   : [],
        Schema1Layers = version == 1 ? ReadSchema1(root) : [],
        Subject = root.TryGetProperty("subject", out JsonElement subject)
                    ? ReadDescriptor(subject)
                    : null,
        ArtifactType = String(root, "artifactType"),
        Annotations = root.TryGetProperty("annotations", out JsonElement a)
                        ? ReadAnnotations(a)
                        : null
      };
    } catch (JsonException ex) {
      throw new InvalidManifestException(
        $"The manifest is not valid JSON ({ex.Message})."
      );
    }
  }

  /// <summary>
  ///   The media type a manifest is stored and served with: its own field,
  ///   else the descriptor's, else what its structure says.
  /// </summary>
  /// <exception cref="InvalidManifestException">The two disagree.</exception>
  public string ResolveMediaType(string? descriptor_type) {
    if (DeclaredMediaType != null &&
        descriptor_type != null &&
        DeclaredMediaType != descriptor_type) {
      throw new InvalidManifestException(
        $"The manifest says it is '{DeclaredMediaType}', its descriptor " +
        $"'{descriptor_type}'."
      );
    }

    if (DeclaredMediaType != null) {
      return DeclaredMediaType;
    }

    if (descriptor_type != null) {
      return descriptor_type;
    }

    if (SchemaVersion == 1) {
      return MediaTypes.C_DOCKER_SCHEMA1_SIGNED;
    }

    return HasManifests ? MediaTypes.C_OCI_INDEX : MediaTypes.C_OCI_MANIFEST;
  }

  private static List<Descriptor> ReadList(JsonElement list) {
    if (list.ValueKind != JsonValueKind.Array) {
      throw new InvalidManifestException("A descriptor list is not an array.");
    }

    List<Descriptor> result = [];
    foreach (JsonElement item in list.EnumerateArray()) {
      result.Add(ReadDescriptor(item));
    }

    return result;
  }

  private static Descriptor ReadDescriptor(JsonElement element) {
    if (element.ValueKind != JsonValueKind.Object) {
      throw new InvalidManifestException("A descriptor is not an object.");
    }

    string? digest = String(element, "digest");
    if (!Digest.TryParse(digest, out Digest parsed)) {
      throw new InvalidManifestException(
        $"Descriptor digest '{digest}' is not a sha256 digest."
      );
    }

    if (!element.TryGetProperty("size", out JsonElement size) ||
        size.ValueKind != JsonValueKind.Number ||
        !size.TryGetInt64(out long bytes) ||
        bytes < 0) {
      throw new InvalidManifestException($"Descriptor {digest} has no size.");
    }

    Platform? platform = null;
    if (element.TryGetProperty("platform", out JsonElement p) &&
        p.ValueKind == JsonValueKind.Object) {
      platform = new Platform {
        Os = String(p, "os") ?? "",
        Architecture = String(p, "architecture") ?? "",
        Variant = String(p, "variant")
      };
    }

    return new Descriptor {
      MediaType = String(element, "mediaType"),
      Digest = parsed,
      Size = bytes,
      ArtifactType = String(element, "artifactType"),
      Platform = platform,
      Annotations = element.TryGetProperty("annotations", out JsonElement a)
                      ? ReadAnnotations(a)
                      : null
    };
  }

  private static List<Digest> ReadSchema1(JsonElement root) {
    List<Digest> result = [];
    if (!root.TryGetProperty("fsLayers", out JsonElement layers) ||
        layers.ValueKind != JsonValueKind.Array) {
      return result;
    }

    foreach (JsonElement layer in layers.EnumerateArray()) {
      string? sum = layer.ValueKind == JsonValueKind.Object
                      ? String(layer, "blobSum")
                      : null;
      if (!Digest.TryParse(sum, out Digest digest)) {
        throw new InvalidManifestException(
          $"Schema 1 layer '{sum}' is not a sha256 digest."
        );
      }

      if (!result.Contains(digest)) {
        result.Add(digest);
      }
    }

    return result;
  }

  private static Dictionary<string, string>? ReadAnnotations(
    JsonElement element) {
    if (element.ValueKind != JsonValueKind.Object) {
      return null;
    }

    Dictionary<string, string> result = new(StringComparer.Ordinal);
    foreach (JsonProperty property in element.EnumerateObject()) {
      if (property.Value.ValueKind == JsonValueKind.String) {
        result[property.Name] = property.Value.GetString()!;
      }
    }

    return result;
  }

  private static string? String(JsonElement element, string name) {
    return element.TryGetProperty(name, out JsonElement value) &&
           value.ValueKind == JsonValueKind.String
             ? value.GetString()
             : null;
  }
}