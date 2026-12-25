using System.Net;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// While a game's failed slices are retried, the progress the manager reads must still describe the whole game:
/// the bytes so far against the game's full size, never the game's bytes against the size of the retried slices.
/// </summary>
public sealed class RetryProgressTotalTests
{
    private const string GameId = "GAME";
    private const string CdnHost = "assets1.xboxlive.com";
    private const int SliceCount = 10;
    private const int SliceSize = 1024;
    private static readonly string[] FailFirstTime = { "file-7", "file-8", "file-9" };

    /// <summary>
    /// Each case holds the retry of a different failed slice, so the progress is read at every point of the retry
    /// pass whatever order the retried slices run in.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RetryKeepsTheGameSizeAsTheProgressTotal(int heldSlice)
    {
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        using var budget = new RequestBudget(AppConfig.MaxConcurrentRequests);
        // At 2 requests at a time the three failing slices stay below two waves of failures in a row, so the retry
        // pass, not the give-up, handles them.
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { GameId }, MaxConcurrency = 2 },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new RetryCacheHandler(FailFirstTime[heldSlice]);
        using var download = new DownloadHandler(new ApiConsoleAdapter(new SilentLogin(), run), run, cache, "10.0.0.1");

        var finished = download.DownloadQueuedChunksAsync(BuildQueue(), new PackageManifest
        {
            CdnHost = CdnHost,
            CdnRootUrl = $"http://{CdnHost}",
            Version = "1.0.0.0"
        }, GameId, GameId);
        RunItemSnapshot game;
        try
        {
            await cache.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
            game = Assert.Single(run.Progress.GetPage(0, 10).Items, item => item.AppId == GameId);
        }
        finally
        {
            cache.Release.TrySetResult();
        }

        Assert.True(await finished.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(game.TotalBytes is { } total && game.BytesTransferred < total,
            $"While the retry is still running the game shows {game.BytesTransferred} of {game.TotalBytes} bytes, " +
            $"which the manager draws as 100%; the game is {SliceCount * SliceSize} bytes.");
    }

    private static List<QueuedRequest> BuildQueue()
    {
        var queue = new List<QueuedRequest>(SliceCount);
        for (var i = 0; i < SliceCount; i++)
        {
            queue.Add(new QueuedRequest
            {
                DownloadUrl = $"/filestreamingservice/files/file-{i}",
                UpstreamHost = CdnHost,
                LowerByteRange = 0,
                UpperByteRange = SliceSize - 1,
                DownloadSizeBytes = SliceSize
            });
        }
        return queue;
    }

    /// <summary>
    /// Fails the last three slices on their first request, serves every other request, and holds the retry of
    /// one chosen slice until the test releases it.
    /// </summary>
    private sealed class RetryCacheHandler : HttpMessageHandler
    {
        private readonly string _held;
        private readonly Dictionary<string, int> _attempts = new();

        public RetryCacheHandler(string held)
        {
            _held = held;
        }

        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var file = request.RequestUri!.AbsolutePath.Split('/').Last();
            int attempt;
            lock (_attempts)
            {
                attempt = _attempts[file] = _attempts.GetValueOrDefault(file) + 1;
            }

            if (FailFirstTime.Contains(file))
            {
                if (attempt == 1)
                {
                    throw new HttpRequestException("Connection reset");
                }

                if (file == _held)
                {
                    Held.TrySetResult();
                    await Release.Task.WaitAsync(cancellationToken);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[SliceSize])
            };
        }
    }

    private sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }
}
