using Microsoft.Extensions.Logging;

namespace Dashboard.Application.Services;

/// <summary>
/// Executes asynchronous synchronization operations with configurable retry attempts
/// for platform-classified transient failures.
/// </summary>
public static class SyncRetryHelper
{
    public static async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<Exception, bool> isTransientFailure,
        string accountIdentifier,
        string operationName,
        PlatformSyncPolicy? policy = null,
        ILogger? logger = null,
        int? maxAttempts = null,
        TimeSpan? baseDelay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(isTransientFailure);

        var effectivePolicy = policy ?? PlatformSyncPolicy.Default;
        var effectiveMaxAttempts = maxAttempts ?? effectivePolicy.MaxRetryAttempts;
        var effectiveBaseDelay = baseDelay ?? effectivePolicy.RetryBaseDelay;

        if (effectiveMaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Max retry attempts must be at least 1.");

        int attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempt++;
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception ex) when (attempt < effectiveMaxAttempts && isTransientFailure(ex))
            {
                var delay = TimeSpan.FromMilliseconds(effectiveBaseDelay.TotalMilliseconds * attempt);
                logger?.LogWarning(
                    "Transient failure on {Operation} for account {AccountIdentifier} (attempt {Attempt}/{MaxAttempts}, {ExceptionType}). Retrying in {DelayMs}ms.",
                    operationName,
                    accountIdentifier,
                    attempt,
                    effectiveMaxAttempts,
                    ex.GetType().Name,
                    (long)delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
        }
    }
}
