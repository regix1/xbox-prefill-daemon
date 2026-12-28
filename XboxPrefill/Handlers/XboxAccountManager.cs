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

        // A renewed login whose save failed, as the text for the file. The refresh token still in the file is spent, so
        // the next account manager that finds that token there continues with this login.
        private static (string FileRefreshToken, string RefreshToken, string Json, long SignIn)? _unsavedRenewal;

        // Account managers and log outs are numbered in the order they come. A login is saved only while neither a log
        // out nor the login of a newer account manager came after it. A cancel changes none of these numbers.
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
        public void ExpireTokens()
        {
            _loginLock.Wait();
            try
            {
                if (Account == null) return;
                Account.XboxLiveToken = null;
                Account.UpdateToken = null;
                // Keep this expired copy in memory if the write fails so the next load does not reuse the file's tokens.
                Save(Account.RefreshToken);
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

        public async Task AuthorizeAsync(HttpRequestMessage request, bool package, CancellationToken cancellationToken)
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
                // Re-check after acquiring the lock — a concurrent caller may have already refreshed.
                if (!TokensAreExpired())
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
                                Save();
                            }
                            catch (Exception ex) when (ex is not XboxLoginException)
                            {
                                _ansiConsole.LogMarkupLine(
                                    $"Could not save Xbox display name ({ex.GetType().Name}); continuing with it in memory.");
                            }
                        }
                    }
                    return;
                }

                var previousXuid = Account?.Xuid;
                EnsureSigner();
                string accessToken = null;
                // The refresh token that a renewal of the saved login spent. Null when this login is no renewal.
                string? sentRefreshToken = null;
                FileStream? reserved = null;
                try
                {
                    if (Account?.RefreshToken != null)
                    {
                        _ansiConsole.LogMarkupLine("Refreshing Xbox access token...");
                        string savedRefreshToken = Account.RefreshToken;
                        reserved = ReserveStore();
                        if (await TryRefreshAccessTokenAsync(savedRefreshToken, cancellationToken))
                        {
                            accessToken = _pendingAccessToken;
                            _pendingAccessToken = null;
                            sentRefreshToken = savedRefreshToken;
                        }
                        else if (reserved != null)
                        {
                            await reserved.DisposeAsync();
                            if (File.Exists(reserved.Name)) { File.Delete(reserved.Name); }
                            reserved = null;
                        }
                    }

                    // Fresh device-code login if there was no refresh token or the refresh failed. Headless callers
                    // (interactive == false) must not dangle on a device-code prompt nobody can answer — fail loudly
                    // so the orchestrator surfaces a clear "re-login required" instead of hanging.
                    if (accessToken == null && !interactive)
                    {
                        throw new XboxLoginException(
                            "Xbox re-login required: the saved Microsoft refresh token is expired or invalid. Log in again.");
                    }

                    bool refreshed = accessToken != null;
                    accessToken ??= await DeviceCodeLoginAsync(reasonCode: null, cancellationToken);

                    try
                    {
                        try
                        {
                            await MintXstsTokensAsync(accessToken, cancellationToken);
                        }
                        catch (XboxLoginException ex) when (refreshed && interactive)
                        {
                            // Xbox refuses the saved account, and a refresh would bring back the same one at every sign-in,
                            // so only a new code can sign in. The saved login stays stored until that code is accepted.
                            _ansiConsole.LogMarkupLine($"{ex.Message} Asking for a new sign-in code...");
                            // Before the save: when it fails, the catch below must not save the same login once more.
                            refreshed = false;
                            FileStream? renewalStore = reserved;
                            reserved = null;
                            Save(sentRefreshToken, renewalStore);
                            sentRefreshToken = null;
                            accessToken = await DeviceCodeLoginAsync("account-refused", cancellationToken);
                            await MintXstsTokensAsync(accessToken, cancellationToken);
                        }
                        await SetGamertagAsync(previousXuid, cancellationToken);
                    }
                    catch when (refreshed)
                    {
                        // Microsoft may have replaced the saved refresh token, so the new one is kept when a later step fails.
                        FileStream? renewalStore = reserved;
                        reserved = null;
                        Save(sentRefreshToken, renewalStore);
                        throw;
                    }
                    FileStream? finalStore = reserved;
                    reserved = null;
                    Save(sentRefreshToken, finalStore);
                }
                finally
                {
                    if (reserved != null)
                    {
                        await reserved.DisposeAsync();
                        if (File.Exists(reserved.Name)) { File.Delete(reserved.Name); }
                    }
                }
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
                int canceledByStop = 0;
                // Decide the cancellation source when the sign-in token fires: a stop cancels stopToken before
                // the linked sign-in token, while a user cancel leaves stopToken uncanceled even if a stop follows
                // during the renewal's 5-second grace period.
                using CancellationTokenRegistration cancelKind = cancellationToken.Register(
                    () => Interlocked.CompareExchange(ref canceledByStop, stopToken.IsCancellationRequested ? 1 : 2, 0));

                FileStream? reserved = ReserveStore();
                try
                {
                    var previousXuid = Account?.Xuid;
                    Account ??= new XboxAccount();
                    Account.RefreshToken = refreshToken;
                    // The imported token's true issue time is unknown to us, so stamp now. This is conservative:
                    // the reported AuthExpiryUtc (now + 90d) may slightly overstate the real expiry, never understate
                    // it less than the remaining life — re-import resets it. A rolling refresh below re-stamps it.
                    Account.RefreshTokenIssuedUtc = DateTime.UtcNow;

                    // Prefer the caller-supplied device key so the device identity matches what the orchestrator
                    // expects; otherwise EnsureSigner generates and persists a fresh one.
                    if (!string.IsNullOrEmpty(deviceKeyPkcs8))
                    {
                        Account.DeviceKeyPkcs8 = deviceKeyPkcs8;
                        _signer = XblRequestSigner.FromPkcs8Base64(deviceKeyPkcs8);
                    }

                    EnsureSigner();

                    _ansiConsole.LogMarkupLine("Refreshing Xbox access token from imported credentials...");
                    if (!await TryRefreshAccessTokenAsync(refreshToken, cancellationToken))
                    {
                        // Non-interactive path: never fall back to device-code. Fail loudly instead.
                        throw new XboxLoginException("The imported MSA refresh token was rejected. Re-import a valid refresh token.");
                    }

                    var accessToken = _pendingAccessToken;
                    _pendingAccessToken = null;

                    try
                    {
                        await MintXstsTokensAsync(accessToken, cancellationToken);
                        await SetGamertagAsync(previousXuid, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && Volatile.Read(ref canceledByStop) == 1)
                    {
                        // Microsoft may have replaced the refresh token before the daemon stopped, so keep it.
                        FileStream? stopStore = reserved;
                        reserved = null;
                        Save(reserved: stopStore);
                        throw;
                    }
                    FileStream? finalStore = reserved;
                    reserved = null;
                    Save(reserved: finalStore);
                }
                finally
                {
                    if (reserved != null)
                    {
                        await reserved.DisposeAsync();
                        if (File.Exists(reserved.Name)) { File.Delete(reserved.Name); }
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
                throw new XboxLoginException("Failed to obtain the Xbox user token.");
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
                throw new XboxLoginException("Failed to obtain the Xbox device token.");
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
                throw new XboxLoginException($"Failed to obtain the XSTS token for {relyingParty}.");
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
                string rawContent;
                try
                {
                    rawContent = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Only a missing file means that no login is saved. Any other error is thrown, because the next
                    // sign-in would be saved over the login that could not be read.
                    return manager;
                }
                catch (Exception ex)
                {
                    throw new LoginFileUnreadableException(ex);
                }

                try
                {
                    if (TokenStorageEncryption.IsEncrypted(rawContent))
                    {
                        string json;
                        try
                        {
                            json = TokenStorageEncryption.Decrypt(rawContent);
                        }
                        catch (Exception ex) when (ex is not (CryptographicException or FormatException))
                        {
                            // The key file could not be read, which says nothing about the login.
                            throw new LoginFileUnreadableException(ex);
                        }
                        manager.Account = JsonSerializer.Deserialize(json, SerializationContext.Default.XboxAccount);
                    }
                    else
                    {
                        ansiConsole.LogMarkupLine("Migrating account credentials to encrypted storage...");
                        manager.Account = JsonSerializer.Deserialize(rawContent, SerializationContext.Default.XboxAccount);
                        // Not a new login, so it does not count as one that was saved.
                        if (manager.Account != null)
                        {
                            try
                            {
                                WriteStore(JsonSerializer.Serialize(manager.Account, SerializationContext.Default.XboxAccount));
                            }
                            catch (Exception ex)
                            {
                                ansiConsole.LogMarkupLine(
                                    $"Could not save migrated account credentials ({ex.GetType().Name}); continuing with the login in memory.");
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
                {
                    if (_unsavedRenewal is { } unsavedRenewal)
                    {
                        // Keep the damaged file so SaveUnsavedRenewal can overwrite it on the next retry.
                        manager.Account = JsonSerializer.Deserialize(unsavedRenewal.Json, SerializationContext.Default.XboxAccount);
                        return manager;
                    }
                    // Store was encrypted under a key this container cannot reproduce (pre-key-file
                    // build, or a lost key file), or a stopped write left it cut off or empty. Discard and start
                    // fresh - the user must log in again once; afterwards the key travels with the volume.
                    ansiConsole.LogMarkupLine("Stored Xbox credentials could not be decrypted; discarded stale token store, please log in again.");
                    try
                    {
                        File.Delete(AppConfig.AccountSettingsStorePath);
                    }
                    catch (Exception)
                    {
                        // Deletion is best-effort; a fresh Save() overwrites it anyway.
                    }
                }

                // Any other token in the file belongs to a login that was saved later, and no file means signed out.
                if (_unsavedRenewal is { } renewal && renewal.FileRefreshToken == manager.Account?.RefreshToken)
                {
                    manager.Account = JsonSerializer.Deserialize(renewal.Json, SerializationContext.Default.XboxAccount);
                }
            }

            return manager;
        }

        /// <param name="sentRefreshToken">
        /// The refresh token the file still holds when the save fails (the token that was renewed, or the refused token
        /// being marked expired). Null for a sign-in that must not stay in memory after a failed save.
        /// </param>
        private void Save(string? sentRefreshToken = null, FileStream? reserved = null)
        {
            bool passed = false;
            try
            {
                if (_save != null) { _save(); return; }
                if (Account == null)
                {
                    return;
                }

                string json = JsonSerializer.Serialize(Account, SerializationContext.Default.XboxAccount);
                lock (StoreLock)
                {
                    if (_signIn < _lastLogOut || _signIn < _lastSaved) throw new XboxLoginException("Account changed during authentication.");
                    passed = true;
                    try
                    {
                        WriteStore(json, reserved);
                    }
                    catch when (sentRefreshToken != null)
                    {
                        // The token sent was itself never saved when an earlier save failed too; the file holds the one before.
                        string fileRefreshToken = _unsavedRenewal is { } earlier && earlier.RefreshToken == sentRefreshToken
                            ? earlier.FileRefreshToken
                            : sentRefreshToken;
                        _unsavedRenewal = (fileRefreshToken, Account.RefreshToken, json, _signIn);
                        throw;
                    }
                    _unsavedRenewal = null;
                    _lastSaved = _signIn;
                }
            }
            finally
            {
                if (!passed && reserved != null)
                {
                    reserved.Dispose();
                    if (File.Exists(reserved.Name)) { File.Delete(reserved.Name); }
                }
            }
        }

        /// <summary>
        /// Writes a renewed login whose earlier save failed. Writes only while the store file still holds the token
        /// that was renewed, so it never recreates a signed-out file or replaces a newer login, and keeps the login in
        /// memory when reading or writing fails.
        /// </summary>
        internal static bool SaveUnsavedRenewal()
        {
            lock (StoreLock)
            {
                if (_unsavedRenewal is not { } renewal)
                {
                    return false;
                }

                // Never create a file when none exists, because no file means signed out.
                // Keep the renewal remembered because File.Exists also returns false for an unreadable folder.
                if (!File.Exists(AppConfig.AccountSettingsStorePath))
                {
                    return false;
                }

                try
                {
                    string rawContent = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
                    string json = TokenStorageEncryption.IsEncrypted(rawContent)
                        ? TokenStorageEncryption.Decrypt(rawContent)
                        : rawContent;
                    XboxAccount? stored = JsonSerializer.Deserialize(json, SerializationContext.Default.XboxAccount);
                    if (stored?.RefreshToken != renewal.FileRefreshToken)
                    {
                        // Another login replaced the file on disk, so this renewal is no longer the current account.
                        _unsavedRenewal = null;
                        return false;
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
                {
                    // A damaged file or replaced key holds no newer login; overwrite it with the renewal below.
                }
                catch (Exception)
                {
                    // Keep the renewal for the next try; callers run on a timer or at stop and must not throw or repeat log lines.
                    return false;
                }

                try
                {
                    WriteStore(renewal.Json);
                }
                catch (Exception)
                {
                    return false;
                }

                _unsavedRenewal = null;
                _lastSaved = renewal.SignIn;
                return true;
            }
        }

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

        private FileStream? ReserveStore()
        {
            if (_save != null)
            {
                return null;
            }

            string path = AppConfig.AccountSettingsStorePath + "." + _signIn + ".reserved";
            FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            try
            {
                byte[] filler = RandomNumberGenerator.GetBytes(ReservedBytes);
                stream.Write(filler);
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
                stream.Dispose();
                File.Delete(path);
                throw;
            }
        }

        private static void WriteStore(string json, FileStream? reserved = null)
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
                File.Move(temporary, AppConfig.AccountSettingsStorePath, overwrite: true);
            }
            finally
            {
                reserved?.Dispose();
                // A failed save leaves no partial copy in the config folder.
                if (File.Exists(temporary)) { File.Delete(temporary); }
            }
        }

        #endregion
    }
}
