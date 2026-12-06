namespace Bento.Api.Oci;

/// <summary>
///   Manifest media types and what Bento needs to know of them.
/// </summary>
public static class MediaTypes {
  public const string C_OCI_INDEX = "application/vnd.oci.image.index.v1+json";

  public const string C_OCI_MANIFEST =
    "application/vnd.oci.image.manifest.v1+json";

  public const string C_DOCKER_LIST =
    "application/vnd.docker.distribution.manifest.list.v2+json";

  public const string C_DOCKER_MANIFEST =
    "application/vnd.docker.distribution.manifest.v2+json";

  public const string C_DOCKER_SCHEMA1 =
    "application/vnd.docker.distribution.manifest.v1+json";

  public const string C_DOCKER_SCHEMA1_SIGNED =
    "application/vnd.docker.distribution.manifest.v1+prettyjws";

  public const string C_OCI_CONFIG =
    "application/vnd.oci.image.config.v1+json";

  public const string C_DOCKER_CONFIG =
    "application/vnd.docker.container.image.v1+json";

  public const string C_OCI_LAYER = "application/vnd.oci.image.layer.v1.tar";

  public const string C_OCI_LAYER_GZIP =
    "application/vnd.oci.image.layer.v1.tar+gzip";

  public const string C_OCTET_STREAM = "application/octet-stream";

  /// <summary>
  ///   Codes for the catalog's compact form; 0 is anything else (whose type
  ///   is then kept as text).
  /// </summary>
  private static readonly string[] S_CODES_ = [
    "",
    C_OCI_INDEX,
    C_OCI_MANIFEST,
    C_DOCKER_LIST,
    C_DOCKER_MANIFEST,
    C_DOCKER_SCHEMA1,
    C_DOCKER_SCHEMA1_SIGNED,
    "application/vnd.oci.artifact.manifest.v1+json"
  ];

  public static bool IsIndex(string media_type) {
    return media_type is C_OCI_INDEX or C_DOCKER_LIST;
  }

  public static bool IsSchema1(string media_type) {
    return media_type is C_DOCKER_SCHEMA1 or C_DOCKER_SCHEMA1_SIGNED;
  }


  public static byte Code(string media_type) {
    for (int i = 1; i < S_CODES_.Length; i++) {
      if (S_CODES_[i] == media_type) {
        return (byte)i;
      }
    }

    return 0;
  }

  public static string? FromCode(byte code) {
    return code > 0 && code < S_CODES_.Length ? S_CODES_[code] : null;
  }

  /// <summary>
  ///   Layers a registry is not expected to have (Windows base layers of
  ///   old images); they are fetched from their own URLs.
  /// </summary>
  public static bool IsNonDistributable(string? media_type) {
    return media_type != null &&
           (media_type.Contains(
              "nondistributable",
              StringComparison.Ordinal
            ) ||
            media_type.Contains(".foreign.", StringComparison.Ordinal));
  }
}