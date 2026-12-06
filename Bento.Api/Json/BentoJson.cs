using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Bento.Api.Endpoints;
using Bento.Api.Oci;
using Bento.Api.Repositories;

namespace Bento.Api.Json;

/// <summary>Digests as their <c>sha256:...</c> text.</summary>
public sealed class DigestConverter : JsonConverter<Digest> {
  public override Digest Read(ref Utf8JsonReader reader, Type type,
                              JsonSerializerOptions options) {
    string? text = reader.GetString();
    return Digest.TryParse(text, out Digest digest)
             ? digest
             : throw new JsonException($"'{text}' is not a sha256 digest");
  }

  public override void Write(Utf8JsonWriter writer, Digest value,
                             JsonSerializerOptions options) {
    writer.WriteStringValue(value.ToString());
  }

  public override Digest ReadAsPropertyName(ref Utf8JsonReader reader,
                                            Type type,
                                            JsonSerializerOptions options) {
    return Read(ref reader, type, options);
  }

  public override void WriteAsPropertyName(Utf8JsonWriter writer,
                                           Digest value,
                                           JsonSerializerOptions options) {
    writer.WritePropertyName(value.ToString());
  }
}

/// <summary>Source generated serializers for everything Bento writes.</summary>
[JsonSourceGenerationOptions(
  PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
  DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  Converters = [typeof(DigestConverter)]
)]
[JsonSerializable(typeof(RecordDocument))]
[JsonSerializable(typeof(RepositoryDocument))]
[JsonSerializable(typeof(UploadResponse))]
[JsonSerializable(typeof(RepositoryResponse))]
[JsonSerializable(typeof(OperationResponse))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(GcReport))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public sealed partial class BentoJson : JsonSerializerContext {
  public static readonly BentoJson S_CONTEXT = new(
    new JsonSerializerOptions {
      PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
      // Media types contain "+"; write it as it is.
      Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
      Converters = {
        new DigestConverter()
      }
    }
  );

  public static byte[] SerializeGzip<T>(T value, JsonTypeInfo<T> type) {
    using MemoryStream buffer = new();
    using (GZipStream gzip = new(buffer, CompressionLevel.Fastest, true)) {
      JsonSerializer.Serialize(gzip, value, type);
    }

    return buffer.ToArray();
  }

  /// <exception cref="InvalidDataException">Not gzip.</exception>
  /// <exception cref="JsonException">Not the expected JSON.</exception>
  public static T? DeserializeGzip<T>(byte[] content, JsonTypeInfo<T> type) {
    using MemoryStream buffer = new(content, false);
    using GZipStream gzip = new(buffer, CompressionMode.Decompress);
    return JsonSerializer.Deserialize(gzip, type);
  }
}

/// <summary>
///   Registry API documents (OCI shapes) are written by hand with
///   <see cref="Utf8JsonWriter" />, so their field names and order match the
///   registries exactly.
/// </summary>
public static class OciJson {
  public static readonly JsonWriterOptions S_WRITER = new() {
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
  };
}