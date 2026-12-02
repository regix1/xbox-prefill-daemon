using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

public sealed class AnsweredHostThatStopsTests
{
    private const string UnservedHost = "xvcf1.xboxlive.com";

    /// <summary>
    /// A game's files sit on a host that serves and a host that never serves. The cache serves the first host's first
    /// two slices and then stops answering. In the last pass that host answers one slice, then gets no answer, and the
    /// other host fails too. The cache itself stopped, so the download gives up as a cache that stopped answering, never
    /// with the cache-domain advice for the host that never served. Both queue layouts put the never-served host's
    /// slices before or after the left-over slices of the serving host.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostThatAnsweredThenStoppedInTheLastPass_GivesUpAsAStoppedCache(bool unservedSlicesLast)
    {
        var protocol = new PrefillProtocol(1);
        using var budget = new RequestBudget(1);
        var run = new PrefillRun("run-stopped", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 1 },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(
            requestsToFail: int.MaxValue, servedBeforeFailing: 2, neverServedHost: UnservedHost);
        using var download = new DownloadHandler(
            new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), run),
            run, cache, "10.0.0.1");

        // At limit 1, the first pass serves slice 0, fails two slices of the never-served host and leaves the rest
        // unsent. The retry pass sends the serving host's slices first: one is served, the next gets no answer, and
        // then the never-served host fails, which is two failures in a row in the last pass.
        var queue = DownloadAbandonsDeadCacheTests.BuildQueue(6);
        queue[1].UpstreamHost = UnservedHost;
        queue[2].UpstreamHost = UnservedHost;
        queue[unservedSlicesLast ? 5 : 3].UpstreamHost = UnservedHost;

        var failure = await Record.ExceptionAsync(
            () => download.DownloadQueuedChunksAsync(queue, DownloadAbandonsDeadCacheTests.BuildManifest(), "GAME", "GAME"));

        Assert.True(failure is TimeoutException && failure is not CacheDomainMissingException,
            "a host that answered early in the last pass and then stopped answering left the never-served host with the "
            + $"cache-domain advice: {failure?.GetType().Name}: {failure?.Message}");
    }
}
