using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Against a cache that answers nothing, a game is abandoned after two full waves of failed requests. A wave is
/// as wide as the run's own concurrency, so a run at 1 request at a time must give up after 2 failures, not
/// after the 60 that two waves at the 30-request default would take (60 x the 100 s header wait).
/// </summary>
public sealed class DeadCacheLowConcurrencyTests
{
    private const string CdnHost = "assets1.xboxlive.com";
    private const int QueueLength = 600;
    private const int RunConcurrency = 1;

    [Fact]
    public async Task RunAtOneRequestAtATimeAbandonsADeadCacheAfterTwoWaves()
    {
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        using var budget = new RequestBudget(AppConfig.MaxConcurrentRequests);
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = RunConcurrency },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: int.MaxValue);
        using var download = new DownloadHandler(new ApiConsoleAdapter(new SilentLogin(), run), run, cache, "10.0.0.1");

        await Assert.ThrowsAnyAsync<TimeoutException>(
            () => download.DownloadQueuedChunksAsync(BuildQueue(), new PackageManifest
            {
                CdnHost = CdnHost,
                CdnRootUrl = $"http://{CdnHost}",
                Version = "1.0.0.0"
            }, "GAME", "GAME"));

        Assert.True(cache.RequestCount <= 2 * RunConcurrency,
            $"At {RunConcurrency} request at a time the dead cache saw {cache.RequestCount} requests before the game was " +
            $"abandoned; each one waits the 100 s header timeout, and two full waves at this concurrency is {2 * RunConcurrency}.");
    }

    private static List<QueuedRequest> BuildQueue()
    {
        var queue = new List<QueuedRequest>(QueueLength);
        for (var i = 0; i < QueueLength; i++)
        {
            queue.Add(new QueuedRequest
            {
                DownloadUrl = $"/filestreamingservice/files/file-{i}",
                UpstreamHost = CdnHost,
                LowerByteRange = 0,
                UpperByteRange = 1023,
                DownloadSizeBytes = 1024
            });
        }
        return queue;
    }

    internal sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }
}
