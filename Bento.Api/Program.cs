using System.Diagnostics;
using Bento.Api.Archives;
using Bento.Api.Catalog;
using Bento.Api.Configuration;
using Bento.Api.Endpoints;
using Bento.Api.Maintenance;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.Extensions.Options;

namespace Bento.Api;

/// <summary>
///   Bento: an offline container registry backed only by S3 that answers as
///   the public registries do, so their host names can be pointed at it.
/// </summary>
public class Program {
  public static async Task Main(string[] args) {
    WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

    builder.Services.Configure<BentoOptions>(
      builder.Configuration.GetSection(BentoOptions.C_SECTION)
    );
    builder.Services.Configure<StorageOptions>(
      builder.Configuration.GetSection(StorageOptions.C_SECTION)
    );
    builder.Services.AddSingleton<IObjectStore>(
      services => new S3ObjectStore(
        services.GetRequiredService<IOptions<StorageOptions>>().Value,
        services.GetRequiredService<ILogger<S3ObjectStore>>()
      )
    );
    builder.Services.AddSingleton<RegistryMap>();
    builder.Services.AddSingleton<RegistryCatalog>();
    builder.Services.AddSingleton<ChangeFeed>();
    builder.Services.AddSingleton<RepositoryStore>();
    builder.Services.AddSingleton<RepositoryCommitter>();
    builder.Services.AddSingleton<ArchiveIngestor>();
    builder.Services.AddSingleton<ManifestCache>();
    builder.Services.AddSingleton<BlobCache>();
    builder.Services.AddSingleton<RepositoryLookup>();
    builder.Services.AddSingleton<CatalogSynchronizer>();
    builder.Services.AddSingleton<GarbageCollector>();
    builder.Services.AddHostedService<CatalogSyncService>();
    builder.WebHost.ConfigureKestrel(
      kestrel => {
        // Uploads raise their own limit (Bento:MaxArchiveBytes).
        kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
      }
    );

    WebApplication app = builder.Build();
    LogConfiguration(app);

    app.Use(LogRequestsAsync);
    app.UseExceptionHandler(
      new ExceptionHandlerOptions {
        ExceptionHandler = HandleErrorAsync
      }
    );
    app.MapGet(
      "/",
      () => Results.Text(
        $"Bento {BentoVersion.S_CURRENT}: an offline container registry.\n"
      )
    );
    app.MapMiscEndpoints();
    app.MapAdminEndpoints();
    app.MapRegistryEndpoints();
    app.MapFallback(
      (HttpContext context, ILoggerFactory logger_factory) =>
        RegistryEndpoints.Unhandled(context, logger_factory)
    );

    await app.RunAsync();
  }

  /// <summary>
  ///   Errors in the registry's shape. A busy or unreachable store is a 503
  ///   that clients (and upload scripts) retry.
  /// </summary>
  private static async Task HandleErrorAsync(HttpContext context) {
    Exception? error = context.Features
                              .Get<Microsoft.AspNetCore.Diagnostics.
                                IExceptionHandlerFeature>()
                              ?.Error;
    bool storage = error is Amazon.Runtime.AmazonServiceException or
                     HttpRequestException or IOException;
    if (storage) {
      context.Response.Headers.RetryAfter = "5";
    }

    IResult result = HttpHelpers.Oci(
      storage
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status500InternalServerError,
      storage ? OciError.C_UNAVAILABLE : "UNKNOWN",
      storage
        ? "the storage is unavailable or busy; please retry"
        : "unknown error"
    );
    await result.ExecuteAsync(context);
  }

  private static void LogConfiguration(WebApplication app) {
    ILogger logger = app.Services
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Bento");
    BentoOptions options = app.Services
                              .GetRequiredService<IOptions<BentoOptions>>()
                              .Value;
    RegistryMap registries = app.Services.GetRequiredService<RegistryMap>();
    logger.LogInformation("Bento {Version}", BentoVersion.S_CURRENT);
    logger.LogInformation(
      "Registries: {Registries}; other host names mean {Default}",
      string.Join(
        ", ",
        registries.Registries.Select(
          r => r.Aliases.Count == 0
                 ? r.Name
                 : $"{r.Name} ({string.Join(", ", r.Aliases)})"
        )
      ),
      registries.DefaultRegistry
    );
    if (options.GetApiKeys().Count == 0) {
      logger.LogWarning(
        "No API key configured: uploads and administration are disabled. " +
        "Set Bento__ApiKey (or Bento__ApiKeys__0, ...) to enable them"
      );
    }
  }

  private static async Task LogRequestsAsync(HttpContext context,
                                             RequestDelegate next) {
    long start = Stopwatch.GetTimestamp();
    await next(context);
    if (context.Request.Path.StartsWithSegments("/health") ||
        !context.RequestServices
                .GetRequiredService<IOptions<BentoOptions>>()
                .Value
                .LogRequests) {
      return;
    }

    context.RequestServices
           .GetRequiredService<ILoggerFactory>()
           .CreateLogger("Bento.Requests")
           .LogInformation(
             "{Method} {Host}{Path}{Query} -> {Status} in {Elapsed:0} ms " +
             "({UserAgent})",
             context.Request.Method,
             context.Request.Host.Value,
             context.Request.Path,
             context.Request.QueryString,
             context.Response.StatusCode,
             Stopwatch.GetElapsedTime(start).TotalMilliseconds,
             context.Request.Headers.UserAgent.ToString()
           );
  }
}