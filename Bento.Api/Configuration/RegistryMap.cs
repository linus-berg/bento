using Bento.Api.Oci;
using Microsoft.Extensions.Options;

namespace Bento.Api.Configuration;

/// <summary>
///   Which registry a host name means. One Bento answers for every
///   impersonated registry; each has its own namespace of repositories.
/// </summary>
public sealed class RegistryMap {
  /// <summary>Registries served when none are configured.</summary>
  public static readonly IReadOnlyList<RegistryOptions> S_DEFAULTS = [
    new() {
      Name = "docker.io",
      Aliases = ["registry-1.docker.io", "index.docker.io", "auth.docker.io"],
      Accept = AcceptHandling.STORED
    },
    new() {
      Name = "ghcr.io"
    },
    new() {
      Name = "quay.io"
    },
    new() {
      Name = "gcr.io"
    },
    new() {
      Name = "registry.k8s.io"
    },
    new() {
      Name = "mcr.microsoft.com"
    },
    new() {
      Name = "public.ecr.aws"
    },
    new() {
      Name = "nvcr.io"
    }
  ];

  private readonly Dictionary<string, RegistryOptions> by_host_ =
    new(StringComparer.Ordinal);

  public RegistryMap(IOptions<BentoOptions> options) {
    IReadOnlyList<RegistryOptions> registries =
      options.Value.Registries.Count > 0
        ? options.Value.Registries
        : S_DEFAULTS;
    foreach (RegistryOptions registry in registries) {
      string name = registry.Name.Trim().ToLowerInvariant();
      if (!RepositoryName.IsValidRegistry(name)) {
        throw new InvalidOperationException(
          $"Bento:Registries: '{registry.Name}' is not a valid registry name."
        );
      }

      RegistryOptions normalised = new() {
        Name = name,
        Aliases = registry.Aliases.Select(a => a.Trim().ToLowerInvariant())
                          .ToList(),
        Accept = registry.Accept
      };
      Registries.Add(normalised);
      by_host_[name] = normalised;
      foreach (string alias in normalised.Aliases) {
        by_host_[alias] = normalised;
      }
    }

    DefaultRegistry = Canonical(
      options.Value.DefaultRegistry.Trim().ToLowerInvariant()
    );
  }

  public List<RegistryOptions> Registries { get; } = [];

  public string DefaultRegistry { get; }


  /// <summary>The registry a host means, or <c>null</c>.</summary>
  public RegistryOptions? FindHost(string host) {
    string lower = host.ToLowerInvariant();
    return by_host_.GetValueOrDefault(lower) ??
           by_host_.GetValueOrDefault(StripPort(lower));
  }

  /// <summary>A registry's canonical name (aliases resolved).</summary>
  public string Canonical(string registry) {
    return by_host_.TryGetValue(registry, out RegistryOptions? found)
             ? found.Name
             : registry;
  }

  public bool IsServed(string registry) {
    return by_host_.ContainsKey(registry);
  }

  public AcceptHandling AcceptFor(string registry) {
    return by_host_.TryGetValue(registry, out RegistryOptions? found)
             ? found.Accept
             : AcceptHandling.NEGOTIATE;
  }

  /// <summary>
  ///   The repository a request means: the registry of its host and the
  ///   name as sent; or, for other hosts (Bento's own name), the registry
  ///   the name starts with (<c>ghcr.io/org/app</c>), else the default
  ///   registry (like a Docker Hub mirror).
  /// </summary>
  public RepositoryName? Resolve(string host, string name) {
    RegistryOptions? registry = FindHost(host);
    if (registry != null) {
      return RepositoryName.TryCreate(
               registry.Name,
               Normalise(registry.Name, name),
               out RepositoryName? named
             )
               ? named
               : null;
    }

    int slash = name.IndexOf('/');
    if (slash > 0) {
      string first = name[..slash];
      if (first.Contains('.') || first.Contains(':') || first == "localhost") {
        string canonical = Canonical(first);
        return RepositoryName.TryCreate(
                 canonical,
                 Normalise(canonical, name[(slash + 1)..]),
                 out RepositoryName? prefixed
               )
                 ? prefixed
                 : null;
      }
    }

    return RepositoryName.TryCreate(
             DefaultRegistry,
             Normalise(DefaultRegistry, name),
             out RepositoryName? fallback
           )
             ? fallback
             : null;
  }

  /// <summary>
  ///   Docker Hub's single component names are <c>library/</c>.
  /// </summary>
  private static string Normalise(string registry, string name) {
    return registry == ImageReference.C_DOCKER_HUB && !name.Contains('/')
             ? "library/" + name
             : name;
  }

  private static string StripPort(string host) {
    if (host.StartsWith('[')) {
      return host;
    }

    int colon = host.LastIndexOf(':');
    return colon > 0 ? host[..colon] : host;
  }
}