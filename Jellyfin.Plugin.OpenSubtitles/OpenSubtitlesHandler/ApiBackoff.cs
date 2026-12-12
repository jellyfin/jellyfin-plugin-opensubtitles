using System;
using System.Globalization;
using System.Net.Http.Headers;
using System.Threading;

namespace Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler;

/// <summary>
/// Tracks how the OpenSubtitles API wants to be treated by this server: how long to back off after a 429,
/// and whether this plugin version is still accepted at all (426).
/// Registered as a singleton so the state outlives the HTTP handlers, which are recycled by the HTTP client factory.
/// </summary>
public sealed class ApiBackoff
{
    private static readonly TimeSpan _maxBackoff = TimeSpan.FromMinutes(15);

    private readonly Lock _lock = new ();
    private DateTime _blockedUntil = DateTime.MinValue;
    private int _consecutiveRateLimits;

    /// <summary>
    /// Gets a value indicating whether the API rejected this plugin version (HTTP 426 Upgrade Required).
    /// </summary>
    public bool UpgradeRequired { get; private set; }

    /// <summary>
    /// Gets the time to wait before the next request may be sent.
    /// </summary>
    /// <param name="now">The current time (UTC).</param>
    /// <returns>The remaining backoff, zero or negative if requests are allowed.</returns>
    public TimeSpan GetRemaining(DateTime now)
    {
        lock (_lock)
        {
            return _blockedUntil - now;
        }
    }

    /// <summary>
    /// Records a 429 response and extends the backoff accordingly.
    /// </summary>
    /// <param name="retryAfter">The Retry-After header, if any.</param>
    /// <param name="rateLimitReset">The ratelimit-reset header (seconds), if any.</param>
    /// <param name="now">The current time (UTC).</param>
    /// <returns>The time to wait before the next request may be sent.</returns>
    public TimeSpan OnRateLimited(RetryConditionHeaderValue? retryAfter, string? rateLimitReset, DateTime now)
    {
        lock (_lock)
        {
            _consecutiveRateLimits++;
            var until = now + GetDelay(retryAfter, rateLimitReset, _consecutiveRateLimits, now);
            if (until > _blockedUntil)
            {
                _blockedUntil = until;
            }

            return _blockedUntil - now;
        }
    }

    /// <summary>
    /// Records a response that wasn't rate limited, resetting the exponential backoff.
    /// </summary>
    public void OnSuccess()
    {
        lock (_lock)
        {
            _consecutiveRateLimits = 0;
        }
    }

    /// <summary>
    /// Records that the API rejected this plugin version.
    /// </summary>
    /// <returns><c>true</c> if this is the first time, <c>false</c> if it was already known.</returns>
    public bool OnUpgradeRequired()
    {
        lock (_lock)
        {
            var first = !UpgradeRequired;
            UpgradeRequired = true;
            return first;
        }
    }

    /// <summary>
    /// Determines how long to wait after a 429 response: the server's hint if there is one, else exponential backoff.
    /// </summary>
    /// <param name="retryAfter">The Retry-After header, if any.</param>
    /// <param name="rateLimitReset">The ratelimit-reset header (seconds), if any.</param>
    /// <param name="consecutiveRateLimits">How many 429 responses were received in a row, including this one.</param>
    /// <param name="now">The current time (UTC).</param>
    /// <returns>The time to wait, capped at 15 minutes.</returns>
    public static TimeSpan GetDelay(RetryConditionHeaderValue? retryAfter, string? rateLimitReset, int consecutiveRateLimits, DateTime now)
    {
        TimeSpan? delay = retryAfter?.Delta ?? (retryAfter?.Date - now);

        if (delay is null
            && double.TryParse(rateLimitReset, NumberStyles.Float, CultureInfo.InvariantCulture, out var resetSeconds))
        {
            delay = TimeSpan.FromSeconds(resetSeconds);
        }

        if (delay is null || delay <= TimeSpan.Zero)
        {
            // 1s, 2s, 4s, ...
            delay = TimeSpan.FromSeconds(Math.Pow(2, Math.Clamp(consecutiveRateLimits - 1, 0, 20)));
        }

        return delay.Value > _maxBackoff ? _maxBackoff : delay.Value;
    }
}
