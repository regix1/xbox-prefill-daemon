using System.Net;
using XboxPrefill.Api;
using XboxPrefill.Handlers;

namespace XboxPrefill.Test;

/// <summary>
/// The cache can answer a slice with success and without all of its bytes. Such a slice is not in the cache whole, so it
/// is asked for again, and a slice that stays short fails the download.
/// </summary>
public sealed class ShortSliceAnswerTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1023)]
    public async Task ASliceThatStaysShortFailsTheDownload(int length)
    {
        using var cache = new SliceHandler(_ => length);

        Assert.False(await DownloadAsync(cache));
        Assert.Equal(2, cache.Requests);
    }

    [Fact]
    public async Task ASliceThatIsWholeOnTheRetryCompletesTheDownload()
    {
        using var cache = new SliceHandler(number => number == 1 ? 0 : 1024);

        Assert.True(await DownloadAsync(cache));
        Assert.Equal(2, cache.Requests);
    }

    // A cache that keeps a host's files whole, or whose origin takes no ranges, answers a slice with the whole file.
    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public async Task ASliceThatIsWholeCompletesTheDownloadAtOnce(int length)
    {
        using var cache = new SliceHandler(_ => length);

        Assert.True(await DownloadAsync(cache));
        Assert.Equal(1, cache.Requests);
    }

    // One slice of 1024 bytes, through the daemon's own console, which draws no live display.
    private static async Task<bool> DownloadAsync(SliceHandler cache)
    {
        using var download = new DownloadHandler(
            new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), NullProgress.Instance),
            NullProgress.Instance, cache, "10.0.0.1");
        return await download.DownloadQueuedChunksAsync(
            DownloadAbandonsDeadCacheTests.BuildQueue(1), DownloadAbandonsDeadCacheTests.BuildManifest());
    }

    // Answers each request with as many bytes as answerLength names for its number.
    private sealed class SliceHandler(Func<int, int> answerLength) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[answerLength(Interlocked.Increment(ref _requests))])
            });
    }
}
