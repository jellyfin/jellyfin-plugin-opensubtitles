using System;
using System.Net.Http.Headers;
using Xunit;

namespace Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler.Tests;

public static class ApiBackoffTests
{
    private static readonly DateTime _now = new (2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public static void RetryAfterSeconds_IsRespected()
        => Assert.Equal(TimeSpan.FromSeconds(7), ApiBackoff.GetDelay(new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)), null, 1, _now));

    [Fact]
    public static void RetryAfterDate_IsRespected()
        => Assert.Equal(TimeSpan.FromSeconds(30), ApiBackoff.GetDelay(new RetryConditionHeaderValue(new DateTimeOffset(_now.AddSeconds(30))), null, 1, _now));

    [Fact]
    public static void RateLimitReset_IsUsedWithoutRetryAfter()
        => Assert.Equal(TimeSpan.FromSeconds(3), ApiBackoff.GetDelay(null, "3", 1, _now));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(6, 32)]
    public static void NoHint_BacksOffExponentially(int consecutive, int expectedSeconds)
        => Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ApiBackoff.GetDelay(null, null, consecutive, _now));

    [Fact]
    public static void Delay_IsCapped()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), ApiBackoff.GetDelay(null, null, 50, _now));
        Assert.Equal(TimeSpan.FromMinutes(15), ApiBackoff.GetDelay(new RetryConditionHeaderValue(TimeSpan.FromDays(1)), null, 1, _now));
    }

    [Fact]
    public static void Backoff_IsSharedAndResetOnSuccess()
    {
        var backoff = new ApiBackoff();
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.OnRateLimited(null, null, _now));
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.OnRateLimited(null, null, _now));
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.GetRemaining(_now));

        backoff.OnSuccess();
        // the backoff already in effect stays, but the exponential backoff starts over (1s, 2s, ...)
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.OnRateLimited(null, null, _now));
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.OnRateLimited(null, null, _now.AddSeconds(5)));
    }
}
