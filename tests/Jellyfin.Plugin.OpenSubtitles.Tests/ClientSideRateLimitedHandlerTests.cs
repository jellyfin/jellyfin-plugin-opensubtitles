using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OpenSubtitles.Tests;

public class ClientSideRateLimitedHandlerTests
{
    [Fact]
    public async Task ShortRetryAfter_IsWaitedOutAndRetried()
    {
        var inner = new FakeHandler(Respond(HttpStatusCode.TooManyRequests, TimeSpan.Zero), Respond(HttpStatusCode.OK));
        using var client = CreateClient(new ApiBackoff(), inner);

        using var response = await client.GetAsync(new Uri("https://example.org/"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task LongRetryAfter_FailsFastWithoutSendingFurtherRequests()
    {
        var backoff = new ApiBackoff();
        var inner = new FakeHandler(Respond(HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(5)));
        using var client = CreateClient(backoff, inner);

        using var first = await client.GetAsync(new Uri("https://example.org/"));
        using var second = await client.GetAsync(new Uri("https://example.org/"));

        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(1, inner.Calls);
        Assert.NotNull(second.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public async Task PersistentRateLimit_IsRetriedABoundedNumberOfTimes()
    {
        var inner = new FakeHandler(Respond(HttpStatusCode.TooManyRequests, TimeSpan.Zero));
        using var client = CreateClient(new ApiBackoff(), inner);

        using var response = await client.GetAsync(new Uri("https://example.org/"));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task UpgradeRequired_StopsAllFurtherRequests()
    {
        var backoff = new ApiBackoff();
        var inner = new FakeHandler(Respond(HttpStatusCode.UpgradeRequired));
        using var client = CreateClient(backoff, inner);

        using var first = await client.GetAsync(new Uri("https://example.org/"));
        using var second = await client.GetAsync(new Uri("https://example.org/"));

        Assert.Equal(HttpStatusCode.UpgradeRequired, second.StatusCode);
        Assert.True(backoff.UpgradeRequired);
        Assert.Equal(1, inner.Calls);
    }

    private static HttpClient CreateClient(ApiBackoff backoff, HttpMessageHandler inner)
        => new (new ClientSideRateLimitedHandler(backoff, NullLogger<ClientSideRateLimitedHandler>.Instance) { InnerHandler = inner });

    private static Func<HttpResponseMessage> Respond(HttpStatusCode code, TimeSpan? retryAfter = null)
        => () =>
        {
            var response = new HttpResponseMessage(code);
            if (retryAfter is { } delay)
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
            }

            return response;
        };

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses;
        private readonly Func<HttpResponseMessage> _last;

        public FakeHandler(params Func<HttpResponseMessage>[] responses)
        {
            _responses = new Queue<Func<HttpResponseMessage>>(responses);
            _last = responses[^1];
        }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult((_responses.Count > 0 ? _responses.Dequeue() : _last)());
        }
    }
}
