#nullable enable

namespace XboxPrefill.Api;

/// <summary>
/// High-level programmatic API for Xbox Prefill operations.
/// </summary>
public sealed class XboxPrefillApi : IDisposable
{
    private readonly IXboxAuthProvider _authProvider;
    private readonly IPrefillProgress _progress;
    private readonly RequestBudget? _budget;
    private readonly int? _maxRequests;
    private readonly TimeProvider _clock;

    private static readonly TimeSpan CacheStatusResponseReserve = TimeSpan.FromSeconds(2);

    private XboxManager? _xboxManager;

    private List<string>? _selectedAppsCache;
    private bool _isInitialized;
    private bool _isDisposed;

    public XboxPrefillApi(
        IXboxAuthProvider authProvider,
        IPrefillProgress? progress = null,
        RequestBudget? budget = null,
        int? maxRequests = null,
        TimeProvider? clock = null)
    {
        _budget = budget;
        _maxRequests = maxRequests;
        _clock = clock ?? TimeProvider.System;
        _authProvider = authProvider ?? throw new ArgumentNullException(nameof(authProvider));
        _progress = progress ?? NullProgress.Instance;
    }

    public bool IsInitialized => _isInitialized;

    public Task PrefillAsync(PrefillRun run, CancellationToken cancellationToken)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();
        return _xboxManager!.DownloadMultipleAppsAsync(run, cancellationToken);
    }

    public string? DisplayName => _xboxManager?.DisplayName;

    /// <summary>True when a long-lived MSA refresh token is stored (the real ~90d login bound).</summary>
    public bool HasRefreshToken => _xboxManager?.HasRefreshToken ?? false;

    /// <summary>Expiry (UTC) of the short-lived (~16h) XSTS tokens; null when none minted / not logged in.</summary>
    public DateTime? XstsExpiryUtc => _xboxManager?.XstsExpiryUtc;

    /// <summary>Expiry (UTC) of the MSA refresh token (issued + ~90d); the real ~90d re-login bound. Null when none stamped / not logged in.</summary>
    public DateTime? AuthExpiryUtc => _xboxManager?.AuthExpiryUtc;

    /// <summary>
    /// Drops the XSTS tokens Xbox Live rejected, so the next login mints new ones instead of reusing them. False when
    /// the sign-in is not lost, because a newer login took the place of the refused one.
    /// </summary>
    public bool ExpireTokens(string? refusedAccessToken) => _xboxManager?.ExpireTokens(refusedAccessToken) ?? true;

    /// <summary>
    /// Initializes the API and logs into Xbox.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_isInitialized)
            return;

        _progress.OnOperationStarted("Initializing Xbox connection");
        var timer = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            BuildManager();

            await _xboxManager!.InitializeAsync(cancellationToken);
            _isInitialized = true;

            _progress.OnOperationCompleted("Initializing Xbox connection", timer.Elapsed);
            _progress.OnLog(LogLevel.Info, "Successfully logged into Xbox");
        }
        catch (Exception ex)
        {
            _progress.OnError("Failed to initialize Xbox connection", ex);
            throw;
        }
    }

    /// <summary>
    /// Non-interactive login: imports a supplied MSA refresh token + device key (PKCS#8) into the
    /// encrypted store, then mints XSTS tokens. The device-code fallback is suppressed for this path.
    /// </summary>
    public async Task InitializeWithImportAsync(string refreshToken, string? deviceKeyPkcs8, CancellationToken cancellationToken = default, CancellationToken stopToken = default)
    {
        ThrowIfDisposed();

        if (_isInitialized)
            return;

        _progress.OnOperationStarted("Initializing Xbox connection (imported credentials)");
        var timer = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            BuildManager();

            await _xboxManager!.ImportLoginAsync(refreshToken, deviceKeyPkcs8, cancellationToken, stopToken);
            _isInitialized = true;

            _progress.OnOperationCompleted("Initializing Xbox connection (imported credentials)", timer.Elapsed);
            _progress.OnLog(LogLevel.Info, "Successfully logged into Xbox (non-interactive)");
        }
        catch (Exception ex)
        {
            _progress.OnError("Failed to initialize Xbox connection from imported credentials", ex);
            throw;
        }
    }

    private void BuildManager()
    {
        var consoleAdapter = new ApiConsoleAdapter(_authProvider, _progress);

        var downloadArgs = new DownloadArguments
        {
            Force = false,
            TransferSpeedUnit = LancachePrefill.Common.Enums.TransferSpeedUnit.Bits
        };

        _xboxManager = new XboxManager(consoleAdapter, downloadArgs, _authProvider, _progress, _budget, _maxRequests);
    }

    /// <summary>
    /// Gets all games owned by the logged-in user
    /// </summary>
    public async Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        _progress.OnOperationStarted("Fetching owned games");
        var timer = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var apps = await _xboxManager!.GetAvailableGamesAsync(cancellationToken);
            var result = apps.Select(a => new OwnedGame
            {
                AppId = a.AppId,
                Name = a.Title
            }).ToList();

            _progress.OnOperationCompleted("Fetching owned games", timer.Elapsed);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _progress.OnError("Failed to fetch owned games", ex);
            throw;
        }
    }

    /// <summary>
    /// Gets CDN URL patterns for owned games.
    /// For each game, resolves the manifest URL to extract the CDN host and chunk base URL.
    /// These patterns can be used to identify which game a cached download belongs to.
    /// </summary>
    public async Task<CdnInfoResult> GetCdnInfoAsync(List<string>? appIds = null, CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        _progress.OnOperationStarted("Fetching CDN info");
        var timer = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var allGames = await _xboxManager!.GetAvailableGamesAsync(cancellationToken);

            // Filter to requested appIds if provided. An appIds entry can be missing from the owned library, for
            // example a saved selection whose title has left it; synthesize an AppInfo for those so they are still
            // resolved rather than silently dropped.
            if (appIds != null && appIds.Count > 0)
            {
                var ownedById = allGames.ToDictionary(g => g.AppId, g => g, StringComparer.OrdinalIgnoreCase);
                allGames = appIds.Distinct(StringComparer.OrdinalIgnoreCase)
                                 .Select(id => ownedById.TryGetValue(id, out var owned)
                                     ? owned
                                     : new AppInfo { AppId = id, Title = id })
                                 .ToList();
            }

            var results = new List<CdnInfo>();
            int failedApps = 0;
            var packageRequests = new PackageRequestCount();
            foreach (var app in allGames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var manifest = await _xboxManager.GetManifestDownloadUrlAsync(app, packageRequests, cancellationToken);
                    results.Add(new CdnInfo
                    {
                        AppId = app.AppId,
                        Name = app.Title,
                        CdnHost = manifest.ManifestDownloadUri.Host,
                        ChunkBaseUrl = manifest.ChunkBaseUrl,
                        FilePathFragments = manifest.FilePathFragments
                    });

                    // Opt-in [MAP] diagnostics: log the exact /filestreamingservice/files/<GUID> fragments this app
                    // emits for naming, so they can be compared against the GUIDs the daemon later requests.
                    MappingDebugLogger.LogCdnInfoEmit(_progress, app.Title, app.AppId, manifest.ManifestDownloadUri.Host, manifest.FilePathFragments);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (XboxLoginException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _progress.OnLog(LogLevel.Warning, $"Failed to get CDN info for {app.Title} ({app.AppId}): {ex.Message}");
                    // Continue with other games. Xbox did answer for a title without a package of its own, such as a
                    // bundle edition, so that one is no failed read.
                    if (ex is not ManifestException) { failedApps++; }
                }
            }

            packageRequests.ThrowIfAllForbidden();
            _progress.OnOperationCompleted("Fetching CDN info", timer.Elapsed);
            return new CdnInfoResult
            {
                Apps = results,
                FailedApps = failedApps,
                Message = $"Retrieved CDN info for {results.Count} of {allGames.Count} games"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _progress.OnError("Failed to fetch CDN info", ex);
            throw;
        }
    }

    public List<string> GetSelectedApps()
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        if (_selectedAppsCache != null)
        {
            _progress.OnLog(LogLevel.Info, $"GetSelectedApps: Returning {_selectedAppsCache.Count} cached apps");
            return _selectedAppsCache;
        }

        var fileApps = _xboxManager!.LoadPreviouslySelectedApps();
        _progress.OnLog(LogLevel.Info, $"GetSelectedApps: Loaded {fileApps.Count} apps from file");
        return fileApps;
    }

    /// <summary>
    /// Gets status of selected apps including names and download sizes.
    /// Downloads manifests to calculate actual sizes (may take a moment for many apps).
    /// </summary>
    public async Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(IReadOnlyList<CachedAppInput>? cachedApps,
        List<string>? operatingSystems = null, CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var selectedAppIds = GetSelectedApps();
        if (selectedAppIds.Count == 0)
        {
            return new SelectedAppsStatus
            {
                Apps = new List<AppStatus>(),
                TotalDownloadSize = 0,
                Message = "No apps selected"
            };
        }

        try
        {
            var allGames = await _xboxManager!.GetAvailableGamesAsync(cancellationToken);
            var gamesByAppId = allGames.ToDictionary(g => g.AppId, g => g);

            var apps = new List<AppStatus>();
            long totalDownloadSize = 0;
            var packageRequests = new PackageRequestCount();
            bool listRefused = false;

            foreach (var appId in selectedAppIds)
            {
                // An appIds entry can be missing from the owned library, for example a saved selection whose title
                // has left it; synthesize an AppInfo so it is still resolved (size + up-to-date check) instead of
                // reported as size 0.
                if (!gamesByAppId.TryGetValue(appId, out var game))
                {
                    game = new AppInfo { AppId = appId, Title = appId };
                }

                // The up-to-date check compares the game's current version, which only its package manifest carries.
                PackageManifest? manifest = null;
                try
                {
                    manifest = await _xboxManager.GetManifestDownloadUrlAsync(game, packageRequests, cancellationToken);
                    game.BuildVersion = manifest.Version;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (XboxLoginException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _progress.OnLog(LogLevel.Warning, $"Failed to get size for {game.Title}: {ex.Message}");
                }

                // A manager request carries the list the run decides from, empty included; only a request from an
                // older manager has no list, and then the container's own markers decide, as before.
                bool isMarkedUpToDate = false;
                if (cachedApps == null)
                {
                    try
                    {
                        isMarkedUpToDate = _xboxManager.IsAppUpToDate(game) == true;
                    }
                    catch (Exception ex)
                    {
                        // Without its marker nobody knows whether this game still has to be downloaded, so it has no size.
                        manifest = null;
                        if (!listRefused)
                        {
                            _progress.OnLog(LogLevel.Warning, $"Failed to read the list of downloaded games: {ex.Message}");
                        }
                        listRefused = true;
                    }
                }
                bool isUpToDate = CachedAppInput.IsUpToDateForStatus(cachedApps, appId, game.BuildVersion, isMarkedUpToDate);
                long? downloadSize = null;

                if (manifest != null && !isUpToDate)
                {
                    downloadSize = manifest.QueuedRequests.Sum(e => (long)e.DownloadSizeBytes);
                }

                bool sizeFailed = downloadSize == null && !isUpToDate;
                totalDownloadSize += downloadSize ?? 0;
                apps.Add(new AppStatus
                {
                    AppId = appId,
                    Name = game.Title,
                    DownloadSize = downloadSize ?? 0,
                    IsUpToDate = isUpToDate,
                    UnavailableReason = sizeFailed ? "Failed to calculate size" : null,
                    UnavailableReasonCode = sizeFailed ? "size-failed" : null
                });
            }

            packageRequests.ThrowIfAllForbidden();
            return new SelectedAppsStatus
            {
                Apps = apps,
                TotalDownloadSize = totalDownloadSize
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (XboxLoginException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _progress.OnError("Failed to get selected apps status", ex);
            return new SelectedAppsStatus
            {
                Apps = new List<AppStatus>(),
                TotalDownloadSize = 0,
                Message = $"Error: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Checks cache status by comparing app build versions against previously downloaded versions.
    /// Returns which apps are up-to-date and which need updating.
    /// </summary>
#pragma warning disable CA1068 // New optional wire fields follow the established cancellation-token position to preserve callers.
    public async Task<CacheStatusResult> CheckCacheStatusAsync(
        List<CachedAppInput> cachedApps,
        CancellationToken cancellationToken = default,
        DateTimeOffset? expiresAtUtc = null,
        int? version = null)
#pragma warning restore CA1068
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        if (version is not null and not 2)
        {
            throw new ArgumentOutOfRangeException(nameof(version), "Cache status version must be 2 when supplied.");
        }

        var v2 = version == 2;
        var requestedApps = v2
            ? cachedApps
            : cachedApps.DistinctBy(app => app.AppId, StringComparer.OrdinalIgnoreCase).ToList();

        if (requestedApps.Count == 0)
        {
            return new CacheStatusResult
            {
                Apps = new List<AppCacheStatus>(),
                Message = v2 ? null : "No app IDs provided",
                Version = v2 ? 2 : null
            };
        }

        var apps = new List<AppCacheStatus>();
        DateTimeOffset? inspectionEndsAt = expiresAtUtc - CacheStatusResponseReserve;
        if (inspectionEndsAt <= _clock.GetUtcNow())
        {
            if (v2)
            {
                apps.AddRange(requestedApps.Select(app => new AppCacheStatus
                {
                    AppId = app.AppId,
                    Name = app.AppId,
                    IsUpToDate = false,
                    Outcome = CacheOutcome.Unknown,
                    Reason = CacheReason.DeadlineReached
                }));
            }

            return new CacheStatusResult
            {
                Apps = apps,
                Message = v2 ? null : $"Checked {apps.Count} apps",
                Version = v2 ? 2 : null
            };
        }

        using var deadlineCancellation = inspectionEndsAt.HasValue
            ? new CancellationTokenSource(inspectionEndsAt.Value - _clock.GetUtcNow(), _clock)
            : new CancellationTokenSource();
        using var inspectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineCancellation.Token);
        var inspectionToken = inspectionCancellation.Token;

        List<AppInfo> allGames;
        try
        {
            allGames = await _xboxManager!.GetAvailableGamesAsync(inspectionToken);
            inspectionToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (deadlineCancellation.IsCancellationRequested)
        {
            if (v2)
            {
                apps.AddRange(requestedApps.Select(app => new AppCacheStatus
                {
                    AppId = app.AppId,
                    Name = app.AppId,
                    IsUpToDate = false,
                    Outcome = CacheOutcome.Unknown,
                    Reason = CacheReason.DeadlineReached
                }));
            }

            return new CacheStatusResult
            {
                Apps = apps,
                Message = v2 ? null : $"Checked {apps.Count} apps",
                Version = v2 ? 2 : null
            };
        }
        catch (XboxLoginException)
        {
            throw;
        }
        catch (Exception) when (deadlineCancellation.IsCancellationRequested)
        {
            if (v2)
            {
                apps.AddRange(requestedApps.Select(app => new AppCacheStatus
                {
                    AppId = app.AppId,
                    Name = app.AppId,
                    IsUpToDate = false,
                    Outcome = CacheOutcome.Unknown,
                    Reason = CacheReason.DeadlineReached
                }));
            }

            return new CacheStatusResult
            {
                Apps = apps,
                Message = v2 ? null : $"Checked {apps.Count} apps",
                Version = v2 ? 2 : null
            };
        }
        catch (Exception ex)
        {
            _progress.OnLog(LogLevel.Warning, $"Failed to prepare cache status inspection: {ex.Message}");
            if (v2)
            {
                apps.AddRange(requestedApps.Select(app => new AppCacheStatus
                {
                    AppId = app.AppId,
                    Name = app.AppId,
                    IsUpToDate = false,
                    Outcome = CacheOutcome.Unknown,
                    Reason = CacheReason.InspectionFailed
                }));
            }

            return new CacheStatusResult
            {
                Apps = apps,
                Message = v2 ? null : $"Checked {apps.Count} apps",
                Version = v2 ? 2 : null
            };
        }

        var gamesByAppId = allGames.ToDictionary(g => g.AppId, g => g, StringComparer.OrdinalIgnoreCase);
        var packageRequests = new PackageRequestCount();
        bool listRefused = false;
        int nextAppIndex = 0;
        for (; nextAppIndex < requestedApps.Count; nextAppIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadlineCancellation.IsCancellationRequested)
            {
                break;
            }

            var cachedApp = requestedApps[nextAppIndex];
            if (!gamesByAppId.TryGetValue(cachedApp.AppId, out var game))
            {
                game = new AppInfo { AppId = cachedApp.AppId, Title = cachedApp.AppId };
            }

            string currentRevision;
            try
            {
                currentRevision = await _xboxManager.GetCurrentRevisionAsync(game, packageRequests, inspectionToken);
                inspectionToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (deadlineCancellation.IsCancellationRequested)
            {
                break;
            }
            catch (XboxLoginException)
            {
                throw;
            }
            catch (Exception) when (deadlineCancellation.IsCancellationRequested)
            {
                break;
            }
            catch (ManifestException ex)
            {
                _progress.OnLog(LogLevel.Warning, $"Manifest unavailable for {game.Title} ({game.AppId}): {ex.Message}");
                if (v2)
                {
                    apps.Add(new AppCacheStatus
                    {
                        AppId = cachedApp.AppId,
                        Name = game.Title,
                        IsUpToDate = false,
                        Outcome = CacheOutcome.Unknown,
                        Reason = CacheReason.ManifestUnavailable
                    });
                }

                continue;
            }
            catch (Exception ex)
            {
                _progress.OnLog(LogLevel.Warning, $"Cache status inspection failed for {game.Title} ({game.AppId}): {ex.Message}");
                if (v2)
                {
                    apps.Add(new AppCacheStatus
                    {
                        AppId = cachedApp.AppId,
                        Name = game.Title,
                        IsUpToDate = false,
                        Outcome = CacheOutcome.Unknown,
                        Reason = CacheReason.InspectionFailed
                    });
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(currentRevision))
            {
                if (v2)
                {
                    apps.Add(new AppCacheStatus
                    {
                        AppId = cachedApp.AppId,
                        Name = game.Title,
                        IsUpToDate = false,
                        Outcome = CacheOutcome.Unknown,
                        Reason = CacheReason.ManifestUnavailable
                    });
                }

                continue;
            }

            bool? isUpToDate;
            if (string.IsNullOrWhiteSpace(cachedApp.Revision))
            {
                game.BuildVersion = currentRevision;
                try
                {
                    isUpToDate = _xboxManager.IsAppUpToDate(game);
                }
                catch (Exception ex)
                {
                    if (!listRefused)
                    {
                        _progress.OnLog(LogLevel.Warning, $"Failed to read the list of downloaded games: {ex.Message}");
                    }
                    listRefused = true;
                    if (v2)
                    {
                        apps.Add(new AppCacheStatus
                        {
                            AppId = cachedApp.AppId,
                            Name = game.Title,
                            IsUpToDate = false,
                            Outcome = CacheOutcome.Unknown,
                            Reason = CacheReason.InspectionFailed
                        });
                    }

                    continue;
                }
            }
            else
            {
                isUpToDate = StringComparer.Ordinal.Equals(cachedApp.Revision, currentRevision);
            }

            if (!isUpToDate.HasValue)
            {
                if (v2)
                {
                    apps.Add(new AppCacheStatus
                    {
                        AppId = cachedApp.AppId,
                        Name = game.Title,
                        IsUpToDate = false,
                        Outcome = CacheOutcome.Unknown,
                        Reason = CacheReason.NoCacheEvidence
                    });
                }

                continue;
            }

            apps.Add(new AppCacheStatus
            {
                AppId = cachedApp.AppId,
                Name = game.Title,
                IsUpToDate = isUpToDate.Value,
                Outcome = v2
                    ? isUpToDate.Value ? CacheOutcome.Current : CacheOutcome.Outdated
                    : null
            });
        }

        if (!deadlineCancellation.IsCancellationRequested)
        {
            packageRequests.ThrowIfAllForbidden();
        }

        if (v2 && nextAppIndex < requestedApps.Count)
        {
            for (; nextAppIndex < requestedApps.Count; nextAppIndex++)
            {
                var cachedApp = requestedApps[nextAppIndex];
                apps.Add(new AppCacheStatus
                {
                    AppId = cachedApp.AppId,
                    Name = gamesByAppId.TryGetValue(cachedApp.AppId, out var game) ? game.Title : cachedApp.AppId,
                    IsUpToDate = false,
                    Outcome = CacheOutcome.Unknown,
                    Reason = CacheReason.DeadlineReached
                });
            }
        }

        return new CacheStatusResult
        {
            Apps = apps,
            Message = v2 ? null : $"Checked {apps.Count} apps",
            Version = v2 ? 2 : null
        };
    }

    public void SetSelectedApps(IEnumerable<string> appIds)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var appIdList = appIds.ToList();

        _selectedAppsCache = appIdList;

        var tuiApps = appIdList.Select(id => new LancachePrefill.Common.SelectAppsTui.TuiAppInfo(id, "")
        {
            IsSelected = true
        }).ToList();

        try
        {
            _xboxManager!.SetAppsAsSelected(tuiApps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The choice is already in memory, so a Config folder that cannot be written must not refuse it.
            _progress.OnLog(LogLevel.Warning, $"Failed to save the selected apps, so they are kept in memory only: {ex.Message}");
        }
        _progress.OnLog(LogLevel.Info, $"Set {tuiApps.Count} apps for prefill (cached in memory)");
    }

    private static (int FileCount, long TotalBytes)? GetCacheStats()
    {
        var tempDir = new DirectoryInfo(AppConfig.TempDir);
        if (!tempDir.Exists)
            return null;

        // The daemon's own log lives in this folder but is not cache.
        List<FileInfo> tempFiles = tempDir.EnumerateFiles("*.*", SearchOption.AllDirectories)
            .Where(file => file.FullName != FileLogger.LogFilePath)
            .ToList();
        return (tempFiles.Count, tempFiles.Sum(e => e.Length));
    }

    // A test replaces the delete to fail it: the folder is a fixed path, and the daemon runs as root.
    internal static Action<string, bool> DeleteDirectory { get; set; } = Directory.Delete;

    public static ClearCacheResult ClearCache()
    {
        var stats = GetCacheStats();
        if (stats is not { FileCount: > 0 })
        {
            return new ClearCacheResult { Success = true, FileCount = 0, BytesCleared = 0, Message = "Cache directory is already empty" };
        }

        var (fileCount, totalBytes) = stats.Value;

        try
        {
            try
            {
                DeleteDirectory(AppConfig.TempDir, true);
            }
            // The log goes with the cache. A line logged during the delete writes the log back, and then only the folder
            // itself cannot be removed; every cache file is already gone.
            catch (IOException) when (Directory.EnumerateFileSystemEntries(AppConfig.TempDir).All(entry => entry == FileLogger.LogFilePath))
            {
            }
            Directory.CreateDirectory(AppConfig.TempDir);
            var clearedSize = ByteSize.FromBytes(totalBytes);
            return new ClearCacheResult
            {
                Success = true,
                FileCount = fileCount,
                BytesCleared = totalBytes,
                Message = $"Cleared {fileCount} files ({clearedSize.ToDecimalString()})"
            };
        }
        catch (Exception ex)
        {
            return new ClearCacheResult { Success = false, FileCount = 0, BytesCleared = 0, Message = $"Failed to clear cache: {ex.Message}" };
        }
    }

    public static ClearCacheResult GetCacheInfo()
    {
        var stats = GetCacheStats();
        if (stats == null)
        {
            return new ClearCacheResult { Success = true, FileCount = 0, BytesCleared = 0, Message = "Cache directory is empty" };
        }

        var (fileCount, totalBytes) = stats.Value;
        var cacheSize = ByteSize.FromBytes(totalBytes);

        return new ClearCacheResult
        {
            Success = true,
            FileCount = fileCount,
            BytesCleared = totalBytes,
            Message = $"Cache contains {fileCount} files ({cacheSize.ToDecimalString()})"
        };
    }

    public void Shutdown()
    {
        // Unconditional (not gated on _isInitialized): _xboxManager is constructed synchronously
        // before the MSA/XSTS login handshake completes, so a logout racing a mid-login task must
        // still be able to drop the in-memory token state even though _isInitialized never
        // flipped true.
        _xboxManager?.ClearAccount();
        _isInitialized = false;
        _progress.OnLog(LogLevel.Info, "Disconnected from Xbox");
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        Shutdown();
        _xboxManager?.Dispose();
        _isDisposed = true;
    }

    private void ThrowIfNotInitialized()
    {
        if (!_isInitialized)
            throw new InvalidOperationException("XboxPrefillApi not initialized. Call InitializeAsync first.");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }
}
