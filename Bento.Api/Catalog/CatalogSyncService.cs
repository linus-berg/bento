using Microsoft.Extensions.Options;
using Bento.Api.Configuration;
using Bento.Api.Repositories;
using Polly;
using Polly.Retry;

namespace Bento.Api.Catalog;

/// <summary>Loads the catalog at startup, then keeps it in sync.</summary>
public sealed class CatalogSyncService(
  CatalogSynchronizer synchronizer,
  RepositoryCommitter committer,
  IOptions<BentoOptions> options,
  ILogger<CatalogSyncService> logger
)
  : BackgroundService {
  private static readonly TimeSpan S_RECOVERY_INTERVAL_ =
    TimeSpan.FromSeconds(30);

  protected override async Task ExecuteAsync(CancellationToken stopping) {
    // Keep serving what works without the catalog and retry until S3 is
    // reachable (it may simply not be up yet).
    ResiliencePipeline startup = new ResiliencePipelineBuilder()
                                 .AddRetry(
                                   new RetryStrategyOptions {
                                     ShouldHandle = new PredicateBuilder()
                                       .Handle<Exception>(
                                         _ => !stopping.IsCancellationRequested
                                       ),
                                     MaxRetryAttempts = int.MaxValue,
                                     BackoffType = DelayBackoffType.Exponential,
                                     UseJitter = true,
                                     Delay = TimeSpan.FromSeconds(2),
                                     MaxDelay = TimeSpan.FromSeconds(30),
                                     OnRetry = args => {
                                       logger.LogError(
                                         args.Outcome.Exception,
                                         "Could not load the catalog; " +
                                         "retrying in {Delay}",
                                         args.RetryDelay
                                       );
                                       return ValueTask.CompletedTask;
                                     }
                                   }
                                 )
                                 .Build();
    try {
      await startup.ExecuteAsync(
        async token => await synchronizer.InitializeAsync(token),
        stopping
      );
    } catch (OperationCanceledException) when (
      stopping.IsCancellationRequested) {
      return;
    }

    SyncOptions sync = options.Value.Sync;
    if (sync.PollIntervalSeconds <= 0) {
      return;
    }

    TimeSpan poll = TimeSpan.FromSeconds(sync.PollIntervalSeconds);
    TimeSpan recheck =
      TimeSpan.FromMinutes(Math.Max(0.1, sync.RecheckIntervalMinutes));
    DateTimeOffset next_recheck = DateTimeOffset.UtcNow + recheck;
    DateTimeOffset next_recovery = DateTimeOffset.UtcNow + S_RECOVERY_INTERVAL_;
    while (!stopping.IsCancellationRequested) {
      try {
        await Task.Delay(poll, stopping);
        await synchronizer.PollAsync(stopping);
        committer.PruneIdleQueues();
        if (DateTimeOffset.UtcNow >= next_recheck) {
          next_recheck = DateTimeOffset.UtcNow + recheck;
          synchronizer.RecheckWaiting();
        }

        if (DateTimeOffset.UtcNow >= next_recovery) {
          next_recovery = DateTimeOffset.UtcNow + S_RECOVERY_INTERVAL_;
          await synchronizer.RecoverPendingAsync(stopping);
        }

        await synchronizer.MaybeWriteSnapshotAsync(stopping);
      } catch (OperationCanceledException) when (stopping
                                                   .IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        logger.LogWarning(ex, "Catalog synchronization failed; will retry");
      }
    }
  }

  public override async Task StopAsync(CancellationToken ct) {
    await base.StopAsync(ct);
    // Commit what was acknowledged but is still queued.
    await committer.DrainAsync(TimeSpan.FromSeconds(20));
  }
}