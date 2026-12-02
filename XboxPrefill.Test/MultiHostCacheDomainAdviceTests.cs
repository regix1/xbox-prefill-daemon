using System.Net;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

// Sets DownloadHandler.ResponseHeadersTimeout for the stalled-host sub-case.
[Collection("ProcessEnvironment")]
public sealed class MultiHostCacheDomainAdviceTests
{
    private const string ServedHost = "assets1.xboxlive.com";
    private const string UnservedHost = "xvcf1.xboxlive.com";
    private const string LancacheAddress = "10.0.0.1";

    /// <summary>
    /// When a game's files sit on an answering host and a host whose cache-domain group is missing, the missing host
    /// still gets <see cref="CacheDomainMissingException"/> naming it across every left-over pattern:
    /// (a) pass 1 abandons later slices of the answering host after two waves of the missing host fail, and the retry
    ///     pass gives up on the missing host without sending every slice;
    /// (b) pass 1 fails one slice of the answering host transiently (connection reset) and the retry pass sends it to
    ///     success instead of abandoning it behind two waves of the missing host;
    /// (c) the answering host answers HTTP 404 on a single missing file while serving its other slices, and the
    ///     missing host stalls on response headers or fails every request;
    /// while the stall-path guard still holds when the answering host stops answering on the retry pass.
    /// </summary>
    [Fact]
    public async Task UnservedHostStillGetsCacheDomainAdvice_WhenAnsweringHostLeavesUnsentRetriedOrNotFoundSlices()
    {
        var failures = new List<string>();

        foreach (var stallUnservedHeaders in new[] { false, true })
        {
            foreach (var unservedBeforeAbandonedServed in new[] { false, true })
            {
                var abandonedFailure = await RunRetryGiveUpWithUnsentAnsweringSlicesAsync(stallUnservedHeaders, unservedBeforeAbandonedServed);
                if (abandonedFailure != null)
                {
                    failures.Add(abandonedFailure);
                }
            }
        }

        foreach (var transientFirst in new[] { true, false })
        {
            var transientFailure = await RunTransientAnsweringSliceRetriedBeforeUnservedGiveUpAsync(transientFirst);
            if (transientFailure != null)
            {
                failures.Add(transientFailure);
            }
        }

        var notFoundStallFailure = await RunAnsweringNotFoundBesideStalledHostAsync(stopAnsweringOnRetry: false);
        if (notFoundStallFailure != null)
        {
            failures.Add(notFoundStallFailure);
        }

        var stoppedAnsweringGuardFailure = await RunAnsweringNotFoundBesideStalledHostAsync(stopAnsweringOnRetry: true);
        if (stoppedAnsweringGuardFailure != null)
        {
            failures.Add(stoppedAnsweringGuardFailure);
        }

        Assert.True(failures.Count == 0,
            "an unserved host lost its cache-domain advice (or gave false advice when the cache stopped answering): " +
            string.Join("; ", failures));
    }

    /// <summary>
    /// When a download gives up with nothing served (<c>_servedHosts.IsEmpty</c>), the message names the slice host
    /// whose requests failed rather than the manifest root URL's host when those differ.
    /// </summary>
    [Fact]
    public async Task GiveUpWithNothingServed_NamesTheFailedSliceHostInsteadOfTheManifestHost()
    {
        const string manifestHost = "packagespc.xboxlive.com";
        const string failedSliceHost = "xvcf2.xboxlive.com";

        var protocol = new PrefillProtocol(2);
        using var budget = new RequestBudget(2);
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 2 },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(
            requestsToFail: int.MaxValue, neverServedHost: failedSliceHost);
        using var download = new DownloadHandler(
            new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), run),
            run, cache, LancacheAddress);

        var queue = DownloadAbandonsDeadCacheTests.BuildQueue(20);
        foreach (var slice in queue)
        {
            slice.UpstreamHost = failedSliceHost;
        }

        var manifest = new PackageManifest
        {
            CdnHost = manifestHost,
            CdnRootUrl = $"http://{manifestHost}",
            Version = "1.0.0.0"
        };

        var exception = await Assert.ThrowsAsync<CacheDomainMissingException>(
            () => download.DownloadQueuedChunksAsync(queue, manifest, "GAME", "GAME"));

        Assert.True(
            exception.Message.Contains($"'{failedSliceHost}'", StringComparison.Ordinal)
            && !exception.Message.Contains($"'{manifestHost}'", StringComparison.Ordinal),
            $"expected give-up with nothing served to name failed slice host '{failedSliceHost}' instead of manifest host '{manifestHost}', " +
            $"got: {exception.Message}");
    }

    private static async Task<string?> RunRetryGiveUpWithUnsentAnsweringSlicesAsync(bool stallUnservedHeaders, bool unservedBeforeAbandonedServed)
    {
        var savedTimeout = DownloadHandler.ResponseHeadersTimeout;
        try
        {
            if (stallUnservedHeaders)
            {
                DownloadHandler.ResponseHeadersTimeout = TimeSpan.FromMilliseconds(150);
            }

            // PrefillProtocol(1) caps Parallel.ForEachAsync workers to 1 so queue order is deterministic:
            // pass 1 serves slice 0 (ServedHost), fails slices 1 and 2 (UnservedHost) to reach the give-up threshold
            // (2 consecutive failures at limit 1), and abandons the rest unsent. The two queue layouts place the
            // abandoned ServedHost slices before or after the abandoned UnservedHost slices:
            // - unservedBeforeAbandonedServed = false puts ServedHost at 3..4 and UnservedHost at 5..14;
            // - unservedBeforeAbandonedServed = true puts UnservedHost at 3..10 and ServedHost at 11..14.
            // In both, the retry pass sends the ServedHost slices first, so they succeed, and then gives up on
            // UnservedHost in the last pass's give-up, which names the host that never served.
            var protocol = new PrefillProtocol(1);
            using var budget = new RequestBudget(1);
            var run = new PrefillRun("run-unsent", protocol,
                new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 1 },
                budget, new ItemClaims(), NullProgress.Instance);
            using HttpMessageHandler cache = stallUnservedHeaders
                ? new MultiHostScenarioHandler(stallUnservedHeaders: true)
                : new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: 0, neverServedHost: UnservedHost);
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), run),
                run, cache, LancacheAddress);

            var queue = DownloadAbandonsDeadCacheTests.BuildQueue(15);
            queue[1].UpstreamHost = UnservedHost;
            queue[2].UpstreamHost = UnservedHost;
            if (unservedBeforeAbandonedServed)
            {
                for (var i = 3; i <= 10; i++)
                {
                    queue[i].UpstreamHost = UnservedHost;
                }
            }
            else
            {
                for (var i = 5; i <= 14; i++)
                {
                    queue[i].UpstreamHost = UnservedHost;
                }
            }

            var failure = await Record.ExceptionAsync(
                () => download.DownloadQueuedChunksAsync(queue, DownloadAbandonsDeadCacheTests.BuildManifest(), "GAME", "GAME"));

            if (failure is CacheDomainMissingException missing
                && missing.Message.Contains($"'{UnservedHost}'", StringComparison.Ordinal))
            {
                return null;
            }

            var mode = stallUnservedHeaders ? "header-stalled unserved host" : "refused unserved host";
            var order = unservedBeforeAbandonedServed ? "ServedHost abandoned last" : "ServedHost abandoned before UnservedHost tail";
            return $"unsent answering slices ({order}) behind {mode}: ended with {DescribeOutcome(failure)} instead of CacheDomainMissingException naming '{UnservedHost}'";
        }
        finally
        {
            DownloadHandler.ResponseHeadersTimeout = savedTimeout;
        }
    }

    private static async Task<string?> RunTransientAnsweringSliceRetriedBeforeUnservedGiveUpAsync(bool transientFirstInQueue)
    {
        const string transientPath = "/filestreamingservice/files/file-transient";
        // PrefillProtocol(1) caps Parallel.ForEachAsync workers to 1 so queue order is deterministic.
        var protocol = new PrefillProtocol(1);
        using var budget = new RequestBudget(1);
        var run = new PrefillRun("run-transient", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 1 },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new MultiHostScenarioHandler(transientFailOncePath: transientPath);
        using var download = new DownloadHandler(
            new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), run),
            run, cache, LancacheAddress);

        // Pass 1 at concurrency 1 never reaches two consecutive failures because ServedHost slices reset the counter:
        // slice 0 serves ServedHost; then in both orderings (transient ServedHost slice before or after four
        // alternating UnservedHost/ServedHost pairs) pass 1 finishes with succeededCount > 0 and hands the one
        // failed ServedHost slice plus the failed UnservedHost slices to the retry pass. If the retry pass does not
        // prioritize served-host slices, two UnservedHost failures trip sourceIsDown before the transient ServedHost
        // slice is retried.
        var queue = new List<QueuedRequest>
        {
            Slice("/filestreamingservice/files/file-served-0", ServedHost)
        };
        if (transientFirstInQueue)
        {
            queue.Add(Slice(transientPath, ServedHost));
            queue.Add(Slice("/filestreamingservice/files/file-served-reset", ServedHost));
        }

        for (var i = 0; i < 4; i++)
        {
            queue.Add(Slice($"/filestreamingservice/files/file-unserved-{i}", UnservedHost));
            queue.Add(Slice($"/filestreamingservice/files/file-served-after-{i}", ServedHost));
        }

        if (!transientFirstInQueue)
        {
            queue.Add(Slice(transientPath, ServedHost));
        }

        var failure = await Record.ExceptionAsync(
            () => download.DownloadQueuedChunksAsync(queue, DownloadAbandonsDeadCacheTests.BuildManifest(), "GAME", "GAME"));

        var label = transientFirstInQueue ? "transient ServedHost slice queued before UnservedHost slices" : "transient ServedHost slice queued after UnservedHost slices";
        if (cache.AttemptsFor(transientPath) < 2)
        {
            return $"{label}: retry pass abandoned the transient ServedHost slice after {cache.AttemptsFor(transientPath)} attempt(s) instead of sending served-host slices first (ended with {DescribeOutcome(failure)})";
        }

        if (failure is CacheDomainMissingException missing
            && missing.Message.Contains($"'{UnservedHost}'", StringComparison.Ordinal))
        {
            return null;
        }

        return $"{label}: ended with {DescribeOutcome(failure)} instead of CacheDomainMissingException naming '{UnservedHost}'";
    }

    private static async Task<string?> RunAnsweringNotFoundBesideStalledHostAsync(bool stopAnsweringOnRetry)
    {
        const string notFoundPath = "/filestreamingservice/files/file-missing-404";
        var savedTimeout = DownloadHandler.ResponseHeadersTimeout;
        try
        {
            DownloadHandler.ResponseHeadersTimeout = TimeSpan.FromMilliseconds(150);
            var protocol = new PrefillProtocol(2);
            using var budget = new RequestBudget(2);
            // Concurrency 2 keeps pass 1 and pass 2 below the give-up threshold (4 consecutive failures) when only 1
            // ServedHost 404 slice and 2 UnservedHost header-stalled slices fail, so the download ends in the
            // end-of-download stall check of DownloadQueuedChunksAsync.
            var run = new PrefillRun("run-stall", protocol,
                new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 2 },
                budget, new ItemClaims(), NullProgress.Instance);
            using var cache = new MultiHostScenarioHandler(
                notFoundPath: notFoundPath,
                stallUnservedHeaders: true,
                stopAnsweringServedHostAfterAttempt: stopAnsweringOnRetry ? 2 : int.MaxValue);
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), run),
                run, cache, LancacheAddress);

            var queue = new List<QueuedRequest>
            {
                Slice("/filestreamingservice/files/file-ok-0", ServedHost),
                Slice(notFoundPath, ServedHost),
                Slice("/filestreamingservice/files/file-stalled-0", UnservedHost),
                Slice("/filestreamingservice/files/file-stalled-1", UnservedHost)
            };

            var completed = false;
            var failure = await Record.ExceptionAsync(async () =>
            {
                completed = await download.DownloadQueuedChunksAsync(
                    queue, DownloadAbandonsDeadCacheTests.BuildManifest(), "GAME", "GAME");
            });

            if (!stopAnsweringOnRetry)
            {
                if (failure is CacheDomainMissingException missing
                    && missing.Message.Contains($"'{UnservedHost}'", StringComparison.Ordinal))
                {
                    return null;
                }

                return $"HTTP 404 on answering host beside stalled '{UnservedHost}': ended with {(failure == null ? $"return {completed}" : DescribeOutcome(failure))} instead of CacheDomainMissingException naming '{UnservedHost}'";
            }

            if (failure == null && !completed)
            {
                return null;
            }

            return $"stall-path guard when answering host stopped answering on retry: ended with {(failure == null ? $"return {completed}" : DescribeOutcome(failure))} instead of returning false without CacheDomainMissingException";
        }
        finally
        {
            DownloadHandler.ResponseHeadersTimeout = savedTimeout;
        }
    }

    private static QueuedRequest Slice(string path, string host) => new QueuedRequest
    {
        DownloadUrl = path,
        UpstreamHost = host,
        LowerByteRange = 0,
        UpperByteRange = 1023,
        DownloadSizeBytes = 1024
    };

    private static string DescribeOutcome(Exception? failure)
        => failure == null ? "no exception (returned false)" : $"{failure.GetType().Name}: {failure.Message}";

    private sealed class MultiHostScenarioHandler : HttpMessageHandler
    {
        private readonly string? _transientFailOncePath;
        private readonly string? _notFoundPath;
        private readonly bool _stallUnservedHeaders;
        private readonly int _stopAnsweringServedHostAfterAttempt;
        private readonly Dictionary<string, int> _pathAttempts = new(StringComparer.OrdinalIgnoreCase);
        private int _servedHostAttempts;

        public MultiHostScenarioHandler(
            string? transientFailOncePath = null,
            string? notFoundPath = null,
            bool stallUnservedHeaders = false,
            int stopAnsweringServedHostAfterAttempt = int.MaxValue)
        {
            _transientFailOncePath = transientFailOncePath;
            _notFoundPath = notFoundPath;
            _stallUnservedHeaders = stallUnservedHeaders;
            _stopAnsweringServedHostAfterAttempt = stopAnsweringServedHostAfterAttempt;
        }

        public int AttemptsFor(string path)
        {
            lock (_pathAttempts)
            {
                return _pathAttempts.GetValueOrDefault(path);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            int pathAttempt;
            lock (_pathAttempts)
            {
                pathAttempt = _pathAttempts[path] = _pathAttempts.GetValueOrDefault(path) + 1;
            }

            if (string.Equals(request.Headers.Host, UnservedHost, StringComparison.OrdinalIgnoreCase))
            {
                if (_stallUnservedHeaders)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                throw new HttpRequestException("Connection refused");
            }

            var servedAttempt = Interlocked.Increment(ref _servedHostAttempts);
            if (servedAttempt > _stopAnsweringServedHostAfterAttempt)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (_transientFailOncePath != null
                && string.Equals(path, _transientFailOncePath, StringComparison.OrdinalIgnoreCase)
                && pathAttempt == 1)
            {
                throw new HttpRequestException("Connection reset by peer");
            }

            if (_notFoundPath != null && string.Equals(path, _notFoundPath, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                };
            }

            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[1024])
            };
        }
    }
}
