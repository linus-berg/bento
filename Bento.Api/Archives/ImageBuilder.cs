using System.Globalization;
using System.Text;
using System.Text.Json;
using Bento.Api.Configuration;
using Bento.Api.Oci;
using Bento.Api.Repositories;
using Bento.Api.Storage;

namespace Bento.Api.Archives;

/// <summary>A top-level image of an archive and the names it goes by.</summary>
public sealed class BuiltImage {
  public required Digest Digest { get; init; }
  public required string MediaType { get; init; }
  public required List<ImageReference> References { get; init; }
  public DateTimeOffset? Exported { get; set; }
  public string? ExportedFrom { get; set; }
  public string? Description { get; init; }

  /// <summary>
  ///   Every manifest under it (itself included) that is there.
  /// </summary>
  public HashSet<Digest> Manifests { get; } = [];
}

/// <summary>The images of an archive, checked and ready to commit.</summary>
public sealed class BuiltArchive {
  public required string Format { get; init; }
  public List<BuiltImage> Images { get; } = [];
  public Dictionary<Digest, ManifestRecord> Manifests { get; } = new();
  public Dictionary<Digest, byte[]> ManifestBytes { get; } = new();

  /// <summary>Blobs the manifests refer to (for storing small ones).</summary>
  public HashSet<Digest> Blobs { get; } = [];
}

/// <summary>
///   Turns what <see cref="ArchiveReader" /> read into images: finds the
///   references, walks every manifest from <c>index.json</c> (or builds one
///   from a <c>docker save</c> file), and checks every digest, size and
///   media type against what the manifests say.
/// </summary>
public sealed class ImageBuilder(IObjectStore store, RegistryMap registries) {
  /// <summary>
  ///   Bento's own annotations (on <c>index.json</c> descriptors): the full
  ///   reference, and when the image was exported from its registry.
  /// </summary>
  public const string C_REFERENCE_ANNOTATION =
    "io.github.linus-berg.bento.reference";

  public const string C_EXPORTED_ANNOTATION =
    "io.github.linus-berg.bento.exported";

  public const string C_REF_NAME_ANNOTATION =
    "org.opencontainers.image.ref.name";

  public const string C_CONTAINERD_NAME_ANNOTATION = "io.containerd.image.name";
  public const string C_CREATED_ANNOTATION = "org.opencontainers.image.created";

  public const string C_DESCRIPTION_ANNOTATION =
    "org.opencontainers.image.description";

  private const int C_MAX_DEPTH_ = 8;
  private const int C_MAX_MANIFESTS_ = 100_000;

  /// <param name="content">What the archive held.</param>
  /// <param name="reference">
  ///   The name to give the archive's one image instead of its own.
  /// </param>
  /// <param name="tag">
  ///   The tag to give the archive's one image, keeping the repository the
  ///   archive names (for old archives whose tag was lost).
  /// </param>
  /// <param name="ct">Cancellation.</param>
  /// <exception cref="InvalidArchiveException">Not usable.</exception>
  public async Task<BuiltArchive> BuildAsync(ArchiveContent content,
                                             ImageReference? reference,
                                             string? tag,
                                             CancellationToken ct) {
    BuiltArchive built;
    if (content.IndexJson != null) {
      built = await BuildOciAsync(content, reference, ct);
    } else if (content.DockerManifest != null) {
      built = await BuildDockerAsync(content, reference, ct);
    } else {
      throw new InvalidArchiveException(
        "The archive has neither an index.json (OCI image layout) nor a " +
        "manifest.json (docker save)."
      );
    }

    if (tag != null) {
      if (built.Images.Count != 1) {
        throw new InvalidArchiveException(
          "A tag can only be given for an archive with one image."
        );
      }

      List<ImageReference> retagged = built.Images[0]
                                           .References
                                           .Select(r => r.Repository)
                                           .Distinct()
                                           .Select(
                                             r => ImageReference.Create(
                                               r,
                                               tag,
                                               null
                                             )
                                           )
                                           .ToList();
      built.Images[0].References.Clear();
      built.Images[0].References.AddRange(retagged);
    }

    return built;
  }

  private async Task<BuiltArchive> BuildOciAsync(ArchiveContent content,
                                                 ImageReference? reference,
                                                 CancellationToken ct) {
    if (content.OciLayout != null) {
      CheckLayout(content.OciLayout, content);
    } else {
      content.Warnings.Add("The archive has no oci-layout file.");
    }

    Manifest index = Parse(content.IndexJson!, "index.json");
    if (!index.HasManifests || index.Manifests.Count == 0) {
      throw new InvalidArchiveException("index.json lists no images.");
    }

    if (reference != null && index.Manifests.Count != 1) {
      throw new InvalidArchiveException(
        "A reference can only be given for an archive with one image; " +
        $"index.json lists {index.Manifests.Count}."
      );
    }

    BuiltArchive built = new() {
      Format = "oci"
    };
    foreach (Descriptor top in index.Manifests) {
      List<ImageReference> references = reference != null
                                          ? [reference]
                                          : ReferencesOf(top);
      if (references.Count == 0) {
        throw new InvalidArchiveException(
          $"index.json names no reference for {top.Digest}: give the full " +
          $"reference in the '{C_REFERENCE_ANNOTATION}' or " +
          $"'{C_REF_NAME_ANNOTATION}' annotation."
        );
      }

      foreach (ImageReference named in references) {
        if (named.Digest != null && named.Digest != top.Digest) {
          throw new InvalidArchiveException(
            $"'{named}' names another digest than its descriptor " +
            $"({top.Digest})."
          );
        }
      }

      BuiltImage image = new() {
        Digest = top.Digest,
        MediaType = top.MediaType ?? "",
        References = references,
        Description = Annotation(top, C_DESCRIPTION_ANNOTATION) ??
                      index.Annotations?.GetValueOrDefault(
                        C_DESCRIPTION_ANNOTATION
                      )
      };
      if (!await WalkAsync(top, content, built, image, 0, ct)) {
        throw new InvalidArchiveException(
          $"The manifest {top.Digest} that index.json names is neither in " +
          "the archive nor stored already."
        );
      }

      BuiltImage resolved = new() {
        Digest = image.Digest,
        MediaType = built.Manifests[image.Digest].MediaType,
        References = image.References,
        Description = image.Description ??
                      built.Manifests[image.Digest]
                           .Annotations?.GetValueOrDefault(
                             C_DESCRIPTION_ANNOTATION
                           )
      };
      resolved.Manifests.UnionWith(image.Manifests);
      SetExported(resolved, top, index, built, content);
      built.Images.Add(resolved);
    }

    return built;
  }

  /// <summary>
  ///   The names an index.json entry gives: Bento's annotation; a full
  ///   <c>ref.name</c> (as skopeo writes it); containerd's name (with
  ///   <c>ref.name</c> as the tag, as <c>docker save</c> and <c>ctr</c> write
  ///   them).
  /// </summary>
  private List<ImageReference> ReferencesOf(Descriptor top) {
    string? bento = Annotation(top, C_REFERENCE_ANNOTATION);
    if (bento != null) {
      return [ParseReference(bento, C_REFERENCE_ANNOTATION)];
    }

    string? ref_name = Annotation(top, C_REF_NAME_ANNOTATION);
    if (ref_name != null &&
        (ref_name.Contains('/') || ref_name.Contains(':'))) {
      return [ParseReference(ref_name, C_REF_NAME_ANNOTATION)];
    }

    string? containerd = Annotation(top, C_CONTAINERD_NAME_ANNOTATION);
    if (containerd != null) {
      ImageReference named = ParseReference(
        containerd,
        C_CONTAINERD_NAME_ANNOTATION
      );
      if (named.Tag == null && ref_name != null) {
        named = ImageReference.Create(named.Repository, ref_name, named.Digest);
      }

      return [named];
    }

    return [];
  }

  private ImageReference ParseReference(string text, string source) {
    if (!ImageReference.TryParse(
          text,
          out ImageReference? reference,
          out string? problem
        )) {
      throw new InvalidArchiveException(
        $"'{text}' ({source}) is not a valid image reference: {problem}."
      );
    }

    string canonical = registries.Canonical(reference.Repository.Registry);
    return canonical == reference.Repository.Registry
             ? reference
             : reference.WithRegistry(canonical);
  }

  /// <summary>
  ///   When the image was exported: Bento's annotation, else the image's
  ///   creation time (annotation, else the newest of its configs). Only the
  ///   order matters, and every source is in the archive.
  /// </summary>
  private void SetExported(BuiltImage image, Descriptor top, Manifest index,
                           BuiltArchive built, ArchiveContent content) {
    string? exported = Annotation(top, C_EXPORTED_ANNOTATION) ??
                       index.Annotations?.GetValueOrDefault(
                         C_EXPORTED_ANNOTATION
                       );
    if (exported != null) {
      image.Exported = ParseTime(exported, C_EXPORTED_ANNOTATION);
      image.ExportedFrom = "annotation";
      return;
    }

    string? created = Annotation(top, C_CREATED_ANNOTATION) ??
                      built.Manifests[image.Digest]
                           .Annotations?.GetValueOrDefault(
                             C_CREATED_ANNOTATION
                           );
    if (created != null &&
        DateTimeOffset.TryParse(
          created,
          CultureInfo.InvariantCulture,
          DateTimeStyles.AssumeUniversal,
          out DateTimeOffset when
        )) {
      image.Exported = when.ToUniversalTime();
      image.ExportedFrom = "created";
      return;
    }

    DateTimeOffset? newest = null;
    foreach (Digest digest in image.Manifests) {
      ManifestRecord manifest = built.Manifests[digest];
      if (MediaTypes.IsIndex(manifest.MediaType) || manifest.Blobs.Count == 0) {
        continue;
      }

      DateTimeOffset? config = ConfigCreated(manifest.Blobs[0].Digest, content);
      if (config != null && (newest == null || config > newest)) {
        newest = config;
      }
    }

    if (newest != null) {
      image.Exported = newest;
      image.ExportedFrom = "config";
    }
  }

  private static DateTimeOffset ParseTime(string text, string source) {
    if (!DateTimeOffset.TryParse(
          text,
          CultureInfo.InvariantCulture,
          DateTimeStyles.AssumeUniversal,
          out DateTimeOffset when
        )) {
      throw new InvalidArchiveException(
        $"'{text}' ({source}) is not a time (RFC 3339)."
      );
    }

    return when.ToUniversalTime();
  }

  /// <summary>The <c>created</c> time of a config held in memory.</summary>
  private static DateTimeOffset? ConfigCreated(Digest digest,
                                               ArchiveContent content) {
    if (!content.Blobs.TryGetValue(digest, out ArchiveBlob? blob) ||
        blob.Content == null) {
      return null;
    }

    try {
      using JsonDocument config = JsonDocument.Parse(blob.Content);
      if (config.RootElement.ValueKind == JsonValueKind.Object &&
          config.RootElement.TryGetProperty("created", out JsonElement value) &&
          value.ValueKind == JsonValueKind.String &&
          DateTimeOffset.TryParse(
            value.GetString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out DateTimeOffset created
          )) {
        return created.ToUniversalTime();
      }
    } catch (JsonException) {
      // Not a JSON config (an artifact).
    }

    return null;
  }

  /// <summary>
  ///   Checks a manifest and records it with everything under it.
  /// </summary>
  /// <returns><c>false</c> when the manifest is not available at all.</returns>
  private async Task<bool> WalkAsync(Descriptor descriptor,
                                     ArchiveContent content,
                                     BuiltArchive built, BuiltImage image,
                                     int depth, CancellationToken ct) {
    if (built.Manifests.ContainsKey(descriptor.Digest)) {
      image.Manifests.Add(descriptor.Digest);
      AddAll(built, image, descriptor.Digest);
      return true;
    }

    if (depth > C_MAX_DEPTH_) {
      throw new InvalidArchiveException("Image indexes are nested too deeply.");
    }

    if (built.Manifests.Count >= C_MAX_MANIFESTS_) {
      throw new InvalidArchiveException("The archive has too many manifests.");
    }

    byte[]? bytes = await LoadManifestAsync(descriptor.Digest, content, ct);
    if (bytes == null) {
      return false;
    }

    if (bytes.Length != descriptor.Size) {
      throw new InvalidArchiveException(
        $"The manifest {descriptor.Digest} has {bytes.Length:N0} bytes; its " +
        $"descriptor says {descriptor.Size:N0}."
      );
    }

    if (Digest.Compute(bytes) != descriptor.Digest) {
      throw new InvalidArchiveException(
        $"The stored manifest {descriptor.Digest} does not match its digest."
      );
    }

    Manifest manifest = Parse(bytes, descriptor.Digest.ToString());
    string media_type;
    try {
      media_type = manifest.ResolveMediaType(descriptor.MediaType);
    } catch (InvalidManifestException ex) {
      throw new InvalidArchiveException($"{descriptor.Digest}: {ex.Message}");
    }

    List<Digest> children = [];
    List<BlobRef> blobs = [];
    if (MediaTypes.IsIndex(media_type)) {
      foreach (Descriptor child in manifest.Manifests) {
        children.Add(child.Digest);
      }
    } else if (MediaTypes.IsSchema1(media_type)) {
      foreach (Digest layer in manifest.Schema1Layers) {
        long size = await BlobSizeAsync(layer, content, ct) ??
                    throw new InvalidArchiveException(
                      $"The schema 1 layer {layer} is neither in the " +
                      "archive nor stored already."
                    );
        blobs.Add(
          new BlobRef {
            Digest = layer,
            Size = size
          }
        );
      }
    } else {
      foreach (Descriptor blob in manifest.Blobs) {
        if (content.Blobs.TryGetValue(blob.Digest, out ArchiveBlob? found) &&
            found.Size != blob.Size) {
          throw new InvalidArchiveException(
            $"The blob {blob.Digest} has {found.Size:N0} bytes; the manifest " +
            $"{descriptor.Digest} says {blob.Size:N0}."
          );
        }

        blobs.Add(
          new BlobRef {
            Digest = blob.Digest,
            Size = blob.Size
          }
        );
      }
    }

    built.Manifests[descriptor.Digest] = new ManifestRecord {
      Digest = descriptor.Digest,
      MediaType = media_type,
      Size = bytes.Length,
      Children = children,
      Blobs = blobs,
      Subject = manifest.Subject?.Digest,
      ArtifactType = manifest.ArtifactType ?? manifest.Config?.MediaType,
      Annotations = manifest.Annotations?.ToDictionary(StringComparer.Ordinal)
    };
    built.ManifestBytes[descriptor.Digest] = bytes;
    built.Blobs.UnionWith(blobs.Select(b => b.Digest));
    image.Manifests.Add(descriptor.Digest);
    foreach (Descriptor child in manifest.Manifests) {
      if (MediaTypes.IsIndex(media_type)) {
        // Entries that are not here: the index is stored all the same and
        // they can arrive with a later archive.
        await WalkAsync(child, content, built, image, depth + 1, ct);
      }
    }

    return true;
  }

  /// <summary>
  ///   Adds a manifest walked for another image, and its entries.
  /// </summary>
  private static void AddAll(BuiltArchive built, BuiltImage image,
                             Digest digest) {
    if (!built.Manifests.TryGetValue(digest, out ManifestRecord? manifest)) {
      return;
    }

    foreach (Digest child in manifest.Children) {
      if (built.Manifests.ContainsKey(child) && image.Manifests.Add(child)) {
        AddAll(built, image, child);
      }
    }
  }

  /// <summary>
  ///   A manifest's bytes: from the archive (held in memory, or stored
  ///   already because the upload held too much), or a manifest an earlier
  ///   upload stored.
  /// </summary>
  private async Task<byte[]?> LoadManifestAsync(Digest digest,
                                                ArchiveContent content,
                                                CancellationToken ct) {
    if (content.Blobs.TryGetValue(digest, out ArchiveBlob? blob)) {
      if (blob.Content != null) {
        return blob.Content;
      }

      if (blob.Size > Manifest.C_MAX_BYTES) {
        throw new InvalidArchiveException(
          $"{digest} is used as a manifest but is larger than 4 MiB."
        );
      }

      StoredObject? spilled = await store.GetAsync(
                                StorageKeys.Blob(digest),
                                ct
                              );
      if (spilled != null) {
        return spilled.Content;
      }
    }

    StoredObject? stored = await store.GetAsync(
                             StorageKeys.Manifest(digest),
                             ct
                           );
    return stored?.Content;
  }

  private async Task<long?> BlobSizeAsync(Digest digest,
                                          ArchiveContent content,
                                          CancellationToken ct) {
    if (content.Blobs.TryGetValue(digest, out ArchiveBlob? blob)) {
      return blob.Size;
    }

    ObjectInfo? info = await store.HeadAsync(StorageKeys.Blob(digest), ct);
    return info?.Size;
  }

  /// <summary>
  ///   The <c>docker save</c> format: no manifests, so one is built from the
  ///   config and the layers, always the same way, so the same file always
  ///   gives the same digests (which differ from the registry's).
  /// </summary>
  private async Task<BuiltArchive> BuildDockerAsync(ArchiveContent content,
                                                    ImageReference? reference,
                                                    CancellationToken ct) {
    List<DockerEntry> entries;
    try {
      entries = ParseDockerManifest(content.DockerManifest!);
    } catch (JsonException ex) {
      throw new InvalidArchiveException(
        $"manifest.json is not valid ({ex.Message})."
      );
    }

    if (entries.Count == 0) {
      throw new InvalidArchiveException("manifest.json lists no images.");
    }

    if (reference != null && entries.Count != 1) {
      throw new InvalidArchiveException(
        "A reference can only be given for an archive with one image; " +
        $"manifest.json lists {entries.Count}."
      );
    }

    BuiltArchive built = new() {
      Format = "docker"
    };
    foreach (DockerEntry entry in entries) {
      Digest config = content.ResolveFile(entry.Config) ??
                      throw new InvalidArchiveException(
                        $"The config '{entry.Config}' is not in the archive."
                      );
      byte[] config_bytes = await LoadBlobAsync(config, content, ct);
      (List<string> diff_ids, DateTimeOffset? created) =
        ReadDockerConfig(config_bytes);
      StringBuilder json = new();
      json.Append(
        "{\"schemaVersion\":2,\"mediaType\":\"" +
        MediaTypes.C_OCI_MANIFEST +
        "\",\"config\":{\"mediaType\":\"" +
        MediaTypes.C_OCI_CONFIG +
        "\",\"digest\":\"" +
        config +
        "\",\"size\":" +
        config_bytes.Length.ToString(CultureInfo.InvariantCulture) +
        "},\"layers\":["
      );
      List<BlobRef> blobs = [
        new() {
          Digest = config,
          Size = config_bytes.Length
        }
      ];
      for (int i = 0; i < entry.Layers.Count; i++) {
        Digest layer = content.ResolveFile(entry.Layers[i]) ??
                       throw new InvalidArchiveException(
                         $"The layer '{entry.Layers[i]}' is not in the " +
                         "archive."
                       );
        ArchiveBlob blob = content.Blobs[layer];
        string media_type = MediaTypes.C_OCI_LAYER;
        if (i >= diff_ids.Count || diff_ids[i] != layer.ToString()) {
          bool gzip = blob.Magic is [0x1F, 0x8B, ..];
          media_type = MediaTypes.C_OCI_LAYER_GZIP;
          if (!gzip) {
            content.Warnings.Add(
              $"The layer '{entry.Layers[i]}' is not the one the config " +
              "names; it is stored as a gzip layer."
            );
          }
        }

        if (i > 0) {
          json.Append(',');
        }

        json.Append(
          "{\"mediaType\":\"" +
          media_type +
          "\",\"digest\":\"" +
          layer +
          "\",\"size\":" +
          blob.Size.ToString(CultureInfo.InvariantCulture) +
          "}"
        );
        blobs.Add(
          new BlobRef {
            Digest = layer,
            Size = blob.Size
          }
        );
      }

      json.Append("]}");
      byte[] bytes = Encoding.UTF8.GetBytes(json.ToString());
      Digest digest = Digest.Compute(bytes);
      built.Manifests[digest] = new ManifestRecord {
        Digest = digest,
        MediaType = MediaTypes.C_OCI_MANIFEST,
        Size = bytes.Length,
        Blobs = blobs,
        ArtifactType = MediaTypes.C_OCI_CONFIG
      };
      built.ManifestBytes[digest] = bytes;
      built.Blobs.UnionWith(blobs.Select(b => b.Digest));

      List<ImageReference> references = [];
      if (reference != null) {
        references.Add(reference);
      } else {
        foreach (string tag in entry.RepoTags) {
          references.Add(ParseReference(tag, "RepoTags"));
        }
      }

      if (references.Count == 0) {
        throw new InvalidArchiveException(
          "manifest.json names no RepoTags for an image; give the reference " +
          "with ?reference=."
        );
      }

      BuiltImage image = new() {
        Digest = digest,
        MediaType = MediaTypes.C_OCI_MANIFEST,
        References = references,
        Exported = created,
        ExportedFrom = created == null ? null : "config"
      };
      image.Manifests.Add(digest);
      built.Images.Add(image);
    }

    return built;
  }

  private async Task<byte[]> LoadBlobAsync(Digest digest,
                                           ArchiveContent content,
                                           CancellationToken ct) {
    if (content.Blobs.TryGetValue(digest, out ArchiveBlob? blob) &&
        blob.Content != null) {
      return blob.Content;
    }

    StoredObject? stored = await store.GetAsync(StorageKeys.Blob(digest), ct);
    return stored?.Content ??
           throw new InvalidArchiveException($"The blob {digest} is missing.");
  }

  private static (List<string> DiffIds, DateTimeOffset? Created)
    ReadDockerConfig(byte[] config) {
    try {
      using JsonDocument document = JsonDocument.Parse(config);
      JsonElement root = document.RootElement;
      List<string> diff_ids = [];
      if (root.TryGetProperty("rootfs", out JsonElement rootfs) &&
          rootfs.TryGetProperty("diff_ids", out JsonElement ids) &&
          ids.ValueKind == JsonValueKind.Array) {
        diff_ids.AddRange(
          ids.EnumerateArray()
             .Where(i => i.ValueKind == JsonValueKind.String)
             .Select(i => i.GetString()!)
        );
      }

      DateTimeOffset? created = null;
      if (root.TryGetProperty("created", out JsonElement value) &&
          value.ValueKind == JsonValueKind.String &&
          DateTimeOffset.TryParse(
            value.GetString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out DateTimeOffset when
          )) {
        created = when.ToUniversalTime();
      }

      return (diff_ids, created);
    } catch (JsonException ex) {
      throw new InvalidArchiveException(
        $"An image config is not valid JSON ({ex.Message})."
      );
    }
  }

  private static List<DockerEntry> ParseDockerManifest(byte[] json) {
    using JsonDocument document = JsonDocument.Parse(
      json,
      new JsonDocumentOptions {
        MaxDepth = 16
      }
    );
    List<DockerEntry> result = [];
    if (document.RootElement.ValueKind != JsonValueKind.Array) {
      throw new JsonException("not an array");
    }

    foreach (JsonElement item in document.RootElement.EnumerateArray()) {
      string config = item.TryGetProperty("Config", out JsonElement c) &&
                      c.ValueKind == JsonValueKind.String
                        ? c.GetString()!
                        : throw new JsonException("an entry has no Config");
      List<string> tags = item.TryGetProperty("RepoTags", out JsonElement t) &&
                          t.ValueKind == JsonValueKind.Array
                            ? t.EnumerateArray()
                               .Where(x => x.ValueKind == JsonValueKind.String)
                               .Select(x => x.GetString()!)
                               .ToList()
                            : [];
      List<string> layers = item.TryGetProperty("Layers", out JsonElement l) &&
                            l.ValueKind == JsonValueKind.Array
                              ? l.EnumerateArray()
                                 .Where(
                                   x => x.ValueKind == JsonValueKind.String
                                 )
                                 .Select(x => x.GetString()!)
                                 .ToList()
                              : [];
      result.Add(new DockerEntry(config, tags, layers));
    }

    return result;
  }

  private static void CheckLayout(byte[] layout, ArchiveContent content) {
    try {
      using JsonDocument document = JsonDocument.Parse(layout);
      string? version =
        document.RootElement.ValueKind == JsonValueKind.Object &&
        document.RootElement.TryGetProperty(
          "imageLayoutVersion",
          out JsonElement v
        ) &&
        v.ValueKind == JsonValueKind.String
          ? v.GetString()
          : null;
      if (version != "1.0.0") {
        content.Warnings.Add($"oci-layout has version '{version}'.");
      }
    } catch (JsonException) {
      throw new InvalidArchiveException("oci-layout is not valid JSON.");
    }
  }

  private static Manifest Parse(byte[] bytes, string what) {
    try {
      return Manifest.Parse(bytes);
    } catch (InvalidManifestException ex) {
      throw new InvalidArchiveException($"{what}: {ex.Message}");
    }
  }

  private static string? Annotation(Descriptor descriptor, string name) {
    return descriptor.Annotations?.GetValueOrDefault(name);
  }

  private sealed record DockerEntry(
    string Config,
    List<string> RepoTags,
    List<string> Layers
  );
}