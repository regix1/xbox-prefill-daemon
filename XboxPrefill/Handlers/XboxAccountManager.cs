#nullable enable annotations

namespace XboxPrefill.Handlers
{
    /// <summary>
    /// Handles the Xbox Live login chain (all steps PROVEN live against a real account):
    /// device-code (MSA) -> user token (user.auth) -> device token (device.auth, signed) ->
    /// XSTS per relying party (titlehub + update). Persists the session encrypted to disk and refreshes
    /// the access token via the MSA refresh token when the XSTS tokens expire.
    /// </summary>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Signer outlives the manager and is reused for the process lifetime; disposed implicitly at exit.")]
    public sealed class XboxAccountManager
    {
        private readonly IAnsiConsole _ansiConsole;
        private readonly IXboxAuthProvider _authProvider;
        private readonly HttpClient _client;
        private readonly Action? _save;

        private XblRequestSigner _signer;
        private readonly SemaphoreSlim _loginLock = new SemaphoreSlim(1, 1);

        // Covers the login file and the fields below together, for every account manager of the process. Always the last
        // lock taken: sign-ins save while they hold their own locks, so waiting for another lock under it could hang.
        internal static readonly object StoreLock = new();

        // The values of LoginSaveFailure. With the second one the file still holds the login of another account.
        internal const string LoginNotSavedCode = "login-not-saved";
        internal const string EarlierLoginKeptCode = "earlier-login-kept";

        /// <summary>How long after each failed save the next one is tried. The last delay repeats.</summary>
        internal static readonly IReadOnlyList<TimeSpan> SaveRetryDelays =
        [
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(40),
            TimeSpan.FromSeconds(60)
        ];

        // A login whose save failed, as the text for the file. FileRefreshToken is what the file held then: a refresh
        // token, the text of a damaged file, or null without a file. SaveFailure is null for a renewal: the refresh token
        // still in the file is spent, so the next account manager that finds that token there continues with this login.
        // A new sign-in has a code there, and counts whatever the file holds. FileHoldsLogin and FileXuid tell the next
        // account manager whose login stays when it cannot read the file. Refused is true once Microsoft or Xbox Live refused
        // the login: losing it costs nothing then.
        private static (string? FileRefreshToken, bool FileHoldsLogin, string? FileXuid, string? RefreshToken, string Json, long SignIn, string? SaveFailure, bool Refused)? _unsavedRenewal;

        // What the login file held when this account manager last read or wrote it. The account id is a copy, because a
        // sign-in changes the account object in place.
        private (string? Held, bool HoldsLogin, string? Xuid) _lastRead;

        // True when the clock is so far ahead that the tokens in memory looked run out as soon as they were made. Their
        // refusal counts then: the next renewal would bring tokens that look the same, so it could never decide.
        private bool _newTokensLookRunOut;

        // Names the reserved files of this process, so that no other container writes into them. Not readonly, because a
        // test that plays two containers in one process gives each its own.
        private static string _reservedPrefix = AppConfig.AccountSettingsStorePath + "." + Guid.NewGuid().ToString("N") + ".";

        // How long a save waits for the lock file, and a refused renewal for the login another container is saving. Only
        // a test sets it.
        internal static TimeSpan LoginFileLockWait { get; set; } = TimeSpan.FromSeconds(2);

        // Only a test sets it: runs when the new file is written and has not replaced the login file yet.
        internal static Action? BeforeReplace { get; set; }

        // Account managers and log outs are numbered in the order they come. A login is saved only while neither a log
        // out nor the sign-in of a newer account manager came after it. Only a new sign-in counts there: a renewal of a
        // newer account manager must not shut out an earlier one, whose own renewal Microsoft can still answer. A cancel
        // changes none of these numbers.
        private static long _lastSignIn;
        private static long _lastSaved;
        private static long _lastLogOut;
        private readonly long _signIn = Interlocked.Increment(ref _lastSignIn);

        public XboxAccount Account { get; private set; }

        private XboxAccountManager(IAnsiConsole ansiConsole, IXboxAuthProvider authProvider)
        {
            _ansiConsole = ansiConsole;
            _authProvider = authProvider;
            _client = new HttpClient
            {
                Timeout = AppConfig.DefaultRequestTimeout
            };
            _client.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
        }

        public string? DisplayName => Account?.DisplayName;

        internal XboxAccountManager(IAnsiConsole ansiConsole, IXboxAuthProvider authProvider, HttpMessageHandler handler, Action save)
            : this(ansiConsole, authProvider)
        {
            _client.Dispose();
            _client = new HttpClient(handler);
            _save = save;
        }
        public string? Xuid => Account?.Xuid;

        /// <summary>
        /// Drops the in-memory MSA refresh token and XSTS token state so it cannot outlive a
        /// logout. The persisted store file is deleted separately by the daemon's logout handler;
        /// this clears the copy already held by this manager instance so a mid-login orphan that
        /// finishes late can't keep serving it either.
        /// </summary>
        public void ClearAccount()
        {
            _loginLock.Wait();
            try { Account = null; }
            finally { _loginLock.Release(); }
        }

        /// <summary>
        /// Drops the XSTS tokens after Xbox Live rejected them, in memory and in the store file, so the next login
        /// cannot reuse them before their stored expiry. The refresh token stays, so that login mints new ones.
        /// </summary>
        /// <param name="refusedAccessToken">The whole authorization header of the refused request, or null when it is not known.</param>
        /// <returns>
        /// True when the sign-in is lost. False when the refused token was renewed meanwhile or had run out anyway, or when
        /// another container saved a newer login, which this account manager goes on with.
        /// </returns>
        public bool ExpireTokens(string? refusedAccessToken = null)
        {
            _loginLock.Wait();
            try
            {
                if (Account == null) return true;
                // A request can go out with the run out tokens of a login that was taken over a moment before. Its refusal
                // says nothing about that login: the next request renews it, and a refused renewal ends the sign-in.
                if (refusedAccessToken != null
                    && ((refusedAccessToken != TitleHubAuthorizationHeader && refusedAccessToken != UpdateAuthorizationHeader)
                        || (TokensAreExpired() && !_newTokensLookRunOut)))
                {
                    return false;
                }
                if (AdoptStoredLogin(out _)) return false;
                XboxAccount refused = Account;
                refused.XboxLiveToken = null;
                refused.UpdateToken = null;
                // Keep this expired copy in memory if the write fails so the next load does not reuse the file's tokens.
                Save(refused.RefreshToken);
                return ReferenceEquals(Account, refused);
            }
            finally { _loginLock.Release(); }
        }

        /// <summary>
        /// True when a long-lived MSA refresh token is present. This token (not the short-lived XSTS
        /// tokens) is the real login bound — it slides ~90 days, so as long as it is stored the daemon
        /// can re-mint XSTS tokens without an interactive login.
        /// </summary>
        public bool HasRefreshToken => !string.IsNullOrEmpty(Account?.RefreshToken);

        /// <summary>
        /// Expiry of the currently minted XSTS tokens (the earlier of the titlehub / update token expiries).
        /// This is the short-lived (~16h) bound; null when no tokens have been minted yet.
        /// </summary>
        public DateTime? XstsExpiryUtc
        {
            get
            {
                if (Account == null || string.IsNullOrEmpty(Account.XboxLiveToken) || string.IsNullOrEmpty(Account.UpdateToken))
                {
                    return null;
                }

                var earliest = Account.XboxLiveExpiresAt < Account.UpdateExpiresAt
                    ? Account.XboxLiveExpiresAt
                    : Account.UpdateExpiresAt;
                return DateTime.SpecifyKind(earliest, DateTimeKind.Utc);
            }
        }

        /// <summary>
        /// Expiry of the MSA refresh token (the real re-login bound): the time it was issued / last rotated, plus
        /// <see cref="AppConfig.RefreshTokenValidityDays"/> (default 90, overridable via XBOX_REFRESH_TOKEN_VALIDITY_DAYS).
        /// Null when no refresh token has been stamped yet.
        /// </summary>
        public DateTime? AuthExpiryUtc =>
            Account?.RefreshTokenIssuedUtc is { } issued
                ? DateTime.SpecifyKind(issued, DateTimeKind.Utc).AddDays(AppConfig.RefreshTokenValidityDays)
                : (DateTime?)null;

        /// <summary>The titlehub XBL3.0 authorization header (<c>XBL3.0 x={uhs};{token}</c>).</summary>
        public string TitleHubAuthorizationHeader => $"XBL3.0 x={Account!.XboxLiveUhs};{Account.XboxLiveToken}";

        /// <summary>The update/package XBL3.0 authorization header (<c>XBL3.0 x={uhs};{token}</c>).</summary>
        public string UpdateAuthorizationHeader => $"XBL3.0 x={Account!.UpdateUhs};{Account.UpdateToken}";

        public XblRequestSigner Signer => _signer;

        public string Sign(string method, string path, string authorization, byte[] body)
        {
            lock (_signer) { return _signer.Sign(method, path, authorization, body); }
        }

        /// <summary>Adds the authorization of the current login, and the signature that a package request needs.</summary>
        /// <returns>
        /// The user id of the account the authorization belongs to, or null. Taken in the same look, because the login of
        /// another account can be taken over at any time.
        /// </returns>
        public async Task<string?> AuthorizeAsync(HttpRequestMessage request, bool package, CancellationToken cancellationToken)
        {
            await _loginLock.WaitAsync(cancellationToken);
            try
            {
                if (Account == null) throw new XboxLoginException("Xbox re-login required.");
                var authorization = package ? UpdateAuthorizationHeader : TitleHubAuthorizationHeader;
                request.Headers.Add("Authorization", authorization);
                if (package)
                {
                    EnsureSigner();
                    request.Headers.Add("Signature", Sign("GET", request.RequestUri!.PathAndQuery, authorization, Array.Empty<byte>()));
                }
                return Account.Xuid;
            }
            finally { _loginLock.Release(); }
        }

        public bool TokensAreExpired()
        {
            if (Account == null || string.IsNullOrEmpty(Account.XboxLiveToken) || string.IsNullOrEmpty(Account.UpdateToken))
            {
                return true;
            }

            // 10 minute buffer so a token can't expire mid-use
            var now = DateTimeOffset.UtcNow.UtcDateTime;
            return now > Account.XboxLiveExpiresAt.AddMinutes(-10) || now > Account.UpdateExpiresAt.AddMinutes(-10);
        }

        /// <summary>
        /// Ensures the account is logged in and the XSTS tokens are fresh. Reuses the stored session when valid,
        /// refreshes via the MSA refresh token when possible, and falls back to a fresh device-code login.
        /// </summary>
        /// <param name="interactive">
        /// When true (the explicit <c>login</c> command), a failed/absent refresh falls back to an interactive
        /// device-code login. When false (headless callers such as the lazy token-refresh hook), a failed/absent
        /// refresh throws instead of dangling on a device-code prompt nobody can answer.
        /// </param>
        public async Task LoginAsync(bool interactive = true, CancellationToken cancellationToken = default)
        {
            await _loginLock.WaitAsync(cancellationToken);
            try
            {
                // Re-check after acquiring the lock — a concurrent caller may have already refreshed, or another container
                // saved a newer login.
                if (!TokensAreExpired() || (AdoptStoredLogin(out _) && !TokensAreExpired()))
                {
                    _ansiConsole.LogMarkupLine("Reusing existing Xbox auth session...");
                    if (Account != null && string.IsNullOrWhiteSpace(Account.DisplayName))
                    {
                        var gamertag = await TryGetGamertagAsync(cancellationToken);
                        if (!string.IsNullOrWhiteSpace(gamertag))
                        {
                            Account.DisplayName = gamertag;
                            try
                            {
                                Save(Account.RefreshToken);
                            }
                            catch (Exception ex) when (ex is not XboxLoginException)
                            {
                                _ansiConsole.LogMarkupLine(
                                    $"Could not save Xbox display name ({ex.GetType().Name}); continuing with it in memory.");
                            }
                        }
                    }
                    // The save can have found a newer login of another container whose tokens have run out.
                    if (!TokensAreExpired()) return;
                }

                EnsureSigner();
                string? codeReason = null;
                // Each pass renews one saved login. A newer one that another container saved meanwhile is taken over, and
                // gets a pass of its own when its tokens have run out too.
                while (Account?.RefreshToken != null)
                {
                    // Looked at again for each request: a file can have come since the last look, or gone.
                    if (AdoptStoredLogin(out bool noFile) && !TokensAreExpired()) return;
                    XboxAccount saved = Account;
                    string sentRefreshToken = saved.RefreshToken;
                    string? previousXuid = saved.Xuid;
                    _ansiConsole.LogMarkupLine("Refreshing Xbox access token...");
                    bool onlyInMemory;
                    // Without a file another container signed out, so no file can keep the spent login either.
                    lock (StoreLock) { onlyInMemory = noFile || _unsavedRenewal?.RefreshToken == sentRefreshToken; }
                    bool renewed;
                    XboxLoginException? refusal = null;
                    await using FileStream? reserved = ReserveStore(required: !onlyInMemory);
                    try
                    {
                        renewed = await TryRefreshAccessTokenAsync(sentRefreshToken, cancellationToken);
                        if (renewed)
                        {
                            string accessToken = _pendingAccessToken;
                            _pendingAccessToken = null;
                            try
                            {
                                await MintXstsTokensAsync(accessToken, cancellationToken);
                                await SetGamertagAsync(previousXuid, cancellationToken);
                            }
                            catch (XboxLoginException ex)
                            {
                                refusal = ex;
                            }
                            finally
                            {
                                // Microsoft may have replaced the saved refresh token, so the new one is kept when a later step fails.
                                try
                                {
                                    Save(sentRefreshToken, reserved);
                                }
                                catch (Exception ex) when (onlyInMemory && ex is not XboxLoginException)
                                {
                                    // The login was only in memory before, and stays there with its new token.
                                    FileLogger.LogExceptionNoStackTrace("The renewed Xbox login could not be saved", ex);
                                }
                            }
                        }
                        else
                        {
                            // Another container can have used the token, and saves its new login a moment later.
                            await AdoptLateLoginAsync(cancellationToken);
                        }
                    }
                    finally
                    {
                        if (reserved != null)
                        {
                            await reserved.DisposeAsync();
                            DeleteReserved(reserved.Name);
                        }
                    }

                    if (!ReferenceEquals(Account, saved))
                    {
                        if (!TokensAreExpired()) return;
                        continue;
                    }
                    bool refused = !renewed || refusal != null;
                    lock (StoreLock)
                    {
                        if (_unsavedRenewal is { } unsaved && unsaved.RefreshToken == saved.RefreshToken)
                        {
                            _unsavedRenewal = unsaved with { Refused = refused };
                        }
                    }
                    if (!refused) return;
                    if (refusal != null)
                    {
                        if (!interactive) throw refusal;
                        // Xbox refuses the saved account, and a refresh would bring back the same one at every sign-in,
                        // so only a new code can sign in. The saved login stays stored until that code is accepted.
                        _ansiConsole.LogMarkupLine($"{refusal.Message} Asking for a new sign-in code...");
                        codeReason = "account-refused";
                    }
                    break;
                }

                // Fresh device-code login if there was no refresh token or the refresh failed. Headless callers
                // (interactive == false) must not dangle on a device-code prompt nobody can answer — fail loudly
                // so the orchestrator surfaces a clear "re-login required" instead of hanging.
                if (!interactive)
                {
                    throw new XboxLoginException(
                        "Xbox re-login required: the saved Microsoft refresh token is expired or invalid. Log in again.");
                }

                string? earlierXuid = Account?.Xuid;
                string codeAccessToken = await DeviceCodeLoginAsync(codeReason, cancellationToken);
                await MintXstsTokensAsync(codeAccessToken, cancellationToken);
                await SetGamertagAsync(earlierXuid, cancellationToken);
                Save();
            }
            finally
            {
                _loginLock.Release();
            }
        }

        /// <summary>
        /// Imports a supplied MSA refresh token and (optional) device identity key (PKCS#8, base64) into the
        /// session, persists them to the encrypted store, and mints fresh XSTS tokens — all without ever
        /// presenting the interactive device-code challenge. Used by the <c>provide-auto-login</c> path so an
        /// orchestrator can log the daemon in non-interactively using credentials it already holds.
        /// </summary>
        public async Task ImportAndLoginAsync(string refreshToken, string deviceKeyPkcs8, CancellationToken cancellationToken = default, CancellationToken stopToken = default)
        {
            if (string.IsNullOrEmpty(refreshToken))
            {
                throw new XboxLoginException("A non-empty MSA refresh token is required for non-interactive login.");
            }

            await _loginLock.WaitAsync(cancellationToken);
            try
            {
                bool stopped = false;
                // The requests get a token of their own, so none of them can end before it is settled who ended this
                // sign-in: a stop cancels stopToken before the linked sign-in token, while a person's cancel leaves
                // stopToken uncanceled even if a stop follows during the renewal's 5-second grace period.
                using var requestEnd = new CancellationTokenSource();
                using CancellationTokenRegistration signInEnd = cancellationToken.Register(() =>
                {
                    stopped = stopToken.IsCancellationRequested;
#pragma warning disable AsyncFixer02 // CancellationToken.Register callbacks cannot await asynchronous cancellation.
                    requestEnd.Cancel();
#pragma warning restore AsyncFixer02
                });

                await using FileStream? reserved = ReserveStore(required: false);
                try
                {
                    // Starts from an empty account, so that a stop before the new tokens arrive cannot save the new
                    // refresh token beside the tokens and the name of the earlier account.
                    XboxAccount? earlier = Account;
                    Account = new XboxAccount
                    {
                        RefreshToken = refreshToken,
                        // The imported token's true issue time is unknown to us, so stamp now. This is conservative:
                        // the reported AuthExpiryUtc (now + 90d) may slightly overstate the real expiry, never understate
                        // it less than the remaining life — re-import resets it. A rolling refresh below re-stamps it.
                        RefreshTokenIssuedUtc = DateTime.UtcNow,
                        // Prefer the caller-supplied device key so the device identity matches what the orchestrator
                        // expects; otherwise EnsureSigner generates and persists a fresh one.
                        DeviceKeyPkcs8 = string.IsNullOrEmpty(deviceKeyPkcs8) ? null : deviceKeyPkcs8
                    };
                    _signer = null;
                    EnsureSigner();

                    _ansiConsole.LogMarkupLine("Refreshing Xbox access token from imported credentials...");
                    if (!await TryRefreshAccessTokenAsync(refreshToken, requestEnd.Token))
                    {
                        // Non-interactive path: never fall back to device-code. Fail loudly instead.
                        throw new XboxLoginException("The imported MSA refresh token was rejected. Re-import a valid refresh token.");
                    }

                    var accessToken = _pendingAccessToken;
                    _pendingAccessToken = null;

                    try
                    {
                        await MintXstsTokensAsync(accessToken, requestEnd.Token);
                        // The name of the same account stays when the lookup fails.
                        Account.DisplayName = earlier?.DisplayName;
                        await SetGamertagAsync(earlier?.Xuid, requestEnd.Token);
                    }
                    // A refused account and a sign-in a person canceled leave the earlier login in the file. requestEnd is
                    // asked first: stopped is final once it is canceled.
                    catch (Exception ex) when (ex is not XboxLoginException && (!requestEnd.IsCancellationRequested || stopped))
                    {
                        // Microsoft may have replaced the refresh token before the daemon stopped or a later step failed,
                        // so keep it.
                        Save(reserved: reserved);
                        throw;
                    }
                    Save(reserved: reserved);
                }
                finally
                {
                    if (reserved != null)
                    {
                        await reserved.DisposeAsync();
                        DeleteReserved(reserved.Name);
                    }
                }
            }
            finally
            {
                _loginLock.Release();
            }
        }

        private void EnsureSigner()
        {
            if (_signer != null)
            {
                return;
            }

            if (Account?.DeviceKeyPkcs8 != null)
            {
                _signer = XblRequestSigner.FromPkcs8Base64(Account.DeviceKeyPkcs8);
            }
            else
            {
                _signer = XblRequestSigner.CreateNew();
                Account ??= new XboxAccount();
                Account.DeviceKeyPkcs8 = _signer.ExportPkcs8Base64();
            }
        }

        #region MSA device-code flow

        private async Task<string> DeviceCodeLoginAsync(string? reasonCode, CancellationToken cancellationToken)
        {
            DeviceCodeResponse deviceCode = await RequestDeviceCodeAsync(cancellationToken);
            await _authProvider.PresentDeviceCodeAsync(deviceCode.UserCode, deviceCode.VerificationUri, reasonCode, cancellationToken);

            var msaToken = await PollForTokenAsync(deviceCode, cancellationToken);
            Account ??= new XboxAccount();
            Account.RefreshToken = msaToken.RefreshToken;
            // Fresh refresh token just issued — stamp now so AuthExpiryUtc reports issued + 90d.
            Account.RefreshTokenIssuedUtc = DateTime.UtcNow;
            return msaToken.AccessToken;
        }

        private async Task<DeviceCodeResponse> RequestDeviceCodeAsync(CancellationToken cancellationToken)
        {
            var form = new Dictionary<string, string>
            {
                { "client_id", AppConfig.ClientId },
                { "scope", AppConfig.AuthScope },
                { "response_type", "device_code" }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AppConfig.DeviceCodeUrl))
            {
                Content = new FormUrlEncodedContent(form)
            };
            using var response = await _client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var deviceCode = await JsonSerializer.DeserializeAsync(stream, SerializationContext.Default.DeviceCodeResponse, cancellationToken);
            if (deviceCode?.DeviceCode == null)
            {
                throw new XboxLoginException("Failed to obtain a device code from Microsoft.");
            }
            return deviceCode;
        }

        private async Task<MsaTokenResponse> PollForTokenAsync(DeviceCodeResponse deviceCode, CancellationToken cancellationToken)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(deviceCode.Interval, 1));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(deviceCode.ExpiresIn);
            var failedPolls = 0;

            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(interval, cancellationToken);

                var form = new Dictionary<string, string>
                {
                    { "client_id", AppConfig.ClientId },
                    { "grant_type", AppConfig.DeviceCodeGrantType },
                    { "device_code", deviceCode.DeviceCode }
                };

                MsaTokenResponse token;
                try
                {
                    token = await PostTokenFormAsync(form, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // One poll that timed out leaves the device code valid; keep polling until it expires.
                    continue;
                }
                catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested && failedPolls < 2)
                {
                    // A 5xx or a dropped connection on one poll leaves the device code valid, as a timed-out poll
                    // does. Slow down by 5 seconds per failure, and let a third in a row end the sign-in naming the
                    // error instead of polling until the code expires.
                    failedPolls++;
                    interval = interval.Add(TimeSpan.FromSeconds(5));
                    continue;
                }
                catch (JsonException) when (!cancellationToken.IsCancellationRequested && failedPolls < 2)
                {
                    // A non-JSON page (also with status 200) is treated as a failed poll with the same 5-second backoff
                    // and three-in-a-row limit.
                    failedPolls++;
                    interval = interval.Add(TimeSpan.FromSeconds(5));
                    continue;
                }

                failedPolls = 0;

                if (token.AccessToken != null)
                {
                    return token;
                }

                // authorization_pending / slow_down => keep polling. Anything else is fatal.
                if (token.Error == "slow_down")
                {
                    interval = interval.Add(TimeSpan.FromSeconds(5));
                }
                else if (token.Error != null && token.Error != "authorization_pending")
                {
                    throw new XboxLoginException($"Xbox device-code login failed: {token.Error}");
                }
            }

            throw new XboxLoginException("Xbox device-code login timed out. Please try again.");
        }

        private async Task<bool> TryRefreshAccessTokenAsync(string refreshToken, CancellationToken cancellationToken)
        {
            // The legacy login.live.com refresh grant REQUIRES the scope parameter (the same MBI_SSL scope
            // the refresh token was issued under). Omitting it makes the endpoint return invalid_scope, so a
            // saved login cannot be restored across restarts. See the msndevs MSA protocol docs.
            var form = new Dictionary<string, string>
            {
                { "client_id", AppConfig.ClientId },
                { "scope", AppConfig.AuthScope },
                { "grant_type", "refresh_token" },
                { "refresh_token", refreshToken }
            };

            // The refresh token is spent once it was sent, so the answer must be kept: a cancel gives it 5 more seconds.
            // Not longer, because a log out waits 8 seconds for the sign-in to end.
            using var renewalEnd = new CancellationTokenSource();
            using CancellationTokenRegistration callerCancel = cancellationToken.Register(() => renewalEnd.CancelAfter(TimeSpan.FromSeconds(5)));
            cancellationToken.ThrowIfCancellationRequested();
            MsaTokenResponse token;
            try
            {
                token = await PostTokenFormAsync(form, renewalEnd.Token);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, cancellationToken);
            }
            if (token.AccessToken == null)
            {
                if (token.Error is not ("invalid_grant" or "invalid_token" or "interaction_required"))
                {
                    throw new HttpRequestException("Microsoft token refresh did not return an access token.");
                }
                return false;
            }

            if (token.RefreshToken != null)
            {
                Account!.RefreshToken = token.RefreshToken;
                // Rolling refresh token rotated — re-stamp so the 90d sliding window restarts from now.
                Account.RefreshTokenIssuedUtc = DateTime.UtcNow;
            }

            // Cache the access token on the instance so MintXstsTokensAsync can read it.
            _pendingAccessToken = token.AccessToken;
            return true;
        }

        private string _pendingAccessToken;

        private async Task<MsaTokenResponse> PostTokenFormAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AppConfig.TokenUrl))
            {
                Content = new FormUrlEncodedContent(form)
            };
            using var response = await _client.SendAsync(request, cancellationToken);
            // A 5xx body is an error page, not a token reply, so report the status instead of a parse error.
            // 4xx replies carry authorization_pending, slow_down and invalid_grant, which the callers read.
            if ((int)response.StatusCode >= 500) response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            MsaTokenResponse? token;
            try
            {
                token = await JsonSerializer.DeserializeAsync(stream, SerializationContext.Default.MsaTokenResponse, cancellationToken);
            }
            catch (JsonException ex) when (!response.IsSuccessStatusCode)
            {
                // A 4xx error page is not a token reply; counting it as a failed poll lets the three-in-a-row rule end the sign-in naming the status.
                throw new HttpRequestException($"Token endpoint answered {(int)response.StatusCode} with a body that is not a token reply", ex, response.StatusCode);
            }
            return token ?? new MsaTokenResponse();
        }

        #endregion

        #region XBL token chain

        private async Task MintXstsTokensAsync(string accessToken, CancellationToken cancellationToken)
        {
            var userToken = await AuthenticateUserAsync(accessToken, cancellationToken);
            var deviceToken = await AuthenticateDeviceAsync(cancellationToken);

            // Titlehub audience: user token only (device token optional).
            var titleHubXsts = await AuthorizeXstsAsync(userToken, deviceToken: null, AppConfig.TitleHubRelyingParty, signed: false, cancellationToken);
            // Update audience: device-bearing + signed (mandatory, else GetBasePackage 403s).
            var updateXsts = await AuthorizeXstsAsync(userToken, deviceToken, AppConfig.UpdateRelyingParty, signed: true, cancellationToken);

            Account ??= new XboxAccount();
            var titleClaims = titleHubXsts.DisplayClaims?.Xui?.FirstOrDefault();
            var updateClaims = updateXsts.DisplayClaims?.Xui?.FirstOrDefault();

            Account.XboxLiveToken = titleHubXsts.Token;
            Account.XboxLiveUhs = titleClaims?.Uhs;
            Account.XboxLiveExpiresAt = titleHubXsts.NotAfter;
            Account.UpdateToken = updateXsts.Token;
            Account.UpdateUhs = updateClaims?.Uhs;
            Account.UpdateExpiresAt = updateXsts.NotAfter;
            Account.Xuid = titleClaims?.Xid;
            _newTokensLookRunOut = TokensAreExpired();
        }

        private async Task SetGamertagAsync(string? previousXuid, CancellationToken cancellationToken)
        {
            if (!string.Equals(previousXuid, Account?.Xuid, StringComparison.Ordinal))
            {
                Account!.DisplayName = null;
            }

            var gamertag = await TryGetGamertagAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(gamertag))
            {
                Account!.DisplayName = gamertag;
            }
        }

        private async Task<string?> TryGetGamertagAsync(CancellationToken cancellationToken)
        {
            var xuid = Account?.Xuid;
            if (string.IsNullOrWhiteSpace(xuid)
                || string.IsNullOrWhiteSpace(Account?.XboxLiveToken)
                || string.IsNullOrWhiteSpace(Account?.XboxLiveUhs))
            {
                return null;
            }

            try
            {
                var uri = new Uri($"https://profile.xboxlive.com/users/xuid({Uri.EscapeDataString(xuid)})/profile/settings?settings=Gamertag");
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("Authorization", TitleHubAuthorizationHeader);
                request.Headers.Add("x-xbl-contract-version", "2");
                request.Headers.AcceptLanguage.ParseAdd("en-US");

                using var response = await _client.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _ansiConsole.LogMarkupLine(
                        $"Xbox profile lookup returned HTTP {(int)response.StatusCode}; continuing without a display name.");
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var profile = await JsonSerializer.DeserializeAsync(
                    stream,
                    SerializationContext.Default.XboxProfileResponse,
                    cancellationToken);
                var gamertag = profile?.Users?
                    .SelectMany(user => user.Settings ?? Enumerable.Empty<XboxProfileSetting>())
                    .FirstOrDefault(setting => string.Equals(setting.Id, "Gamertag", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(setting.Value))
                    ?.Value;
                return string.IsNullOrWhiteSpace(gamertag) ? null : gamertag.Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _ansiConsole.LogMarkupLine(
                    $"Xbox profile lookup failed ({ex.GetType().Name}); continuing without a display name.");
                return null;
            }
        }

        private async Task<string> AuthenticateUserAsync(string accessToken, CancellationToken cancellationToken)
        {
            var body = new XblUserAuthRequest
            {
                Properties = new XblUserAuthProperties { RpsTicket = accessToken }
            };
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body, SerializationContext.Default.XblUserAuthRequest);

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AppConfig.UserAuthUrl));
            request.Headers.Add("x-xbl-contract-version", "1");
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await _client.SendAsync(request, cancellationToken);
            await EnsureAccountAcceptedAsync(response, cancellationToken);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync(stream, SerializationContext.Default.XblAuthResponse, cancellationToken);
            if (result?.Token == null)
            {
                throw new HttpRequestException("Failed to obtain the Xbox user token.");
            }
            return result.Token;
        }

        private async Task<string> AuthenticateDeviceAsync(CancellationToken cancellationToken)
        {
            var body = new XblDeviceAuthRequest
            {
                Properties = new XblDeviceAuthProperties
                {
                    Id = $"{{{Guid.NewGuid()}}}",
                    ProofKey = _signer.GetProofKey()
                }
            };
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body, SerializationContext.Default.XblDeviceAuthRequest);

            var uri = new Uri(AppConfig.DeviceAuthUrl);
            var signature = Sign("POST", uri.PathAndQuery, string.Empty, bodyBytes);

            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Add("x-xbl-contract-version", "1");
            request.Headers.Add("Signature", signature);
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await _client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync(stream, SerializationContext.Default.XblAuthResponse, cancellationToken);
            if (result?.Token == null)
            {
                throw new HttpRequestException("Failed to obtain the Xbox device token.");
            }
            return result.Token;
        }

        private async Task<XstsTokenResponse> AuthorizeXstsAsync(string userToken, string deviceToken, string relyingParty, bool signed, CancellationToken cancellationToken)
        {
            var body = new XstsAuthRequest
            {
                RelyingParty = relyingParty,
                Properties = new XstsAuthProperties
                {
                    UserTokens = new[] { userToken },
                    DeviceToken = deviceToken
                }
            };
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body, SerializationContext.Default.XstsAuthRequest);

            var uri = new Uri(AppConfig.XstsAuthUrl);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Add("x-xbl-contract-version", "1");
            if (signed)
            {
                request.Headers.Add("Signature", Sign("POST", uri.PathAndQuery, string.Empty, bodyBytes));
            }
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await _client.SendAsync(request, cancellationToken);
            await EnsureAccountAcceptedAsync(response, cancellationToken);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync(stream, SerializationContext.Default.XstsTokenResponse, cancellationToken);
            if (result?.Token == null)
            {
                throw new HttpRequestException($"Failed to obtain the XSTS token for {relyingParty}.");
            }
            return result;
        }

        /// <summary>
        /// The user and XSTS services answer 401 when Xbox refuses the account itself. That ends the sign-in, so it is
        /// thrown as a lost sign-in that names the reason; any other failure stays a failed request.
        /// </summary>
        private static async Task EnsureAccountAcceptedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
            {
                response.EnsureSuccessStatusCode();
                return;
            }

            long? xErr = null;
            try
            {
                await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                XblAuthErrorResponse? error = await JsonSerializer.DeserializeAsync(stream, SerializationContext.Default.XblAuthErrorResponse, cancellationToken);
                xErr = error?.XErr;
            }
            catch (JsonException)
            {
                // A 401 without a JSON body names no reason.
            }

            throw new XboxLoginException(xErr switch
            {
                2148916227 => "This account is banned from Xbox Live.",
                2148916233 => "This Microsoft account has no Xbox profile. Sign in once at xbox.com to create one, then try again.",
                2148916234 => "This account has not accepted the current Xbox terms. Sign in at xbox.com to accept them, then try again.",
                2148916235 => "Xbox Live is not available in this account's country or region.",
                2148916236 or 2148916237 => "This account needs age verification in its country before it can use Xbox Live.",
                2148916238 => "This is a child account. An adult must add it to a Microsoft family group before it can use Xbox Live.",
                > 0 => $"Xbox refused the account (XErr {xErr}).",
                _ => "Xbox refused the account (HTTP 401)."
            });
        }

        #endregion

        #region Persistence

        public static XboxAccountManager LoadFromFile(IAnsiConsole ansiConsole, IXboxAuthProvider authProvider)
        {
            var manager = new XboxAccountManager(ansiConsole, authProvider);

            lock (StoreLock)
            {
                (string? Held, XboxAccount? Login, string? Content) store;
                try
                {
                    store = ReadStore();
                    manager._lastRead = (store.Held, store.Login != null, store.Login?.Xuid);
                }
                catch (Exception ex)
                {
                    // Only a missing file means that no login is saved. Any other error is thrown, because the next
                    // sign-in would be saved over the login that could not be read. A sign-in that is only in memory
                    // counts without the file, and has kept what the file held.
                    if (_unsavedRenewal is not { SaveFailure: not null } signIn) { throw new LoginFileUnreadableException(ex); }
                    store = (signIn.FileRefreshToken, null, null);
                    manager._lastRead = (signIn.FileRefreshToken, signIn.FileHoldsLogin, signIn.FileXuid);
                }

                if (store.Login != null && !TokenStorageEncryption.IsEncrypted(store.Content))
                {
                    ansiConsole.LogMarkupLine("Migrating account credentials to encrypted storage...");
                    // Not a new login, so it does not count as one that was saved.
                    try
                    {
                        using FileStream lockFile = LockLoginFile(wait: true);
                        WriteStore(JsonSerializer.Serialize(store.Login, SerializationContext.Default.XboxAccount),
                            mayReplace: () => ReadStore().Content == store.Content);
                    }
                    catch (Exception ex)
                    {
                        ansiConsole.LogMarkupLine(
                            $"Could not save migrated account credentials ({ex.GetType().Name}); continuing with the login in memory.");
                    }
                }

                manager.Account = CurrentLogin(store);
                if (manager.Account == null && store.Content != null)
                {
                    // Store was encrypted under a key this container cannot reproduce (pre-key-file
                    // build, or a lost key file), or a stopped write left it cut off or empty. The file stays, and the
                    // next save overwrites it - the user must log in again once; afterwards the key travels with the volume.
                    ansiConsole.LogMarkupLine("Stored Xbox credentials could not be decrypted; please log in again.");
                }
            }

            return manager;
        }

        /// <summary>
        /// Reads the login file. Held is the refresh token of its login, the text of a damaged file, or null without a
        /// file. A damaged file stays, because the next save would take a missing one for a log out. Throws when the
        /// file or its key cannot be read, which says nothing about the login.
        /// </summary>
        private static (string? Held, XboxAccount? Login, string? Content) ReadStore()
        {
            string text;
            try
            {
                text = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return (null, null, null);
            }

            XboxAccount? login = null;
            try
            {
                string json = TokenStorageEncryption.IsEncrypted(text) ? TokenStorageEncryption.Decrypt(text) : text;
                login = JsonSerializer.Deserialize(json, SerializationContext.Default.XboxAccount);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                // Damaged: the text is all there is to compare.
            }
            return (login?.RefreshToken ?? text, login, text);
        }

        /// <summary>
        /// True when the file is damaged or still holds what it held when <paramref name="held"/> was read. A file that
        /// was damaged then and can be read now is the same one when its text is.
        /// </summary>
        private static bool MayReplace((string? Held, XboxAccount? Login, string? Content) store, string? held)
            => store.Held == held || (store.Content != null && (store.Login == null || store.Content == held));

        /// <summary>The login that counts for a file that was just read. The caller holds <see cref="StoreLock"/>.</summary>
        private static XboxAccount? CurrentLogin((string? Held, XboxAccount? Login, string? Content) store)
        {
            // Any other token in the file belongs to a login that was saved later, and no file means signed out.
            if (_unsavedRenewal is { } unsaved
                && (unsaved.SaveFailure != null || (store.Content != null && MayReplace(store, unsaved.FileRefreshToken))))
            {
                return JsonSerializer.Deserialize(unsaved.Json, SerializationContext.Default.XboxAccount);
            }
            return store.Login;
        }

        /// <summary>
        /// True when a log out or a newer sign-in of this process came after this account manager. The caller holds
        /// <see cref="StoreLock"/>.
        /// </summary>
        private bool IsOvertaken()
            => _signIn < _lastLogOut || _signIn < _lastSaved
                || (_unsavedRenewal is { SaveFailure: not null } signIn && _signIn < signIn.SignIn);

        /// <summary>
        /// Goes on with the login in the file when it is another one than the one in memory. True when it did. The
        /// caller holds the login lock.
        /// </summary>
        /// <param name="noFile">
        /// True when there is no login file. False for a damaged one, whose login can be read again once its key is back,
        /// and for one that could not be read.
        /// </param>
        private bool AdoptStoredLogin(out bool noFile)
        {
            noFile = false;
            if (_save != null) { return false; }
            lock (StoreLock)
            {
                if (Account == null || IsOvertaken()) { return false; }
                (string? Held, XboxAccount? Login, string? Content) store;
                try
                {
                    store = ReadStore();
                }
                catch (Exception)
                {
                    // Not readable this time, which says nothing about the login in memory.
                    return false;
                }
                _lastRead = (store.Held, store.Login != null, store.Login?.Xuid);
                noFile = store.Content == null;
                XboxAccount? current = CurrentLogin(store);
                if (current == null || current.RefreshToken == Account.RefreshToken) { return false; }
                Account = current;
                _newTokensLookRunOut = false;
                // The device key belongs to the login.
                _signer = null;
                EnsureSigner();
                return true;
            }
        }

        /// <summary>Looks for a newer login in the file for as long as another container may take to save it.</summary>
        private async Task AdoptLateLoginAsync(CancellationToken cancellationToken)
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (!AdoptStoredLogin(out _) && waited.Elapsed < LoginFileLockWait)
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        /// <summary>
        /// Opens the lock file beside the login file, which one process at a time can do, and never deletes it. With
        /// <paramref name="wait"/> it waits for another process that holds the file; every other error of the open is
        /// thrown at once. It gets no owner-only rights, because a container with another user must be able to open it.
        /// </summary>
        private static FileStream LockLoginFile(bool wait)
        {
            const int HeldByAnotherProcess = 11; // EAGAIN, the only error of the open that ends by itself.
            string path = AppConfig.AccountSettingsStorePath + ".lock";
            Stopwatch waited = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    try
                    {
                        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (UnauthorizedAccessException) when (File.Exists(path))
                    {
                        // Made by a container with another user. A handle that only reads holds the lock as well.
                        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    }
                }
                catch (IOException ex) when (wait && ex.HResult == HeldByAnotherProcess && waited.Elapsed < LoginFileLockWait)
                {
                    Thread.Sleep(20);
                }
            }
        }

        /// <summary>
        /// The lock file for a new sign-in or a log out. Both count more than a renewal of another container, so they go
        /// on without it: null when it cannot be had.
        /// </summary>
        internal static FileStream? TryLockLoginFile()
        {
            try
            {
                return LockLoginFile(wait: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Saves the login in memory, or goes on with the one another container saved meanwhile.
        /// </summary>
        /// <param name="sentRefreshToken">
        /// The refresh token this login was renewed from, or its own when only something else about it changed. Null for a
        /// new sign-in, which replaces the file whatever it holds and stays in memory when it cannot be saved.
        /// </param>
        /// <param name="reserved">Open reservation to overwrite and move over the login file, or null. The caller closes it.</param>
        private void Save(string? sentRefreshToken = null, FileStream? reserved = null)
        {
            if (_save != null) { _save(); return; }
            if (Account == null)
            {
                return;
            }

            string json = JsonSerializer.Serialize(Account, SerializationContext.Default.XboxAccount);
            lock (StoreLock)
            {
                if (IsOvertaken()) throw new XboxLoginException("Account changed during authentication.");
                if (sentRefreshToken == null)
                {
                    SaveSignIn(json, reserved);
                    return;
                }

                // The token sent was itself never saved when an earlier save failed too; the file holds the one before.
                // The number stays the one of that sign-in: with its own, this account manager would shut out the one
                // before it, whose renewal of the same login Microsoft can still answer. A refused login stays refused until
                // LoginAsync knows more.
                (string? fileRefreshToken, bool fileHoldsLogin, string? fileXuid, string? saveFailure, long signIn, bool refused) =
                    _unsavedRenewal is { } earlier && earlier.RefreshToken == sentRefreshToken
                        ? (earlier.FileRefreshToken, earlier.FileHoldsLogin, earlier.FileXuid, earlier.SaveFailure, earlier.SignIn, earlier.Refused)
                        : (sentRefreshToken, true, Account.Xuid, null, 0, false);
                (string? Held, XboxAccount? Login, string? Content) store = default;
                bool replaced;
                try
                {
                    using FileStream lockFile = LockLoginFile(wait: true);
                    replaced = WriteStore(json, reserved, () => MayReplace(store = ReadStore(), fileRefreshToken));
                }
                catch
                {
                    _unsavedRenewal = (fileRefreshToken, fileHoldsLogin, fileXuid, Account.RefreshToken, json, signIn, saveFailure, refused);
                    throw;
                }

                if (!replaced && saveFailure != null)
                {
                    // The file holds another login, and the sign-in of this process still counts.
                    _unsavedRenewal = (fileRefreshToken, store.Login != null, store.Login?.Xuid, Account.RefreshToken, json, signIn, saveFailure, refused);
                    return;
                }
                _unsavedRenewal = null;
                if (replaced)
                {
                    CountAsSaved(signIn);
                    _lastRead = (Account.RefreshToken, true, Account.Xuid);
                    return;
                }
                // Without a file somebody signed out, and this login stays in memory only.
                AdoptStoredLogin(out _);
            }
        }

        /// <summary>
        /// Saves a new sign-in, or keeps it in memory with the reason: Microsoft accepted it, so a full disk does not end
        /// it. The caller holds <see cref="StoreLock"/>.
        /// </summary>
        private void SaveSignIn(string json, FileStream? reserved)
        {
            using FileStream? lockFile = TryLockLoginFile();
            try
            {
                WriteStore(json, reserved);
                _unsavedRenewal = null;
                _lastSaved = _signIn;
                return;
            }
            catch (Exception ex)
            {
                FileLogger.LogExceptionNoStackTrace("The Xbox login could not be saved and stays in memory", ex);
            }

            (string? held, bool holdsLogin, string? xuid) = _lastRead;
            bool unchanged = false;
            try
            {
                (string? Held, XboxAccount? Login, string? Content) store = ReadStore();
                unchanged = store.Held == held;
                (held, holdsLogin, xuid) = (store.Held, store.Login != null, store.Login?.Xuid);
            }
            catch (Exception)
            {
                // Not readable now either, so what was read before the sign-in is the best answer.
            }

            bool sameAccount = xuid != null && xuid == Account.Xuid;
            string saveFailure = !holdsLogin || sameAccount ? LoginNotSavedCode : EarlierLoginKeptCode;
            // The login of another account must not come back after a restart.
            if (unchanged && !sameAccount && xuid != null && Account.Xuid != null)
            {
                try
                {
                    File.Delete(AppConfig.AccountSettingsStorePath);
                    (held, holdsLogin, xuid) = (null, false, null);
                    saveFailure = LoginNotSavedCode;
                }
                catch (Exception ex)
                {
                    FileLogger.LogExceptionNoStackTrace("The earlier Xbox login could not be deleted", ex);
                }
            }
            _unsavedRenewal = (held, holdsLogin, xuid, Account.RefreshToken, json, _signIn, saveFailure, false);
        }

        /// <summary>
        /// Why the new sign-in of this process is only in memory, or null, also once that login was refused. Read without
        /// <see cref="StoreLock"/>.
        /// </summary>
        internal static string? LoginSaveFailure => _unsavedRenewal is { Refused: false } unsaved ? unsaved.SaveFailure : null;

        /// <summary>True while a login is only in memory. Read without <see cref="StoreLock"/>.</summary>
        internal static bool HasUnsavedLogin => _unsavedRenewal != null;

        /// <summary>
        /// Writes a login whose earlier save failed. Writes only while the store file still holds what it held then, so
        /// it never recreates a signed-out file or replaces a newer login, and keeps the login in memory when reading or
        /// writing fails.
        /// </summary>
        /// <param name="wait">
        /// Whether to wait for another container that holds the lock file. Only the last save before the process ends does:
        /// a try of the timer that waited would hold <see cref="StoreLock"/> against every other save.
        /// </param>
        internal static bool SaveUnsavedRenewal(bool wait = false)
        {
            lock (StoreLock)
            {
                if (_unsavedRenewal is not { } renewal)
                {
                    return false;
                }

                try
                {
                    using FileStream lockFile = LockLoginFile(wait);
                    // Asked before the write too, so a login that may not be saved writes nothing each time.
                    (string? Held, XboxAccount? Login, string? Content) store = ReadStore();
                    if (!MayReplace(store, renewal.FileRefreshToken))
                    {
                        // Another login replaced the file on disk, so a renewal is no longer the current account.
                        if (store.Content != null && renewal.SaveFailure == null) { _unsavedRenewal = null; }
                        return false;
                    }
                    if (!WriteStore(renewal.Json, mayReplace: () => MayReplace(ReadStore(), renewal.FileRefreshToken))) { return false; }
                }
                catch (Exception)
                {
                    // Keep the login for the next try; callers run on a timer or at stop and must not throw or repeat log lines.
                    return false;
                }

                _unsavedRenewal = null;
                CountAsSaved(renewal.SignIn);
                return true;
            }
        }

        /// <summary>
        /// Counts a renewal or a mark that reached the file under the number of its sign-in, 0 when that is not known.
        /// The first number after the last log out shuts nobody out and makes <see cref="SavedSinceLogOut"/> true.
        /// </summary>
        private static void CountAsSaved(long signIn)
            => _lastSaved = Math.Max(_lastSaved, Math.Max(signIn, _lastLogOut + 1));

        /// <summary>
        /// Ends every sign-in that began until now: none of them can save its login any more, and a renewed login whose
        /// save failed leaves the memory. The caller holds <see cref="StoreLock"/> from the delete of the file to this.
        /// </summary>
        internal static void ForgetSignIns()
        {
            _lastLogOut = Interlocked.Increment(ref _lastSignIn);
            _unsavedRenewal = null;
        }

        /// <summary>True when a login was saved after the last log out. Read under <see cref="StoreLock"/>.</summary>
        internal static bool SavedSinceLogOut => _lastSaved > _lastLogOut;

        // 64 KB holds the few-KB encrypted login with room to spare; random bytes cannot be compressed away.
        private const int ReservedBytes = 64 * 1024;

        /// <param name="required">
        /// True for a renewal of the login in the file, which is not sent without room for its answer: the file would
        /// keep a spent login. False for a login that is not in the file, where null means that there is no room.
        /// </param>
        private FileStream? ReserveStore(bool required)
        {
            if (_save != null)
            {
                return null;
            }

            DeleteLeftReservations();
            string path = _reservedPrefix + _signIn + ".reserved";
            FileStream? stream = null;
            try
            {
                stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.Write(RandomNumberGenerator.GetBytes(ReservedBytes));
                stream.Flush(true);
                // The key file needs space too, so it is there before the request.
                lock (StoreLock)
                {
                    if (_signIn >= _lastLogOut) { TokenStorageEncryption.Encrypt(string.Empty); }
                }
                TokenStorageEncryption.SetRestrictivePermissions(path);
                return stream;
            }
            catch
            {
                stream?.Dispose();
                DeleteReserved(path);
                if (!required) { return null; }
                throw;
            }
        }

        // Best effort: a reservation that cannot be deleted must not end the login it was made for, and a later one
        // deletes it.
        private static void DeleteReserved(string path)
        {
            try
            {
                if (File.Exists(path)) { File.Delete(path); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // The reserved files of killed processes. No renewal takes an hour, so an older one belongs to nobody.
        private static void DeleteLeftReservations()
        {
            try
            {
                string pattern = Path.GetFileName(AppConfig.AccountSettingsStorePath) + ".*.reserved";
                foreach (string left in Directory.EnumerateFiles(AppConfig.ConfigDir, pattern))
                {
                    if (File.GetLastWriteTimeUtc(left) < DateTime.UtcNow.AddHours(-1)) { File.Delete(left); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next renewal tries again.
            }
        }

        /// <summary>
        /// Writes a login beside the login file and moves it there. <paramref name="mayReplace"/> is asked right before
        /// the move, because a write to a slow disk can take longer than another container waits for the lock file.
        /// </summary>
        /// <returns>False when <paramref name="mayReplace"/> said no and the login file stayed as it was.</returns>
        private static bool WriteStore(string json, FileStream? reserved = null, Func<bool>? mayReplace = null)
        {
            string temporary = reserved?.Name ?? AppConfig.AccountSettingsStorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string encrypted = TokenStorageEncryption.Encrypt(json);
                byte[] bytes = Encoding.UTF8.GetBytes(encrypted);
                if (reserved != null)
                {
                    // Keep the reserved space until the encrypted text replaces it, then shorten.
                    reserved.Position = 0;
                    reserved.Write(bytes);
                    reserved.SetLength(bytes.Length);
                    reserved.Flush(true);
                    reserved.Dispose();
                }
                else
                {
                    // A stop during the write leaves the old file whole, so the sign-in is never lost.
                    using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    TokenStorageEncryption.SetRestrictivePermissions(temporary);
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                BeforeReplace?.Invoke();
                if (mayReplace?.Invoke() == false) { return false; }
                File.Move(temporary, AppConfig.AccountSettingsStorePath, overwrite: true);
                return true;
            }
            catch (Exception ex) when (reserved != null && ex is IOException or UnauthorizedAccessException)
            {
                // Closing writes what the failed write left in the buffer, so it can fail the same way.
                try { reserved.Dispose(); }
                catch (IOException) { }
                // The folder can still have room for a new file, once the reserved one is gone.
                DeleteReserved(temporary);
                return WriteStore(json, mayReplace: mayReplace);
            }
            finally
            {
                // A failed save leaves no partial copy in the config folder.
                if (File.Exists(temporary)) { File.Delete(temporary); }
            }
        }

        #endregion
    }
}
