using System.Net;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

public sealed class AnsweredErrorsGiveUpTests
{
    private const int ServedInFirstPass = 6;

    /// <summary>
    /// The cache serves the first slices of a game and then answers every other slice with 404, so on the last retry
    /// pass a long run of requests fails with an HTTP answer from the cache. The cache answered each of them, so the
    /// download must not end by telling the person to check that the LANCache is running and can reach the internet,
    /// nor by telling them to enable a cache-domain group. Runs with the last pass serving no slice and with it serving
    /// a few slices before the run of 404 answers.
    /// </summary>
    [Fact]
    public async Task ServedHostAnsweringWithNotFound_IsNotReportedAsACacheThatStoppedAnswering()
    {
        var wrongOutcomes = new List<string>();
        foreach (var servedInLastPass in new[] { 0, ServedInFirstPass })
        {
            using var cache = new ServesThenNotFoundHandler(servedInLastPass);
            using var download = new DownloadHandler(
                new ApiConsoleAdapter(new DeadCacheLowConcurrencyTests.SilentLogin(), NullProgress.Instance),
                NullProgress.Instance, cache, "10.0.0.1");

            var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
                DownloadAbandonsDeadCacheTests.BuildQueue(600), DownloadAbandonsDeadCacheTests.BuildManifest()));

            if (failure is CacheDomainMissingException
                || (failure != null && failure.Message.Contains("can reach the internet", StringComparison.Ordinal)))
            {
                wrongOutcomes.Add($"last pass served {servedInLastPass} slices: {failure.GetType().Name}: {failure.Message}");
            }
        }

        Assert.True(wrongOutcomes.Count == 0,
            "the cache answered every failed request with 404, and the download ended as if it stopped answering: " +
            string.Join("; ", wrongOutcomes));
    }

    // Serves the first ServedInFirstPass requests of the first pass and the first servedInLastPass requests of the retry
    // pass, and answers every other request with 404. A request's pass is the number of times its path was requested.
    private sealed class ServesThenNotFoundHandler(int servedInLastPass) : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _pathAttempts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, int> _passRequests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int passRequest;
            int pass;
            lock (_pathAttempts)
            {
                var path = request.RequestUri!.AbsolutePath;
                pass = _pathAttempts[path] = _pathAttempts.GetValueOrDefault(path) + 1;
                passRequest = _passRequests[pass] = _passRequests.GetValueOrDefault(pass) + 1;
            }

            var servedInPass = pass == 1 ? ServedInFirstPass : servedInLastPass;
            return Task.FromResult(passRequest <= servedInPass
                ? new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[1024]) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent(Array.Empty<byte>()) });
        }
    }
}
