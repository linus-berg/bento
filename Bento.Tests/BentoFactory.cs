using System.Net.Http.Headers;
using System.Text.Json;
using Bento.Api;
using Bento.Api.Catalog;
using Bento.Api.Maintenance;
using Bento.Api.Repositories;
using Bento.Api.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Bento.Tests;

/// <summary>
///   Runs Bento in-process on an <see cref="InMemoryObjectStore" />. Several
///   factories sharing one store behave like several instances.
/// </summary>
public sealed class BentoFactory : WebApplicationFactory<Program> {
  public const string C_API_KEY = "test-api-key";

  /// <summary>What Docker, containerd and Podman send.</summary>
  public const string C_ACCEPT_ALL =
    "application/vnd.oci.image.index.v1+json, " +
    "application/vnd.docker.distribution.manifest.list.v2+json, " +
    "application/vnd.oci.image.manifest.v1+json, " +
    "application/vnd.docker.distribution.manifest.v2+json";

  private readonly Dictionary<string, string?> settings_ = new();

  static BentoFactory() {
    // Every host would watch appsettings.json; many test hosts at once run
    // out of inotify instances.
    Environment.SetEnvironmentVariable(
      "DOTNET_hostBuilder__reloadConfigOnChange",
      "false"
    );
  }

  public BentoFactory(InMemoryObjectStore? store = null) {
    Store = store ?? new InMemoryObjectStore();
  }

  public InMemoryObjectStore Store { get; }

  public RegistryCatalog Catalog =>
    Services.GetRequiredService<RegistryCatalog>();

  public CatalogSynchronizer Synchronizer =>
    Services.GetRequiredService<CatalogSynchronizer>();

  public RepositoryCommitter Committer =>
    Services.GetRequiredService<RepositoryCommitter>();

  public GarbageCollector Gc => Services.GetRequiredService<GarbageCollector>();

  public BentoFactory WithSetting(string key, string? value) {
    settings_[key] = value;
    return this;
  }

  protected override void ConfigureWebHost(IWebHostBuilder builder) {
    builder.UseEnvironment("Testing");
    builder.UseSetting("Bento:ApiKey", C_API_KEY);
    builder.UseSetting("Bento:LogRequests", "false");
    // Tests drive synchronization explicitly.
    builder.UseSetting("Bento:Sync:PollIntervalSeconds", "0");
    builder.UseSetting("Bento:Ingest:BusyWindowMilliseconds", "0");
    foreach (KeyValuePair<string, string?> setting in settings_) {
      builder.UseSetting(setting.Key, setting.Value);
    }

    builder.ConfigureTestServices(
      services => { services.AddSingleton<IObjectStore>(Store); }
    );
  }

  /// <summary>
  ///   Starts the server and waits until the catalog is loaded.
  /// </summary>
  public async Task<BentoFactory> StartAsync() {
    _ = Server;
    await Catalog.WhenReady.WaitAsync(TimeSpan.FromSeconds(30));
    return this;
  }

  public HttpClient Client() {
    return CreateClient(
      new WebApplicationFactoryClientOptions {
        BaseAddress = new Uri("http://localhost/"),
        AllowAutoRedirect = false
      }
    );
  }

  public async Task<HttpResponseMessage> UploadAsync(byte[] archive,
    string? query = null,
    string? api_key = C_API_KEY) {
    using HttpClient client = Client();
    ByteArrayContent content = new(archive);
    content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
    using HttpRequestMessage request = new(
      HttpMethod.Put,
      "/bento/v1/archives" + (query == null ? "" : "?" + query)
    ) {
      Content = content
    };
    if (api_key != null) {
      request.Headers.Authorization =
        new AuthenticationHeaderValue("Bearer", api_key);
    }

    return await client.SendAsync(request);
  }

  public async Task<JsonElement> UploadOkAsync(byte[] archive,
                                               string? query = null) {
    using HttpResponseMessage response = await UploadAsync(archive, query);
    string body = await response.Content.ReadAsStringAsync();
    Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
    return JsonDocument.Parse(body).RootElement.Clone();
  }

  /// <summary>
  ///   A registry request as a client of one registry sends it.
  /// </summary>
  public async Task<HttpResponseMessage> SendAsync(HttpMethod method,
                                                   string host, string path,
                                                   string? accept =
                                                     C_ACCEPT_ALL,
                                                   Action<HttpRequestMessage>?
                                                     setup = null) {
    using HttpClient client = Client();
    using HttpRequestMessage request = new(method, path);
    request.Headers.Host = host;
    if (accept != null) {
      request.Headers.TryAddWithoutValidation("Accept", accept);
    }

    setup?.Invoke(request);
    return await client.SendAsync(request);
  }

  public Task<HttpResponseMessage> GetAsync(string host, string path,
                                            string? accept = C_ACCEPT_ALL) {
    return SendAsync(HttpMethod.Get, host, path, accept);
  }

  public async Task<HttpResponseMessage> AdminAsync(HttpMethod method,
                                                    string path,
                                                    HttpContent? content =
                                                      null) {
    using HttpClient client = Client();
    using HttpRequestMessage request = new(method, path) {
      Content = content
    };
    request.Headers.Authorization =
      new AuthenticationHeaderValue("Bearer", C_API_KEY);
    return await client.SendAsync(request);
  }

  public async Task<JsonElement> JsonAsync(string host, string path) {
    using HttpResponseMessage response = await GetAsync(host, path);
    string body = await response.Content.ReadAsStringAsync();
    Assert.True(
      response.IsSuccessStatusCode,
      $"GET {path}: {response.StatusCode} {body}"
    );
    return JsonDocument.Parse(body).RootElement.Clone();
  }

  /// <summary>The digest a tag resolves to, or null.</summary>
  public async Task<string?> TagAsync(string host, string repository,
                                      string tag) {
    using HttpResponseMessage response = await SendAsync(
                                           HttpMethod.Head,
                                           host,
                                           $"/v2/{repository}/manifests/{tag}"
                                         );
    return response.IsSuccessStatusCode
             ? response.Headers.GetValues("Docker-Content-Digest").First()
             : null;
  }
}