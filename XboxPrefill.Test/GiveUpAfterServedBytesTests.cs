using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test
{
    public sealed class GiveUpAfterServedBytesTests
    {
        private const string SecondHost = "assets2.xboxlive.com";

        /// <summary>
        /// A game's files sit on two hosts. The cache serves the first slices of the first host and then stops
        /// answering, so the retry pass fails every slice it sends, for both hosts. The cache did serve this game,
        /// so the pass where nothing succeeded must not end with the cache-domain advice for the second host.
        /// </summary>
        [Fact]
        public async Task ACacheThatStopsAfterServingOneHost_IsNotReportedAsMissingTheOtherHostsCacheDomain()
        {
            using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(
                requestsToFail: int.MaxValue, servedBeforeFailing: 6, neverServedHost: SecondHost);
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), NullProgress.Instance),
                NullProgress.Instance, cache, "10.0.0.1");
            var first = DownloadAbandonsDeadCacheTests.BuildQueue(300);
            var second = DownloadAbandonsDeadCacheTests.BuildQueue(300);
            foreach (var slice in second) slice.UpstreamHost = SecondHost;
            var queue = first.Zip(second, (a, b) => new List<QueuedRequest> { a, b }).SelectMany(pair => pair).ToList();

            var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
                queue, DownloadAbandonsDeadCacheTests.BuildManifest()));

            Assert.False(failure is CacheDomainMissingException,
                $"the cache served slices of this game's first host before it stopped answering, and the download ended with: {failure?.Message}");
        }

        /// <summary>
        /// The cache answers every slice and sends its first bytes, then each body stalls until its idle timeout
        /// ends the read. Bytes of this game arrived, so the download must not end with the give-up that says not
        /// one byte arrived and tells the person to enable the cache-domain groups.
        /// </summary>
        [Fact]
        public async Task EverySliceStallingAfterItsFirstBytes_IsNotReportedAsNeverServing()
        {
            const int slices = 200;
            using var cache = new ConcurrentPrefillTests.BodyHandler();
            for (var index = 0; index < slices; index++)
            {
                // Already ended, so each body's wait after its first bytes ends at once the way the idle timeout ends it.
                cache.Get($"filestreamingservice/files/file-{index}").Release
                    .TrySetException(new TimeoutException("No data within the idle window."));
            }
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), NullProgress.Instance),
                NullProgress.Instance, cache, "10.0.0.1");

            var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
                DownloadAbandonsDeadCacheTests.BuildQueue(slices), DownloadAbandonsDeadCacheTests.BuildManifest()));

            Assert.False(failure is CacheDomainMissingException,
                $"the first bytes of every slice arrived before its body stalled, and the download ended with: {failure?.Message}");
        }
    }
}
