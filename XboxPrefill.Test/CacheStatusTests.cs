using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class CacheStatusTests
{
    private static readonly DateTimeOffset StartTime = new(2026, 9, 21, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LegacyAndV2WireStayCompatible()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock, cacheOwnedApp: true);
        var request = new List<CachedAppInput> { new() { AppId = "OWNED" } };

        var legacy = await fixture.Api.CheckCacheStatusAsync(request);
        var v2 = await fixture.Api.CheckCacheStatusAsync(
            request,
            expiresAtUtc: StartTime.AddMinutes(1),
            version: 2);

        Assert.Equal("Checked 1 apps", legacy.Message);
        Assert.Null(v2.Message);

        var legacyJson = JsonSerializer.Serialize(
            legacy,
            DaemonSerializationContext.Default.CacheStatusResult).Replace("\r\n", "\n", StringComparison.Ordinal);
        var v2Json = JsonSerializer.Serialize(
            v2,
            DaemonSerializationContext.Default.CacheStatusResult).Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Equal(
            """
            {
              "apps": [
                {
                  "appId": "OWNED",
                  "name": "Owned App",
                  "isUpToDate": true
                }
              ],
              "message": "Checked 1 apps"
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal),
            legacyJson);
        Assert.Equal(
            """
            {
              "apps": [
                {
                  "appId": "OWNED",
                  "name": "Owned App",
                  "isUpToDate": true,
                  "outcome": "Current"
                }
              ],
              "version": 2
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal),
            v2Json);
    }

    [Fact]
    public async Task ExpiredV2ReturnsEveryRowWithoutHttp()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);
        var requested = new List<CachedAppInput>
        {
            new() { AppId = "OWNED", Revision = "revision-1" },
            new() { AppId = "MANUAL", Revision = "revision-1" }
        };

        var result = await fixture.Api.CheckCacheStatusAsync(
            requested,
            expiresAtUtc: StartTime.AddSeconds(2),
            version: 2);

        Assert.Equal(2, result.Version);
        Assert.Null(result.Message);
        Assert.Equal(new[] { "OWNED", "MANUAL" }, result.Apps.Select(app => app.AppId));
        Assert.All(result.Apps, app =>
        {
            Assert.False(app.IsUpToDate);
            Assert.Equal(CacheOutcome.Unknown, app.Outcome);
            Assert.Equal(CacheReason.DeadlineReached, app.Reason);
        });
        Assert.Equal(0, fixture.Http.Requests);
    }

    [Fact]
    public async Task MalformedV2FailsAtSocketBoundary()
    {
        var clock = new CacheStatusClock(StartTime);
        var protocol = new PrefillProtocol(1, "1");
        await using var commands = new SocketCommandInterface(
            0,
            protocol,
            (_, _) => Task.CompletedTask,
            clock);
        var missingExpiry = CreateCommand(
            "[{\"appId\":\"OWNED\",\"revision\":\"revision-1\"}]",
            version: "2");

        var missingExpiryResponse = await commands.HandleCommandAsync(missingExpiry, CancellationToken.None);

        Assert.False(missingExpiryResponse.Success);
        Assert.Contains("expiresAtUtc", missingExpiryResponse.Error, StringComparison.Ordinal);

        var duplicateIds = CreateCommand(
            "[{\"appId\":\"OWNED\"},{\"appId\":\"owned\"}]",
            version: "2",
            expiresAtUtc: StartTime.AddMinutes(1).ToString("O"));
        var duplicateResponse = await commands.HandleCommandAsync(duplicateIds, CancellationToken.None);

        Assert.False(duplicateResponse.Success);
        Assert.Contains("unique", duplicateResponse.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusAdvertisesCacheStatusV2Locally()
    {
        var protocol = new PrefillProtocol(1, "1");
        await using var commands = new SocketCommandInterface(
            0,
            protocol,
            (_, _) => Task.CompletedTask,
            new CacheStatusClock(StartTime));

        var response = await commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" },
            CancellationToken.None);

        var status = Assert.IsType<StatusData>(response.Data);
        Assert.Contains("cacheStatusV2", status.Features);
    }

    [Fact]
    public async Task StatusSaysWhetherALoginRuns()
    {
        var protocol = new PrefillProtocol(1, "1");
        await using var commands = new SocketCommandInterface(
            0,
            protocol,
            (_, _) => Task.CompletedTask,
            new CacheStatusClock(StartTime));
        var loggingIn = typeof(SocketCommandInterface).GetField("_isLoggingIn", BindingFlags.Instance | BindingFlags.NonPublic)!;

        async Task<JsonElement> ReadStatusAsync()
        {
            var response = await commands.HandleCommandAsync(
                new CommandRequest { Id = "status", Type = "status" },
                CancellationToken.None);
            var json = JsonSerializer.Serialize(
                Assert.IsType<StatusData>(response.Data),
                DaemonSerializationContext.Default.StatusData);
            Assert.True(JsonDocument.Parse(json).RootElement.TryGetProperty("isLoggingIn", out var value), json);
            return value;
        }

        loggingIn.SetValue(commands, true);
        Assert.True((await ReadStatusAsync()).GetBoolean());

        loggingIn.SetValue(commands, false);
        Assert.False((await ReadStatusAsync()).GetBoolean());
    }

    [Fact]
    public async Task DeadlineKeepsCompletedRowAndCancelsHeldHttp()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);
        var inspection = fixture.Api.CheckCacheStatusAsync(
            new List<CachedAppInput>
            {
                new() { AppId = "OWNED", Revision = "revision-1" },
                new() { AppId = "HELD", Revision = "revision-1" }
            },
            expiresAtUtc: StartTime.AddSeconds(10),
            version: 2);

        await fixture.Http.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(8));
        var result = await inspection.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Collection(
            result.Apps,
            completed =>
            {
                Assert.Equal("OWNED", completed.AppId);
                Assert.Equal(CacheOutcome.Current, completed.Outcome);
                Assert.Null(completed.Reason);
            },
            timedOut =>
            {
                Assert.Equal("HELD", timedOut.AppId);
                Assert.Equal(CacheOutcome.Unknown, timedOut.Outcome);
                Assert.Equal(CacheReason.DeadlineReached, timedOut.Reason);
            });
        Assert.Null(result.Message);
        await fixture.Http.HeldCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, fixture.Http.Active);
    }

    [Fact]
    public async Task LegacyExpiryReturnsOnlyCompletedDeterminateRows()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);
        var inspection = fixture.Api.CheckCacheStatusAsync(
            new List<CachedAppInput>
            {
                new() { AppId = "OWNED", Revision = "revision-1" },
                new() { AppId = "HELD", Revision = "revision-1" }
            },
            expiresAtUtc: StartTime.AddSeconds(10));

        await fixture.Http.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(8));
        var result = await inspection.WaitAsync(TimeSpan.FromSeconds(5));

        var app = Assert.Single(result.Apps);
        Assert.Equal("OWNED", app.AppId);
        Assert.True(app.IsUpToDate);
        Assert.Null(app.Outcome);
        Assert.Null(app.Reason);
        Assert.Null(result.Version);
        Assert.Equal("Checked 1 apps", result.Message);
        await fixture.Http.HeldCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, fixture.Http.Active);
    }

    [Fact]
    public async Task CallerCancellationWinsDeadlineRace()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);
        using var caller = new CancellationTokenSource();
        var inspection = fixture.Api.CheckCacheStatusAsync(
            new List<CachedAppInput> { new() { AppId = "HELD", Revision = "revision-1" } },
            caller.Token,
            StartTime.AddSeconds(10),
            2);

        await fixture.Http.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        clock.Advance(TimeSpan.FromSeconds(8));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection);
        await fixture.Http.HeldCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, fixture.Http.Active);
    }

    [Fact]
    public async Task ItemFailureDoesNotBlockLaterManualId()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);

        var result = await fixture.Api.CheckCacheStatusAsync(
            new List<CachedAppInput>
            {
                new() { AppId = "FAIL", Revision = "revision-1" },
                new() { AppId = "MANUAL", Revision = "revision-1" }
            },
            expiresAtUtc: StartTime.AddMinutes(1),
            version: 2);

        Assert.Collection(
            result.Apps,
            failed =>
            {
                Assert.Equal("FAIL", failed.AppId);
                Assert.Equal(CacheOutcome.Unknown, failed.Outcome);
                Assert.Equal(CacheReason.InspectionFailed, failed.Reason);
            },
            manual =>
            {
                Assert.Equal("MANUAL", manual.AppId);
                Assert.Equal("MANUAL", manual.Name);
                Assert.True(manual.IsUpToDate);
                Assert.Equal(CacheOutcome.Current, manual.Outcome);
            });
        Assert.Null(result.Message);
    }

    [Fact]
    public async Task MissingManifestAndCacheEvidenceReturnTypedUnknownRows()
    {
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);

        var result = await fixture.Api.CheckCacheStatusAsync(
            new List<CachedAppInput>
            {
                new() { AppId = "MISSING" },
                new() { AppId = "OWNED" }
            },
            expiresAtUtc: StartTime.AddMinutes(1),
            version: 2);

        Assert.Collection(
            result.Apps,
            missingManifest =>
            {
                Assert.Equal(CacheReason.ManifestUnavailable, missingManifest.Reason);
                Assert.Equal(CacheOutcome.Unknown, missingManifest.Outcome);
            },
            noCacheEvidence =>
            {
                Assert.Equal(CacheReason.NoCacheEvidence, noCacheEvidence.Reason);
                Assert.Equal(CacheOutcome.Unknown, noCacheEvidence.Outcome);
            });
        Assert.Null(result.Message);
    }

    // Without a revision the container's own list decides. A folder in its place refuses the read.
    [Fact]
    public async Task ARefusedListCostsTheGamesItWasReadFor()
    {
        var log = new SelectedAppsEstimateTests.WarningLog();
        using var fixture = new CacheFixture(new CacheStatusClock(StartTime), cacheOwnedApp: true, log);
        var request = new List<CachedAppInput> { new() { AppId = "OWNED" }, new() { AppId = "REFUSED" }, new() { AppId = "owned-too" } };
        fixture.Records.MarkDownloadAsSuccessful(new AppInfo { AppId = "owned-too", BuildVersion = "revision-1" });
        fixture.Records.MarkDownloadAsSuccessful(new AppInfo { AppId = "REFUSED", BuildVersion = "revision-1" });
        fixture.Http.Asked = uri =>
        {
            if (uri.Query.Contains("bigIds=REFUSED", StringComparison.Ordinal)) { fixture.RefuseTheList(); }
            if (uri.Query.Contains("bigIds=owned-too", StringComparison.Ordinal)) { fixture.OpenTheList(); }
        };

        CacheStatusResult oneRefused = await fixture.Api.CheckCacheStatusAsync(request, expiresAtUtc: StartTime.AddMinutes(1), version: 2);

        Assert.Equal([CacheOutcome.Current, CacheOutcome.Unknown, CacheOutcome.Current], oneRefused.Apps.Select(app => app.Outcome!.Value));
        Assert.Equal([null, CacheReason.InspectionFailed, null], oneRefused.Apps.Select(app => app.Reason));
        Assert.Contains("success.json", Assert.Single(log.Warnings), StringComparison.Ordinal);

        log.Warnings.Clear();
        fixture.Http.Asked = null;
        fixture.RefuseTheList();

        CacheStatusResult allRefused = await fixture.Api.CheckCacheStatusAsync(request, expiresAtUtc: StartTime.AddMinutes(1), version: 2);

        Assert.Equal(3, allRefused.Apps.Count);
        Assert.All(allRefused.Apps, app => Assert.Equal((CacheOutcome.Unknown, CacheReason.InspectionFailed), (app.Outcome, app.Reason)));
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void MultiSliceExpansionObservesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var slices = ManifestHandler.BuildChunkRequests(
                "/filestreamingservice/files/test",
                "assets.test",
                5UL * ManifestHandler.SliceSizeBytes,
                cancellation.Token)
            .GetEnumerator();

        Assert.True(slices.MoveNext());
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => slices.MoveNext());
    }

    [Fact]
    public async Task FramedSocketWritesDeadlineRowsBeforeClientDisconnect()
    {
        const string socketSecretVariable = "PREFILL_SOCKET_SECRET";
        var originalSecret = Environment.GetEnvironmentVariable(socketSecretVariable);
        Environment.SetEnvironmentVariable(socketSecretVariable, null);
        var clock = new CacheStatusClock(StartTime);
        using var fixture = new CacheFixture(clock);
        var protocol = new PrefillProtocol(1, "1");
        var port = GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(
            port,
            protocol,
            (_, _) => Task.CompletedTask,
            clock);
        SetField(commands, "_api", fixture.Api);

        try
        {
            await commands.StartAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            await WriteCommandAsync(
                stream,
                CreateCommand(
                    "[{\"appId\":\"OWNED\",\"revision\":\"revision-1\"}]",
                    version: "2",
                    expiresAtUtc: StartTime.AddSeconds(2).ToString("O")));

            using var response = await ReadFrameAsync(stream).WaitAsync(TimeSpan.FromSeconds(5));
            var root = response.RootElement;
            Assert.True(root.GetProperty("success").GetBoolean());
            var row = root.GetProperty("data").GetProperty("apps")[0];
            Assert.Equal("Unknown", row.GetProperty("outcome").GetString());
            Assert.Equal("DeadlineReached", row.GetProperty("reason").GetString());
            Assert.True(client.Connected);
        }
        finally
        {
            await commands.StopAsync();
            SetField(commands, "_api", null);
            Environment.SetEnvironmentVariable(socketSecretVariable, originalSecret);
        }
    }

    [Fact]
    public async Task CanceledPushLeavesTheWaitingClientConnected()
    {
        const string socketSecretVariable = "PREFILL_SOCKET_SECRET";
        var originalSecret = Environment.GetEnvironmentVariable(socketSecretVariable);
        Environment.SetEnvironmentVariable(socketSecretVariable, null);
        var port = GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(port, new PrefillProtocol(1, "1"), execute: null);

        try
        {
            await commands.StartAsync();
            var server = (SocketServer)typeof(SocketCommandInterface)
                .GetField("_socketServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(commands)!;
            var clients = (System.Collections.IDictionary)typeof(SocketServer)
                .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            var connected = clients.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connected.GetType().GetProperty("SendLock")!.GetValue(connected)!;
            var stream = client.GetStream();

            // Holding the send lock keeps the push waiting; the cancel lands well inside the 4 s send deadline.
            sendLock.Wait();
            var held = true;
            try
            {
                using var cancel = new CancellationTokenSource();
                var push = server.BroadcastCredentialChallengeAsync(
                    new CredentialChallengeEvent(SecureCredentialExchange.CreateChallenge("device-code", "https://www.microsoft.com/link", "TESTCODE")),
                    cancel.Token);
                cancel.Cancel();
                await push.WaitAsync(TimeSpan.FromSeconds(2));

                sendLock.Release();
                held = false;
            }
            finally
            {
                if (held) sendLock.Release();
            }

            await server.BroadcastCredentialChallengeAsync(
                new CredentialChallengeEvent(SecureCredentialExchange.CreateChallenge("device-code", "https://www.microsoft.com/link", "TESTCODE")),
                CancellationToken.None);
            using var frame = await ReadFrameAsync(stream).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("credential-challenge", frame.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, clients.Count);
        }
        finally
        {
            await commands.StopAsync();
            Environment.SetEnvironmentVariable(socketSecretVariable, originalSecret);
        }
    }

    private static CommandRequest CreateCommand(
        string cachedApps,
        string? version = null,
        string? expiresAtUtc = null)
    {
        var parameters = new Dictionary<string, string> { ["cachedApps"] = cachedApps };
        if (version != null)
        {
            parameters["cacheStatusVersion"] = version;
        }

        if (expiresAtUtc != null)
        {
            parameters["expiresAtUtc"] = expiresAtUtc;
        }

        return new CommandRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = "check-cache-status",
            Parameters = parameters
        };
    }

    internal static int GetUnusedTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task WriteCommandAsync(NetworkStream stream, CommandRequest request)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            request,
            DaemonSerializationContext.Default.CommandRequest);
        await stream.WriteAsync(BitConverter.GetBytes(bytes.Length));
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    internal static async Task<JsonDocument> ReadFrameAsync(NetworkStream stream)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length);
        var bytes = new byte[BitConverter.ToInt32(length, 0)];
        await stream.ReadExactlyAsync(bytes);
        return JsonDocument.Parse(bytes);
    }

    private static void SetField(object target, string name, object? value)
    {
        typeof(XboxPrefillApi).Assembly
            .GetType(target.GetType().FullName!)!
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);
    }

    private sealed class CacheFixture : IDisposable
    {
        private readonly DirectoryInfo _directory;
        private readonly HttpClientFactory _clients;
        private readonly string _successPath;

        public CacheFixture(CacheStatusClock clock, bool cacheOwnedApp = false, IPrefillProgress? progress = null)
        {
            _directory = Directory.CreateTempSubdirectory("xbox-cache-status-");
            _successPath = Path.Combine(_directory.FullName, "success.json");
            Records = new AppInfoHandler(
                _successPath,
                (source, target) => File.Move(source, target, true));
            if (cacheOwnedApp)
            {
                Records.MarkDownloadAsSuccessful(new AppInfo
                {
                    AppId = "OWNED",
                    BuildVersion = "revision-1"
                });
            }

            Http = new CacheHttpState();
            var account = CreateAccountManager();
            _clients = new HttpClientFactory(
                AnsiConsole.Console,
                account,
                new CacheHttpHandler(Http),
                new CacheHttpHandler(Http));
            var xboxApi = new XboxApi(AnsiConsole.Console, _clients);
            var manifest = new ManifestHandler(AnsiConsole.Console, xboxApi);
            var manager = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
            SetField(manager, "_xboxApi", xboxApi);
            SetField(manager, "_manifestHandler", manifest);
            SetField(manager, "_appInfoHandler", Records);

            Api = new XboxPrefillApi(new SilentLogin(), progress, clock: clock);
            SetField(Api, "_xboxManager", manager);
            SetField(Api, "_isInitialized", true);
        }

        public XboxPrefillApi Api { get; }
        public CacheHttpState Http { get; }
        public AppInfoHandler Records { get; }

        public void RefuseTheList()
        {
            File.Move(_successPath, _successPath + ".aside");
            Directory.CreateDirectory(_successPath);
        }

        public void OpenTheList()
        {
            Directory.Delete(_successPath);
            File.Move(_successPath + ".aside", _successPath);
        }

        public void Dispose()
        {
            _clients.Dispose();
            _directory.Delete(true);
        }

        private static XboxAccountManager CreateAccountManager()
        {
            var manager = (XboxAccountManager)Activator.CreateInstance(
                typeof(XboxAccountManager),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                args: new object[] { AnsiConsole.Console, new SilentLogin() },
                culture: null)!;
            using var signer = XblRequestSigner.CreateNew();
            var account = new XboxAccount
            {
                RefreshToken = "refresh-token",
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "test-account",
                Xuid = "test-xuid",
                DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
                XboxLiveToken = "title-token",
                XboxLiveUhs = "title-uhs",
                XboxLiveExpiresAt = DateTime.UtcNow.AddHours(1),
                UpdateToken = "package-token",
                UpdateUhs = "package-uhs",
                UpdateExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            typeof(XboxAccountManager)
                .GetProperty(nameof(XboxAccountManager.Account))!
                .SetValue(manager, account);
            typeof(XboxAccountManager)
                .GetField("_signer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, XblRequestSigner.FromPkcs8Base64(account.DeviceKeyPkcs8));
            return manager;
        }
    }

    private sealed class CacheHttpState
    {
        private int _active;
        private int _requests;

        public TaskCompletionSource HeldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HeldCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active => Volatile.Read(ref _active);
        public int Requests => Volatile.Read(ref _requests);
        public Action<Uri>? Asked { get; set; }

        public async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var uri = request.RequestUri!;
            Asked?.Invoke(uri);
            if (uri.Query.Contains("bigIds=HELD", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _active);
                HeldStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    HeldCanceled.TrySetResult();
                    throw;
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            }

            if (uri.Query.Contains("bigIds=FAIL", StringComparison.Ordinal))
            {
                throw new HttpRequestException("Injected catalog failure");
            }

            string json;
            if (uri.AbsolutePath.Contains("titlehistory", StringComparison.OrdinalIgnoreCase))
            {
                json = "{\"titles\":[{\"titleId\":\"1\",\"pfn\":\"Owned.Pfn\",\"name\":\"Owned App\",\"type\":\"Game\",\"productId\":\"OWNED\"}]}";
            }
            else if (uri.Query.Contains("bigIds=MISSING", StringComparison.Ordinal))
            {
                json = "{\"Products\":[]}";
            }
            else if (uri.Query.Contains("bigIds=", StringComparison.Ordinal))
            {
                var productId = ReadProductId(uri.Query);
                json = $"{{\"Products\":[{{\"ProductId\":\"{productId}\",\"DisplaySkuAvailabilities\":[{{\"Sku\":{{\"Properties\":{{\"Packages\":[{{\"ContentId\":\"content-{productId}\",\"PackageFormat\":\"xvc\"}}]}}}}}}]}}]}}";
            }
            else
            {
                var contentId = uri.AbsolutePath.Split('/').Last();
                json = $"{{\"PackageFound\":true,\"ContentId\":\"{contentId}\",\"VersionId\":\"1\",\"Version\":\"revision-1\",\"PackageFiles\":[{{\"FileName\":\"file.bin\",\"FileSize\":2097153,\"RelativeUrl\":\"/filestreamingservice/files/{contentId}\",\"CdnRootPaths\":[\"https://assets.test\"]}}]}}";
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json)
            };
        }

        private static string ReadProductId(string query)
        {
            const string key = "bigIds=";
            var start = query.IndexOf(key, StringComparison.Ordinal) + key.Length;
            var end = query.IndexOf('&', start);
            return Uri.UnescapeDataString(end < 0 ? query[start..] : query[start..end]);
        }
    }

    private sealed class CacheHttpHandler : HttpMessageHandler
    {
        private readonly CacheHttpState _http;

        public CacheHttpHandler(CacheHttpState http)
        {
            _http = http;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _http.SendAsync(request, cancellationToken);
    }

    private sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(
            string userCode,
            string verificationUri,
            string? reasonCode,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void CancelPendingRequest()
        {
        }
    }

    [Collection("XboxAccountFile")]
    public sealed class LoginFailurePush : IDisposable
    {
        private const string SocketSecretVariable = "PREFILL_SOCKET_SECRET";
        private static readonly string AccountPath = XboxPrefill.Settings.AppConfig.AccountSettingsStorePath;
        private readonly string? _originalSecret;
        private readonly string? _originalAccountContent;
        private readonly int _port = GetUnusedTcpPort();
        private readonly SocketCommandInterface _commands;

        public LoginFailurePush()
        {
            _originalSecret = Environment.GetEnvironmentVariable(SocketSecretVariable);
            Environment.SetEnvironmentVariable(SocketSecretVariable, null);
            _originalAccountContent = File.Exists(AccountPath) ? File.ReadAllText(AccountPath) : null;
            _commands = new SocketCommandInterface(_port, new PrefillProtocol(1, "1"), execute: null);
        }

        public void Dispose()
        {
            Task.Run(async () =>
            {
                // A sign-in still running when the account file is restored would write over it.
                for (var waited = 0; waited < 5000; waited += 50)
                {
                    var reply = await _commands.HandleCommandAsync(
                        new CommandRequest { Id = "status", Type = "status" },
                        CancellationToken.None);
                    if (!((StatusData)reply.Data!).IsLoggingIn) break;
                    await Task.Delay(50);
                }

                await _commands.StopAsync();
                await _commands.DisposeAsync();
            }).GetAwaiter().GetResult();

            if (_originalAccountContent != null)
            {
                File.WriteAllText(AccountPath, _originalAccountContent);
            }
            else
            {
                File.Delete(AccountPath);
            }

            Environment.SetEnvironmentVariable(SocketSecretVariable, _originalSecret);
        }

        [Fact]
        public async Task StatusSaysASignInRunsUntilItsFailureIsPushed()
        {
            async Task<bool> ReadIsLoggingInAsync()
            {
                var response = await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "status", Type = "status" },
                    CancellationToken.None);
                var json = JsonSerializer.Serialize(
                    Assert.IsType<StatusData>(response.Data),
                    DaemonSerializationContext.Default.StatusData);
                return JsonDocument.Parse(json).RootElement.GetProperty("isLoggingIn").GetBoolean();
            }

            // An expired session with an unreadable device key fails the sign-in with no network call.
            File.WriteAllText(AccountPath, JsonSerializer.Serialize(new XboxAccount
            {
                RefreshToken = "test-refresh-token",
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "test-gamertag",
                Xuid = "test-xuid",
                DeviceKeyPkcs8 = "not-base64!",
                XboxLiveToken = "test-xbl-token",
                XboxLiveUhs = "test-xbl-uhs",
                XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1),
                UpdateToken = "test-update-token",
                UpdateUhs = "test-update-uhs",
                UpdateExpiresAt = DateTime.UtcNow.AddHours(-1)
            }, XboxPrefill.SerializationContext.Default.XboxAccount));
            await _commands.StartAsync();

            var server = typeof(SocketCommandInterface)
                .GetField("_socketServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_commands)!;
            var clients = (System.Collections.IDictionary)server.GetType()
                .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;
            using var clientA = new TcpClient();
            await clientA.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            var connectedA = clients.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connectedA.GetType().GetProperty("SendLock")!.GetValue(connectedA)!;
            using var clientB = new TcpClient();
            await clientB.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 2);
            var streamB = clientB.GetStream();

            // Holding A's send lock keeps the failure push waiting on A after B already has it.
            // Released well inside the 4 s send deadline, which would close A.
            sendLock.Wait();
            var held = true;
            try
            {
                await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);

                using var pushStarted = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                string? errorCode = null;
                while (errorCode != "login-failed")
                {
                    using var frame = await ReadFrameAsync(streamB).WaitAsync(pushStarted.Token);
                    var root = frame.RootElement;
                    errorCode = root.GetProperty("type").GetString() == "auth-state"
                        && root.GetProperty("data").TryGetProperty("errorCode", out var code)
                            ? code.GetString()
                            : null;
                }

                Assert.True(await ReadIsLoggingInAsync());

                sendLock.Release();
                held = false;

                var stillLoggingIn = true;
                for (var waited = 0; stillLoggingIn && waited < 2000; waited += 50)
                {
                    await Task.Delay(50);
                    stillLoggingIn = await ReadIsLoggingInAsync();
                }

                Assert.False(stillLoggingIn);
            }
            finally
            {
                if (held) sendLock.Release();
            }
        }

        [Fact]
        public async Task CancelDuringTheFailurePushKeepsTheFailure()
        {
            // An expired session with an unreadable device key fails the sign-in with no network call.
            File.WriteAllText(AccountPath, JsonSerializer.Serialize(new XboxAccount
            {
                RefreshToken = "test-refresh-token",
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "test-gamertag",
                Xuid = "test-xuid",
                DeviceKeyPkcs8 = "not-base64!",
                XboxLiveToken = "test-xbl-token",
                XboxLiveUhs = "test-xbl-uhs",
                XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1),
                UpdateToken = "test-update-token",
                UpdateUhs = "test-update-uhs",
                UpdateExpiresAt = DateTime.UtcNow.AddHours(-1)
            }, XboxPrefill.SerializationContext.Default.XboxAccount));
            await _commands.StartAsync();

            var server = typeof(SocketCommandInterface)
                .GetField("_socketServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_commands)!;
            var clients = (System.Collections.IDictionary)server.GetType()
                .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;
            using var clientA = new TcpClient();
            await clientA.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            var connectedA = clients.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connectedA.GetType().GetProperty("SendLock")!.GetValue(connectedA)!;
            using var clientB = new TcpClient();
            await clientB.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 2);
            var streamB = clientB.GetStream();

            // Holding A's send lock keeps the failure push waiting on A while the cancel lands.
            // Released well inside the 4 s send deadline, which would close A.
            sendLock.Wait();
            var held = true;
            try
            {
                await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);

                using var pushStarted = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                string? errorCode = null;
                while (errorCode != "login-failed")
                {
                    using var frame = await ReadFrameAsync(streamB).WaitAsync(pushStarted.Token);
                    var root = frame.RootElement;
                    errorCode = root.GetProperty("type").GetString() == "auth-state"
                        && root.GetProperty("data").TryGetProperty("errorCode", out var code)
                            ? code.GetString()
                            : null;
                }

                var cancel = _commands.HandleCommandAsync(
                    new CommandRequest { Id = "cancel-login", Type = "cancel-login" },
                    CancellationToken.None);
                await Task.Delay(100);
                // The reply waits for the failure push to reach A, so A reads the push before the reply.
                Assert.False(cancel.IsCompleted, "The cancel answered before the failure push reached every client.");
                sendLock.Release();
                held = false;
                var response = await cancel.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal("No login in progress", response.Message);

                // A later auth-state without the failure code would replace the failure reason.
                using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    while (true)
                    {
                        using var frame = await ReadFrameAsync(streamB).WaitAsync(quiet.Token);
                        var root = frame.RootElement;
                        if (root.GetProperty("type").GetString() != "auth-state") continue;
                        Assert.True(
                            root.GetProperty("data").TryGetProperty("errorCode", out var code)
                                && code.GetString() == "login-failed",
                            frame.RootElement.GetRawText());
                    }
                }
                catch (OperationCanceledException) when (quiet.IsCancellationRequested)
                {
                }
            }
            finally
            {
                if (held) sendLock.Release();
            }
        }

        [Fact]
        public async Task CancelBesideAFailingSignInSendsOneEnding()
        {
            // An expired session with an unreadable device key fails the sign-in with no network call.
            File.WriteAllText(AccountPath, JsonSerializer.Serialize(new XboxAccount
            {
                RefreshToken = "test-refresh-token",
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "test-gamertag",
                Xuid = "test-xuid",
                DeviceKeyPkcs8 = "not-base64!",
                XboxLiveToken = "test-xbl-token",
                XboxLiveUhs = "test-xbl-uhs",
                XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1),
                UpdateToken = "test-update-token",
                UpdateUhs = "test-update-uhs",
                UpdateExpiresAt = DateTime.UtcNow.AddHours(-1)
            }, XboxPrefill.SerializationContext.Default.XboxAccount));

            // The failure arm parks on its log line before it checks its generation, and the cancel
            // parks on its log line after it found a sign-in running.
            var failureLine = new HeldLine("[ERROR] Login failed:");
            var cancelLine = new HeldLine("Canceling login...");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var progress = typeof(SocketCommandInterface).GetField("_progress", flags)!.GetValue(_commands)!;
            progress.GetType().GetField("_logSink", flags)!.SetValue(progress, new DaemonLogSink(line =>
            {
                failureLine.Write(line);
                cancelLine.Write(line);
            }));
            await _commands.StartAsync();

            var server = typeof(SocketCommandInterface).GetField("_socketServer", flags)!.GetValue(_commands)!;
            var clients = (System.Collections.IDictionary)server.GetType().GetField("_clients", flags)!.GetValue(server)!;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            var stream = client.GetStream();

            var endings = new List<string>();
            // A read that outlives one wait keeps its frame for the next wait.
            Task<JsonDocument>? pendingRead = null;
            async Task ReadEndingsAsync(TimeSpan wait, bool stopAtFailure)
            {
                using var deadline = new CancellationTokenSource(wait);
                try
                {
                    while (true)
                    {
                        pendingRead ??= ReadFrameAsync(stream);
                        using var frame = await pendingRead.WaitAsync(deadline.Token);
                        pendingRead = null;
                        var root = frame.RootElement;
                        if (root.GetProperty("type").GetString() != "auth-state") continue;
                        var authState = root.GetProperty("data");
                        if (authState.GetProperty("state").GetString() != "awaiting-login") continue;
                        var failed = authState.TryGetProperty("errorCode", out var code) && code.GetString() == "login-failed";
                        endings.Add(authState.GetRawText());
                        if (failed && stopAtFailure) return;
                    }
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                }
            }

            try
            {
                await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);
                await failureLine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var cancel = Task.Run(() => _commands.HandleCommandAsync(
                    new CommandRequest { Id = "cancel-login", Type = "cancel-login" },
                    CancellationToken.None));
                await cancelLine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                failureLine.Gate.TrySetResult();
                await ReadEndingsAsync(TimeSpan.FromMilliseconds(500), stopAtFailure: true);
                cancelLine.Gate.TrySetResult();
                await cancel.WaitAsync(TimeSpan.FromSeconds(5));
                await ReadEndingsAsync(TimeSpan.FromSeconds(1), stopAtFailure: false);

                // A second ending would replace the first on the manager's card.
                Assert.Single(endings);
            }
            finally
            {
                failureLine.Gate.TrySetResult();
                cancelLine.Gate.TrySetResult();
            }
        }

        [Fact]
        public async Task LoginDuringTheFailurePushStartsANewSignIn()
        {
            // An expired session with an unreadable device key fails the sign-in with no network call.
            var account = JsonSerializer.Serialize(new XboxAccount
            {
                RefreshToken = "test-refresh-token",
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "test-gamertag",
                Xuid = "test-xuid",
                DeviceKeyPkcs8 = "not-base64!",
                XboxLiveToken = "test-xbl-token",
                XboxLiveUhs = "test-xbl-uhs",
                XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1),
                UpdateToken = "test-update-token",
                UpdateUhs = "test-update-uhs",
                UpdateExpiresAt = DateTime.UtcNow.AddHours(-1)
            }, XboxPrefill.SerializationContext.Default.XboxAccount);
            File.WriteAllText(AccountPath, account);
            await _commands.StartAsync();

            var server = typeof(SocketCommandInterface)
                .GetField("_socketServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_commands)!;
            var clients = (System.Collections.IDictionary)server.GetType()
                .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;
            using var clientA = new TcpClient();
            await clientA.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            var connectedA = clients.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connectedA.GetType().GetProperty("SendLock")!.GetValue(connectedA)!;
            using var clientB = new TcpClient();
            await clientB.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 2);
            var streamB = clientB.GetStream();

            async Task ReadLoginFailedAsync(TimeSpan wait)
            {
                using var deadline = new CancellationTokenSource(wait);
                string? errorCode = null;
                while (errorCode != "login-failed")
                {
                    using var frame = await ReadFrameAsync(streamB).WaitAsync(deadline.Token);
                    var root = frame.RootElement;
                    errorCode = root.GetProperty("type").GetString() == "auth-state"
                        && root.GetProperty("data").TryGetProperty("errorCode", out var code)
                            ? code.GetString()
                            : null;
                }
            }

            // Holding A's send lock keeps the failure push waiting on A after B already has it.
            // Released well inside the 4 s send deadline, which would close A.
            sendLock.Wait();
            var held = true;
            try
            {
                await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);
                await ReadLoginFailedAsync(TimeSpan.FromSeconds(1.5));

                File.WriteAllText(AccountPath, account);
                var response = await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login-again", Type = "login" },
                    CancellationToken.None);

                Assert.Equal("Login started - awaiting credentials", response.Message);

                sendLock.Release();
                held = false;

                // The new sign-in runs to its own outcome, which the manager waits for.
                await ReadLoginFailedAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (held) sendLock.Release();
            }
        }

        [Fact]
        public async Task TimedOutSignInEndsAsAFailure()
        {
            // No account file sends the sign-in to the device-code request, which goes through a
            // proxy that accepts the connection and never answers, so the HttpClient timeout fires.
            File.Delete(AccountPath);
            var proxy = new TcpListener(IPAddress.Loopback, 0);
            proxy.Start();
            var originalProxy = HttpClient.DefaultProxy;
            HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");
            try
            {
                await _commands.StartAsync();
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, _port);
                var stream = client.GetStream();

                await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);

                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                string? state = null;
                string? errorCode = null;
                while (state != "awaiting-login")
                {
                    using var frame = await ReadFrameAsync(stream).WaitAsync(deadline.Token);
                    var root = frame.RootElement;
                    if (root.GetProperty("type").GetString() != "auth-state") continue;
                    var authState = root.GetProperty("data");
                    state = authState.GetProperty("state").GetString();
                    errorCode = authState.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
                }

                Assert.Equal("login-failed", errorCode);
            }
            finally
            {
                HttpClient.DefaultProxy = originalProxy;
                proxy.Stop();
            }
        }

        [Fact]
        public async Task FailedSignInCleanupLeavesANewSignInAlone()
        {
            XboxAccount Account(DateTime tokensExpireAt) => new()
            {
                RefreshToken = "test-refresh-token",
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "test-gamertag",
                Xuid = "test-xuid",
                DeviceKeyPkcs8 = "not-base64!",
                XboxLiveToken = "test-xbl-token",
                XboxLiveUhs = "test-xbl-uhs",
                XboxLiveExpiresAt = tokensExpireAt,
                UpdateToken = "test-update-token",
                UpdateUhs = "test-update-uhs",
                UpdateExpiresAt = tokensExpireAt
            };

            // An expired session with an unreadable device key fails the sign-in with no network call.
            File.WriteAllText(AccountPath, JsonSerializer.Serialize(
                Account(DateTime.UtcNow.AddHours(-1)), XboxPrefill.SerializationContext.Default.XboxAccount));
            await _commands.StartAsync();

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var server = typeof(SocketCommandInterface).GetField("_socketServer", flags)!.GetValue(_commands)!;
            var clients = (System.Collections.IDictionary)server.GetType().GetField("_clients", flags)!.GetValue(server)!;
            using var clientA = new TcpClient();
            await clientA.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            var connectedA = clients.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connectedA.GetType().GetProperty("SendLock")!.GetValue(connectedA)!;
            using var clientB = new TcpClient();
            await clientB.ConnectAsync(IPAddress.Loopback, _port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 2);
            var streamB = clientB.GetStream();

            // Holding A's send lock keeps the failure push waiting on A while the test reaches the failed api.
            sendLock.Wait();
            var held = true;
            var heldLog = new HeldLog();
            try
            {
                await _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);

                using var pushStarted = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                string? errorCode = null;
                while (errorCode != "login-failed")
                {
                    using var frame = await ReadFrameAsync(streamB).WaitAsync(pushStarted.Token);
                    var root = frame.RootElement;
                    errorCode = root.GetProperty("type").GetString() == "auth-state"
                        && root.GetProperty("data").TryGetProperty("errorCode", out var code)
                            ? code.GetString()
                            : null;
                }

                // The failed api's shutdown log parks the old task inside its cleanup.
                var failedApi = typeof(SocketCommandInterface).GetField("_api", flags)!.GetValue(_commands)!;
                typeof(XboxPrefillApi).GetField("_progress", flags)!.SetValue(failedApi, heldLog);
                // An unexpired session signs in again with no network call.
                File.WriteAllText(AccountPath, JsonSerializer.Serialize(
                    Account(DateTime.UtcNow.AddHours(1)), XboxPrefill.SerializationContext.Default.XboxAccount));

                sendLock.Release();
                held = false;
                await heldLog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var login = Task.Run(() => _commands.HandleCommandAsync(
                    new CommandRequest { Id = "login-again", Type = "login" },
                    CancellationToken.None));
                await Task.WhenAny(login, Task.Delay(500));
                heldLog.Gate.TrySetResult();

                Assert.Equal("Login started - awaiting credentials", (await login.WaitAsync(TimeSpan.FromSeconds(5))).Message);

                StatusData status;
                var waited = 0;
                do
                {
                    await Task.Delay(50);
                    waited += 50;
                    status = (StatusData)(await _commands.HandleCommandAsync(
                        new CommandRequest { Id = "status", Type = "status" },
                        CancellationToken.None)).Data!;
                }
                while ((status.IsLoggingIn || !status.IsLoggedIn) && waited < 5000);

                Assert.True(status.IsLoggedIn);
                Assert.True(status.IsInitialized);
            }
            finally
            {
                heldLog.Gate.TrySetResult();
                if (held) sendLock.Release();
            }
        }

        // Blocks the first log line until the gate opens; later lines pass.
        private sealed class HeldLog : IPrefillProgress
        {
            private int _calls;

            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnLog(LogLevel level, string message)
            {
                if (Interlocked.Exchange(ref _calls, 1) != 0) return;
                Entered.TrySetResult();
                Gate.Task.Wait(TimeSpan.FromSeconds(5));
            }

            public void OnOperationStarted(string operationName) { }
            public void OnOperationCompleted(string operationName, TimeSpan elapsed) { }
            public void OnAppStarted(AppDownloadInfo app) { }
            public void OnDownloadProgress(DownloadProgressInfo progress) { }
            public void OnAppCompleted(AppDownloadInfo app, AppDownloadResult result) { }
            public void OnPrefillCompleted(PrefillSummary summary) { }
            public void OnError(string message, Exception? exception = null) { }
        }

        // Blocks the first written line that contains the text until the gate opens; other lines pass.
        internal sealed class HeldLine(string text)
        {
            private int _held;

            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Write(string line)
            {
                if (!line.Contains(text, StringComparison.Ordinal) || Interlocked.Exchange(ref _held, 1) != 0) return;
                Entered.TrySetResult();
                Gate.Task.Wait(TimeSpan.FromSeconds(5));
            }
        }
    }
}
