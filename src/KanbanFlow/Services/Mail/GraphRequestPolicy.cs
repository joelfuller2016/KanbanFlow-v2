using System.Net;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// One policy per Microsoft 365 sync (KF-43), in the manner of <see cref="GmailRequestPolicy"/>: pace
/// the Graph calls and retry Graph's temporary limits. A 429 or 503 waits as long as Graph's
/// Retry-After asks (up to <c>maxRetryAfter</c>); other 5xx answers, network errors and timeouts back off.
/// </summary>
public sealed class GraphRequestPolicy(TimeSpan? interval = null, TimeSpan? retryBase = null, int maxRetries = 6, TimeSpan? maxRetryAfter = null)
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMilliseconds(100);
    private readonly TimeSpan _retryBase = retryBase ?? TimeSpan.FromSeconds(1);
    private readonly TimeSpan _maxRetryAfter = maxRetryAfter ?? TimeSpan.FromMinutes(2);
    private DateTime _nextRequestUtc;

    public async Task<T> ExecuteAsync<T>(Func<Task<T>> request, Action<TimeSpan>? waiting, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var delay = _nextRequestUtc - DateTime.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            _nextRequestUtc = DateTime.UtcNow + _interval;
            try
            {
                return await request();
            }
            catch (Exception ex) when (attempt < maxRetries && IsRetryable(ex, ct))
            {
                var wait = ex is GraphApiException { RetryAfter: TimeSpan asked }
                    ? (asked > _maxRetryAfter ? _maxRetryAfter : asked)
                    : TimeSpan.FromMilliseconds(Math.Min(32000, _retryBase.TotalMilliseconds * Math.Pow(2, attempt))
                        + Random.Shared.Next((int)Math.Max(1, _retryBase.TotalMilliseconds)));
                waiting?.Invoke(wait);
                await Task.Delay(wait, ct);
            }
        }
    }

    public static bool IsRetryable(Exception error, CancellationToken ct = default)
    {
        if (error is HttpRequestException) return true;
        // HttpClient reports its own timeout as a cancellation the caller did not ask for.
        if (error is TaskCanceledException && !ct.IsCancellationRequested) return true;
        if (error is not GraphApiException graph) return false;
        return graph.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
    }
}
