using System.Net;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// One policy per account sync (KF-37, from job-email-tracker's GmailRequestPolicy): pace the calls
/// and retry Gmail's temporary limits (429, 5xx, and 403 rate or quota reasons) with backoff.
/// </summary>
public sealed class GmailRequestPolicy(TimeSpan? interval = null, TimeSpan? retryBase = null, int maxRetries = 8)
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMilliseconds(100);
    private readonly TimeSpan _retryBase = retryBase ?? TimeSpan.FromSeconds(1);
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
            catch (Exception ex) when (attempt < maxRetries && IsRetryable(ex))
            {
                var backoff = TimeSpan.FromMilliseconds(Math.Min(32000, _retryBase.TotalMilliseconds * Math.Pow(2, attempt))
                    + Random.Shared.Next((int)Math.Max(1, _retryBase.TotalMilliseconds)));
                waiting?.Invoke(backoff);
                await Task.Delay(backoff, ct);
            }
        }
    }

    public static bool IsRetryable(Exception error)
    {
        if (error is HttpRequestException) return true;
        if (error is not GmailApiException gmail) return false;
        var status = (int)gmail.StatusCode;
        if (status == 429 || status >= 500) return true;
        return gmail.StatusCode == HttpStatusCode.Forbidden
            && gmail.Reason is "rateLimitExceeded" or "userRateLimitExceeded" or "quotaExceeded" or "RESOURCE_EXHAUSTED";
    }
}
