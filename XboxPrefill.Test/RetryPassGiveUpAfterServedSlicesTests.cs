using System.Net;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test
{
    public sealed class RetryPassGiveUpAfterServedSlicesTests
    {
        /// <summary>
        /// The cache serves the first slices of a game and then stops answering. The first pass stops after two
        /// waves of failures and hands the rest to the retry pass, which fails every slice it sends. The cache did
        /// serve this game, so its cache-domain groups are enabled: the failure must not tell the person to enable
        /// them, or say that not one byte arrived.
        /// </summary>
        [Fact]
        public async Task CacheThatStopsAfterServingSlices_IsNotReportedAsAMissingCacheDomain()
        {
            const int served = 6;
            using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: int.MaxValue, servedBeforeFailing: served);
            // The daemon's own console, which draws no live display, so this test shares no display with the others.
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), NullProgress.Instance),
                NullProgress.Instance, cache, "10.0.0.1");

            var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
                DownloadAbandonsDeadCacheTests.BuildQueue(600), DownloadAbandonsDeadCacheTests.BuildManifest()));

            Assert.False(failure is CacheDomainMissingException,
                $"the cache served {served} slices of the game before it stopped answering, and the download ended with: {failure?.Message}");
        }

        /// <summary>
        /// A game's first slice sits on one host and the rest on a second. The cache serves the first host, and for the
        /// second it sends success headers and then a body that stalls before its first byte. Headers came back for the
        /// second host, so its cache-domain group is enabled: the failure must be the plain timeout, not the advice to
        /// enable that group.
        /// </summary>
        [Fact]
        public async Task HeadersThenAStalledBodyOnTheSecondHost_IsNotReportedAsAMissingCacheDomain()
        {
            const string secondHost = "assets2.xboxlive.com";
            using var cache = new StallsBodyOnHostHandler(secondHost);
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), NullProgress.Instance),
                NullProgress.Instance, cache, "10.0.0.1");
            var queue = DownloadAbandonsDeadCacheTests.BuildQueue(600);
            foreach (var slice in queue.Skip(1))
            {
                slice.UpstreamHost = secondHost;
            }

            var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
                queue, DownloadAbandonsDeadCacheTests.BuildManifest()));

            Assert.IsType<TimeoutException>(failure);
        }

        // Serves every host but one in full; that one gets success headers and a body whose first read fails the way
        // the idle timeout ends a stalled read, so not one of its bytes arrives.
        private sealed class StallsBodyOnHostHandler(string stalledHost) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                HttpContent content = string.Equals(request.Headers.Host, stalledHost, StringComparison.OrdinalIgnoreCase)
                    ? new StreamContent(new StalledBody())
                    : new ByteArrayContent(new byte[1024]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
            }
        }

        private sealed class StalledBody : MemoryStream
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => throw new TimeoutException("No data within the idle window.");
        }
    }
}
