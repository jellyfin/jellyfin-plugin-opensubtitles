using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OpenSubtitles;

/// <summary>
/// Keeps the plugin a well-behaved API client: limits the request rate, backs off on 429 (shared by all requests),
/// retries transient failures a bounded number of times and stops entirely once the plugin version is rejected (426).
/// </summary>
internal sealed class ClientSideRateLimitedHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;

    /// <summary>
    /// Longer backoffs are not waited out in-line: the request fails fast until the backoff has passed.
    /// </summary>
    private static readonly TimeSpan _maxInlineWait = TimeSpan.FromSeconds(10);

    private static readonly RateLimiter _rateLimiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 5,
        Window = TimeSpan.FromSeconds(1),
        // Queue requests instead of failing them, so bursts are smoothed out rather than retried
        QueueLimit = 1000,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    private readonly ApiBackoff _backoff;
    private readonly ILogger<ClientSideRateLimitedHandler> _logger;

    internal ClientSideRateLimitedHandler(ApiBackoff backoff, ILogger<ClientSideRateLimitedHandler> logger)
        : this(
            backoff,
            logger,
            new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8
            })
    {
    }

    internal ClientSideRateLimitedHandler(ApiBackoff backoff, ILogger<ClientSideRateLimitedHandler> logger, HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _backoff = backoff;
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (_backoff.UpgradeRequired)
            {
                return Synthetic(request, HttpStatusCode.UpgradeRequired, null);
            }

            var wait = _backoff.GetRemaining(DateTime.UtcNow);
            if (wait > _maxInlineWait)
            {
                return Synthetic(request, HttpStatusCode.TooManyRequests, wait);
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }

            HttpResponseMessage response;
            using (var lease = await _rateLimiter.AcquireAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                if (!lease.IsAcquired)
                {
                    // Only if the local queue is full
                    return Synthetic(request, HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(1));
                }

                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.TooManyRequests:
                {
                    var reset = response.Headers.TryGetValues("ratelimit-reset", out var values) ? values.FirstOrDefault() : null;
                    var delay = _backoff.OnRateLimited(response.Headers.RetryAfter, reset, DateTime.UtcNow);
                    _logger.LogDebug("Rate limited by OpenSubtitles, backing off for {Delay}", delay);

                    if (attempt < MaxAttempts && delay <= _maxInlineWait)
                    {
                        response.Dispose();
                        continue;
                    }

                    return response;
                }

                case HttpStatusCode.BadGateway when attempt < MaxAttempts:
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;

                case HttpStatusCode.UpgradeRequired:
                    if (_backoff.OnUpgradeRequired())
                    {
                        _logger.LogError("OpenSubtitles no longer accepts this version of the Open Subtitles plugin (426 Upgrade Required). Please update the plugin from the Jellyfin plugin catalog. No further requests will be made until then");
                    }

                    return response;

                default:
                    _backoff.OnSuccess();
                    return response;
            }
        }
    }

    private static HttpResponseMessage Synthetic(HttpRequestMessage request, HttpStatusCode code, TimeSpan? retryAfter)
    {
        var response = new HttpResponseMessage(code) { RequestMessage = request };
        if (retryAfter is { } wait)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds)));
            response.Headers.Add("x-reason", string.Format(CultureInfo.InvariantCulture, "Rate limited by OpenSubtitles, backing off for {0:F0} more seconds", wait.TotalSeconds));
        }
        else if (code == HttpStatusCode.UpgradeRequired)
        {
            response.Headers.Add("x-reason", "This plugin version is no longer accepted by OpenSubtitles, please update the plugin");
        }

        return response;
    }
}
