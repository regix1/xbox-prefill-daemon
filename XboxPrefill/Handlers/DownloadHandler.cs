#nullable enable annotations

using System.Threading;

namespace XboxPrefill.Handlers
{
    public sealed class DownloadHandler : IDisposable
    {
        /// <summary>
        /// Retries after the first attempt, so one retry means two attempts in total. Kept at one because these
        /// requests all go to the same lancache on the local network: when it is down, a third attempt only
        /// repeats what the second already established, and the cost is paid per app across a whole scheduled
        /// run. A retry still covers the case worth covering, a single slice that failed while the cache is up.
        /// </summary>
        private const int MaxDownloadRetries = 1;

        /// <summary>
        /// Maximum time to wait for lancache to START responding (i.e. return response headers) to a
        /// content request. This bounds ONLY the time-to-first-response-headers, not the body transfer,
        /// so a slow-but-progressing large file is never cut off. When lancache has no upstream for the
        /// request's Host (e.g. the cache-domain group covering that host is not enabled), nginx never
        /// sends response headers and the request would otherwise hang forever transferring 0 bytes;
        /// this timeout makes that case fail fast instead. Settable so a test can reach the stalled-host path
        /// without waiting out the full window.
        /// </summary>
        internal static TimeSpan ResponseHeadersTimeout { get; set; } = TimeSpan.FromSeconds(100);

        /// <summary>
        /// Maximum time the body read may go WITHOUT receiving any new bytes before the slice is treated as a
        /// stalled (retriable) failure. The window is reset on every successful read, so a slow-but-progressing
        /// large file is never cut off - only a mid-stream stall trips it (e.g. nginx sent 200 headers then the
        /// slice subrequest died and the connection hangs). This is separate from <see cref="ResponseHeadersTimeout"/>,
        /// which bounds only the wait for response headers, not the body transfer.
        /// </summary>
        private static readonly TimeSpan BodyIdleTimeout = TimeSpan.FromSeconds(100);

        private readonly IAnsiConsole _ansiConsole;
        private readonly HttpClient _client;
        private readonly IPrefillProgress _progress;
        private readonly PrefillRun? _run;
        private readonly RequestBudget? _budget;
        private readonly string _operationId = Guid.NewGuid().ToString("D");
        private readonly int _maxRequests = AppConfig.MaxConcurrentRequests;
        private long _bytesTransferred;
        public long BytesTransferred => Interlocked.Read(ref _bytesTransferred);

        /// <summary>
        /// The upstream hosts whose content requests timed out waiting for lancache to start responding. This is
        /// the signature of a lancache that cannot serve the request's upstream Host (missing cache-domain
        /// group), so we surface a specific, actionable error instead of a silent stall + retry loop.
        /// </summary>
        private readonly ConcurrentDictionary<string, byte> _stalledHosts = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The upstream hosts lancache answered with a success status for at least one slice of this download. Its
        /// headers prove the host's cache-domain group is enabled, even when the body then stalls. One game's files can
        /// sit on several hosts, each behind its own cache-domain group, so only a host that never served gets the
        /// cache-domain advice.
        /// </summary>
        private readonly ConcurrentDictionary<string, byte> _servedHosts = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The upstream hosts of the requests the current pass sent that failed. With each host the pass also keeps the
        /// newest answer it got (a completed slice read or a 4xx status), dated by when its headers came, and the newest
        /// request the cache did not answer (no headers, a 5xx status, or a body that stalled or broke), dated by when it
        /// was sent. Both dates come from <see cref="_requestClock"/>, so the newer of the two says whether the host is
        /// still answering, whatever order the requests finished in. All three are cleared when a pass starts, so after
        /// the last pass they describe that pass alone. A request the pass left unsent is in none of them.
        /// </summary>
        private readonly ConcurrentDictionary<string, byte> _failedHosts = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _answeredHosts = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _unansweredHosts = new(StringComparer.OrdinalIgnoreCase);
        private long _requestClock;

        /// <summary>
        /// The URL/IP Address where the Lancache has been detected.
        /// </summary>
        private string _lancacheAddress;

        public DownloadHandler(IAnsiConsole ansiConsole, IPrefillProgress? progress = null, RequestBudget? budget = null, int? maxRequests = null)
        {
            _budget = budget;
            _maxRequests = maxRequests ?? AppConfig.MaxConcurrentRequests;
            _ansiConsole = ansiConsole;
            _progress = progress ?? NullProgress.Instance;
            _run = progress as PrefillRun;

            _client = new HttpClient();
            _client.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
            // Disable HttpClient's overall timeout so it never cuts off a slow-but-progressing large file.
            // Timeouts are scoped per request to the response-headers wait only (see ResponseHeadersTimeout).
            _client.Timeout = Timeout.InfiniteTimeSpan;
        }

        /// <summary>
        /// Builds a handler against a supplied message handler and a known cache address, so the download loop can
        /// be exercised without a real cache or a DNS lookup. Mirrors the seam on <see cref="HttpClientFactory"/>.
        /// </summary>
        internal DownloadHandler(IAnsiConsole ansiConsole, IPrefillProgress progress, HttpMessageHandler handler, string lancacheAddress)
        {
            _ansiConsole = ansiConsole;
            _progress = progress;
            _run = progress as PrefillRun;
            _lancacheAddress = lancacheAddress;

            _client = new HttpClient(handler);
            _client.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
            _client.Timeout = Timeout.InfiniteTimeSpan;
        }

        //TODO document allManifestUrls
        //TODO why does the manifest url need to be passed in?
        /// <summary>
        /// Attempts to download all queued requests.  If all downloads are successful, will return true.
        /// In the case of any failed downloads, the failed downloads will be retried up to 3 times.  If the downloads fail 3 times, then
        /// false will be returned
        /// </summary>
        /// <returns>True if all downloads succeeded.  False if downloads failed 3 times.</returns>
        public async Task<bool> DownloadQueuedChunksAsync(List<QueuedRequest> queuedRequests, PackageManifest manifestUrl, string? appId = null, string? appName = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _bytesTransferred, 0);
            _stalledHosts.Clear();
            _servedHosts.Clear();
            if (AppConfig.SkipDownloads)
            {
                return true;
            }
            if (_lancacheAddress == null)
            {
                var cdnUrl = manifestUrl.ManifestDownloadUri.Host;
                _lancacheAddress = await LancacheIpResolver.ResolveLancacheIpAsync(_ansiConsole, cdnUrl);
            }

            int retryCount = 0;
            var failedRequests = new ConcurrentBag<QueuedRequest>();
            // A retry pass covers only the failed slices, but the reported total stays the whole game's size, because
            // the bytes reported are the game's running total.
            var gameTotalBytes = queuedRequests.Sum(e => (long)e.DownloadSizeBytes);
            await _ansiConsole.CreateSpectreProgress(TransferSpeedUnit.Bits).StartAsync(async ctx =>
            {
                //TODO should probably implement cycling through available CDNs when one fails
                // Run the initial download
                failedRequests = await AttemptDownloadAsync(ctx, "Downloading..", queuedRequests, gameTotalBytes, new Uri(manifestUrl.ManifestDownloadUrl), retryCount < MaxDownloadRetries, appId: appId, appName: appName, cancellationToken: cancellationToken);

                // Handle any failed requests
                while (failedRequests.Any() && retryCount < MaxDownloadRetries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    retryCount++;
                    await Task.Delay(2000 * retryCount, cancellationToken);
                    var upstreamCdn = new Uri(manifestUrl.ManifestDownloadUrl);
                    // Requests for a host that has served go first, so a cache that stopped answering fails one of them
                    // before the pass can give up on the others.
                    var retryList = failedRequests.OrderByDescending(chunk => _servedHosts.ContainsKey(UpstreamHostOf(chunk, upstreamCdn))).ToList();
                    failedRequests = await AttemptDownloadAsync(ctx, $"Retrying  {retryCount}..", retryList, gameTotalBytes, upstreamCdn, retryCount < MaxDownloadRetries, appId: appId, appName: appName, cancellationToken: cancellationToken);
                }
            });

            // Handling final failed requests
            if (!failedRequests.Any())
            {
                return true;
            }

            // If requests stalled waiting for lancache to even start responding, the cause is almost
            // always a lancache that has no upstream configured for the content host - i.e. the relevant
            // cache-domain group is not enabled. The typed exception becomes the game's failure reason,
            // which the manager shows as the cache-domain advice instead of a bare "download failed". A host that
            // served a slice earlier has its group enabled, so its later stalls are a plain failed download, and so is
            // every stall when such a host got no answer in the last pass after sending a request the cache left
            // unanswered, which shows the cache itself stopped answering.
            var stalledHost = ServedHostStoppedAnswering()
                ? null
                : _stalledHosts.Keys.FirstOrDefault(host => !_servedHosts.ContainsKey(host));
            if (stalledHost != null)
            {
                var message =
                    $"Download stalled: lancache returned no data for Host '{stalledHost}' " +
                    $"(no response within {ResponseHeadersTimeout.TotalSeconds:0} seconds). " +
                    CacheDomainAdvice(stalledHost);
                _ansiConsole.LogMarkupError(message);
                _ansiConsole.WriteLine();
                _progress.OnError(message);
                throw new CacheDomainMissingException(message);
            }

            _ansiConsole.LogMarkupError($"Download failed with {LightYellow(failedRequests.Count)} failed requests");
            _ansiConsole.WriteLine();
            return false;
        }

        /// <summary>
        /// Attempts to download the specified requests.  Returns a list of any requests that have failed for any reason.
        /// </summary>
        /// <returns>A list of failed requests</returns>
        private async Task<ConcurrentBag<QueuedRequest>> AttemptDownloadAsync(ProgressContext ctx, string taskTitle, List<QueuedRequest> requestsToDownload, long gameTotalBytes,
                                                                                Uri upstreamCdn, bool canRetry, string? appId = null, string? appName = null, CancellationToken cancellationToken = default)
        {
            double requestTotalSize = requestsToDownload.Sum(e => (long)e.DownloadSizeBytes);
            // A run's budget limits requests in flight to the run's current limit, which a change-concurrency
            // command can raise mid-run, so the pool keeps workers up to the process ceiling.
            var workers = _run?.MaxConcurrentRequests ?? _maxRequests;
            var progressTask = ctx.AddTask(taskTitle, new ProgressTaskSettings { MaxValue = requestTotalSize });

            var failedRequests = new ConcurrentBag<QueuedRequest>();
            // Counts requests that finished their read loop without throwing. This has to be its own counter:
            // bytesDownloaded below is incremented for EVERY request including the failed ones, and from the
            // manifest's slice size rather than the bytes actually read, because it drives the progress bar.
            var succeededCount = 0;
            // The rest of the queue is abandoned once two waves of the run's limit fail in a row, before or after a
            // success: that is a cache that stopped answering, while one failed wave that recovers is not. Any success
            // starts the count again. Without it the walk costs ceil(queueLength / limit) x ResponseHeadersTimeout,
            // which for a large game runs to hours because the slice queue, not the timeout, is the multiplier.
            var consecutiveFailures = 0;
            // The threshold that fired, so the give-up message can name it; 0 while the cache is still answering.
            var sourceIsDown = 0;
            _failedHosts.Clear();
            _answeredHosts.Clear();
            _unansweredHosts.Clear();
            long bytesDownloaded = 0;
            var startTime = DateTime.UtcNow;
            long lastProgressReportTicks = 0;
            var progressThrottle = TimeSpan.FromMilliseconds(250);

            var progressAppId = appId ?? upstreamCdn.Host;
            var progressAppName = appName ?? upstreamCdn.Host;

            // Opt-in [MAP] diagnostics state (only built when XBOX_DEBUG_MAPPING is on, so the hot path is untouched
            // otherwise). Pre-group the slice list by distinct file path so each file's request/response is logged
            // ONCE (on its first slice) and a single completion line can report bytes-received vs file size across all
            // slices, instead of emitting tens of thousands of per-slice lines.
            var debugMapping = MappingDebugLogger.Enabled;
            Dictionary<string, long>? debugExpectedBytesByFile = null;
            Dictionary<string, int>? debugSliceCountByFile = null;
            ConcurrentDictionary<string, FileDebugProgress>? debugProgressByFile = null;
            if (debugMapping)
            {
                debugExpectedBytesByFile = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                debugSliceCountByFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var request in requestsToDownload)
                {
                    var filePath = MappingDebugLogger.ToFragment(request.DownloadUrl);
                    debugExpectedBytesByFile[filePath] = debugExpectedBytesByFile.GetValueOrDefault(filePath) + (long)request.DownloadSizeBytes;
                    debugSliceCountByFile[filePath] = debugSliceCountByFile.GetValueOrDefault(filePath) + 1;
                }
                debugProgressByFile = new ConcurrentDictionary<string, FileDebugProgress>(StringComparer.OrdinalIgnoreCase);
            }

            await Parallel.ForEachAsync(requestsToDownload, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken }, async (chunk, ct) =>
            {
                // Two waves have failed in a row, so the rest of the queue is skipped: the throw below reports it when
                // nothing arrived, and the retry pass takes these requests otherwise. Returning here also leaves the
                // progress bar alone, which would otherwise advance for work that was never attempted.
                if (Volatile.Read(ref sourceIsDown) != 0)
                {
                    failedRequests.Add(chunk);
                    return;
                }

                var upstreamHost = UpstreamHostOf(chunk, upstreamCdn);

                using var permit = _run != null ? await _run.AcquireAsync(ct)
                    : _budget != null ? await _budget.AcquireAsync(_operationId, _maxRequests, ct) : null;

                // The pool is wider than the run's limit, so a worker can wait out both waves for its permit.
                if (Volatile.Read(ref sourceIsDown) != 0)
                {
                    failedRequests.Add(chunk);
                    return;
                }

                // Two waves of the run's current limit, read while this request's permit keeps the run's queue in the
                // budget, so a limit changed mid-run moves the threshold with it.
                var failuresBeforeSourceIsDown = (_run?.LimitFor() ?? _maxRequests) * 2;
                var succeeded = false;

                // Bound ONLY the wait for response headers (the time for lancache to start responding).
                using var headersTimeoutCts = new CancellationTokenSource(ResponseHeadersTimeout);
                using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct, headersTimeoutCts.Token);

                // Idle body-read timeout: armed only once the body is being read (CancelAfter below) and reset on
                // each successful read, so a slow-but-progressing large file is never cut off - only a mid-stream
                // stall trips it. Declared out here so the catch filters can tell an idle stall apart from a
                // caller cancel or a headers timeout. headersReceived disambiguates the two timers, since the
                // 100 s headers timer keeps running and could fire spuriously during a long body read.
                using var bodyIdleCts = new CancellationTokenSource();
                using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct, bodyIdleCts.Token);
                bool headersReceived = false;
                var sentAt = Interlocked.Increment(ref _requestClock);
                long answeredAt = 0;

                try
                {
                    // Resolve this file's [MAP] accounting handle once (gated; nothing is allocated when disabled).
                    FileDebugProgress? fileProgress = null;
                    string? requestPath = null;
                    if (debugMapping)
                    {
                        requestPath = MappingDebugLogger.ToFragment(chunk.DownloadUrl);
                        fileProgress = debugProgressByFile!.GetOrAdd(requestPath, static _ => new FileDebugProgress());
                    }

                    using var requestMessage = BuildContentRequest(_lancacheAddress, chunk, upstreamHost);

                    using var response = await _client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, headersCts.Token);
                    headersReceived = true; // past the headers wait; from here only the idle body timeout applies
                    var headersAt = Interlocked.Increment(ref _requestClock);

                    // [MAP] request/response: log once per distinct file (the first slice to arrive), capturing the
                    // requested GUID + the CDN status BEFORE EnsureSuccessStatusCode so a 200/403/404 is still recorded.
                    if (debugMapping && fileProgress!.TryMarkRequestLogged())
                    {
                        MappingDebugLogger.LogFileRequest(_progress, requestPath!, upstreamHost,
                            $"bytes={chunk.LowerByteRange}-{chunk.UpperByteRange}",
                            (int)response.StatusCode,
                            response.Content.Headers.ContentRange?.ToString());
                    }

                    // A 4xx status proves the cache and upstream answered this host without marking it served.
                    if ((int)response.StatusCode is >= 400 and < 500)
                    {
                        answeredAt = headersAt;
                    }

                    response.EnsureSuccessStatusCode();
                    _servedHosts.TryAdd(upstreamHost, 0);
                    using Stream responseStream = await response.Content.ReadAsStreamAsync(ct);

                    // Don't save the data anywhere, so we don't have to waste time writing it to disk.
                    var buffer = new byte[4096];
                    long sliceBytesRead = 0;
                    bodyIdleCts.CancelAfter(BodyIdleTimeout); // arm the idle window before the first read
                    int bytesRead;
                    while ((bytesRead = await responseStream.ReadAsync(buffer, bodyCts.Token)) != 0)
                    {
                        Interlocked.Add(ref _bytesTransferred, bytesRead);
                        Interlocked.Add(ref bytesDownloaded, bytesRead);
                        bodyIdleCts.CancelAfter(BodyIdleTimeout); // reset the idle window on each successful read
                        sliceBytesRead += bytesRead;
                    }
                    // A cache whose origin takes no ranges answers with the whole file, which holds the slice.
                    if (sliceBytesRead < (long)chunk.DownloadSizeBytes)
                    {
                        throw new IOException("The slice response was shorter than its expected length.");
                    }

                    // [MAP] completion: when this file's LAST slice finishes, log bytes received vs file size so a human
                    // can confirm bytes actually flowed for the requested GUID (not a 0-byte stall).
                    if (debugMapping && fileProgress!.TryCompleteSlice(sliceBytesRead, debugSliceCountByFile![requestPath!], out var fileBytesReceived, out var slicesCompleted))
                    {
                        MappingDebugLogger.LogFileCompleted(_progress, requestPath!, fileBytesReceived, debugExpectedBytesByFile![requestPath!], slicesCompleted);
                    }

                    Interlocked.Increment(ref succeededCount);
                    answeredAt = headersAt;
                    Volatile.Write(ref consecutiveFailures, 0);
                    succeeded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Propagate caller cancellation - let Parallel.ForEachAsync stop
                    throw;
                }
                catch (OperationCanceledException) when (!headersReceived && headersTimeoutCts.IsCancellationRequested)
                {
                    // lancache never started responding for this Host - the cache-domain group covering it
                    // is almost certainly not enabled. Record the host so the final failure can name it.
                    _stalledHosts.TryAdd(upstreamHost, 0);
                    failedRequests.Add(chunk);
                    FileLogger.LogExceptionNoStackTrace($"Request {chunk.DownloadUrl}",
                        new TimeoutException($"lancache returned no response for Host '{upstreamHost}' within {ResponseHeadersTimeout.TotalSeconds:0}s"));
                }
                catch (OperationCanceledException) when (bodyIdleCts.IsCancellationRequested)
                {
                    // Headers arrived but the body stalled mid-stream (no new bytes within the idle window) - the
                    // signature of a slice subrequest that died upstream. Record the slice as a retriable failure
                    // so the existing retry loop re-fetches it instead of hanging forever.
                    failedRequests.Add(chunk);
                    FileLogger.LogExceptionNoStackTrace($"Request {chunk.DownloadUrl}",
                        new TimeoutException($"lancache stalled mid-transfer for Host '{upstreamHost}' (no data within {BodyIdleTimeout.TotalSeconds:0}s)"));
                }
                catch (Exception e)
                {
                    failedRequests.Add(chunk);
                    FileLogger.LogExceptionNoStackTrace($"Request {chunk.DownloadUrl}", e);
                }

                // An answer is dated by its headers and a request the cache did not answer by its send, so a request that
                // finishes late cannot outweigh what the host did after it was sent.
                if (answeredAt != 0)
                {
                    _answeredHosts.AddOrUpdate(upstreamHost, answeredAt, (_, held) => Math.Max(held, answeredAt));
                }

                if (!succeeded)
                {
                    _failedHosts.TryAdd(upstreamHost, 0);
                    if (answeredAt == 0)
                    {
                        _unansweredHosts.AddOrUpdate(upstreamHost, sentAt, (_, held) => Math.Max(held, sentAt));
                    }
                    if (Interlocked.Increment(ref consecutiveFailures) >= failuresBeforeSourceIsDown)
                    {
                        Interlocked.CompareExchange(ref sourceIsDown, failuresBeforeSourceIsDown, 0);
                    }
                }

                progressTask.Increment(chunk.DownloadSizeBytes);

                // Report progress via IPrefillProgress (throttled)
                var downloaded = Interlocked.Read(ref _bytesTransferred);
                var now = DateTime.UtcNow;
                var nowTicks = now.Ticks;
                long prevTicks = Volatile.Read(ref lastProgressReportTicks);
                if (prevTicks == 0 || (nowTicks - prevTicks) >= progressThrottle.Ticks)
                {
                    if (Interlocked.CompareExchange(ref lastProgressReportTicks, nowTicks, prevTicks) == prevTicks)
                    {
                        var elapsed = now - startTime;
                        var bytesPerSecond = elapsed.TotalSeconds > 0 ? downloaded / elapsed.TotalSeconds : 0;

                        _progress.OnDownloadProgress(new DownloadProgressInfo
                        {
                            AppId = progressAppId,
                            AppName = progressAppName,
                            TotalBytes = gameTotalBytes,
                            BytesDownloaded = downloaded,
                            BytesPerSecond = bytesPerSecond,
                            Elapsed = elapsed
                        });
                    }
                }
            });

            // Thrown here rather than inside the loop body: the body's own catch (Exception) would swallow it, and
            // concurrent throws would arrive wrapped in an AggregateException with this message buried out of sight.
            // A pass in which nothing arrived throws, and so does the last pass when no retry remains. After a success
            // in a pass that still has a retry, the cache did serve, so the failed and abandoned requests go back to
            // the caller's retry pass instead of failing the game. The cache-domain advice is given only for a host
            // that has not served any slice of this download, and only when no host that served has stopped answering
            // in this pass. When every host that failed has served and got an answer in this pass after each request the
            // cache left unanswered, the cache is up and answering, so the requests go back to the caller, which retries
            // them or fails the game.
            if (Volatile.Read(ref sourceIsDown) != 0 && (Volatile.Read(ref succeededCount) == 0 || !canRetry))
            {
                if (_servedHosts.IsEmpty)
                {
                    var failedHost = _failedHosts.Keys.First();
                    throw new CacheDomainMissingException(
                        $"Gave up downloading from LANCache at {_lancacheAddress}. The first {Volatile.Read(ref sourceIsDown)} requests " +
                        $"for '{failedHost}' all failed and not one byte arrived, so the rest of the queue " +
                        $"({requestsToDownload.Count} files in total) was abandoned rather than waiting on every one of them. " +
                        CacheDomainAdvice(failedHost));
                }

                var unservedHost = ServedHostStoppedAnswering()
                    ? null
                    : _failedHosts.Keys.FirstOrDefault(host => !_servedHosts.ContainsKey(host));
                if (unservedHost != null)
                {
                    throw new CacheDomainMissingException(
                        $"Gave up downloading from LANCache at {_lancacheAddress}. It served other files of this game, but " +
                        $"every request for '{unservedHost}' failed and none of them has succeeded, so the rest of the queue " +
                        $"({requestsToDownload.Count} files in total) was abandoned rather than waiting on every one of them. " +
                        CacheDomainAdvice(unservedHost));
                }

                if (ServedHostStoppedAnswering())
                {
                    throw new TimeoutException(
                        $"Gave up downloading from LANCache at {_lancacheAddress}. It served part of this game and then the last " +
                        $"{Volatile.Read(ref sourceIsDown)} requests all failed, so the rest of the queue ({requestsToDownload.Count} files " +
                        "in total) was abandoned rather than waiting on every one of them. Check that the LANCache is running and can " +
                        "reach the internet.");
                }
            }

            // Making sure the progress bar is always set to its max value, in-case some unexpected error leaves the progress bar showing as unfinished
            progressTask.Increment(progressTask.MaxValue);

            // Send a final progress report to ensure the client sees 100% completion
            var finalElapsed = DateTime.UtcNow - startTime;
            var finalBytesPerSecond = finalElapsed.TotalSeconds > 0 ? bytesDownloaded / finalElapsed.TotalSeconds : 0;
            _progress.OnDownloadProgress(new DownloadProgressInfo
            {
                AppId = progressAppId,
                AppName = progressAppName,
                TotalBytes = gameTotalBytes,
                BytesDownloaded = Interlocked.Read(ref _bytesTransferred),
                BytesPerSecond = finalBytesPerSecond,
                Elapsed = finalElapsed
            });

            return failedRequests;
        }

        private static string UpstreamHostOf(QueuedRequest chunk, Uri upstreamCdn)
            => string.IsNullOrEmpty(chunk.UpstreamHost) ? upstreamCdn.Host : chunk.UpstreamHost;

        /// <summary>
        /// True when a host that served this download sent a request in the last pass that the cache did not answer,
        /// and got no answer after that request was sent. Its group is enabled, so the cache itself stopped answering,
        /// and no host gets the cache-domain advice. A request the pass left unsent proves nothing, and neither does a
        /// 4xx file of a host that still answers.
        /// </summary>
        private bool ServedHostStoppedAnswering()
            => _unansweredHosts.Any(host => _servedHosts.ContainsKey(host.Key) && host.Value > _answeredHosts.GetValueOrDefault(host.Key));

        private static string CacheDomainAdvice(string host)
            => $"The usual cause is that the cache-domain group covering '{host}' is not enabled: Xbox game " +
               "content needs the 'windowsupdates' and 'xboxlive' groups, so enable them in your LANCache " +
               "(uklans/cache-domains) and reload. Otherwise check that the LANCache is running and can reach the internet.";

        /// <summary>
        /// Builds the lancache content request for a single 1 MB-aligned slice: <c>GET http://{lancache}{path}</c>
        /// with the upstream <c>Host</c> header and an exact-boundary <c>Range</c> header
        /// (<c>bytes={Lower}-{Upper}</c>). The Range is the crux of the fix - it makes nginx's
        /// <c>@upstream_redirect</c> forward a matching <c>$http_range</c> to delivery.mp so the slice module
        /// gets the 206 it demands. A request with no Range (or an open-ended <c>bytes=0-</c>) makes the CDN
        /// return 200 / a whole-file 206 and the slice subrequest aborts at 0 bytes.
        /// </summary>
        /// <remarks>
        /// No query parameter is ever appended, not even a cache-bust marker for a Force run.
        /// lancache's slice cache key is <c>md5($cacheidentifier$uri$slice_range)</c> where nginx
        /// <c>$uri</c> is the request path WITHOUT the query string, so any query-based cache-bust
        /// is a complete no-op against the slice key. Xbox content <c>DownloadUrl</c> values are
        /// already signed URIs (carrying P1/P2/P3/P4 params); appending a second <c>?</c> corrupts
        /// the signature and causes 403s on every retry. Retries simply re-request the identical
        /// URL; lancache will re-fetch from upstream for any stale or missing slice automatically.
        /// </remarks>
        internal static HttpRequestMessage BuildContentRequest(string lancacheAddress, QueuedRequest chunk, string upstreamHost)
        {
            var url = Path.Join($"http://{lancacheAddress}", chunk.DownloadUrl);

            var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
            // The Host header carries THIS file's upstream CDN host (files can live on different hosts).
            // Fall back to the manifest-wide host only if a request didn't capture its own.
            requestMessage.Headers.Host = upstreamHost;
            // Exact 1 MB-aligned slice range so nginx's $slice_range is matched and delivery.mp returns 206.
            requestMessage.Headers.Range = new RangeHeaderValue(chunk.LowerByteRange, chunk.UpperByteRange);
            return requestMessage;
        }

        /// <summary>
        /// Thread-safe per-file accounting for the opt-in <c>[MAP]</c> diagnostics. A package file is fetched as many
        /// parallel 1 MB slices, so this collapses those slices back to one request-log decision and one completion
        /// line: <see cref="TryMarkRequestLogged"/> returns true for exactly the first slice to reach the request log,
        /// and <see cref="TryCompleteSlice"/> returns true only for the slice that completes the file (the running
        /// byte total is then fully settled because every slice adds its bytes before incrementing the count).
        /// </summary>
        private sealed class FileDebugProgress
        {
            private long _bytesReceived;
            private int _slicesCompleted;
            private int _requestLogged;

            /// <summary>Returns true exactly once, for the first slice of the file to reach the request log.</summary>
            public bool TryMarkRequestLogged() => Interlocked.Exchange(ref _requestLogged, 1) == 0;

            /// <summary>
            /// Records a completed slice's byte count. Returns true only when this is the file's final slice
            /// (<paramref name="slicesCompleted"/> == <paramref name="expectedSlices"/>), with the fully-settled
            /// <paramref name="totalBytes"/> received across all slices.
            /// </summary>
            public bool TryCompleteSlice(long sliceBytes, int expectedSlices, out long totalBytes, out int slicesCompleted)
            {
                Interlocked.Add(ref _bytesReceived, sliceBytes);
                slicesCompleted = Interlocked.Increment(ref _slicesCompleted);
                if (slicesCompleted == expectedSlices)
                {
                    totalBytes = Interlocked.Read(ref _bytesReceived);
                    return true;
                }
                totalBytes = 0;
                return false;
            }
        }

        public void Dispose()
        {
            _client?.Dispose();
        }
    }
}
