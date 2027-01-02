#nullable enable annotations

namespace XboxPrefill.Handlers
{
    /// <summary>
    /// Talks to the Xbox Live APIs: titlehub (the account's title library), DisplayCatalog
    /// (ProductId -> ContentId, anonymous), and the package service (ContentId -> PackageFiles, signed).
    /// Methods return the API data with minimal transformation. All flows are PROVEN live.
    ///
    /// Every call here reads with <see cref="HttpCompletionOption.ResponseHeadersRead"/>, which takes the body
    /// read outside <see cref="HttpClient.Timeout"/> - that timeout only bounds the wait for response headers.
    /// A service that returns headers and then stops sending would otherwise stall the daemon forever with no
    /// error, so each body read is bounded separately and reports which service went quiet.
    /// </summary>
    public sealed class XboxApi
    {
        private readonly IAnsiConsole _ansiConsole;
        private readonly HttpClientFactory _httpClientFactory;

        public XboxApi(IAnsiConsole ansiConsole, HttpClientFactory httpClientFactory)
        {
            _ansiConsole = ansiConsole;
            _httpClientFactory = httpClientFactory;
        }

        /// <summary>
        /// Enumerates the account's prefillable titles via titlehub. Only MS-Store/Xbox titles
        /// (those with a non-null pfn AND productId) are returned; non-Store titles are excluded.
        /// </summary>
        public Task<List<TitleHubTitle>> GetOwnedTitlesAsync(CancellationToken cancellationToken = default)
            => GetOwnedTitlesAsync(null, cancellationToken);

        public async Task<List<TitleHubTitle>> GetOwnedTitlesAsync(PrefillRun? run, CancellationToken cancellationToken)
        {
            await _httpClientFactory.CatalogGate.WaitAsync(cancellationToken);
            try
            {
                _ansiConsole.LogMarkupLine("Retrieving owned titles from titlehub");
                var timer = Stopwatch.StartNew();

                // Token refresh is authoritative in GetHttpClientAsync — no manual check needed here.
                HttpClient httpClient = await _httpClientFactory.GetHttpClientAsync(cancellationToken);
                using var request = new HttpRequestMessage { Method = HttpMethod.Get };
                // The URL comes after the authorization, because it names the account the authorization belongs to.
                string? xuid = await _httpClientFactory.AccountManager.AuthorizeAsync(request, false, cancellationToken);
                if (string.IsNullOrEmpty(xuid))
                {
                    throw new XboxLoginException("No Xbox user id available. Login may have failed.", request.Headers.Authorization?.ToString());
                }

                // "titleHistory" adds a per-title lastTimePlayed/visible/canHide block (xbox-webapi-python's
                // TitlehubProvider models this as recently-played metadata); needed to back the "Recent" preset.
                request.RequestUri = new Uri($"{AppConfig.TitleHubBaseUrl}/users/xuid({xuid})/titles/titlehistory/decoration/detail,image,productId,gamepass,titleHistory");
                using var permit = run == null ? null : await run.AcquireAsync(cancellationToken);
                request.Headers.Add("x-xbl-contract-version", "2");
                request.Headers.Add("Accept-Language", "en-US");
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                // A 403 refuses the account only with Xbox's own error. A block page of a server on the way says nothing about it.
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    || (response.StatusCode == System.Net.HttpStatusCode.Forbidden && await HasErrorCodeAsync(response, cancellationToken)))
                {
                    throw new XboxLoginException("Xbox account authorization was rejected. Log in again.", request.Headers.Authorization?.ToString());
                }
                response.EnsureSuccessStatusCode();

                using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bodyDeadline.CancelAfter(AppConfig.DefaultRequestTimeout);
                await using var stream = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
                TitleHubResponse titleHub;
                try
                {
                    titleHub = await JsonSerializer.DeserializeAsync(
                        stream,
                        SerializationContext.Default.TitleHubResponse,
                        bodyDeadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && bodyDeadline.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Xbox Live sent no reply body for the owned titles request within {AppConfig.DefaultRequestTimeout.TotalSeconds:0} seconds. " +
                        "Xbox Live is unreachable or not responding right now, so the title list could not be read. Try again in a few minutes.");
                }

                // An account without games gets an empty list. An answer without the list did not answer the question.
                if (titleHub?.Titles == null)
                {
                    throw new HttpRequestException("Xbox Live answered the owned titles request without a title list. Try again in a few minutes.");
                }

                List<TitleHubTitle> prefillable = titleHub.Titles
                    .Where(t => !string.IsNullOrEmpty(t.Pfn) && !string.IsNullOrEmpty(t.ProductId))
                    .GroupBy(t => t.ProductId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                _ansiConsole.LogMarkupLine($"Retrieved {Magenta(prefillable.Count)} prefillable titles", timer);
                return prefillable;
            }
            finally { _httpClientFactory.CatalogGate.Release(); }
        }

        /// <summary>
        /// Resolves a Store ProductId to its package ContentId(s) via the anonymous DisplayCatalog endpoint.
        /// A product may expose several SKUs/packages; all ContentIds are collected.
        /// </summary>
        public Task<List<string>> GetContentIdsAsync(string productId, CancellationToken cancellationToken = default)
            => GetContentIdsAsync(productId, null, cancellationToken);

        public async Task<List<string>> GetContentIdsAsync(
            string productId, PrefillRun? run, CancellationToken cancellationToken)
        {
            await _httpClientFactory.CatalogGate.WaitAsync(cancellationToken);
            try
            {
                using var permit = run == null ? null : await run.AcquireAsync(cancellationToken);
                var url = $"{AppConfig.DisplayCatalogBaseUrl}/v7.0/products?bigIds={productId}&market=US&languages=en-US,neutral&fieldsTemplate=details";
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));

                // DisplayCatalog is anonymous — use the shared anonymous client, no token refresh required.
                using var response = await _httpClientFactory.AnonymousClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bodyDeadline.CancelAfter(AppConfig.DefaultRequestTimeout);
                await using var stream = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
                DisplayCatalogResponse catalog;
                try
                {
                    catalog = await JsonSerializer.DeserializeAsync(
                        stream,
                        SerializationContext.Default.DisplayCatalogResponse,
                        bodyDeadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && bodyDeadline.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"The Microsoft Store catalog sent no reply body for product '{productId}' within {AppConfig.DefaultRequestTimeout.TotalSeconds:0} seconds. " +
                        "The Store catalog service is unreachable or not responding right now. Try again in a few minutes.");
                }

                // A product without a package is answered with an empty list. Without the list the product was not read.
                if (catalog?.Products == null)
                {
                    throw new InvalidDataException($"The Microsoft Store catalog answered for product '{productId}' without a product list. Try again in a few minutes.");
                }

                var contentIds = new List<string>();
                foreach (var product in catalog.Products)
                {
                    foreach (var skuAvailability in product.DisplaySkuAvailabilities ?? new List<DisplaySkuAvailability>())
                    {
                        foreach (var package in skuAvailability.Sku?.Properties?.Packages ?? new List<DisplayCatalogPackage>())
                        {
                            if (!string.IsNullOrEmpty(package.ContentId) && !contentIds.Contains(package.ContentId, StringComparer.OrdinalIgnoreCase))
                            {
                                contentIds.Add(package.ContentId);
                            }
                        }
                    }
                }

                return contentIds;
            }
            finally { _httpClientFactory.CatalogGate.Release(); }
        }

        /// <summary>
        /// Fetches the base package (PackageFiles + version) for a ContentId from the package service.
        /// Requires the device-bearing update token AND a per-request Signature (else the service 403s).
        /// </summary>
        public Task<GetBasePackageResponse> GetBasePackageAsync(string contentId, CancellationToken cancellationToken = default)
            => GetBasePackageAsync(contentId, new PackageRequestCount(), null, cancellationToken);

        public async Task<GetBasePackageResponse> GetBasePackageAsync(
            string contentId, PackageRequestCount requests, PrefillRun? run, CancellationToken cancellationToken)
        {
            await _httpClientFactory.CatalogGate.WaitAsync(cancellationToken);
            try
            {
                // Token refresh is authoritative in GetHttpClientAsync — no manual check needed here.
                var httpClient = await _httpClientFactory.GetHttpClientAsync(cancellationToken);

                var account = _httpClientFactory.AccountManager;
                var url = $"{AppConfig.PackageServiceBaseUrl}{contentId}";
                var uri = new Uri(url);

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                await account.AuthorizeAsync(request, true, cancellationToken);
                using var permit = run == null ? null : await run.AcquireAsync(cancellationToken);
                request.Headers.Add("x-xbl-contract-version", "1");

                requests.Sent++;
                using var response = await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    throw new XboxLoginException("Xbox package authorization was rejected. Log in again.", request.Headers.Authorization?.ToString());
                // A 403 can be about this one game, so it fails this game and the command decides after its last one. It
                // counts only with Xbox's own error, as for the library. Once an earlier request did not count, no later one
                // can sign out, so its body is not waited for.
                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden
                    && requests.Forbidden == requests.Sent - 1
                    && await HasErrorCodeAsync(response, cancellationToken))
                {
                    requests.Forbidden++;
                    requests.RefusedAccessToken = request.Headers.Authorization?.ToString();
                }
                response.EnsureSuccessStatusCode();

                using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bodyDeadline.CancelAfter(AppConfig.DefaultRequestTimeout);
                await using var stream = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
                GetBasePackageResponse package;
                try
                {
                    package = await JsonSerializer.DeserializeAsync(
                        stream,
                        SerializationContext.Default.GetBasePackageResponse,
                        bodyDeadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && bodyDeadline.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"The Xbox package service sent no reply body for content '{contentId}' within {AppConfig.DefaultRequestTimeout.TotalSeconds:0} seconds. " +
                        "The package service is unreachable or not responding right now, so this game's files could not be listed. Try again in a few minutes.");
                }

                return package ?? new GetBasePackageResponse { PackageFound = false };
            }
            finally { _httpClientFactory.CatalogGate.Release(); }
        }

        /// <summary>
        /// True when the body is one of the two errors Microsoft documents for Xbox Live: errorCode (which can be null) with
        /// errorMessage, or code with source and description. False for any other body, such as a block page, and for one
        /// that does not arrive in time.
        /// </summary>
        private static async Task<bool> HasErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            using CancellationTokenSource bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bodyDeadline.CancelAfter(AppConfig.DefaultRequestTimeout);
            try
            {
                await using Stream stream = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
                using JsonDocument error = await JsonDocument.ParseAsync(stream, cancellationToken: bodyDeadline.Token);
                return error.RootElement.TryGetProperty("errorCode", out _)
                    || (error.RootElement.TryGetProperty("code", out _) && error.RootElement.TryGetProperty("source", out _));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
            {
                // Not JSON, JSON that is no object, or a connection that broke before the end.
                return false;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }
    }
}
