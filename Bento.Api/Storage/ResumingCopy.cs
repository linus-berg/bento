using System.Buffers;

namespace Bento.Api.Storage;

/// <summary>
///   Copies an object, or a range of it, to a stream. When the store ends a
///   response early (a dropped connection, a restarted node), the rest is
///   asked for again from where it stopped, so one broken connection to the
///   store does not cost a client its 20 GB layer download.
/// </summary>
public static class ResumingCopy {
  private const int C_BUFFER_ = 256 * 1024;

  /// <summary>Attempts in a row that bring no data before giving up.</summary>
  private const int C_ATTEMPTS_ = 5;

  /// <summary>
  ///   Copies <paramref name="length" /> bytes, starting with
  ///   <paramref name="first" /> (opened at <paramref name="offset" />, and
  ///   owned by the caller). Throws an <see cref="IOException" /> when the
  ///   store keeps failing or the object changed size.
  /// </summary>
  public static async Task CopyAsync(IObjectStore store, string key,
                                     long offset, long length,
                                     ObjectReadStream first,
                                     Stream destination, ILogger logger,
                                     CancellationToken ct) {
    byte[] buffer = ArrayPool<byte>.Shared.Rent(C_BUFFER_);
    ObjectReadStream current = first;
    long done = 0;
    int failures = 0;
    try {
      while (done < length) {
        Exception? error = null;
        int read;
        try {
          read = await current.Stream.ReadAsync(
                   buffer.AsMemory(
                     0,
                     (int)Math.Min(buffer.Length, length - done)
                   ),
                   ct
                 );
        } catch (Exception e) when (e is IOException or HttpRequestException &&
                                    !ct.IsCancellationRequested) {
          read = 0;
          error = e;
        }

        if (read > 0) {
          await destination.WriteAsync(buffer.AsMemory(0, read), ct);
          done += read;
          failures = 0;
          continue;
        }

        failures++;
        if (failures > C_ATTEMPTS_) {
          throw new IOException(
            $"Reading '{key}' failed {C_ATTEMPTS_} times in a row at " +
            $"{offset + done} of {first.TotalSize} bytes",
            error
          );
        }

        logger.LogWarning(
          "Reading {Key} stopped at {Position} of {Size} bytes ({Error}); " +
          "asking for the rest again",
          key,
          offset + done,
          first.TotalSize,
          error?.Message ?? "the response ended early"
        );
        await Task.Delay(TimeSpan.FromMilliseconds(200 * failures), ct);
        if (current != first) {
          await current.DisposeAsync();
        }

        current = first;
        ObjectReadStream? next = await store.OpenReadAsync(
                                   key,
                                   offset + done,
                                   length - done,
                                   ct
                                 );
        if (next == null || next.TotalSize != first.TotalSize) {
          if (next != null) {
            await next.DisposeAsync();
          }

          throw new IOException(
            $"'{key}' disappeared or changed while it was being read"
          );
        }

        current = next;
      }
    } finally {
      if (current != first) {
        await current.DisposeAsync();
      }

      ArrayPool<byte>.Shared.Return(buffer);
    }
  }
}