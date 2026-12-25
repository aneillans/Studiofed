using System.Net;

namespace Studiofed.Web.Services;

/// <summary>When a delivery that failed is tried again, and when it's given up on. Both are Mastodon's rules.</summary>
public static class DeliveryRetries
{
    /// <summary>A delivery that has failed this often is given up on, after two to three days.</summary>
    public const int MaxAttempts = 16;

    /// <summary>
    /// How long to wait after this many failures: seconds at first, half a day by the end. Up to half as long again is
    /// added at random, so what was queued during an outage doesn't all come back at once.
    /// </summary>
    public static TimeSpan DelayAfter(int failures)
    {
        var backoff = Math.Pow(Math.Clamp(failures, 1, MaxAttempts), 4);
        return TimeSpan.FromSeconds(backoff + 15 + (Random.Shared.NextDouble() * backoff / 2));
    }

    /// <summary>
    /// Whether an inbox's answer won't change by asking again: a 4xx or 501. Not a 401 (it may not have been able to
    /// fetch our key), 408 or 429.
    /// </summary>
    public static bool IsPermanent(HttpStatusCode status)
        => status == HttpStatusCode.NotImplemented
            || ((int)status is >= 400 and < 500
                && status is not (HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests));
}
