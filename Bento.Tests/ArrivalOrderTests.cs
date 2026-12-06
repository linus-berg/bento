using System.Text.Json;
using Bento.Api.Oci;

namespace Bento.Tests;

/// <summary>
///   Whatever order archives arrive in, and however often, the registry
///   ends up the same.
/// </summary>
public sealed class ArrivalOrderTests {
  private static readonly DateTimeOffset S_T0_ = new(
    2026,
    1,
    1,
    0,
    0,
    0,
    TimeSpan.Zero
  );

  /// <summary>
  ///   A tag exported four times (moving forward, then back to the first
  ///   digest), two exports with the same time, an export without export
  ///   time (ordered by its config), images sharing a base layer, a partial
  ///   index and the archive that completes it.
  /// </summary>
  private static List<byte[]> Archives() {
    TestBlob shared = new(
      MediaTypes.C_OCI_LAYER_GZIP,
      TestArchives.Random("base", 100_000)
    );
    TestManifest a = TestArchives.MultiPlatform("nginx-a", shared: [shared]);
    TestManifest b = TestArchives.MultiPlatform("nginx-b", shared: [shared]);
    TestManifest c = TestArchives.MultiPlatform("nginx-c", shared: [shared]);
    TestManifest tie_1 = TestArchives.Image("tie-1");
    TestManifest tie_2 = TestArchives.Image("tie-2");
    TestManifest old = TestArchives.Image("old", created: S_T0_.AddDays(1));
    TestManifest newer = TestArchives.Image("newer", created: S_T0_.AddDays(2));
    TestManifest partial = TestArchives.MultiPlatform("partial");
    return [
      TestArchives.Oci(a, "docker.io/library/nginx:latest", S_T0_.AddDays(1)),
      TestArchives.Oci(b, "docker.io/library/nginx:latest", S_T0_.AddDays(2)),
      TestArchives.Oci(c, "docker.io/library/nginx:latest", S_T0_.AddDays(3)),
      // Rolled back upstream.
      TestArchives.Oci(a, "docker.io/library/nginx:latest", S_T0_.AddDays(4)),
      TestArchives.Oci(b, "docker.io/library/nginx:1.27", S_T0_.AddDays(2)),
      TestArchives.Oci(tie_1, "ghcr.io/org/tie:1", S_T0_.AddDays(5)),
      TestArchives.Oci(tie_2, "ghcr.io/org/tie:1", S_T0_.AddDays(5)),
      TestArchives.Oci(old, "quay.io/org/app:main"),
      TestArchives.Oci(newer, "quay.io/org/app:main"),
      TestArchives.Oci(
        partial,
        "docker.io/library/partial:1",
        S_T0_,
        omit: partial.Children[1].All().Select(x => x.Digest)
      ),
      TestArchives.Oci(
        partial,
        "docker.io/library/partial:1",
        S_T0_.AddDays(1)
      ),
      // A duplicate.
      TestArchives.Oci(c, "docker.io/library/nginx:latest", S_T0_.AddDays(3))
    ];
  }

  [Fact]
  public async Task ShuffledSequentialUploadsGiveTheSameRegistry() {
    List<byte[]> archives = Archives();
    string? expected = null;
    for (int seed = 0; seed < 8; seed++) {
      await using BentoFactory factory = new();
      await factory.StartAsync();
      foreach (byte[] archive in Shuffle(archives, seed)) {
        await factory.UploadOkAsync(archive);
      }

      string state = await StateAsync(factory);
      expected ??= state;
      Assert.Equal(expected, state);
    }

    // The rules: the newest export wins (also when it moves back), ties go to
    // the larger digest, and the config's time orders exports without one.
    using JsonDocument document = JsonDocument.Parse(expected!.Split('\n')[0]);
    JsonElement tags =
      document.RootElement.GetProperty("docker.io/library/nginx");
    Assert.Equal(
      TestArchives.MultiPlatform("nginx-a", shared: [Shared()])
                  .Digest.ToString(),
      tags.GetProperty("latest").GetString()
    );
    string tie = document.RootElement.GetProperty("ghcr.io/org/tie")
                         .GetProperty("1")
                         .GetString()!;
    Assert.Equal(
      new[] {
          TestArchives.Image("tie-1").Digest,
          TestArchives.Image("tie-2").Digest
        }.Max()
         .ToString(),
      tie
    );
    Assert.Equal(
      TestArchives.Image("newer", created: S_T0_.AddDays(2)).Digest.ToString(),
      document.RootElement.GetProperty("quay.io/org/app")
              .GetProperty("main")
              .GetString()
    );
  }

  [Fact]
  public async Task ParallelUploadsThroughTwoInstancesGiveTheSameRegistry() {
    List<byte[]> archives = Archives();
    string expected;
    await using (BentoFactory reference = new()) {
      await reference.StartAsync();
      foreach (byte[] archive in archives) {
        await reference.UploadOkAsync(archive);
      }

      expected = await StateAsync(reference);
    }

    for (int seed = 0; seed < 4; seed++) {
      InMemoryObjectStore store = new() {
        WriteDelay = TimeSpan.FromMilliseconds(2)
      };
      await using BentoFactory one = new(store);
      await using BentoFactory two = new(store);
      await one.StartAsync();
      await two.StartAsync();
      List<byte[]> order = Shuffle(archives, 100 + seed);
      await Parallel.ForEachAsync(
        order.Select((archive, i) => (archive, i)),
        new ParallelOptions {
          MaxDegreeOfParallelism = 6
        },
        async (item, _) => {
          BentoFactory instance = item.i % 2 == 0 ? one : two;
          await instance.UploadOkAsync(item.archive);
        }
      );

      // Repositories that waited for content another upload brought.
      await one.Synchronizer.PollAsync(CancellationToken.None);
      await two.Synchronizer.PollAsync(CancellationToken.None);
      one.Synchronizer.RecheckWaiting();
      two.Synchronizer.RecheckWaiting();
      await one.Committer.DrainAsync(TimeSpan.FromSeconds(10));
      await two.Committer.DrainAsync(TimeSpan.FromSeconds(10));
      await one.Synchronizer.PollAsync(CancellationToken.None);
      await two.Synchronizer.PollAsync(CancellationToken.None);

      Assert.Equal(expected, await StateAsync(one));
      Assert.Equal(expected, await StateAsync(two));
    }
  }

  private static TestBlob Shared() {
    return new TestBlob(
      MediaTypes.C_OCI_LAYER_GZIP,
      TestArchives.Random("base", 100_000)
    );
  }

  private static List<byte[]> Shuffle(List<byte[]> archives, int seed) {
    Random random = new(seed);
    return archives.OrderBy(_ => random.Next()).ToList();
  }

  /// <summary>
  ///   Every repository's tags (from the registry API) and its history
  ///   without arrival times, as one comparable text.
  /// </summary>
  private static async Task<string> StateAsync(BentoFactory factory) {
    SortedDictionary<string, SortedDictionary<string, string>> tags = new(
      StringComparer.Ordinal
    );
    List<string> history = [];
    JsonElement catalog =
      await factory.JsonAsync("bento.internal", "/v2/_catalog");
    foreach (JsonElement item in catalog.GetProperty("repositories")
                                        .EnumerateArray()) {
      string name = item.GetString()!;
      SortedDictionary<string, string> map = new(StringComparer.Ordinal);
      JsonElement list = await factory.JsonAsync(
                           "bento.internal",
                           $"/v2/{name}/tags/list"
                         );
      foreach (JsonElement tag in list.GetProperty("tags").EnumerateArray()) {
        map[tag.GetString()!] = (await factory.TagAsync(
                                   "bento.internal",
                                   name,
                                   tag.GetString()!
                                 ))!;
      }

      tags[name] = map;
      using HttpResponseMessage response = await factory.AdminAsync(
                                             HttpMethod.Get,
                                             $"/bento/v1/repositories/{name}"
                                           );
      JsonElement repository = JsonDocument
                               .Parse(
                                 await response.Content.ReadAsStringAsync()
                               )
                               .RootElement;
      foreach (JsonElement tag in repository.GetProperty("tags")
                                            .EnumerateArray()) {
        foreach (JsonElement entry in tag.GetProperty("history")
                                         .EnumerateArray()) {
          history.Add(
            $"{name}:{Text(tag, "tag")} {Text(entry, "digest")} " +
            $"{Text(entry, "first_exported")} {Text(entry, "last_exported")}"
          );
        }
      }

      foreach (JsonElement manifest in repository.GetProperty("manifests")
                                                 .EnumerateArray()) {
        history.Add(
          $"{name} {manifest.GetProperty("digest").GetString()} " +
          $"usable={manifest.GetProperty("usable").GetBoolean()} " +
          $"missing={Count(manifest, "missing")}"
        );
      }
    }

    history.Sort(StringComparer.Ordinal);
    return JsonSerializer.Serialize(tags) + "\n" + string.Join("\n", history);
  }

  private static string Text(JsonElement element, string name) {
    return element.TryGetProperty(name, out JsonElement value)
             ? value.GetString() ?? ""
             : "-";
  }

  private static int Count(JsonElement element, string name) {
    return element.TryGetProperty(name, out JsonElement value)
             ? value.GetArrayLength()
             : 0;
  }
}