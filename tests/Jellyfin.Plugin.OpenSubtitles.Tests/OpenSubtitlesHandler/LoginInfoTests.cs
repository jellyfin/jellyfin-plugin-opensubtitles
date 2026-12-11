using System;
using System.Text;
using Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler.Models.Responses;
using Xunit;

namespace Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler.Tests;

public static class LoginInfoTests
{
    private static string Base64Url(string s)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public static void ExpirationDate_ReadFromJwt()
    {
        // payload chosen so its base64url encoding contains '-' / '_' characters
        var payload = "{\"sub\":\">>>???\",\"exp\":1767268800}";
        var token = $"{Base64Url("{\"alg\":\"HS256\"}")}.{Base64Url(payload)}.sig";
        Assert.Contains(Base64Url(payload), c => c is '-' or '_');

        var info = new LoginInfo { Token = token };
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1767268800).UtcDateTime, info.ExpirationDate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("a.!!!.c")]
    public static void ExpirationDate_InvalidToken_ReturnsMinValue(string? token)
        => Assert.Equal(DateTime.MinValue, new LoginInfo { Token = token }.ExpirationDate);
}
