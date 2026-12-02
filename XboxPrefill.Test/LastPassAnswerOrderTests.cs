using System.Collections.Concurrent;
using System.Net;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

// Sets DownloadHandler.ResponseHeadersTimeout for the stalled requests.
[Collection("ProcessEnvironment")]
public sealed class LastPassAnswerOrderTests
{
    private const string UnservedHost = "xvcf1.xboxlive.com";
    private const int UnservedSlices = 6;

    // Only turns a step that never comes into a failed request instead of a hung test.
    private static readonly TimeSpan StepBound = TimeSpan.FromSeconds(30);

    public enum Order
    {
        StallEndsAfterTheAnswer,
        StallEndsBeforeTheAnswer,
        BodyEndsAfterTheStall,
        BodyEndsBeforeTheStall,
        ServerErrorsAfterTheAnswer
    }

    /// <summary>
    /// A game's files sit on a host the cache served in the first pass and on a host it never serves. In the last pass,
    /// at limit 2, the served host's requests overlap. A request that got no response headers says the host stopped
    /// answering only when it was sent after the host's latest answer: a stall sent before an answer and ending after it
    /// leaves the host answering, so the never-served host gets the cache-domain advice. A stall or server errors sent
    /// after the host's last answer mean the cache stopped, whatever finishes later, so the download gives up as a
    /// stopped cache.
    /// </summary>
    [Theory]
    [InlineData(Order.StallEndsAfterTheAnswer)]
    [InlineData(Order.StallEndsBeforeTheAnswer)]
    [InlineData(Order.BodyEndsAfterTheStall)]
    [InlineData(Order.BodyEndsBeforeTheStall)]
    [InlineData(Order.ServerErrorsAfterTheAnswer)]
    public async Task ServedHostInTheLastPass_IsJudgedByWhatCameAfterEachRequestWasSent(Order order)
    {
        var savedTimeout = DownloadHandler.ResponseHeadersTimeout;
        try
        {
            DownloadHandler.ResponseHeadersTimeout = TimeSpan.FromMilliseconds(150);
            // Two permits and two workers, so each pass sends its slices in queue order, two at a time.
            var protocol = new PrefillProtocol(2);
            using var budget = new RequestBudget(2);
            var run = new PrefillRun("run-answer-order", protocol,
                new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 2 },
                budget, new ItemClaims(), NullProgress.Instance);

            // The first pass sends two served slices before each slice it fails, so it never reaches the give-up
            // threshold and every failed slice is sent again in the last pass, the served host's first.
            var servedHostRetries = order is Order.StallEndsAfterTheAnswer or Order.StallEndsBeforeTheAnswer ? 2 : 3;
            var retried = servedHostRetries + UnservedSlices;
            var queue = DownloadAbandonsDeadCacheTests.BuildQueue(retried * 3);
            var servedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < retried; i++)
            {
                servedPaths.Add(queue[i * 3].DownloadUrl);
                servedPaths.Add(queue[(i * 3) + 1].DownloadUrl);
                if (i >= servedHostRetries)
                {
                    queue[(i * 3) + 2].UpstreamHost = UnservedHost;
                }
            }

            using var cache = new LastPassCache(order, servedPaths);
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), run),
                run, cache, "10.0.0.1");

            var completed = false;
            var failure = await Record.ExceptionAsync(async () => completed = await download.DownloadQueuedChunksAsync(
                queue, DownloadAbandonsDeadCacheTests.BuildManifest(), "GAME", "GAME"));
            var outcome = failure == null
                ? $"the download returned {completed} with no exception"
                : $"{failure.GetType().Name}: {failure.Message}";

            if (order is Order.StallEndsAfterTheAnswer or Order.StallEndsBeforeTheAnswer)
            {
                Assert.True(failure is CacheDomainMissingException missing
                        && missing.Message.Contains($"'{UnservedHost}'", StringComparison.Ordinal),
                    $"{order}: the served host answered after its stalled request was sent, yet the download did not give "
                    + $"the cache-domain advice for '{UnservedHost}': {outcome}");
            }
            else
            {
                Assert.True(failure is TimeoutException && failure is not CacheDomainMissingException,
                    $"{order}: the served host got no answer after its last answer in the last pass, yet the download did "
                    + $"not give up as a cache that stopped answering: {outcome}");
            }
        }
        finally
        {
            DownloadHandler.ResponseHeadersTimeout = savedTimeout;
        }
    }

    /// <summary>
    /// Serves the first pass's served slices and refuses its other slices. In the last pass it refuses every slice of
    /// the never-served host and answers the served host's slices, by the order they arrive in, as the case lays out.
    /// At two workers the never-served host's first slice goes out only once a worker is free, after the served host's
    /// first two slices, and only after the third when the served host has three.
    /// </summary>
    private sealed class LastPassCache : HttpMessageHandler
    {
        private readonly Order _order;
        private readonly IReadOnlySet<string> _servedPaths;
        private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.OrdinalIgnoreCase);
        private readonly TaskCompletionSource _bodyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Set when the held body is disposed, which comes before the download records the slice's answer.
        private readonly TaskCompletionSource _firstAnswerRecorded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _unservedHostAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first served-host slice of the last pass in the body cases: its first read marks the body started, its
        // second read waits for Release, and its dispose, once the download finished reading it, marks the body read.
        private readonly ConcurrentPrefillTests.Body _heldBody;
        private int _servedHostArrivals;

        public LastPassCache(Order order, IReadOnlySet<string> servedPaths)
        {
            _order = order;
            _servedPaths = servedPaths;
            _heldBody = new ConcurrentPrefillTests.Body(
                () => _bodyStarted.TrySetResult(), () => _firstAnswerRecorded.TrySetResult());
            if (order == Order.ServerErrorsAfterTheAnswer)
            {
                _heldBody.Release.TrySetResult();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var attempt = _attempts.AddOrUpdate(path, 1, (_, previous) => previous + 1);
            if (_servedPaths.Contains(path))
            {
                return Slice();
            }
            if (attempt == 1)
            {
                throw new HttpRequestException("Connection refused");
            }
            if (string.Equals(request.Headers.Host, UnservedHost, StringComparison.OrdinalIgnoreCase))
            {
                _unservedHostAsked.TrySetResult();
                if (_order == Order.BodyEndsAfterTheStall)
                {
                    _heldBody.Release.TrySetResult();
                }
                throw new HttpRequestException("Connection refused");
            }

            var arrival = Interlocked.Increment(ref _servedHostArrivals);
            switch (_order, arrival)
            {
                case (Order.StallEndsAfterTheAnswer, 1):
                    await _unservedHostAsked.Task.WaitAsync(StepBound);
                    return await StallAsync(cancellationToken);
                case (Order.StallEndsAfterTheAnswer, _):
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                case (Order.StallEndsBeforeTheAnswer, 1):
                    return await StallAsync(cancellationToken);
                case (Order.StallEndsBeforeTheAnswer, _):
                    await _unservedHostAsked.Task.WaitAsync(StepBound);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                case (_, 1):
                    return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(_heldBody) };
                case (Order.BodyEndsAfterTheStall or Order.BodyEndsBeforeTheStall, 2):
                    await _bodyStarted.Task.WaitAsync(StepBound);
                    return Slice();
                case (Order.BodyEndsAfterTheStall, _):
                    return await StallAsync(cancellationToken);
                case (Order.BodyEndsBeforeTheStall, _):
                    _heldBody.Release.TrySetResult();
                    await _firstAnswerRecorded.Task.WaitAsync(StepBound);
                    return await StallAsync(cancellationToken);

                default:
                    await _firstAnswerRecorded.Task.WaitAsync(StepBound);
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
        }

        private static async Task<HttpResponseMessage> StallAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("A stalled request ends only when its header wait runs out.");
        }

        private static HttpResponseMessage Slice()
            => new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[1024]) };
    }
}
