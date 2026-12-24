using System.Reflection;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A request that gets no answer in time ends with a cancel exception although nobody canceled the run. It costs only
/// the game it belongs to; a cancel of the run still ends the run.
/// </summary>
public sealed class UnansweredGameTests
{
    private static readonly string[] Library = { "G1", "G2", "G3" };

    [Fact]
    public async Task AGameThatGetsNoAnswerFailsAloneAndTheRunGoesOn()
    {
        OperationPage ended = await RunAsync(hold: false);

        Assert.Equal("failed", ended.Operation.State);
        Assert.Equal(new[] { "already_cached", "failed", "already_cached" }, ended.Items.Select(item => item.Result));
    }

    [Fact]
    public async Task ACancelDuringAGameStillEndsTheRun()
    {
        OperationPage ended = await RunAsync(hold: true);

        Assert.Equal("canceled", ended.Operation.State);
        Assert.Equal("already_cached", ended.Items[0].Result);
        Assert.NotEqual("already_cached", ended.Items[2].Result);
    }

    /// <summary>
    /// Runs the library, whose games are all in the cache already. The catalog request of G2 times out, or with
    /// <paramref name="hold"/> waits until the run is canceled.
    /// </summary>
    private static async Task<OperationPage> RunAsync(bool hold)
    {
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        string records = Path.Combine(Path.GetTempPath(), $"xbox-unanswered-{Guid.NewGuid():N}.json");
        using var catalog = new UnansweredGameHandler("G2", hold);
        using var clients = new HttpClientFactory(AnsiConsole.Console, TopFallbackCountTests.CreateAccountManager(),
            new CatalogHandler(Library, 1024), catalog);
        XboxManager session = TopFallbackCountTests.CreateSession(clients, records);
        await using var commands = new SocketCommandInterface(0, protocol, session.DownloadMultipleAppsAsync);
        try
        {
            CommandRequest start = ConcurrentPrefillTests.Start("run", protocol);
            start.Parameters!["appIds"] = "[\"G1\",\"G2\",\"G3\"]";
            start.Parameters["cachedApps"] =
                "[" + string.Join(",", Library.Select(id => $"{{\"appId\":\"{id}\",\"revision\":\"revision-1\"}}")) + "]";
            CommandResponse started = await commands.HandleCommandAsync(start, CancellationToken.None);
            Assert.True(started.Success, started.Error);
            if (hold)
            {
                await catalog.Asked.WaitAsync(TimeSpan.FromSeconds(10));
                await commands.HandleCommandAsync(new CommandRequest
                {
                    Type = "cancel-prefill",
                    Parameters = new() { ["operationId"] = "run", ["daemonInstanceId"] = protocol.DaemonInstanceId }
                }, CancellationToken.None);
            }

            OwnedOperationCoordinator owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
                .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(commands)!;
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);
            return owner.GetOperation("run", 0, 100)!;
        }
        finally
        {
            File.Delete(records);
        }
    }

    private sealed class UnansweredGameHandler(string productId, bool hold) : DelegatingHandler(new CatalogHandler(Library, 1024))
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.Query.Contains($"bigIds={productId}&", StringComparison.Ordinal))
            {
                return await base.SendAsync(request, cancellationToken);
            }

            _asked.TrySetResult();
            if (hold)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            // What HttpClient throws when its own limit passes.
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());
        }
    }
}
