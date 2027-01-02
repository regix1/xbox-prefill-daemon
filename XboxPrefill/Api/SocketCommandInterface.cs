#nullable enable

using System.Globalization;

namespace XboxPrefill.Api;

/// <summary>
/// Command interface that uses Unix Domain Socket or TCP for IPC.
/// Handles all socket commands for the Xbox prefill daemon.
/// </summary>
public sealed class SocketCommandInterface : IAsyncDisposable
{
    private readonly SocketServer _socketServer;
    private readonly SocketAuthProvider _authProvider;
    private readonly SocketProgress _progress;
    private readonly CancellationTokenSource _cts = new();
    private readonly OwnedOperationCoordinator _prefillOperation;
    private readonly PrefillProtocol _protocol;
    private readonly Func<PrefillRun, CancellationToken, Task>? _execute;
    private readonly RequestBudget _budget;
    private readonly TimeProvider _clock;
    private readonly ItemClaims _claims = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PrefillRun> _runs = new();
    private volatile bool _authLost;
    private CancellationTokenSource? _loginCts;
    private XboxPrefillApi? _api;
    private Task? _loginTask;
    private ITimer? _renewalTimer;
    private volatile bool _isLoggedIn;
    private volatile bool _isLoggingIn;
    // Why the last sign-in failed, until the next one starts. Written under _loginLock before _isLoggingIn changes, so a
    // status that says no sign-in runs also has the reason.
    private string? _signInFailure;
    // The text the push about that failure carried. Set and cleared together with _signInFailure.
    private string? _signInFailureMessage;
    // How often in a row the save timer could not save the login. Only the timer uses it.
    private int _failedSaves;
    private bool _disposed;

    // Bumped by logout (and cancel-login) so a login task that is still unwinding (or already
    // orphaned by a cancellation that never got observed) can tell it has been superseded and must
    // not resurrect _isLoggedIn/_api for whatever now owns them. Written from the socket command
    // loop, read from thread-pool login-task continuations after an await - always accessed via
    // Interlocked, never a plain read/increment.
    private long _loginGeneration;

    // The generation of the last logout. Only a login that began before it may delete the saved sign-in when it ends.
    private long _logoutGeneration;

    // Held while a login task checks its generation and changes shared login state, and while a new
    // sign-in, logout or cancel bumps the generation and takes that state over, so neither lands in
    // the middle of the other.
    private readonly object _loginLock = new();

    // The generation of the last sign-in that failed, so a cancel that lands during its failure push
    // does not send a second, reasonless ending.
    private long _failedLoginGeneration;

    // The failure push of the last sign-in that failed. A cancel that finds no sign-in running answers only once
    // it is out, so a client reads that push before the reply and never takes it as the ending of a sign-in it
    // starts after the reply.
    private Task _failurePush = Task.CompletedTask;

    // The message that the account was refused. A sign-in starts only once it is out, so no client reads it after the
    // new sign-in's first message and takes it as the ending of that sign-in.
    private Task _refusalPush = Task.CompletedTask;

    // A sign-in whose failure is only being pushed is over: a new one may start and take over its cleanup.
    private bool LoginRunning
        => _isLoggingIn && Interlocked.Read(ref _failedLoginGeneration) != Interlocked.Read(ref _loginGeneration);

    // How long logout waits for the runs and an in-flight login task together before it finishes
    // anyway. Logout must never hang on stuck work.
    private static readonly TimeSpan LogoutLoginTaskTimeout = TimeSpan.FromSeconds(8);

    // How long a sign-in waits for the runs of the earlier account, from its start. Only a test sets it.
    internal static TimeSpan RunDrainLimit { get; set; } = TimeSpan.FromSeconds(25);

    // Above the 5 seconds a sent renewal may take and below the 7 seconds the manager waits on stop.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(6);

    private static readonly HashSet<string> PreLoginCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "login",
        "logout",
        "status",
        "cancel-login",
        "provide-credential",
        "provide-auto-login"
        , "get-operation", "cancel-prefill", "change-concurrency"
    };

    public SocketCommandInterface(string socketPath, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _protocol = PrefillProtocol.FromEnvironment(128);
        _prefillOperation = new OwnedOperationCoordinator(_protocol.MaxConcurrentRuns);
        _budget = new RequestBudget(_protocol.MaxConcurrentRequests);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(socketPath, _progress);
        _authProvider = new SocketAuthProvider(_socketServer, _progress);
        _socketServer.OnCommand = HandleCommandAsync;
        _socketServer.CommandLaneSelector = SelectCommandLane;

        _progress.SocketServer = _socketServer;
    }

    public SocketCommandInterface(int tcpPort, TimeProvider? clock = null)
        : this(tcpPort, PrefillProtocol.FromEnvironment(128), null, clock)
    {
    }

    internal SocketCommandInterface(
        int tcpPort,
        PrefillProtocol protocol,
        Func<PrefillRun, CancellationToken, Task>? execute,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _protocol = protocol;
        _execute = execute;
        _isLoggedIn = execute != null;
        _prefillOperation = new OwnedOperationCoordinator(_protocol.MaxConcurrentRuns);
        _budget = new RequestBudget(_protocol.MaxConcurrentRequests);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(tcpPort, _progress);
        _authProvider = new SocketAuthProvider(_socketServer, _progress);
        _socketServer.OnCommand = HandleCommandAsync;
        _socketServer.CommandLaneSelector = SelectCommandLane;

        _progress.SocketServer = _socketServer;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        _progress.OnLog(LogLevel.Info, "Starting socket command interface...");

        await _socketServer.StartAsync(cancellationToken);
        _renewalTimer = _clock.CreateTimer(
            _ => RetryUnsavedLogin(),
            null,
            Handlers.XboxAccountManager.SaveRetryDelays[0],
            Timeout.InfiniteTimeSpan);

        await BroadcastStatusAsync("awaiting-login", "Login required before other commands can be executed");

        _progress.OnLog(LogLevel.Info, "Socket command interface started - awaiting login");
    }

    public async Task StopAsync()
    {
        long stopStart = Stopwatch.GetTimestamp();
        _renewalTimer?.Dispose();
        _renewalTimer = null;
        await _cts.CancelAsync();

        Task prefillsDrain = _prefillOperation.CancelAllAndWaitAsync();
        Task loginDrain = _loginTask ?? Task.CompletedTask;
        Task serverDrain = _socketServer.StopAsync();
        Task allDrains = Task.WhenAll(prefillsDrain, loginDrain, serverDrain);

        TimeSpan Remaining()
        {
            TimeSpan left = StopTimeout - Stopwatch.GetElapsedTime(stopStart);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        TimeSpan renewalWait = Remaining();
        if (renewalWait > TimeSpan.FromSeconds(5))
        {
            renewalWait = TimeSpan.FromSeconds(5);
        }

        Task drainsDone = await Task.WhenAny(allDrains, Task.Delay(renewalWait, CancellationToken.None));
        bool saveFinished = false;
        TimeSpan saveBudget = Remaining();
        if (saveBudget > TimeSpan.Zero)
        {
            Task saveTask = Task.Run(() => TrySaveUnsavedRenewal(wait: true));
            saveFinished = await Task.WhenAny(saveTask, Task.Delay(saveBudget, CancellationToken.None)) == saveTask;
        }

        if (drainsDone != allDrains && !allDrains.IsCompleted)
        {
            TimeSpan remaining = Remaining();
            if (remaining > TimeSpan.Zero)
            {
                await Task.WhenAny(allDrains, Task.Delay(remaining, CancellationToken.None));
            }
        }

        if (loginDrain.IsFaulted)
        {
            _progress.OnLog(LogLevel.Debug, $"Login task failed during stop: {loginDrain.Exception?.GetBaseException().Message}");
        }

        if (!allDrains.IsCompleted || !saveFinished)
        {
            _progress.OnLog(LogLevel.Warning, "Stop limit reached with work still running; exiting without disposing it");
            // The process ends now, and DisposeAsync checks _disposed so it leaves resources held by running work alone.
            _disposed = true;
            return;
        }

        if (prefillsDrain.IsFaulted) await prefillsDrain;
        if (serverDrain.IsFaulted) await serverDrain;
        _progress.OnLog(LogLevel.Info, "Socket command interface stopped");
    }

    // Runs on the save timer and sets it again. While every login is saved it only looks, at the pace of the first delay,
    // so a save that fails is tried again that soon.
    private void RetryUnsavedLogin()
    {
        if (Handlers.XboxAccountManager.HasUnsavedLogin) { TrySaveUnsavedRenewal(wait: false); }
        _failedSaves = Handlers.XboxAccountManager.HasUnsavedLogin ? _failedSaves + 1 : 0;

        IReadOnlyList<TimeSpan> delays = Handlers.XboxAccountManager.SaveRetryDelays;
        _renewalTimer?.Change(delays[Math.Min(_failedSaves, delays.Count - 1)], Timeout.InfiniteTimeSpan);
    }

    private void TrySaveUnsavedRenewal(bool wait)
    {
        if (Handlers.XboxAccountManager.SaveUnsavedRenewal(wait))
        {
            _progress.OnLog(LogLevel.Info, "Saved previously unsaved Xbox login renewal");
        }
    }

    internal async Task<CommandResponse> HandleCommandAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        _progress.OnLog(LogLevel.Debug, $"Processing command: {request.Type} (ID: {request.Id})");

        XboxPrefillApi? api = _api;

        if (!_isLoggedIn && !PreLoginCommands.Contains(request.Type))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Authentication required. Please login first.",
                RequiresLogin = true,
                CompletedAt = DateTime.UtcNow
            };
        }

        try
        {
            CommandResponse response = request.Type.ToLowerInvariant() switch
            {
                "login" => await HandleLoginAsync(request),
                "logout" => await HandleLogoutAsync(request),
                "cancel-login" => await HandleCancelLoginAsync(request),
                "cancel-prefill" => await HandleCancelPrefillAsync(request, cancellationToken),
                "change-concurrency" => await HandleChangeConcurrencyAsync(request, cancellationToken),
                "provide-credential" => HandleProvideCredential(request),
                "provide-auto-login" => await HandleProvideAutoLoginAsync(request, cancellationToken),
                "status" => HandleStatus(request),
                "get-operation" => HandleGetOperation(request),
                "get-owned-games" => await HandleGetOwnedGamesAsync(request, cancellationToken),
                "get-cdn-info" => await HandleGetCdnInfoAsync(request, cancellationToken),
                "get-selected-apps" => HandleGetSelectedApps(request),
                "set-selected-apps" => HandleSetSelectedApps(request),
                "get-selected-apps-status" => await HandleGetSelectedAppsStatusAsync(request, cancellationToken),
                "prefill" => await HandlePrefillAsync(request, cancellationToken),
                "clear-cache" => HandleClearCache(request),
                "get-cache-info" => HandleGetCacheInfo(request),
                "check-cache-status" => await HandleCheckCacheStatusAsync(request, cancellationToken),
                "shutdown" => await HandleShutdownAsync(request, cancellationToken),
                _ => new CommandResponse
                {
                    Id = request.Id,
                    Success = false,
                    Error = $"Unknown command type: {request.Type}",
                    CompletedAt = DateTime.UtcNow
                }
            };
            return SessionEnded(request, api) ? SignedOut(request) : response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (SessionEnded(request, api))
        {
            _progress.OnLog(LogLevel.Info, $"Command {request.Type} ended by a sign-out: {ex.Message}");
            return SignedOut(request);
        }
        catch (XboxLoginException ex)
        {
            _progress.OnLog(LogLevel.Error, $"Error handling command {request.Type}: {ex.Message}");
            bool lost = await LoseSignInAsync(api, ex.RefusedAccessToken);
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = lost ? ex.Message : "The Xbox login was renewed while this command ran. Please try again.",
                ErrorCode = lost ? "auth-lost" : null,
                RequiresLogin = lost,
                CompletedAt = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            _progress.OnLog(LogLevel.Error, $"Error handling command {request.Type}: {ex.Message}");
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = ex.Message,
                ErrorCode = ex.Message is "instance-changed" or "ambiguous-operation" ? ex.Message : null,
                CompletedAt = DateTime.UtcNow
            };
        }
    }

    // A log out waits for the runs but not for the reads, so the session a read started on can end under it.
    private bool SessionEnded(CommandRequest request, XboxPrefillApi? api)
        => (!_isLoggedIn || api is { IsInitialized: false }) && SelectCommandLane(request) == DaemonCommandLane.Concurrent;

    private static CommandResponse SignedOut(CommandRequest request) => new()
    {
        Id = request.Id,
        Success = false,
        Error = "Authentication required. Please login first.",
        ErrorCode = "auth-lost",
        RequiresLogin = true,
        CompletedAt = DateTime.UtcNow
    };

    /// <summary>
    /// Signs the daemon out after Xbox Live refused the session's tokens: they are dropped, so the next login mints new
    /// ones, and every run ends as auth-lost. Only the first refusal of the session that is still in place counts; a
    /// command can outlive its session and must not end the one that replaced it.
    /// </summary>
    /// <returns>
    /// Whether the session of the command is lost. False when it goes on with a newer login than the refused one, and
    /// then nothing changes.
    /// </returns>
    private async Task<bool> LoseSignInAsync(XboxPrefillApi? api, string? refusedAccessToken)
    {
        var refusalPush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_loginLock)
        {
            if (!ReferenceEquals(api, _api) || _authLost) { return true; }

            // Before the flags: until they change a login answers "Already logged in", so none reads the refused tokens,
            // and a refusal that comes too late leaves them as they are.
            try
            {
                if (api?.ExpireTokens(refusedAccessToken) == false) { return false; }
            }
            catch (Exception ex)
            {
                _progress.OnLog(LogLevel.Warning, $"Could not drop the refused tokens from disk: {ex.Message}");
            }
            _authLost = true;
            // Before the flag: a login that sees it down waits for this message.
            _refusalPush = refusalPush.Task;
            _isLoggedIn = false;
        }
        try
        {
            foreach (PrefillRun active in _runs.Values)
            {
                active.TryChooseTerminal("failed", "auth-lost");
                _prefillOperation.Cancel(active.OperationId, _protocol.DaemonInstanceId);
            }
            await BroadcastStatusAsync("auth-required", "Xbox authentication is required");
        }
        finally
        {
            refusalPush.SetResult();
        }
        return true;
    }

    private static DaemonCommandLane SelectCommandLane(CommandRequest request)
        => request.Type.ToLowerInvariant() switch
        {
            "cancel-login" or "cancel-prefill" or "change-concurrency" or "status" or "get-operation" or "shutdown"
                => DaemonCommandLane.Control,
            "get-owned-games" or "get-cdn-info" or "get-selected-apps" or
            "get-selected-apps-status" or "get-cache-info" or "check-cache-status"
                => DaemonCommandLane.Concurrent,
            _ => DaemonCommandLane.Serialized
        };

    private async Task<CommandResponse> HandleLoginAsync(CommandRequest request)
    {
        if (_isLoggedIn)
        {
            _progress.OnLog(LogLevel.Info, "Already logged in");
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Already logged in",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (LoginRunning)
        {
            _progress.OnLog(LogLevel.Info, "Login already in progress");
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Login already in progress",
                CompletedAt = DateTime.UtcNow
            };
        }

        await StartSignInAsync("Login", static (api, _, cancellationToken) => api.InitializeAsync(cancellationToken));

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Login started - awaiting credentials",
            CompletedAt = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Starts the sign-in of <c>login</c> or <c>provide-auto-login</c> in <see cref="_loginTask"/>, and returns once a
    /// message about a refused account is out. The state is set first, so a status, a cancel, a log out and a second
    /// sign-in know this one from the start; everything it has to wait for is inside its task.
    /// </summary>
    /// <param name="name">The kind of sign-in, for the log and the push of a failure.</param>
    /// <param name="signInAsync">
    /// Signs the new session in. Gets the token of the daemon's stop, and the one that also ends with a cancel.
    /// </param>
    private async Task StartSignInAsync(string name, Func<XboxPrefillApi, CancellationToken, CancellationToken, Task> signInAsync)
    {
        var api = new XboxPrefillApi(
            _authProvider,
            _progress,
            _budget,
            _protocol.MaxConcurrentRequests,
            _clock);
        Task refusalPush;
        lock (_loginLock)
        {
            _progress.OnLog(LogLevel.Info, $"{name}: starting via socket...");
            // Captured now: if logout runs before this task settles, it bumps _loginGeneration so a
            // late-completing (superseded) task can tell and must not touch shared login state. A failed
            // sign-in still pushing its failure is superseded the same way and leaves this one alone.
            long loginGeneration = Interlocked.Increment(ref _loginGeneration);
            refusalPush = _refusalPush;
            XboxPrefillApi? earlier = _api;
            _api = api;
            _isLoggingIn = true;
            _signInFailure = null;
            _signInFailureMessage = null;

            _loginCts?.Dispose();
            CancellationToken stopToken = _cts.Token;
            CancellationTokenSource loginCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            _loginCts = loginCts;
            CancellationToken cancellationToken = loginCts.Token;

            _loginTask = Task.Run(async () =>
            {
                bool runsEnded = false;
                try
                {
                    // Before the login file is read, so the last save of a run that is still stopping is in it.
                    try
                    {
                        await Task.WhenAll(refusalPush, EndRunsThenCloseAsync(earlier)).WaitAsync(RunDrainLimit, cancellationToken);
                    }
                    catch (TimeoutException)
                    {
                        throw new InvalidOperationException("A prefill of the earlier account is still stopping. Please try again in a moment.");
                    }
                    runsEnded = true;

                    await signInAsync(api, stopToken, cancellationToken);

                    lock (_loginLock)
                    {
                        if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                        {
                            _progress.OnLog(LogLevel.Info, $"{name} superseded by logout - discarding orphaned session");
                            DisposeOrphanedApi(api, loginGeneration);
                            return;
                        }

                        _isLoggedIn = true;
                        _authLost = false;
                        _isLoggingIn = false;
                    }
                    _progress.OnLog(LogLevel.Info, $"{name} successful - commands now available");

                    await BroadcastStatusAsync("logged-in", "Authenticated and ready for commands", api.DisplayName,
                        reasonCode: Handlers.XboxAccountManager.LoginSaveFailure);
                }
                // An HttpClient timeout also throws a cancel exception without the login's token set; that is a
                // failure, so it goes to the failure arm and carries login-failed.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    _progress.OnLog(LogLevel.Info, $"{name} canceled");
                    lock (_loginLock)
                    {
                        if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                        {
                            DisposeOrphanedApi(api, loginGeneration);
                            return;
                        }
                        // Only a stop of the daemon gets here, and it sends nothing: a client would read the end of the
                        // sign-in as a person's cancel, which cancel-login announces itself.
                        CleanupApiInstance();
                    }
                }
                catch (Exception ex)
                {
                    string message = $"{name} failed: {ex.Message}";
                    _progress.OnLog(LogLevel.Error, message);
                    string? signInFailure = !runsEnded ? "prefill-active"
                        : ex is LoginFileUnreadableException ? LoginFileUnreadableException.ReasonCode : null;
                    var failurePush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_loginLock)
                    {
                        if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                        {
                            DisposeOrphanedApi(api, loginGeneration);
                            return;
                        }
                        // Marks this sign-in over, so a new one may start during the push and own the cleanup.
                        Interlocked.Exchange(ref _failedLoginGeneration, loginGeneration);
                        _failurePush = failurePush.Task;
                        _signInFailure = signInFailure;
                        _signInFailureMessage = message;
                    }
                    if (!stopToken.IsCancellationRequested)
                    {
                        await BroadcastStatusAsync("awaiting-login", message, errorCode: "login-failed", reasonCode: signInFailure);
                    }
                    failurePush.SetResult();
                    lock (_loginLock)
                    {
                        if (loginGeneration == Interlocked.Read(ref _loginGeneration))
                            CleanupApiInstance();
                    }
                }
                finally
                {
                    lock (_loginLock)
                    {
                        if (ReferenceEquals(_loginCts, loginCts))
                        {
                            _loginCts = null;
                        }
                    }
                    loginCts.Dispose();
                }
                // Always enter the body so finally disposes loginCts; the task outlives the command.
            }, CancellationToken.None);
        }
        await refusalPush;
    }

    /// <summary>
    /// Cancels every run, and closes the session they used once they have ended. Takes no token, because the session has
    /// to be closed also when the caller gives up waiting. Never touches the state of the sign-in, which can belong to a
    /// newer one by then.
    /// </summary>
    private async Task EndRunsThenCloseAsync(XboxPrefillApi? session)
    {
        await _prefillOperation.CancelAllAndWaitAsync();
        // On the pool, because a close waits for a save that is under way.
        await Task.Run(() =>
        {
            try
            {
                session?.Dispose();
            }
            catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error during API cleanup: {ex.Message}"); }
        });
    }

    // Takes no token: a log out that began has to finish, also when the client that asked for it is gone.
    private async Task<CommandResponse> HandleLogoutAsync(CommandRequest request)
    {
        XboxPrefillApi? session;
        Task signIn;
        lock (_loginLock)
        {
            // Before anything ends: when the saved login cannot be deleted this throws, the log out is answered as failed,
            // and the session stays as it was. From here on no sign-in and no run that began before can save its login,
            // however late it ends.
            lock (Handlers.XboxAccountManager.StoreLock)
            {
                EraseAccountStore();
                Handlers.XboxAccountManager.ForgetSignIns();
            }

            // A running sign-in closes its own session when it ends. Asked before the generation changes, because one
            // that already failed no longer does that once its generation is over.
            session = LoginRunning ? null : _api;
            signIn = _isLoggingIn && _loginTask != null ? Task.WhenAny(_loginTask) : Task.CompletedTask;

            // Bump the generation so any login task still unwinding (or one that never observes
            // the cancellation below) cannot resurrect _isLoggedIn/_api once it finally settles.
            Interlocked.Exchange(ref _logoutGeneration, Interlocked.Increment(ref _loginGeneration));
            // The store refuses a renewal that ends during the wait below, and that is no account Xbox Live refused.
            _authLost = true;
            _signInFailure = null;
            _signInFailureMessage = null;
        }

        // Bounded wait for the runs and the login task together. Stuck work must never hang logout -
        // what doesn't finish in time goes on alone, and can neither save a login nor resurrect state.
        Task limit = Task.Delay(LogoutLoginTaskTimeout, CancellationToken.None);
        Task runs = EndRunsThenCloseAsync(session);

        // Logout while a login is in progress: cancel it the same way cancel-login does, then
        // fall through to the same cleanup + credential wipe below (cancel-then-forget). Xbox
        // previously had no such logic (unlike steam/epic) - this was the "weakest" daemon per the
        // complete-forget audit.
        if (_isLoggingIn)
        {
            _authProvider.CancelPendingRequest();

            try
            {
                if (_loginCts != null) await _loginCts.CancelAsync();
            }
            catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error canceling login CTS: {ex.Message}"); }

            await Task.WhenAny(signIn, limit);
            // The sign-in is over now, however long the runs still take.
            lock (_loginLock) { _isLoggingIn = false; }
        }
        await Task.WhenAny(runs, limit);

        lock (_loginLock)
        {
            _api = null;
            _isLoggedIn = false;
        }

        // Wipe the persisted account file AND its storage.key so the refresh token cannot linger
        // (or be silently re-decrypted by a later login re-using the same key) after logout.
        // Session 20260703-221336-2070027597 (RC6): logout previously deleted only the account
        // file, leaving storage.key on disk - any subsequent login re-persisted a token the SAME
        // key could still decrypt, making the erase-on-stop/clear-logins policy incomplete.
        lock (Handlers.XboxAccountManager.StoreLock)
        {
            // Also when the delete throws: a login that is only in memory must not be written after a log out.
            try { EraseAccountStore(_progress); }
            finally { Handlers.XboxAccountManager.ForgetSignIns(); }
        }

        _progress.OnLog(LogLevel.Info, "Logged out");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Logged out successfully",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleCancelLoginAsync(CommandRequest request)
    {
        // The check and the bump are one step, so a failure arm cannot mark the sign-in failed and
        // push its ending between them.
        Task? failurePush = null;
        lock (_loginLock)
        {
            if (!LoginRunning)
            {
                failurePush = _failurePush;
            }
            else
            {
                _progress.OnLog(LogLevel.Info, "Canceling login...");

                // Bump the generation first, same as logout: a login task that races past this
                // cancellation (or whose exception is swallowed) must not be able to resurrect
                // _isLoggedIn/_api once it finally settles, even though this handler isn't a logout.
                Interlocked.Increment(ref _loginGeneration);
            }
        }
        if (failurePush != null)
        {
            await failurePush;
            return new CommandResponse { Id = request.Id, Success = true, Message = "No login in progress" };
        }

        _authProvider.CancelPendingRequest();

        try
        {
            if (_loginCts != null) await _loginCts.CancelAsync();
        }
        catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error canceling login CTS: {ex.Message}"); }

        CleanupApiInstance();
        await BroadcastStatusAsync("awaiting-login", "Login canceled - ready for new attempt");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Login canceled",
            CompletedAt = DateTime.UtcNow
        };
    }

    private Task<CommandResponse> HandleCancelPrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        var instance = request.Parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty;
        _protocol.ValidateInstance(instance);
        var snapshot = _prefillOperation.Cancel(operationId, instance);
        return Task.FromResult(new CommandResponse
        {
            Id = request.Id,
            Success = snapshot != null,
            Data = snapshot,
            Error = snapshot == null ? "operation-not-found" : null,
            ErrorCode = snapshot == null ? "operation-not-found" : null
        });
    }

    private Task<CommandResponse> HandleChangeConcurrencyAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        var instance = request.Parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty;
        _protocol.ValidateInstance(instance);
        var limit = PrefillProtocol.ParseRequestLimit(request.Parameters.GetValueOrDefault("maxConcurrency"));
        var snapshot = _prefillOperation.ChangeConcurrency(operationId, instance, limit, _budget);
        return Task.FromResult(new CommandResponse
        {
            Id = request.Id,
            Success = snapshot != null,
            Data = snapshot,
            Error = snapshot == null ? "operation-not-found" : null,
            ErrorCode = snapshot == null ? "operation-not-found" : null
        });
    }

    private CommandResponse HandleProvideCredential(CommandRequest request)
    {
        var challengeId = request.Parameters?.GetValueOrDefault("challengeId");
        var clientPublicKey = request.Parameters?.GetValueOrDefault("clientPublicKey");
        var encryptedCredential = request.Parameters?.GetValueOrDefault("encryptedCredential");
        var nonce = request.Parameters?.GetValueOrDefault("nonce");
        var tag = request.Parameters?.GetValueOrDefault("tag");

        if (string.IsNullOrEmpty(challengeId) || string.IsNullOrEmpty(clientPublicKey) ||
            string.IsNullOrEmpty(encryptedCredential) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(tag))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Missing required credential parameters",
                CompletedAt = DateTime.UtcNow
            };
        }

        var response = new EncryptedCredentialResponse
        {
            ChallengeId = challengeId,
            ClientPublicKey = clientPublicKey,
            EncryptedCredential = encryptedCredential,
            Nonce = nonce,
            Tag = tag
        };

        _authProvider.ReceiveCredential(response);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Credential received",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleProvideAutoLoginAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        if (_isLoggedIn)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Already logged in",
                CompletedAt = DateTime.UtcNow
            };
        }

        var challengeId = request.Parameters?.GetValueOrDefault("challengeId");
        var clientPublicKey = request.Parameters?.GetValueOrDefault("clientPublicKey");
        var encryptedCredential = request.Parameters?.GetValueOrDefault("encryptedCredential");
        var nonce = request.Parameters?.GetValueOrDefault("nonce");
        var tag = request.Parameters?.GetValueOrDefault("tag");

        // Step 1: no encrypted payload yet — issue a challenge over the existing secure channel and return
        // the server public key so the caller can encrypt the refresh token + device key against it.
        if (string.IsNullOrEmpty(encryptedCredential))
        {
            var challenge = await _authProvider.IssueAutoLoginChallengeAsync(cancellationToken);
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Auto-login challenge issued - resend provide-auto-login with the encrypted payload",
                Data = challenge,
                CompletedAt = DateTime.UtcNow
            };
        }

        // Step 2: decrypt the supplied payload using the same ECDH + AES-GCM exchange as interactive auth.
        if (string.IsNullOrEmpty(challengeId) || string.IsNullOrEmpty(clientPublicKey) ||
            string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(tag))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Missing required encrypted auto-login parameters",
                CompletedAt = DateTime.UtcNow
            };
        }

        var encResponse = new EncryptedCredentialResponse
        {
            ChallengeId = challengeId,
            ClientPublicKey = clientPublicKey,
            EncryptedCredential = encryptedCredential,
            Nonce = nonce,
            Tag = tag
        };

        var plaintext = _authProvider.DecryptAutoLoginPayload(encResponse);
        if (string.IsNullOrEmpty(plaintext))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Failed to decrypt auto-login payload (expired or invalid challenge)",
                CompletedAt = DateTime.UtcNow
            };
        }

        AutoLoginPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(plaintext, DaemonSerializationContext.Default.AutoLoginPayload);
        }
        catch (JsonException ex)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = $"Malformed auto-login payload: {ex.Message}",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (payload == null || string.IsNullOrEmpty(payload.RefreshToken))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Auto-login payload missing refreshToken",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (LoginRunning)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "A login is already in progress",
                ErrorCode = "login-in-progress",
                CompletedAt = DateTime.UtcNow
            };
        }

        await StartSignInAsync("Auto-login", (api, stopToken, signInToken)
            => api.InitializeWithImportAsync(payload.RefreshToken, payload.DeviceKeyPkcs8, signInToken, stopToken));

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Auto-login started",
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleStatus(CommandRequest request)
    {
        // Read before the values below: a login that succeeds sets _isLoggedIn before it clears _isLoggingIn, so a reply
        // never says neither while a login is succeeding, and one that failed sets its reason before that.
        bool isLoggingIn = _isLoggingIn;
        bool isLoggedIn = _isLoggedIn;

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = new StatusData
            {
                IsLoggingIn = isLoggingIn,
                SignInFailure = _signInFailure,
                SignInFailureMessage = _signInFailureMessage,
                IsLoggedIn = isLoggedIn,
                LoginSaveFailure = Handlers.XboxAccountManager.LoginSaveFailure,
                IsInitialized = _api?.IsInitialized ?? false,
                IsPrefilling = _prefillOperation.IsRunning,
                ProtocolVersion = PrefillProtocol.Version,
                Features = PrefillProtocol.Features
                    .Append("cacheStatusV2")
                    .Append("addressProbe")
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                DaemonInstanceId = _protocol.DaemonInstanceId,
                MaxConcurrentRuns = _protocol.MaxConcurrentRuns,
                MaxConcurrentRequests = _protocol.MaxConcurrentRequests,
                ActiveOperations = _prefillOperation.GetActiveOperations(),
                RecentOperations = _prefillOperation.GetRecentOperations(),
                // The real login bound is the MSA refresh token (~90d sliding). It is stamped on every
                // login/refresh as (issued time + 90d) and surfaced here; the short XSTS expiry is surfaced
                // separately via XstsExpiryUtc while logged in.
                AuthExpiryUtc = isLoggedIn ? _api?.AuthExpiryUtc : null,
                XstsExpiryUtc = isLoggedIn ? _api?.XstsExpiryUtc : null,
                AccountDisplayName = isLoggedIn ? _api?.DisplayName : null
            },
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetOwnedGamesAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();
        var games = await _api!.GetOwnedGamesAsync(cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = games,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetCdnInfoAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();

        // Optional: filter by specific appIds
        List<string>? appIds = null;
        if (request.Parameters?.TryGetValue("appIds", out var appIdsJson) == true && !string.IsNullOrEmpty(appIdsJson))
        {
            appIds = JsonSerializer.Deserialize(appIdsJson, DaemonSerializationContext.Default.ListString);
        }

        var result = await _api!.GetCdnInfoAsync(appIds, cancellationToken);
        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = result,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetSelectedApps(CommandRequest request)
    {
        EnsureLoggedIn();
        var selected = _api!.GetSelectedApps();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = selected,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleSetSelectedApps(CommandRequest request)
    {
        EnsureLoggedIn();

        var appIdsJson = request.Parameters?.GetValueOrDefault("appIds");
        if (string.IsNullOrEmpty(appIdsJson))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds parameter required",
                CompletedAt = DateTime.UtcNow
            };
        }

        var appIds = JsonSerializer.Deserialize(appIdsJson, DaemonSerializationContext.Default.ListString);
        if (appIds == null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds must be a JSON array",
                CompletedAt = DateTime.UtcNow
            };
        }

        // An empty array is a valid request: it clears the current selection.
        _api!.SetSelectedApps(appIds);
        _progress.OnLog(LogLevel.Info, $"Set {appIds.Count} selected apps");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Apps selected",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetSelectedAppsStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();

        List<string>? operatingSystems = null;
        var osParam = request.Parameters?.GetValueOrDefault("os");
        if (!string.IsNullOrEmpty(osParam))
        {
            operatingSystems = osParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        var status = await _api!.GetSelectedAppsStatusAsync(PrefillRun.ParseCachedApps(request), operatingSystems,
            cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandlePrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Parameters?.GetValueOrDefault("protocolVersion") != "2")
            return new CommandResponse { Id = request.Id, Success = false, ErrorCode = "daemon-outdated", Error = "This daemon only accepts protocol version 2.", CompletedAt = DateTime.UtcNow };

        EnsureLoggedIn();

        // A bad limit answers its own code; Capture then parses the same value into the run's options.
        if (request.Parameters?.TryGetValue("maxConcurrency", out var limit) == true)
        {
            try { _ = PrefillProtocol.ParseRequestLimit(limit); }
            catch (ArgumentException ex) { return new CommandResponse { Id = request.Id, Success = false, Error = ex.Message, ErrorCode = "invalid-concurrency", CompletedAt = DateTime.UtcNow }; }
        }

        var captured = PrefillRun.Capture(request, _protocol);
        var api = _api!;
        var run = new PrefillRun(request.Id, _protocol, captured, _budget, _claims, _progress,
            (snapshot, token) => _socketServer.BroadcastProgressAsync(new ProgressEvent(ToProgress(snapshot)), token));
        var admission = await _prefillOperation.StartAsync(request.Id, PrefillProtocol.Fingerprint(captured), run.Progress,
            async token =>
            {
                _runs.TryAdd(run.OperationId, run);
                try
                {
                    if (_authLost) throw new XboxLoginException("Xbox re-login required.");
                    // The manager records the address the cache logs for this request as the run's prefill address,
                    // which works in every network setup without the manager knowing which. A failed send is logged
                    // inside; a cache that cannot be found fails the run here, as the first download's lookup would.
                    await LancacheIpResolver.SendRunProbeAsync(new ApiConsoleAdapter(_authProvider, run),
                        AppConfig.XboxTriggerDomain, run.OperationId, token);
                    if (_execute != null) await _execute(run, token);
                    else await api.PrefillAsync(run, token);
                }
                catch (XboxLoginException ex)
                {
                    // Asked first: a refusal that comes too late fails this run and keeps the sign-in.
                    bool lost = await LoseSignInAsync(api, ex.RefusedAccessToken);
                    run.TryChooseTerminal("failed", lost ? "auth-lost" : "download-failed");
                    throw;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    run.TryChooseTerminal("canceled");
                    throw;
                }
                catch (Exception ex)
                {
                    _progress.OnLog(LogLevel.Error, $"Prefill failed: {ex.Message}");
                    var reason = ex switch
                    {
                        LancacheNotFoundException => "lancache-not-found",
                        TimeoutException => "download-timeout",
                        IOException => "cache-write-failed",
                        _ => "download-failed"
                    };
                    run.TryChooseTerminal("failed", reason);
                    throw;
                }
                finally
                {
                    await run.CompleteAsync();
                    _runs.TryRemove(run.OperationId, out _);
                }
            }, _cts.Token);
        return new CommandResponse
        {
            Id = request.Id,
            Success = admission.Accepted || admission.Replayed,
            Error = admission.Error,
            ErrorCode = admission.Error,
            Data = admission.Operation == null ? null : new PrefillStart
            {
                RunId = request.Id,
                DaemonInstanceId = _protocol.DaemonInstanceId,
                State = admission.Replayed ? admission.Operation.State : "running"
            }
        };
    }

    private CommandResponse HandleGetOperation(CommandRequest request)
    {
        var parameters = request.Parameters ?? throw new ArgumentException("Missing operation parameters.", nameof(request));
        _protocol.ValidateInstance(parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty);
        var operationId = parameters.GetValueOrDefault("operationId") ?? string.Empty;
        var offset = parameters.TryGetValue("offset", out var start) ? int.Parse(start, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var limit = parameters.TryGetValue("limit", out var count) ? int.Parse(count, System.Globalization.CultureInfo.InvariantCulture) : 100;
        var operation = _prefillOperation.GetOperation(operationId, offset, limit);
        return new CommandResponse
        {
            Id = request.Id,
            Success = operation != null,
            Data = operation,
            Error = operation == null ? "operation-not-found" : null,
            ErrorCode = operation == null ? "operation-not-found" : null
        };
    }

    private static PrefillProgressUpdate ToProgress(RunSnapshot snapshot) => new()
    {
        OperationId = snapshot.OperationId,
        DaemonInstanceId = snapshot.DaemonInstanceId,
        Sequence = snapshot.Sequence,
        State = snapshot.State,
        Reason = snapshot.Reason ?? snapshot.CurrentItem?.Reason,
        StartedAt = snapshot.StartedAt,
        UpdatedAt = snapshot.UpdatedAt.UtcDateTime,
        CurrentAppId = snapshot.CurrentItem?.AppId,
        CurrentAppName = snapshot.CurrentItem?.Name,
        TotalBytes = snapshot.CurrentItem?.TotalBytes ?? 0,
        CacheRevision = snapshot.CurrentItem?.CacheRevision,
        BytesDownloaded = snapshot.CurrentItem?.BytesTransferred ?? 0,
        PercentComplete = snapshot.CurrentItem?.TotalBytes > 0
            ? Math.Min(100, 100.0 * snapshot.CurrentItem.BytesTransferred / snapshot.CurrentItem.TotalBytes.Value) : 0,
        TotalTime = snapshot.UpdatedAt - snapshot.StartedAt,
        Result = snapshot.CurrentItem?.Result,
        TotalApps = snapshot.TotalApps,
        UpdatedApps = snapshot.CompletedApps,
        AlreadyUpToDate = snapshot.CachedApps,
        FailedApps = snapshot.FailedApps,
        SkippedApps = snapshot.SkippedApps,
        CanceledApps = snapshot.CanceledApps,
        TotalBytesTransferred = snapshot.BytesTransferred,
        CurrentItem = snapshot.CurrentItem
    };

    private CommandResponse HandleClearCache(CommandRequest request)
    {
        if (_prefillOperation.IsRunning) return new CommandResponse { Id = request.Id, Success = false, Error = "A prefill is in progress", ErrorCode = "prefill-active" };
        var result = XboxPrefillApi.ClearCache();

        return new CommandResponse
        {
            Id = request.Id,
            Success = result.Success,
            ErrorCode = result.Success ? null : "clear-failed",
            Data = result,
            Message = result.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetCacheInfo(CommandRequest request)
    {
        var info = XboxPrefillApi.GetCacheInfo();

        return new CommandResponse
        {
            Id = request.Id,
            Success = info.Success,
            Data = info,
            Message = info.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleCheckCacheStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();

        int? version = null;
        var versionText = request.Parameters?.GetValueOrDefault("cacheStatusVersion");
        if (versionText != null)
        {
            if (!int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVersion)
                || parsedVersion != 2)
            {
                throw new ArgumentException("cacheStatusVersion must be 2 when supplied");
            }

            version = parsedVersion;
        }

        DateTimeOffset? expiresAtUtc = null;
        var expiryText = request.Parameters?.GetValueOrDefault("expiresAtUtc");
        if (version == 2 && string.IsNullOrWhiteSpace(expiryText))
        {
            throw new ArgumentException("expiresAtUtc is required for cache status version 2");
        }

        if (expiryText != null)
        {
            if (!DateTimeOffset.TryParseExact(
                    expiryText,
                    "O",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsedExpiry)
                || parsedExpiry.Offset != TimeSpan.Zero)
            {
                throw new ArgumentException("expiresAtUtc must be a round-trip UTC timestamp");
            }

            expiresAtUtc = parsedExpiry;
        }

        List<CachedAppInput> cachedApps;
        var cachedAppsJson = request.Parameters?.GetValueOrDefault("cachedApps");
        if (!string.IsNullOrEmpty(cachedAppsJson))
        {
            cachedApps = JsonSerializer.Deserialize(cachedAppsJson, DaemonSerializationContext.Default.ListCachedAppInput)
                ?? throw new ArgumentException("cachedApps must be an array");
        }
        else
        {
            if (version == 2)
            {
                throw new ArgumentException("cachedApps must be an array for cache status version 2");
            }

            // No app IDs provided
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Data = new CacheStatusResult { Apps = new List<AppCacheStatus>(), Message = "No app IDs provided" },
                Message = "No app IDs provided",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (version == 2)
        {
            var appIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cachedApp in cachedApps)
            {
                if (string.IsNullOrWhiteSpace(cachedApp.AppId))
                {
                    throw new ArgumentException("cachedApps must contain nonempty appId values");
                }

                if (!appIds.Add(cachedApp.AppId))
                {
                    throw new ArgumentException("cachedApps must contain case-insensitively unique appId values");
                }
            }
        }

        var status = await _api!.CheckCacheStatusAsync(
            cachedApps,
            cancellationToken,
            expiresAtUtc,
            version);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleShutdownAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        _isLoggedIn = false;
        await _cts.CancelAsync();
        await _prefillOperation.CancelAllAndWaitAsync(cancellationToken);
        CleanupApiInstance();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Shutdown complete",
            CompletedAt = DateTime.UtcNow
        };
    }

    private void EnsureLoggedIn()
    {
        if (_authLost || !_isLoggedIn || (_execute == null && (_api == null || !_api.IsInitialized)))
            throw new InvalidOperationException("Not logged in. Please login first.");
    }

    private void CleanupApiInstance()
    {
        try
        {
            _api?.Shutdown();
            _api?.Dispose();
        }
        catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error during API cleanup: {ex.Message}"); }
        _isLoggedIn = false;
        _api = null;
        _isLoggingIn = false;
    }

    /// <summary>
    /// Tears down an api instance that lost the generation race (superseded by a logout or a cancel) without
    /// touching any of the shared fields, since a newer login/logout cycle may already own them.
    /// After a logout it also erases what is in the account store, also when a cancel came in between. A cancel alone
    /// keeps the files, so the next login needs no new code. A sign-in that began after the logout keeps them too, while
    /// it is in place or once it has saved its login: they are its own by now.
    /// </summary>
    private void DisposeOrphanedApi(XboxPrefillApi api, long loginGeneration)
    {
        try
        {
            api.Shutdown();
            api.Dispose();
        }
        catch { /* ignore cleanup errors for a discarded orphan */ }

        lock (_loginLock)
        {
            if (Interlocked.Read(ref _logoutGeneration) < loginGeneration || _api != null) return;
            lock (Handlers.XboxAccountManager.StoreLock)
            {
                if (Handlers.XboxAccountManager.SavedSinceLogOut) return;
                try { EraseAccountStore(); }
                catch (Exception ex) { _progress.OnLog(LogLevel.Warning, $"Could not remove account credentials from disk: {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// Deletes the persisted account file and its storage.key. Shared by <see cref="HandleLogoutAsync"/>
    /// (explicit logout) and <see cref="DisposeOrphanedApi"/> (superseded-login resurrection guard) -
    /// session 20260703-221336-2070027597 (RC6). Both files may already be absent. Throws when the account file
    /// cannot be deleted, so that a logout never reports a login as forgotten while it is still saved.
    /// </summary>
    private static void EraseAccountStore(SocketProgress? progress = null)
    {
        // Without the lock, a save under way could put its file in place right after the delete, without its key.
        lock (Handlers.XboxAccountManager.StoreLock)
        {
            // Keeps a save of another container away from the delete.
            using FileStream? lockFile = Handlers.XboxAccountManager.TryLockLoginFile();
            try { File.Delete(AppConfig.AccountSettingsStorePath); }
            catch (DirectoryNotFoundException) { /* Without its folder no login is saved. */ }
            progress?.OnLog(LogLevel.Info, "No account credentials are left on disk");

            string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
            try
            {
                if (File.Exists(keyPath)) File.Delete(keyPath);
            }
            catch (Exception ex)
            {
                progress?.OnLog(LogLevel.Warning, $"Could not remove storage key from disk: {ex.Message}");
            }
        }
    }

    private async Task BroadcastStatusAsync(string status, string message, string? displayName = null, string? errorCode = null, string? reasonCode = null)
    {
        var statusEvent = new AuthStateEvent(status, message, displayName, errorCode, reasonCode, Handlers.XboxAccountManager.LoginSaveFailure);
        await _socketServer.BroadcastAuthStateAsync(statusEvent);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        _renewalTimer?.Dispose();
        _renewalTimer = null;
        await _cts.CancelAsync();
        _loginCts?.Dispose();
        await _prefillOperation.DisposeAsync().AsTask();
        _budget.Dispose();
        _cts.Dispose();
        _api?.Dispose();
        _authProvider.Dispose();
        await _socketServer.DisposeAsync();
        _disposed = true;

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Progress implementation that broadcasts updates via socket.
    /// </summary>
    internal sealed class SocketProgress : IPrefillProgress
    {
        public SocketServer? SocketServer { get; set; }
        private readonly DaemonLogSink _logSink = new(
            Console.WriteLine,
            AppConfig.DebugLogs ? DaemonLogLevel.Debug : DaemonLogLevel.Info);
        private DateTime _lastProgressBroadcast = DateTime.MinValue;
        private static readonly TimeSpan BroadcastThrottle = TimeSpan.FromMilliseconds(250);

        public void OnLog(LogLevel level, string message)
        {
            var daemonLevel = level switch
            {
                LogLevel.Debug => DaemonLogLevel.Debug,
                LogLevel.Info => DaemonLogLevel.Info,
                LogLevel.Warning => DaemonLogLevel.Warning,
                LogLevel.Error => DaemonLogLevel.Error,
                _ => DaemonLogLevel.Info
            };
            var prefix = level switch
            {
                LogLevel.Debug => "[DEBUG]",
                LogLevel.Info => "[INFO]",
                LogLevel.Warning => "[WARN]",
                LogLevel.Error => "[ERROR]",
                _ => "[LOG]"
            };
            _logSink.Write(daemonLevel, $"{DateTime.UtcNow:HH:mm:ss} {prefix} {message}");
        }

        public void OnOperationStarted(string operationName)
            => OnLog(LogLevel.Info, $"Starting: {operationName}");

        public void OnOperationCompleted(string operationName, TimeSpan elapsed)
            => OnLog(LogLevel.Info, $"Completed: {operationName} ({elapsed.TotalSeconds:F2}s)");

        public void OnAppStarted(AppDownloadInfo app)
        {
            OnLog(LogLevel.Info, $"Downloading: {app.Name} ({app.AppId})");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "downloading",
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                BytesDownloaded = 0,
                PercentComplete = 0,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnDownloadProgress(DownloadProgressInfo progress)
        {
            var now = DateTime.UtcNow;
            if (now - _lastProgressBroadcast < BroadcastThrottle)
                return;

            _lastProgressBroadcast = now;

            var downloadedStr = FormatBytes(progress.BytesDownloaded);
            var totalStr = FormatBytes(progress.TotalBytes);
            var speedStr = FormatBytes((long)progress.BytesPerSecond) + "/s";
            OnLog(LogLevel.Debug, $"{progress.AppName}: {progress.PercentComplete:F1}% - {speedStr} - {downloadedStr} / {totalStr}");

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "downloading",
                CurrentAppId = progress.AppId,
                CurrentAppName = progress.AppName,
                TotalBytes = progress.TotalBytes,
                BytesDownloaded = progress.BytesDownloaded,
                PercentComplete = progress.PercentComplete,
                BytesPerSecond = progress.BytesPerSecond,
                Elapsed = progress.Elapsed,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private static string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:F2} {sizes[order]}";
        }

        public void OnAppCompleted(AppDownloadInfo app, AppDownloadResult result)
        {
            OnLog(LogLevel.Info, $"Completed: {app.Name} - {result}");
            var bytesDownloaded = result == AppDownloadResult.Success ? app.TotalBytes : 0;
            var state = result == AppDownloadResult.AlreadyUpToDate ? "already_cached" : "app_completed";

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = state,
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                CacheRevision = app.CacheRevision,
                BytesDownloaded = bytesDownloaded,
                Result = result.ToString(),
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnPrefillCompleted(PrefillSummary summary)
        {
            OnLog(LogLevel.Info, $"Prefill complete: {summary.UpdatedApps} updated, {summary.AlreadyUpToDate} up-to-date, {summary.FailedApps} failed");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "completed",
                TotalApps = summary.TotalApps,
                UpdatedApps = summary.UpdatedApps,
                AlreadyUpToDate = summary.AlreadyUpToDate,
                FailedApps = summary.FailedApps,
                TotalBytesTransferred = summary.TotalBytesTransferred,
                TotalTime = summary.TotalTime,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnError(string message, Exception? exception = null)
        {
            OnLog(LogLevel.Error, message);
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "failed",
                ErrorMessage = message,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private void BroadcastProgress(PrefillProgressUpdate update)
        {
            if (SocketServer == null) return;

            var progressEvent = new ProgressEvent(update);
            _ = SocketServer.BroadcastProgressAsync(progressEvent);
        }
    }
}
