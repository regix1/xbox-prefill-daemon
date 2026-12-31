using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

// These tests read PREFILL_MAX_REQUESTS and the process-wide credential challenge.
[Collection("ProcessEnvironment")]
public sealed class DaemonCommandTests
{
    private const string CdnHost = "assets1.xboxlive.com";
    private const int QueueLength = 600;

    // With no PREFILL_MAX_REQUESTS the daemon allows the protocol's ceiling of 128 requests at once.
    [Fact]
    public async Task DaemonDefaultsTo128RequestsWithNoOverride()
    {
        var saved = Environment.GetEnvironmentVariable("PREFILL_MAX_REQUESTS");
        try
        {
            Environment.SetEnvironmentVariable("PREFILL_MAX_REQUESTS", null);
            await using var commands = new SocketCommandInterface(0);
            var response = await commands.HandleCommandAsync(
                new CommandRequest { Id = "status", Type = "status" },
                CancellationToken.None);

            var status = Assert.IsType<StatusData>(response.Data);
            Assert.Equal(128, status.MaxConcurrentRequests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PREFILL_MAX_REQUESTS", saved);
        }
    }

    // A run limit outside 1 through 128 is refused, not clamped.
    [Fact]
    public void MaxConcurrencyOutsideTheRequestLimitIsRefused()
    {
        var protocol = new PrefillProtocol(128);
        var request = new CommandRequest
        {
            Parameters = new()
            {
                ["protocolVersion"] = "2",
                ["daemonInstanceId"] = protocol.DaemonInstanceId,
                ["appIds"] = "[\"GAME\"]",
                ["maxConcurrency"] = "200"
            }
        };

        Assert.Throws<ArgumentException>(() => PrefillRun.Capture(request, protocol));
    }

    [Fact]
    public async Task PrefillWithABadLimitAnswersInvalidConcurrency()
    {
        var protocol = new PrefillProtocol(3, "3");
        await using var commands = new SocketCommandInterface(0, protocol, (_, _) => Task.CompletedTask);
        var request = ConcurrentPrefillTests.Start("A", protocol);
        request.Parameters!["maxConcurrency"] = "abc";

        var response = await commands.HandleCommandAsync(request, CancellationToken.None);

        Assert.False(response.Success);
        Assert.Equal("invalid-concurrency", response.ErrorCode);
    }

    // The give-up threshold follows the run's current limit. The limit drops from 8 to 4 once the first request is
    // out, while the rest of the first wave holds its permits, and the pass then stops after two waves of 4;
    // reading the start value would wait for 16 failures in a row.
    [Fact]
    public async Task GiveUpReadsTheRunsCurrentLimit()
    {
        var protocol = new PrefillProtocol(128);
        using var budget = new RequestBudget(128);
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 8 },
            budget, new ItemClaims(), NullProgress.Instance);
        // What a change-concurrency command reaches.
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: int.MaxValue,
            afterFirstRequest: () => budget.ChangeLimit(run.OperationId, 4));
        using var download = new DownloadHandler(new ApiConsoleAdapter(new SilentLogin(), run), run, cache, "10.0.0.1");

        await Assert.ThrowsAsync<CacheDomainMissingException>(
            () => download.DownloadQueuedChunksAsync(BuildQueue(), Manifest(), "GAME", "GAME"));

        Assert.True(cache.RequestCount < 2 * 8,
            $"The dead cache saw {cache.RequestCount} requests after the limit dropped from 8 to 4; two waves of the " +
            $"start limit is {2 * 8}.");
    }

    // Failures in a row still stop a pass after a success, instead of walking the whole queue. The cache served
    // this game's host before it stopped answering, so the give-up is a plain timeout, not the cache-domain advice.
    [Fact]
    public async Task GiveUpCountsFailuresInARowAfterASuccess()
    {
        var protocol = new PrefillProtocol(128);
        using var budget = new RequestBudget(128);
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 8 },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new ServesFirstRequestHandler();
        using var download = new DownloadHandler(new ApiConsoleAdapter(new SilentLogin(), run), run, cache, "10.0.0.1");

        var failure = await Assert.ThrowsAsync<TimeoutException>(
            () => download.DownloadQueuedChunksAsync(BuildQueue(), Manifest(), "GAME", "GAME"));

        Assert.DoesNotContain("not one byte arrived", failure.Message, StringComparison.Ordinal);

        Assert.True(cache.RequestCount <= 1 + 2 * (3 * 8),
            $"The cache saw {cache.RequestCount} requests after it stopped answering; one success plus two passes of " +
            $"two waves of 8 and one wave in flight is {1 + 2 * (3 * 8)}.");
    }

    // A game's files can sit on several hosts, each behind its own cache-domain group. One host serving says nothing
    // about another, so a host whose every request failed still gets the advice, by its own name.
    [Fact]
    public async Task GiveUpNamesTheHostThatNeverServedWhenAnotherHostDid()
    {
        const string otherHost = "xvcf1.xboxlive.com";
        var protocol = new PrefillProtocol(128);
        using var budget = new RequestBudget(128);
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 8 },
            budget, new ItemClaims(), NullProgress.Instance);
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: 0, neverServedHost: otherHost);
        using var download = new DownloadHandler(new ApiConsoleAdapter(new SilentLogin(), run), run, cache, "10.0.0.1");
        var queue = BuildQueue();
        foreach (var slice in queue.Skip(1))
        {
            slice.UpstreamHost = otherHost;
        }

        var failure = await Assert.ThrowsAsync<CacheDomainMissingException>(
            () => download.DownloadQueuedChunksAsync(queue, Manifest(), "GAME", "GAME"));

        Assert.Contains($"'{otherHost}'", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not one byte arrived", failure.Message, StringComparison.Ordinal);
    }

    // A host that served a slice has its cache-domain group enabled, so its later header timeouts end the game as a
    // failed download, not as the cache-domain advice. The queue is shorter than two waves, so no pass gives up.
    [Fact]
    public async Task HeaderTimeoutsOnAHostThatServedDoNotGiveTheCacheDomainAdvice()
    {
        var saved = DownloadHandler.ResponseHeadersTimeout;
        try
        {
            DownloadHandler.ResponseHeadersTimeout = TimeSpan.FromMilliseconds(200);
            using var cache = new ServesFirstThenHangsHandler();
            using DownloadHandler download = DownloadAbandonsDeadCacheTests.NewDownload(cache);

            var completed = await download.DownloadQueuedChunksAsync(BuildQueue().Take(4).ToList(), Manifest(), "GAME", "GAME");

            Assert.False(completed);
        }
        finally
        {
            DownloadHandler.ResponseHeadersTimeout = saved;
        }
    }

    [Fact]
    public async Task RetrySendsTheServedHostFirstSoADeadCacheGetsNoAdvice()
    {
        const string otherHost = "xvcf1.xboxlive.com";
        var protocol = new PrefillProtocol(128);
        // One worker, so every left-over request is added in order on one thread, and a pass gives up after two failures.
        using var budget = new RequestBudget(1);
        var run = new PrefillRun("run", protocol,
            new RunOptions { AppIds = new[] { "GAME" }, MaxConcurrency = 1 },
            budget, new ItemClaims(), NullProgress.Instance);
        // The cache serves slice 0 and then refuses everything. Slice 3 of the served host is left over between the
        // other host's slices, so a retry in left-over order gives up on the other host before it tries slice 3.
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: int.MaxValue,
            servedBeforeFailing: 1, neverServedHost: otherHost);
        using var download = new DownloadHandler(new ApiConsoleAdapter(new SilentLogin(), run), run, cache, "10.0.0.1");
        var queue = BuildQueue().Take(12).ToList();
        foreach (var slice in queue.Where((_, index) => index != 0 && index != 3))
        {
            slice.UpstreamHost = otherHost;
        }

        var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(queue, Manifest(), "GAME", "GAME"));

        Assert.IsType<TimeoutException>(failure);
    }

    // The cache served one slice and then stopped answering every host. The other host never served, but its header
    // timeouts come from the same dead cache, so the game ends as a failed download, not as the cache-domain advice.
    [Fact]
    public async Task HeaderTimeoutsOnEveryHostAfterOneServedDoNotGiveTheCacheDomainAdvice()
    {
        const string otherHost = "xvcf1.xboxlive.com";
        var saved = DownloadHandler.ResponseHeadersTimeout;
        try
        {
            DownloadHandler.ResponseHeadersTimeout = TimeSpan.FromMilliseconds(200);
            using var cache = new ServesFirstThenHangsHandler();
            using DownloadHandler download = DownloadAbandonsDeadCacheTests.NewDownload(cache);
            var queue = BuildQueue().Take(4).ToList();
            queue[2].UpstreamHost = otherHost;
            queue[3].UpstreamHost = otherHost;

            Assert.False(await download.DownloadQueuedChunksAsync(queue, Manifest(), "GAME", "GAME"));
        }
        finally
        {
            DownloadHandler.ResponseHeadersTimeout = saved;
        }
    }

    [Fact]
    public async Task ClearCacheDuringAPrefillAnswersPrefillActive()
    {
        await using SocketCommandInterface commands = await StartBlockingRunAsync(token => Task.Delay(Timeout.Infinite, token));

        var response = await commands.HandleCommandAsync(
            new CommandRequest { Id = "clear", Type = "clear-cache" },
            CancellationToken.None);

        Assert.False(response.Success);
        Assert.Equal("prefill-active", response.ErrorCode);
    }

    [Fact]
    public async Task ClearCacheThatCannotDeleteAnswersClearFailed()
    {
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
        var marker = Path.Combine(AppConfig.TempDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(marker, new byte[] { 1 });
        try
        {
            XboxPrefillApi.DeleteDirectory = (_, _) => throw new IOException("Injected delete failure.");

            var response = await commands.HandleCommandAsync(
                new CommandRequest { Id = "clear", Type = "clear-cache" },
                CancellationToken.None);

            Assert.False(response.Success);
            Assert.Equal("clear-failed", response.ErrorCode);
            Assert.True(File.Exists(marker));
        }
        finally
        {
            XboxPrefillApi.DeleteDirectory = Directory.Delete;
            File.Delete(marker);
        }
    }

    // A sign-out while runs drain leaves the daemon signed out with a run still going. The sign-in waits for that run, so
    // this one is canceled before the run ends and asks Microsoft for nothing.
    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ASignInWhileRunsDrainIsAcceptedAsync(string command)
    {
        var runEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SocketCommandInterface commands = await StartBlockingRunAsync(_ => runEnd.Task);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", false);
        try
        {
            CommandResponse started = await commands.HandleCommandAsync(
                command == "login" ? new CommandRequest { Id = "login", Type = command } : EncryptedAutoLogin(),
                CancellationToken.None);

            Assert.True(started.Success, started.Error);
            CommandResponse status = await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
            Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggingIn, "the accepted sign-in is not in the status");
            CommandResponse canceled = await commands.HandleCommandAsync(new CommandRequest { Id = "cancel", Type = "cancel-login" }, CancellationToken.None);
            Assert.Equal("Login canceled", canceled.Message);
            await ((Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask")).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            runEnd.TrySetResult();
        }
    }

    [Fact]
    public async Task SecondSignInAnswersLoginInProgress()
    {
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), execute: null);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(SocketCommandInterface).GetField("_isLoggingIn", flags)!.SetValue(commands, true);
        typeof(SocketCommandInterface).GetField("_loginGeneration", flags)!.SetValue(commands, 5L);
        typeof(SocketCommandInterface).GetField("_failedLoginGeneration", flags)!.SetValue(commands, 4L);

        var response = await commands.HandleCommandAsync(EncryptedAutoLogin(), CancellationToken.None);

        Assert.False(response.Success);
        Assert.Equal("login-in-progress", response.ErrorCode);
    }

    private static async Task<SocketCommandInterface> StartBlockingRunAsync(Func<CancellationToken, Task> runAsync)
    {
        var protocol = new PrefillProtocol(3, "3");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands = new SocketCommandInterface(0, protocol, async (_, token) =>
        {
            entered.TrySetResult();
            await runAsync(token);
        });
        Assert.True((await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("A", protocol), CancellationToken.None)).Success);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return commands;
    }

    // The client side of the daemon's credential exchange: P-256 ECDH, HKDF-SHA256 salted with the challenge id,
    // then AES-GCM over the auto-login JSON.
    internal static CommandRequest EncryptedAutoLogin(string refreshToken = "token")
    {
        var challenge = SecureCredentialExchange.CreateChallenge("auto-login");
        var serverPublicKey = Convert.FromBase64String(challenge.ServerPublicKey);
        using var server = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = serverPublicKey.AsSpan(1, 32).ToArray(),
                Y = serverPublicKey.AsSpan(33, 32).ToArray()
            }
        });
        using var client = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = client.ExportParameters(false).Q;
        var clientPublicKey = new byte[65];
        clientPublicKey[0] = 0x04;
        point.X!.CopyTo(clientPublicKey, 1);
        point.Y!.CopyTo(clientPublicKey, 33);

        var aesKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, client.DeriveKeyMaterial(server.PublicKey), 32,
            Encoding.UTF8.GetBytes(challenge.ChallengeId), Encoding.UTF8.GetBytes("XboxPrefill-Credential-Encryption"));
        byte[] plaintext = Encoding.UTF8.GetBytes($"{{\"refreshToken\":\"{refreshToken}\"}}");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
#pragma warning disable CA5390 // The AES key is derived from this exchange's ECDH secret and random challenge.
        using var aesGcm = new AesGcm(aesKey, 16);
#pragma warning restore CA5390
        aesGcm.Encrypt(nonce, plaintext, ciphertext, tag);

        return new CommandRequest
        {
            Id = "auto-login",
            Type = "provide-auto-login",
            Parameters = new()
            {
                ["challengeId"] = challenge.ChallengeId,
                ["clientPublicKey"] = Convert.ToBase64String(clientPublicKey),
                ["encryptedCredential"] = Convert.ToBase64String(ciphertext),
                ["nonce"] = Convert.ToBase64String(nonce),
                ["tag"] = Convert.ToBase64String(tag)
            }
        };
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

    private static PackageManifest Manifest() => new()
    {
        CdnHost = CdnHost,
        CdnRootUrl = $"http://{CdnHost}",
        Version = "1.0.0.0"
    };

    private sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }

    // Serves the first request and refuses every later one: a cache that stopped answering partway through.
    private sealed class ServesFirstRequestHandler : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requestCount) > 1)
            {
                throw new HttpRequestException("Connection refused");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[1024])
            });
        }
    }

    // Serves the first request and sends no headers for any later one until the request is canceled, which is how
    // a request waits on LANCache when it has nothing to send.
    private sealed class ServesFirstThenHangsHandler : HttpMessageHandler
    {
        private int _requestCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requestCount) > 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[1024])
            };
        }
    }
}
