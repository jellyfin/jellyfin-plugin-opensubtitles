using Jellyfin.Plugin.OpenSubtitles;
using Xunit;

namespace Jellyfin.Plugin.OpenSubtitles.Tests;

public class SubtitleIdTests
{
    [Theory]
    [InlineData("srt-en-123", "en", 123)]
    [InlineData("srt-pt-br-456", "pt-br", 456)]
    [InlineData("srt-pt-br-456-sdh-forced", "pt-br", 456)]
    [InlineData("srt-zh-CN-789-sdh", "zh-CN", 789)]
    public void ParsesIds(string id, string lang, int fileId)
    {
        Assert.True(OpenSubtitleDownloader.TryParseSubtitleId(id, out var f, out var l, out var n));
        Assert.Equal("srt", f);
        Assert.Equal(lang, l);
        Assert.Equal(fileId, n);
    }

    [Theory]
    [InlineData("srt-en")]
    [InlineData("srt-en-abc")]
    public void RejectsBad(string id) => Assert.False(OpenSubtitleDownloader.TryParseSubtitleId(id, out _, out _, out _));
}
