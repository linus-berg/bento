using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bento.Api.Configuration;
using Bento.Api.Json;
using Microsoft.Extensions.Options;

namespace Bento.Api.Endpoints;

/// <summary>Error codes of the distribution spec.</summary>
public static class OciError {
  public const string C_NAME_UNKNOWN = "NAME_UNKNOWN";
  public const string C_NAME_INVALID = "NAME_INVALID";
  public const string C_MANIFEST_UNKNOWN = "MANIFEST_UNKNOWN";
  public const string C_MANIFEST_INVALID = "MANIFEST_INVALID";
  public const string C_BLOB_UNKNOWN = "BLOB_UNKNOWN";
  public const string C_DIGEST_INVALID = "DIGEST_INVALID";
  public const string C_DENIED = "DENIED";
  public const string C_UNAVAILABLE = "UNAVAILABLE";

  public const string C_PAGINATION_NUMBER_INVALID =
    "PAGINATION_NUMBER_INVALID";

  public const string C_RANGE_INVALID = "RANGE_INVALID";
}

public static class HttpHelpers {
  public const string C_API_KEY_HEADER = "X-Api-Key";
  public const string C_API_VERSION_HEADER = "Docker-Distribution-API-Version";
  public const string C_API_VERSION = "registry/2.0";
  public const string C_DIGEST_HEADER = "Docker-Content-Digest";

  /// <summary>
  ///   An error in the registry's shape:
  ///   <c>{"errors":[{"code":...,"message":...,"detail":...}]}</c>.
  /// </summary>
  public static IResult Oci(int status, string code, string message,
                            object? detail = null) {
    return new OciErrorResult(status, code, message, detail);
  }

  /// <summary>An error of Bento's own API.</summary>
  public static IResult Error(int status, string message) {
    return Results.Json(
      new ErrorResponse {
        Error = message
      },
      BentoJson.S_CONTEXT.ErrorResponse,
      "application/json",
      status
    );
  }

  /// <summary>
  ///   The API key a client sent (<c>Authorization: Bearer</c> or
  ///   <c>X-Api-Key</c>).
  /// </summary>
  public static string? GetApiKey(HttpRequest request) {
    string header = request.Headers[C_API_KEY_HEADER].ToString();
    if (header.Length > 0) {
      return header;
    }

    string authorization = request.Headers.Authorization.ToString();
    return authorization.StartsWith(
             "Bearer ",
             StringComparison.OrdinalIgnoreCase
           )
             ? authorization["Bearer ".Length..].Trim()
             : null;
  }

  public static bool IsValidApiKey(string? key, IReadOnlyList<string> keys) {
    if (string.IsNullOrEmpty(key)) {
      return false;
    }

    // Compare hashes in constant time so timing reveals nothing about keys.
    byte[] given = SHA256.HashData(Encoding.UTF8.GetBytes(key));
    bool valid = false;
    foreach (string expected in keys) {
      byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
      valid |= CryptographicOperations.FixedTimeEquals(given, hash);
    }

    return valid;
  }

  /// <summary>
  ///   <c>null</c> when the request carries a valid API key, else the error
  ///   to send.
  /// </summary>
  public static IResult? CheckApiKey(HttpContext context) {
    IReadOnlyList<string> keys = context.RequestServices
                                        .GetRequiredService<
                                          IOptions<BentoOptions>>()
                                        .Value
                                        .GetApiKeys();
    if (keys.Count == 0) {
      return Error(
        StatusCodes.Status403Forbidden,
        "Writing is disabled: no API key is configured on the server."
      );
    }

    string? key = GetApiKey(context.Request);
    if (!IsValidApiKey(key, keys)) {
      return Error(
        StatusCodes.Status401Unauthorized,
        string.IsNullOrEmpty(key)
          ? "An API key is required (Authorization: Bearer <key>)."
          : "The API key is not valid."
      );
    }

    return null;
  }

  /// <summary>Requires a valid API key for the endpoint.</summary>
  public static TBuilder RequireApiKey<TBuilder>(this TBuilder builder)
    where TBuilder : IEndpointConventionBuilder {
    return builder.AddEndpointFilter(
      async (context, next) =>
        CheckApiKey(context.HttpContext) ?? await next(context)
    );
  }

  /// <summary>
  ///   Content from archives: never let a browser run it on this origin.
  /// </summary>
  public static void SetSafeContentHeaders(HttpResponse response) {
    response.Headers.XContentTypeOptions = "nosniff";
    response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
  }

  /// <summary>Whether <c>If-None-Match</c> lists the ETag.</summary>
  public static bool IfNoneMatch(HttpRequest request, string etag) {
    string bare = etag.Trim('"');
    foreach (string? value in request.Headers.IfNoneMatch) {
      if (value == null) {
        continue;
      }

      foreach (string part in value.Split(',')) {
        string candidate = part.Trim();
        if (candidate.StartsWith("W/", StringComparison.Ordinal)) {
          candidate = candidate[2..];
        }

        if (candidate == "*" || candidate.Trim('"') == bare) {
          return true;
        }
      }
    }

    return false;
  }

  /// <summary>Writes an OCI error body.</summary>
  private sealed class OciErrorResult(
    int status,
    string code,
    string message,
    object? detail
  ) : IResult {
    public async Task ExecuteAsync(HttpContext context) {
      HttpResponse response = context.Response;
      response.StatusCode = status;
      response.ContentType = "application/json";
      response.Headers[C_API_VERSION_HEADER] = C_API_VERSION;
      using MemoryStream buffer = new();
      await using (Utf8JsonWriter writer = new(buffer, OciJson.S_WRITER)) {
        writer.WriteStartObject();
        writer.WriteStartArray("errors");
        writer.WriteStartObject();
        writer.WriteString("code", code);
        writer.WriteString("message", message);
        switch (detail) {
          case null:
            break;
          case string text:
            writer.WriteString("detail", text);
            break;
          case IReadOnlyDictionary<string, string> map:
            writer.WriteStartObject("detail");
            foreach (KeyValuePair<string, string> pair in map) {
              writer.WriteString(pair.Key, pair.Value);
            }

            writer.WriteEndObject();
            break;
        }

        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
      }

      buffer.WriteByte((byte)'\n');
      response.ContentLength = buffer.Length;
      if (!HttpMethods.IsHead(context.Request.Method)) {
        await response.Body.WriteAsync(buffer.ToArray());
      }
    }
  }
}