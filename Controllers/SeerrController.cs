// <copyright file="SeerrController.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

#pragma warning disable CA1848 // Use LoggerMessage delegates for performance
#pragma warning disable CA1031 // Do not catch general exception types
#pragma warning disable CA1308 // Normalize strings to uppercase - standard language codes are lowercase

namespace Litefin.Plugin.Controllers;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Litefin.Plugin.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

/// <summary>
/// Provides a constrained authenticated proxy to the configured Seerr instance.
/// </summary>
[ApiController]
[Authorize]
[Route("Litefin/Seerr")]
[Produces(MediaTypeNames.Application.Json)]
public class SeerrController : ControllerBase
{
    // Upper bound on image bodies GetImage buffers; larger responses fall back to the TMDB redirect
    private const long MaxImageBytes = 20 * 1024 * 1024;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    // TMDB image path segments accepted by GetImage; mirrors Seerr's own imageproxy validation
    private static readonly Regex ImagePathSegmentRegex = new(@"^[A-Za-z0-9_.-]+\z", RegexOptions.Compiled);

    // TMDB duotone filter segments such as w1280_filter(duotone,991B1B,FCA5A5)
    private static readonly Regex ImageDuotoneSegmentRegex = new(@"^w[0-9]+_filter\(duotone,[0-9A-Fa-f]{6},[0-9A-Fa-f]{6}\)\z", RegexOptions.Compiled);

    // Numeric TMDB identifier lists such as "123,456" or "8|337" (keywords, watch providers)
    private static readonly Regex NumericIdListRegex = new(@"^[0-9]+([,|][0-9]+)*\z", RegexOptions.Compiled);

    // TMDB original-language filters: ISO 639-1 codes, optionally pipe-separated ("ja|ko")
    private static readonly Regex OriginalLanguageFilterRegex = new(@"^[a-z]{2}(\|[a-z]{2})*\z", RegexOptions.Compiled);

    // ISO 3166-1 alpha-2 region codes used by TMDB watch provider filters
    private static readonly Regex WatchRegionRegex = new(@"^[A-Z]{2}\z", RegexOptions.Compiled);

    // Image types GetImage passes through, mapped to the type it responds with; anything else
    // falls back to the TMDB redirect. Seerr labels JPEGs "image/jpg" (image/<file extension>).
    private static readonly Dictionary<string, string> AllowedImageContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = "image/jpeg",
        ["image/jpg"] = "image/jpeg",
        ["image/png"] = "image/png",
        ["image/webp"] = "image/webp",
        ["image/gif"] = "image/gif",
    };

    // In-memory cache holding non-admin blocklist visibility permissions
    // Keyed by Jellyfin User ID to avoid repeated upstream network roundtrips
    private static readonly ConcurrentDictionary<Guid, (bool CanView, DateTime ExpiresAt)> BlocklistPermissionCache = new();

    // In-memory cache holding upstream Seerr CSRF tokens and secrets
    // Keyed by normalized base URL to support Seerr instances with CSRF protection enabled
    private static readonly ConcurrentDictionary<string, SeerrCsrfToken> CsrfTokenCache = new(StringComparer.OrdinalIgnoreCase);

    // In-memory cache holding resolved Seerr user IDs for Jellyfin users
    // Keyed by Jellyfin User ID to avoid repeated upstream network roundtrips on GET requests
    private static readonly ConcurrentDictionary<Guid, (int? UserId, DateTime ExpiresAt)> SeerrUserIdCache = new();

    // Delimiters for decomposing language identifiers (e.g. "en-US", "zh_CN")
    private static readonly char[] LanguageDelimiters = ['-', '_'];

    private readonly IHttpClientFactory httpClientFactory;
    private readonly ILogger<SeerrController> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrController"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public SeerrController(IHttpClientFactory httpClientFactory, ILogger<SeerrController> logger)
    {
        this.httpClientFactory = httpClientFactory;
        this.logger = logger;
    }

    /// <summary>
    /// Reports whether Seerr is configured and reachable.
    /// </summary>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The current integration status.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> GetStatus(CancellationToken cancellationToken)
    {
        if (!TryGetConfiguration(out _, out _))
        {
            return this.Ok(new { configured = false, available = false });
        }

        try
        {
            using var response = await this.SendAsync(HttpMethod.Get, "/auth/me", null, cancellationToken).ConfigureAwait(false);
            return this.Ok(new { configured = true, available = IsSeerrJsonResponse(response), imageProxy = true });
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "Unable to reach the configured Seerr instance");
            return this.Ok(new { configured = true, available = false, imageProxy = true });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timed out while checking the configured Seerr instance");
            return this.Ok(new { configured = true, available = false, imageProxy = true });
        }
    }

    /// <summary>
    /// Tests temporary Seerr settings without persisting them.
    /// </summary>
    /// <param name="request">The temporary Seerr settings.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>Whether Seerr accepted the supplied settings.</returns>
    [HttpPost("Status/Test")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<object>> TestConnection(
        [FromBody] SeerrConnectionTestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Validate that a syntactically valid base URL has been supplied
        if (!TryNormalizeUrl(request.SeerrUrl, out var baseUrl))
        {
            return this.BadRequest(new { available = false, message = "A valid Seerr URL is required." });
        }

        var hasApiKey = !string.IsNullOrWhiteSpace(request.SeerrApiKey);

        var customHeaders = GetCustomHeaders(baseUrl, request.SeerrCustomHeaders);

        try
        {
            // If an API key is present, verify full authentication against Seerr /auth/me
            if (hasApiKey)
            {
                var apiKey = request.SeerrApiKey!.Trim();
                using var response = await this.SendAsync(
                    HttpMethod.Get,
                    "/auth/me",
                    null,
                    baseUrl,
                    apiKey,
                    cancellationToken,
                    customHeaders: customHeaders).ConfigureAwait(false);

                // Successfully verified both reachability and API key authentication
                if (IsSeerrJsonResponse(response))
                {
                    return this.Ok(new { available = true, authenticated = true, message = "Connected and authenticated successfully." });
                }

                return this.Ok(new { available = false, authenticated = false, message = DescribeConnectionFailure(response) });
            }

            // If no API key was supplied, verify server reachability via public /api/v1/status
            using var client = this.CreateSeerrClient(customHeaders);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/status");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            // Bound timeout for quick feedback
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromSeconds(10));

            using var pingResponse = await SendSeerrRequestAsync(client, httpRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (IsSeerrJsonResponse(pingResponse))
            {
                return this.Ok(new
                {
                    available = true,
                    authenticated = false,
                    message = "Seerr server is online and reachable (no API key configured yet).",
                });
            }

            return this.Ok(new
            {
                available = false,
                authenticated = false,
                message = DescribeConnectionFailure(pingResponse),
            });
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "Unable to reach Seerr while testing settings at {BaseUrl}", baseUrl);
            return this.Ok(new { available = false, message = $"Cannot reach server ({ex.Message}). Check IP, port, and network route." });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timed out while testing Seerr settings at {BaseUrl}", baseUrl);
            return this.Ok(new { available = false, message = "Connection timed out. Check IP/port and firewall settings." });
        }
    }

    /// <summary>
    /// Tests whether the specified Seerr server is reachable without requiring an API key.
    /// </summary>
    /// <param name="request">The server reachability test parameters.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>A status object indicating whether the server responded and details.</returns>
    [HttpPost("Status/Ping")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<object>> PingServer(
        [FromBody] SeerrServerTestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Normalize and validate the provided Seerr base URL
        if (!TryNormalizeUrl(request.SeerrUrl, out var baseUrl))
        {
            return this.BadRequest(new { reachable = false, message = "A valid Seerr URL is required." });
        }

        var customHeaders = GetCustomHeaders(baseUrl, request.SeerrCustomHeaders);

        try
        {
            // Contact Seerr's public unauthenticated status endpoint
            using var client = this.CreateSeerrClient(customHeaders);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/status");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            // Apply a 10-second timeout to prevent UI hangs
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromSeconds(10));

            using var response = await SendSeerrRequestAsync(client, httpRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (IsSeerrJsonResponse(response))
            {
                return this.Ok(new
                {
                    reachable = true,
                    statusCode = (int)response.StatusCode,
                    message = "Seerr server is online and reachable.",
                });
            }

            return this.Ok(new
            {
                reachable = false,
                statusCode = (int)response.StatusCode,
                message = DescribeConnectionFailure(response),
            });
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "Unable to reach Seerr server at {BaseUrl}", baseUrl);
            return this.Ok(new
            {
                reachable = false,
                message = $"Cannot reach server ({ex.Message}). Check IP, port, and network route.",
            });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timed out pinging Seerr server at {BaseUrl}", baseUrl);
            return this.Ok(new
            {
                reachable = false,
                message = "Connection timed out. Check IP/port and firewall settings.",
            });
        }
    }

    /// <summary>
    /// Initiates a Quick Connect pairing session with Seerr.
    /// </summary>
    /// <param name="request">The Quick Connect initiation parameters containing SeerrUrl.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>A response containing the 6-character user code and status secret.</returns>
    [HttpPost("Auth/QuickConnect/Initiate")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<SeerrQuickConnectInitiateResult>> InitiateQuickConnect(
        [FromBody] SeerrQuickConnectInitiateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Normalize Seerr base URL ensuring valid HTTP/HTTPS scheme
        if (!TryNormalizeUrl(request.SeerrUrl, out var baseUrl))
        {
            return this.BadRequest(new { message = "A valid Seerr URL is required." });
        }

        var customHeaders = GetCustomHeaders(baseUrl, request.SeerrCustomHeaders);

        try
        {
            // Acquire active CSRF credentials if CSRF protection is enabled on the target Seerr server
            var csrf = await this.EnsureCsrfTokenAsync(baseUrl, null, customHeaders, cancellationToken).ConfigureAwait(false);

            // Contact Seerr's Quick Connect initiation endpoint directly
            using var client = this.CreateSeerrClient(customHeaders);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/auth/jellyfin/quickconnect/initiate");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            // Attach CSRF cookies and verification tokens to prevent EBADCSRFTOKEN rejection
            AttachCsrfHeaders(httpRequest, baseUrl, csrf);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(RequestTimeout);

            using var response = await SendSeerrRequestAsync(client, httpRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                this.logger.LogWarning("Seerr Quick Connect initiate failed with status {StatusCode}", response.StatusCode);
                return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Seerr rejected the Quick Connect initiate request. Ensure Quick Connect is enabled in Jellyfin and Seerr." });
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            var code = doc.RootElement.TryGetProperty("code", out var codeProp) ? codeProp.GetString() : string.Empty;
            var secret = doc.RootElement.TryGetProperty("secret", out var secretProp) ? secretProp.GetString() : string.Empty;

            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(secret))
            {
                return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Seerr returned an incomplete Quick Connect response." });
            }

            return this.Ok(new SeerrQuickConnectInitiateResult
            {
                Code = code,
                Secret = secret,
            });
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "Failed to reach Seerr for Quick Connect initiate at {Url}", baseUrl);
            return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Unable to contact Seerr server." });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timed out waiting for Seerr Quick Connect initiate at {Url}", baseUrl);
            return this.StatusCode(StatusCodes.Status504GatewayTimeout, new { message = "The request to Seerr timed out." });
        }
    }

    /// <summary>
    /// Checks Quick Connect authorization status with Seerr and automatically extracts and persists the API key once authorized.
    /// </summary>
    /// <param name="request">The check request containing SeerrUrl and the secret.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>A status result indicating authorization status and save success.</returns>
    [HttpPost("Auth/QuickConnect/Check")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<SeerrQuickConnectCheckResult>> CheckQuickConnect(
        [FromBody] SeerrQuickConnectCheckRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Validate Seerr base URL and secret
        if (!TryNormalizeUrl(request.SeerrUrl, out var baseUrl) || string.IsNullOrWhiteSpace(request.Secret))
        {
            return this.BadRequest(new { message = "A valid Seerr URL and Secret are required." });
        }

        var customHeaders = GetCustomHeaders(baseUrl, request.SeerrCustomHeaders);

        try
        {
            using var client = this.CreateSeerrClient(customHeaders);

            // Step 1: Query Seerr's Quick Connect check endpoint to see if administrator approved the code
            var checkUrl = $"{baseUrl}/api/v1/auth/jellyfin/quickconnect/check?secret={Uri.EscapeDataString(request.Secret)}";
            using var checkRequest = new HttpRequestMessage(HttpMethod.Get, checkUrl);
            checkRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(RequestTimeout);

            using var checkResponse = await SendSeerrRequestAsync(client, checkRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (!checkResponse.IsSuccessStatusCode)
            {
                return this.Ok(new SeerrQuickConnectCheckResult
                {
                    Authenticated = false,
                    Success = false,
                    Message = "Pending approval or expired code.",
                });
            }

            using var checkStream = await checkResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var checkDoc = await JsonDocument.ParseAsync(checkStream, cancellationToken: cancellationToken).ConfigureAwait(false);

            var isAuthenticated = checkDoc.RootElement.TryGetProperty("authenticated", out var authProp) && authProp.GetBoolean();
            if (!isAuthenticated)
            {
                // Still waiting for administrator to authorize code
                return this.Ok(new SeerrQuickConnectCheckResult
                {
                    Authenticated = false,
                    Success = false,
                });
            }

            // Step 2: Exchange authorized secret for an authenticated session with Seerr
            // Acquire active CSRF credentials if CSRF protection is enabled on the target Seerr server
            var csrf = await this.EnsureCsrfTokenAsync(baseUrl, null, customHeaders, cancellationToken).ConfigureAwait(false);

            var authPayload = JsonSerializer.Serialize(new { secret = request.Secret });
            using var exchangeRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/auth/jellyfin/quickconnect/authenticate")
            {
                Content = new StringContent(authPayload, Encoding.UTF8, MediaTypeNames.Application.Json),
            };
            exchangeRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            // Attach CSRF cookies and verification tokens to prevent EBADCSRFTOKEN rejection
            AttachCsrfHeaders(exchangeRequest, baseUrl, csrf);

            using var exchangeResponse = await SendSeerrRequestAsync(client, exchangeRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (!exchangeResponse.IsSuccessStatusCode)
            {
                return this.StatusCode(StatusCodes.Status502BadGateway, new SeerrQuickConnectCheckResult
                {
                    Authenticated = true,
                    Success = false,
                    Message = "Quick Connect authorization confirmed, but failed to establish session with Seerr.",
                });
            }

            // Extract session cookie from Seerr response (connect.sid)
            var cookieHeader = GetCookieHeader(exchangeResponse);
            if (string.IsNullOrWhiteSpace(cookieHeader))
            {
                return this.StatusCode(StatusCodes.Status502BadGateway, new SeerrQuickConnectCheckResult
                {
                    Authenticated = true,
                    Success = false,
                    Message = "Seerr session cookie missing after authentication.",
                });
            }

            // Step 3: Fetch Seerr's main settings to extract the server's API key
            var apiKey = await this.FetchSeerrApiKeyAsync(baseUrl, cookieHeader, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return this.StatusCode(StatusCodes.Status502BadGateway, new SeerrQuickConnectCheckResult
                {
                    Authenticated = true,
                    Success = false,
                    Message = "Quick Connect authorized, but this Jellyfin account lacks administrator rights in Seerr to retrieve the API key.",
                });
            }

            // Step 4: Persist the configuration in the Litefin plugin
            SaveSeerrConfiguration(baseUrl, apiKey, customHeaders);

            this.logger.LogInformation("Successfully paired Litefin with Seerr via Quick Connect at {Url}", baseUrl);

            return this.Ok(new SeerrQuickConnectCheckResult
            {
                Authenticated = true,
                Success = true,
                Message = "Quick Connect pairing successful! Seerr API key acquired and saved.",
            });
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "HTTP error during Seerr Quick Connect check at {Url}", baseUrl);
            return this.StatusCode(StatusCodes.Status502BadGateway, new SeerrQuickConnectCheckResult
            {
                Authenticated = false,
                Success = false,
                Message = "Unable to contact Seerr server.",
            });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timeout during Seerr Quick Connect check at {Url}", baseUrl);
            return this.StatusCode(StatusCodes.Status504GatewayTimeout, new SeerrQuickConnectCheckResult
            {
                Authenticated = false,
                Success = false,
                Message = "Request to Seerr timed out.",
            });
        }
    }

    /// <summary>
    /// Authenticates with Seerr using administrator credentials, retrieves the API key, and saves it.
    /// </summary>
    /// <param name="request">The administrator login credentials and Seerr URL.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>A status result indicating whether the API key was acquired and saved.</returns>
    [HttpPost("Auth/Login")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<SeerrAdminLoginResult>> LoginWithCredentials(
        [FromBody] SeerrAdminLoginRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Validate basic inputs
        if (!TryNormalizeUrl(request.SeerrUrl, out var baseUrl)
            || string.IsNullOrWhiteSpace(request.Username))
        {
            return this.BadRequest(new { message = "Seerr URL and Username are required." });
        }

        var password = request.Password ?? string.Empty;

        var customHeaders = GetCustomHeaders(baseUrl, request.SeerrCustomHeaders);

        try
        {
            using var client = this.CreateSeerrClient(customHeaders);
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(RequestTimeout);

            // Acquire active CSRF credentials if CSRF protection is enabled on the target Seerr server
            var csrf = await this.EnsureCsrfTokenAsync(baseUrl, null, customHeaders, timeoutSource.Token).ConfigureAwait(false);

            // Attempt Jellyfin authentication endpoint on Seerr first
            var jellyfinLoginPayload = JsonSerializer.Serialize(new
            {
                username = request.Username,
                password = password,
            });

            using var jfRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/auth/jellyfin")
            {
                Content = new StringContent(jellyfinLoginPayload, Encoding.UTF8, MediaTypeNames.Application.Json),
            };
            jfRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            // Attach CSRF cookies and verification tokens to prevent EBADCSRFTOKEN rejection
            AttachCsrfHeaders(jfRequest, baseUrl, csrf);

            using var jfResponse = await SendSeerrRequestAsync(client, jfRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);

            string? cookieHeader = null;
            if (jfResponse.IsSuccessStatusCode)
            {
                cookieHeader = GetCookieHeader(jfResponse);
            }
            else
            {
                // Fallback: Attempt local Seerr login in case local authentication is used
                var localLoginPayload = JsonSerializer.Serialize(new
                {
                    email = request.Username,
                    password = password,
                });

                using var localRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/auth/local")
                {
                    Content = new StringContent(localLoginPayload, Encoding.UTF8, MediaTypeNames.Application.Json),
                };
                localRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

                // Attach CSRF cookies and verification tokens to the local authentication fallback
                AttachCsrfHeaders(localRequest, baseUrl, csrf);

                using var localResponse = await SendSeerrRequestAsync(client, localRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
                if (localResponse.IsSuccessStatusCode)
                {
                    cookieHeader = GetCookieHeader(localResponse);
                }
                else
                {
                    this.logger.LogWarning("Seerr login failed with status {StatusCode} (JF) and {LocalStatusCode} (Local)", jfResponse.StatusCode, localResponse.StatusCode);
                    return this.StatusCode(StatusCodes.Status401Unauthorized, new SeerrAdminLoginResult
                    {
                        Success = false,
                        Message = "Invalid Seerr credentials or account not found.",
                    });
                }
            }

            if (string.IsNullOrWhiteSpace(cookieHeader))
            {
                return this.StatusCode(StatusCodes.Status502BadGateway, new SeerrAdminLoginResult
                {
                    Success = false,
                    Message = "Seerr session cookie missing after authentication.",
                });
            }

            // Query Seerr settings/main to obtain the administrator API key
            var apiKey = await this.FetchSeerrApiKeyAsync(baseUrl, cookieHeader, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return this.StatusCode(StatusCodes.Status403Forbidden, new SeerrAdminLoginResult
                {
                    Success = false,
                    Message = "Authentication succeeded, but this user account lacks administrator privileges in Seerr.",
                });
            }

            // Persist the configuration in the Litefin plugin
            SaveSeerrConfiguration(baseUrl, apiKey, customHeaders);

            this.logger.LogInformation("Successfully configured Seerr via admin login at {Url}", baseUrl);

            return this.Ok(new SeerrAdminLoginResult
            {
                Success = true,
                Message = "Logged in successfully! Seerr API key acquired and saved.",
            });
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "HTTP error during Seerr admin login at {Url}", baseUrl);
            return this.StatusCode(StatusCodes.Status502BadGateway, new SeerrAdminLoginResult
            {
                Success = false,
                Message = "Unable to contact Seerr server.",
            });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timeout during Seerr admin login at {Url}", baseUrl);
            return this.StatusCode(StatusCodes.Status504GatewayTimeout, new SeerrAdminLoginResult
            {
                Success = false,
                Message = "Request to Seerr timed out.",
            });
        }
    }

    /// <summary>
    /// Gets trending media from Seerr with localization support.
    /// </summary>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Trending")]
    public Task<IActionResult> GetTrending(
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        // Enforce active language tag onto the upstream discover route
        var path = this.AppendEffectiveLanguage("/discover/trending", language);
        return this.ProxyGetAsync(path, cancellationToken);
    }

    /// <summary>
    /// Gets popular movies from Seerr, optionally filtered by genre, language, certification, keywords, or studio, merging 5 upstream pages.
    /// </summary>
    /// <param name="page">The page number.</param>
    /// <param name="genre">The optional comma-separated genre identifier(s).</param>
    /// <param name="language">The optional pipe-separated ISO 639-1 original-language filter (e.g. ja|ko); not the display language.</param>
    /// <param name="certification">The optional pipe-separated certification rating(s).</param>
    /// <param name="certificationCountry">The optional certification country code (defaults to US).</param>
    /// <param name="keywords">The optional keywords identifier.</param>
    /// <param name="studio">The optional studio identifier.</param>
    /// <param name="sortBy">The optional TMDB sort expression (e.g. popularity.desc, release_date.desc, vote_average.desc, original_title.asc).</param>
    /// <param name="keywordIds">The optional comma- or pipe-separated keyword identifiers; used only when <paramref name="keywords"/> is absent.</param>
    /// <param name="watchProviders">The optional pipe-separated TMDB watch provider identifiers; requires <paramref name="watchRegion"/>.</param>
    /// <param name="watchRegion">The optional ISO 3166-1 region code for <paramref name="watchProviders"/>.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Movies")]
    public Task<IActionResult> GetMovies(
        [FromQuery] int page = 1,
        [FromQuery] string? genre = null,
        [FromQuery] string? language = null,
        [FromQuery] string? certification = null,
        [FromQuery] string? certificationCountry = null,
        [FromQuery] int? keywords = null,
        [FromQuery] int? studio = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? keywordIds = null,
        [FromQuery] string? watchProviders = null,
        [FromQuery] string? watchRegion = null,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>();
        if (!string.IsNullOrWhiteSpace(genre))
        {
            queryParams.Add($"genre={Uri.EscapeDataString(genre)}");
        }

        // Seerr reads `language` on /discover/movies|tv as the TMDB original-language filter, not the
        // display language. Forwarding the Accept-Language header or a UI locale such as "en-US" made
        // every result disappear, so only explicit ISO 639-1 filters ("ja", "ja|ko") pass through.
        if (!string.IsNullOrWhiteSpace(language) && OriginalLanguageFilterRegex.IsMatch(language.Trim()))
        {
            queryParams.Add($"language={Uri.EscapeDataString(language.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(certification))
        {
            var country = !string.IsNullOrWhiteSpace(certificationCountry) ? certificationCountry : "US";
            queryParams.Add($"certificationCountry={Uri.EscapeDataString(country)}");
            queryParams.Add($"certification={Uri.EscapeDataString(certification)}");
        }

        AppendCatalogFilters(queryParams, keywords, keywordIds, watchProviders, watchRegion);

        if (studio.HasValue)
        {
            queryParams.Add($"studio={studio.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(sortBy))
        {
            queryParams.Add($"sortBy={Uri.EscapeDataString(sortBy)}");
        }

        var basePath = queryParams.Count > 0
            ? $"/discover/movies?{string.Join("&", queryParams)}"
            : "/discover/movies";

        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets movies by genre from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="genreId">The genre identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="sortBy">The optional sort expression.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Movies/Genre/{genreId:int}")]
    public Task<IActionResult> GetMoviesByGenre(
        [FromRoute] int genreId,
        [FromQuery] int page = 1,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var sortParam = !string.IsNullOrWhiteSpace(sortBy) ? $"&sortBy={Uri.EscapeDataString(sortBy)}" : string.Empty;
        var rawPath = $"/discover/movies?genre={genreId.ToString(CultureInfo.InvariantCulture)}{sortParam}";
        var basePath = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets movies by keyword from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="keywordId">The keyword identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="sortBy">The optional sort expression.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Movies/Keyword/{keywordId:int}")]
    public Task<IActionResult> GetMoviesByKeyword(
        [FromRoute] int keywordId,
        [FromQuery] int page = 1,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var sortParam = !string.IsNullOrWhiteSpace(sortBy) ? $"&sortBy={Uri.EscapeDataString(sortBy)}" : string.Empty;
        var rawPath = $"/discover/movies?keywords={keywordId.ToString(CultureInfo.InvariantCulture)}{sortParam}";
        var basePath = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets movies by studio from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="studioId">The studio identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Movies/Studio/{studioId:int}")]
    public Task<IActionResult> GetMoviesByStudio(
        [FromRoute] int studioId,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var rawPath = $"/discover/movies/studio/{studioId.ToString(CultureInfo.InvariantCulture)}";
        var basePath = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets popular television series from Seerr, optionally filtered by genre, language, certification, keywords, or network, merging 5 upstream pages.
    /// </summary>
    /// <param name="page">The page number.</param>
    /// <param name="genre">The optional comma-separated genre identifier(s).</param>
    /// <param name="language">The optional pipe-separated ISO 639-1 original-language filter (e.g. ja|ko); not the display language.</param>
    /// <param name="certification">The optional pipe-separated certification rating(s).</param>
    /// <param name="certificationCountry">The optional certification country code (defaults to US).</param>
    /// <param name="keywords">The optional keywords identifier.</param>
    /// <param name="network">The optional network identifier.</param>
    /// <param name="sortBy">The optional TMDB sort expression (e.g. popularity.desc, first_air_date.desc, vote_average.desc, original_title.asc).</param>
    /// <param name="keywordIds">The optional comma- or pipe-separated keyword identifiers; used only when <paramref name="keywords"/> is absent.</param>
    /// <param name="watchProviders">The optional pipe-separated TMDB watch provider identifiers; requires <paramref name="watchRegion"/>.</param>
    /// <param name="watchRegion">The optional ISO 3166-1 region code for <paramref name="watchProviders"/>.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Tv")]
    public Task<IActionResult> GetTv(
        [FromQuery] int page = 1,
        [FromQuery] string? genre = null,
        [FromQuery] string? language = null,
        [FromQuery] string? certification = null,
        [FromQuery] string? certificationCountry = null,
        [FromQuery] int? keywords = null,
        [FromQuery] int? network = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? keywordIds = null,
        [FromQuery] string? watchProviders = null,
        [FromQuery] string? watchRegion = null,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>();
        if (!string.IsNullOrWhiteSpace(genre))
        {
            queryParams.Add($"genre={Uri.EscapeDataString(genre)}");
        }

        // Seerr reads `language` on /discover/movies|tv as the TMDB original-language filter, not the
        // display language. Forwarding the Accept-Language header or a UI locale such as "en-US" made
        // every result disappear, so only explicit ISO 639-1 filters ("ja", "ja|ko") pass through.
        if (!string.IsNullOrWhiteSpace(language) && OriginalLanguageFilterRegex.IsMatch(language.Trim()))
        {
            queryParams.Add($"language={Uri.EscapeDataString(language.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(certification))
        {
            var country = !string.IsNullOrWhiteSpace(certificationCountry) ? certificationCountry : "US";
            queryParams.Add($"certificationCountry={Uri.EscapeDataString(country)}");
            queryParams.Add($"certification={Uri.EscapeDataString(certification)}");
        }

        AppendCatalogFilters(queryParams, keywords, keywordIds, watchProviders, watchRegion);

        if (network.HasValue)
        {
            queryParams.Add($"network={network.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(sortBy))
        {
            queryParams.Add($"sortBy={Uri.EscapeDataString(sortBy)}");
        }

        var basePath = queryParams.Count > 0
            ? $"/discover/tv?{string.Join("&", queryParams)}"
            : "/discover/tv";

        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets television series by genre from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="genreId">The genre identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="sortBy">The optional sort expression.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Tv/Genre/{genreId:int}")]
    public Task<IActionResult> GetTvByGenre(
        [FromRoute] int genreId,
        [FromQuery] int page = 1,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var sortParam = !string.IsNullOrWhiteSpace(sortBy) ? $"&sortBy={Uri.EscapeDataString(sortBy)}" : string.Empty;
        var rawPath = $"/discover/tv?genre={genreId.ToString(CultureInfo.InvariantCulture)}{sortParam}";
        var basePath = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets television series by keyword from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="keywordId">The keyword identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="sortBy">The optional sort expression.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Tv/Keyword/{keywordId:int}")]
    public Task<IActionResult> GetTvByKeyword(
        [FromRoute] int keywordId,
        [FromQuery] int page = 1,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var sortParam = !string.IsNullOrWhiteSpace(sortBy) ? $"&sortBy={Uri.EscapeDataString(sortBy)}" : string.Empty;
        var rawPath = $"/discover/tv?keywords={keywordId.ToString(CultureInfo.InvariantCulture)}{sortParam}";
        var basePath = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets television series by network from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="networkId">The network identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Tv/Network/{networkId:int}")]
    public Task<IActionResult> GetTvByNetwork(
        [FromRoute] int networkId,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var rawPath = $"/discover/tv/network/{networkId.ToString(CultureInfo.InvariantCulture)}";
        var basePath = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetMerged5PagesAsync(basePath, page, cancellationToken);
    }

    /// <summary>
    /// Gets upcoming movies from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Movies/Upcoming")]
    public Task<IActionResult> GetUpcomingMovies(
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetMerged5PagesAsync(this.AppendEffectiveLanguage("/discover/movies/upcoming", language), page, cancellationToken);

    /// <summary>
    /// Gets upcoming television series from Seerr, merging 5 upstream pages.
    /// </summary>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/Tv/Upcoming")]
    public Task<IActionResult> GetUpcomingTv(
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetMerged5PagesAsync(this.AppendEffectiveLanguage("/discover/tv/upcoming", language), page, cancellationToken);

    /// <summary>
    /// Gets the discover slider configuration (built-in and custom rows, order, enabled state) from Seerr.
    /// Seerr allows this for any authenticated user, so no admin permission is required.
    /// </summary>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Settings/Discover")]
    public Task<IActionResult> GetDiscoverSettings(CancellationToken cancellationToken = default)
        => this.ProxyGetAsync("/settings/discover", cancellationToken);

    /// <summary>
    /// Gets movie genre slider items from Seerr.
    /// </summary>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/GenreSlider/Movie")]
    public Task<IActionResult> GetGenreSliderMovie(
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage("/discover/genreslider/movie", language), cancellationToken);

    /// <summary>
    /// Gets tv genre slider items from Seerr.
    /// </summary>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Discover/GenreSlider/Tv")]
    public Task<IActionResult> GetGenreSliderTv(
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage("/discover/genreslider/tv", language), cancellationToken);

    /// <summary>
    /// Searches the Seerr catalogue.
    /// </summary>
    /// <param name="query">The search query.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Search")]
    public Task<IActionResult> Search(
        [FromQuery] string query,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var rawPath = $"/search?query={Uri.EscapeDataString(query ?? string.Empty)}&page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}";
        var path = this.AppendEffectiveLanguage(rawPath, language);
        return this.ProxyGetAsync(path, cancellationToken);
    }

    /// <summary>
    /// Gets details for a Seerr collection.
    /// </summary>
    /// <param name="collectionId">The collection identifier.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Collection/{collectionId:int}")]
    public Task<IActionResult> GetCollectionDetails(
        [FromRoute] int collectionId,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/collection/{collectionId.ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets details for a person from Seerr.
    /// </summary>
    /// <param name="personId">The TMDB person identifier.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Person/{personId:int}")]
    public Task<IActionResult> GetPersonDetails(
        [FromRoute] int personId,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/person/{personId.ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets combined credits (cast and crew filmography) for a person from Seerr.
    /// </summary>
    /// <param name="personId">The TMDB person identifier.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Person/{personId:int}/CombinedCredits")]
    [HttpGet("Person/{personId:int}/combined_credits")]
    public Task<IActionResult> GetPersonCombinedCredits(
        [FromRoute] int personId,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/person/{personId.ToString(CultureInfo.InvariantCulture)}/combined_credits", language), cancellationToken);

    /// <summary>
    /// Serves a TMDB image through Seerr's image cache so clients without internet access can show Seerr artwork.
    /// </summary>
    /// <remarks>
    /// Anonymous because image elements cannot send the Jellyfin authorization header. The path is
    /// validated segment by segment and is only ever forwarded to Seerr's <c>/imageproxy/tmdb/</c> route.
    /// When Seerr cannot serve the image (for example, when its image caching is disabled), the client
    /// is redirected to TMDB instead.
    /// </remarks>
    /// <param name="path">The TMDB image path, for example <c>t/p/w500/abc.jpg</c>.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The image, a redirect to TMDB, or an error status.</returns>
    [HttpGet("Image/{**path}")]
    [AllowAnonymous]
    [Produces("image/jpeg", "image/png", "image/webp", "image/gif")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetImage([FromRoute] string path, CancellationToken cancellationToken)
    {
        if (!TryGetConfiguration(out var baseUrl, out _))
        {
            return this.NotFound();
        }

        var segments = string.IsNullOrEmpty(path) ? Array.Empty<string>() : path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !segments.All(IsAllowedImagePathSegment))
        {
            return this.BadRequest();
        }

        var imagePath = string.Join('/', segments);
        var customHeaders = GetCustomHeaders(baseUrl);

        try
        {
            using var client = this.CreateSeerrClient(customHeaders);
            client.Timeout = RequestTimeout;

            // Bodies over the cap make SendAsync throw HttpRequestException, which falls back to the redirect
            client.MaxResponseContentBufferSize = MaxImageBytes;

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/imageproxy/tmdb/{imagePath}");
            using var response = await SendSeerrRequestAsync(client, request, customHeaders, timeoutSource.Token).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType;

            if (response.IsSuccessStatusCode && contentType != null && AllowedImageContentTypes.TryGetValue(contentType, out var responseType))
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(timeoutSource.Token).ConfigureAwait(false);
                this.Response.Headers.CacheControl = response.Headers.CacheControl?.ToString() ?? "public, max-age=86400";
                this.Response.Headers.XContentTypeOptions = "nosniff";
                return this.File(bytes, responseType);
            }

            this.logger.LogDebug(
                "Seerr image proxy returned {StatusCode} ({ContentType}) for {Path}; redirecting to TMDB",
                (int)response.StatusCode,
                contentType,
                imagePath);
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogDebug(ex, "Seerr image proxy request failed for {Path}; redirecting to TMDB", imagePath);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            this.logger.LogDebug(ex, "Seerr image proxy request timed out for {Path}; redirecting to TMDB", imagePath);
        }

        return this.Redirect($"https://image.tmdb.org/{imagePath}");
    }

    /// <summary>
    /// Gets details for a Seerr movie.
    /// </summary>
    /// <param name="tmdbId">The TMDB movie identifier.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Movie/{tmdbId:int}")]
    public Task<IActionResult> GetMovieDetails(
        [FromRoute] int tmdbId,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/movie/{tmdbId.ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets similar movies from Seerr.
    /// </summary>
    /// <param name="tmdbId">The TMDB movie identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Movie/{tmdbId:int}/Similar")]
    public Task<IActionResult> GetMovieSimilar(
        [FromRoute] int tmdbId,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/movie/{tmdbId.ToString(CultureInfo.InvariantCulture)}/similar?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets recommended movies from Seerr.
    /// </summary>
    /// <param name="tmdbId">The TMDB movie identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Movie/{tmdbId:int}/Recommendations")]
    public Task<IActionResult> GetMovieRecommendations(
        [FromRoute] int tmdbId,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/movie/{tmdbId.ToString(CultureInfo.InvariantCulture)}/recommendations?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets details and seasons for a Seerr television series.
    /// </summary>
    /// <param name="tmdbId">The TMDB series identifier.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Tv/{tmdbId:int}")]
    public Task<IActionResult> GetTvDetails(
        [FromRoute] int tmdbId,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/tv/{tmdbId.ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets similar television series from Seerr.
    /// </summary>
    /// <param name="tmdbId">The TMDB series identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Tv/{tmdbId:int}/Similar")]
    public Task<IActionResult> GetTvSimilar(
        [FromRoute] int tmdbId,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/tv/{tmdbId.ToString(CultureInfo.InvariantCulture)}/similar?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets recommended television series from Seerr.
    /// </summary>
    /// <param name="tmdbId">The TMDB series identifier.</param>
    /// <param name="page">The page number.</param>
    /// <param name="language">The optional language identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpGet("Tv/{tmdbId:int}/Recommendations")]
    public Task<IActionResult> GetTvRecommendations(
        [FromRoute] int tmdbId,
        [FromQuery] int page = 1,
        [FromQuery] string? language = null,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync(this.AppendEffectiveLanguage($"/tv/{tmdbId.ToString(CultureInfo.InvariantCulture)}/recommendations?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}", language), cancellationToken);

    /// <summary>
    /// Gets Seerr requests list scoped specifically to the authenticated Jellyfin user.
    /// </summary>
    /// <param name="take">Number of requests to return.</param>
    /// <param name="skip">Number of requests to skip.</param>
    /// <param name="filter">Request status filter.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr requests list payload for the current user.</returns>
    [HttpGet("Requests")]
    [HttpGet("request")]
    public async Task<IActionResult> GetRequests(
        [FromQuery] int take = 20,
        [FromQuery] int skip = 0,
        [FromQuery] string filter = "all",
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Resolve the authenticated user's Seerr ID to scope requests
            var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
            if (!userId.HasValue)
            {
                // If the user is not linked to Seerr, return an empty payload
                return this.Ok(new
                {
                    page = 1,
                    totalPages = 1,
                    totalResults = 0,
                    results = Array.Empty<object>(),
                });
            }

            // Scope to the specific user via requestedBy parameter and proxy as that user
            var path = $"/request?take={Math.Max(1, take).ToString(CultureInfo.InvariantCulture)}&skip={Math.Max(0, skip).ToString(CultureInfo.InvariantCulture)}&filter={Uri.EscapeDataString(filter)}&requestedBy={userId.Value.ToString(CultureInfo.InvariantCulture)}";
            return await this.ProxyAsync(HttpMethod.Get, path, null, cancellationToken, userId.Value).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Gracefully return empty payload if request listing fails
            this.logger.LogWarning(ex, "Failed to retrieve Seerr requests for authenticated user");
            return this.Ok(new
            {
                page = 1,
                totalPages = 1,
                totalResults = 0,
                results = Array.Empty<object>(),
            });
        }
    }

    /// <summary>
    /// Gets recently added media items from Seerr.
    /// </summary>
    /// <param name="take">Number of items to return.</param>
    /// <param name="skip">Number of items to skip.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The recently added media items payload.</returns>
    [HttpGet("Media")]
    [HttpGet("RecentlyAdded")]
    public Task<IActionResult> GetRecentlyAdded(
        [FromQuery] int take = 20,
        [FromQuery] int skip = 0,
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync($"/media?filter=allavailable&sort=mediaAdded&take={Math.Max(1, take).ToString(CultureInfo.InvariantCulture)}&skip={Math.Max(0, skip).ToString(CultureInfo.InvariantCulture)}", cancellationToken);

    /// <summary>
    /// Creates a Seerr request for the authenticated Jellyfin user.
    /// </summary>
    /// <param name="request">The media request.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr response.</returns>
    [HttpPost("Requests")]
    public async Task<IActionResult> CreateRequest([FromBody] SeerrRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // --------------------------------------------------------------------
        // Validate Media Type and Season Selection:
        // --------------------------------------------------------------------
        var isTv = request.MediaType.Equals("tv", StringComparison.OrdinalIgnoreCase);
        if (!request.MediaType.Equals("movie", StringComparison.OrdinalIgnoreCase) && !isTv)
        {
            this.logger.LogWarning("CreateRequest rejected: MediaType '{MediaType}' is invalid (must be 'movie' or 'tv').", request.MediaType);
            return this.BadRequest(new { message = "MediaType must be movie or tv." });
        }

        var seasons = request.Seasons?.Where(season => season > 0).Distinct().ToArray();
        if (isTv && (seasons == null || seasons.Length == 0))
        {
            this.logger.LogWarning("CreateRequest rejected: Television request for media ID {MediaId} did not specify any seasons.", request.MediaId);
            return this.BadRequest(new { message = "At least one season is required for a television request." });
        }

        // --------------------------------------------------------------------
        // Authenticate Requesting Jellyfin User Context:
        // --------------------------------------------------------------------
        var jellyfinUserId = this.GetAuthenticatedUserId();
        if (jellyfinUserId == null)
        {
            this.logger.LogWarning("CreateRequest rejected: Authenticated Jellyfin user context is missing.");
            return this.Unauthorized(new { message = "Authenticated Jellyfin user context is missing." });
        }

        this.logger.LogInformation(
            "Initiating Seerr request: JellyfinUser={JellyfinUserId}, MediaType={MediaType}, MediaId={MediaId}, IsTv={IsTv}, RequestedUserId={RequestedUserId}",
            jellyfinUserId,
            request.MediaType,
            request.MediaId,
            isTv,
            request.UserId);

        // --------------------------------------------------------------------
        // Resolve Corresponding Seerr User Account:
        // --------------------------------------------------------------------
        int? seerrUserId;
        try
        {
            seerrUserId = await this.ResolveSeerrUserIdAsync(jellyfinUserId.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "Unable to resolve the authenticated user in Seerr (connection error).");
            return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Unable to reach Seerr." });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Timed out while resolving the authenticated user in Seerr.");
            return this.StatusCode(StatusCodes.Status504GatewayTimeout, new { message = "The Seerr request timed out." });
        }

        if (!seerrUserId.HasValue)
        {
            this.logger.LogWarning("CreateRequest rejected: Jellyfin user {JellyfinUserId} is not linked to an account in Seerr.", jellyfinUserId);
            return this.StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "The authenticated Jellyfin user is not linked to a Seerr account.",
            });
        }

        // --------------------------------------------------------------------
        // Assemble Outgoing Seerr Request Payload:
        // --------------------------------------------------------------------
        var payload = new Dictionary<string, object>
        {
            ["mediaType"] = isTv ? "tv" : "movie",
            ["mediaId"] = request.MediaId,
            ["is4k"] = request.Is4K,
        };

        if (request.ServerId.HasValue)
        {
            payload["serverId"] = request.ServerId.Value;
        }

        // Validate permissions for advanced server/profile overrides (permission bit 8192 or admin bit 2)
        var usesAdvancedOptions = request.ServerId.HasValue
            || request.ProfileId.HasValue
            || !string.IsNullOrWhiteSpace(request.RootFolder)
            || request.LanguageProfileId.HasValue;
        if (usesAdvancedOptions
            && !await this.HasSeerrPermissionAsync(seerrUserId.Value, 8192, cancellationToken).ConfigureAwait(false))
        {
            this.logger.LogWarning("CreateRequest rejected: Seerr user {SeerrUserId} lacks advanced request permissions (8192).", seerrUserId);
            return this.StatusCode(StatusCodes.Status403Forbidden, new { message = "Advanced request permission is required." });
        }

        if (request.ProfileId.HasValue)
        {
            payload["profileId"] = request.ProfileId.Value;
        }

        if (!string.IsNullOrWhiteSpace(request.RootFolder))
        {
            payload["rootFolder"] = request.RootFolder;
        }

        if (request.LanguageProfileId.HasValue)
        {
            payload["languageProfileId"] = request.LanguageProfileId.Value;
        }

        // Only send explicit target userId if requesting on behalf of someone else
        // When requesting for oneself, Seerr prefers X-Api-User to prevent unauthorized delegation checks
        if (request.UserId.HasValue && request.UserId.Value != seerrUserId.Value)
        {
            payload["userId"] = request.UserId.Value;
        }

        if (isTv)
        {
            payload["seasons"] = seasons!;
        }

        this.logger.LogInformation(
            "Forwarding request to Seerr for media {MediaId} (Seerr user {SeerrUserId}, 4K={Is4K})",
            request.MediaId,
            seerrUserId,
            request.Is4K);

        return await this.ProxyAsync(HttpMethod.Post, "/request", payload, cancellationToken, seerrUserId).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels a Seerr request for the authenticated Jellyfin user.
    /// </summary>
    /// <param name="requestId">The Seerr request identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>An empty successful response.</returns>
    [HttpDelete("Requests/{requestId:int}")]
    public async Task<IActionResult> CancelRequest([FromRoute] int requestId, CancellationToken cancellationToken)
    {
        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await this.ProxyAsync(HttpMethod.Delete, $"/request/{requestId.ToString(CultureInfo.InvariantCulture)}", null, cancellationToken, userId).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets combined ratings for a media item.
    /// </summary>
    /// <param name="mediaType">The media type.</param>
    /// <param name="tmdbId">The TMDB media identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The ratings response.</returns>
    [HttpGet("Ratings/{mediaType}/{tmdbId:int}")]
    public async Task<IActionResult> GetRatingsCombined([FromRoute] string mediaType, [FromRoute] int tmdbId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        var routeType = mediaType.Equals("tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await this.ProxyAsync(HttpMethod.Get, $"/{routeType}/{tmdbId.ToString(CultureInfo.InvariantCulture)}/ratingscombined", null, cancellationToken, userId).ConfigureAwait(false);
    }

    /// <summary>Gets services configured in Seerr.</summary>
    /// <param name="mediaType">The Seerr media type.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The services list.</returns>
    [HttpGet("Services/{mediaType}")]
    public async Task<IActionResult> GetServices([FromRoute] string mediaType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        var service = GetServiceName(mediaType);
        if (service == null)
        {
            return this.BadRequest(new { message = "MediaType must be movie or tv." });
        }

        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await this.ProxyAsync(HttpMethod.Get, $"/service/{service}", null, cancellationToken, userId).ConfigureAwait(false);
    }

    /// <summary>Gets the authenticated user's public Seerr capabilities.</summary>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The permission bitmask used to shape the client UI.</returns>
    [HttpGet("User")]
    public async Task<IActionResult> GetUserCapabilities(CancellationToken cancellationToken)
    {
        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        using var response = await this.SendAsync(HttpMethod.Get, "/auth/me", null, cancellationToken, userId).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var permissions = document.RootElement.TryGetProperty("permissions", out var value) && value.TryGetInt32(out var mask) ? mask : 0;
        return this.StatusCode((int)response.StatusCode, new { permissions });
    }

    /// <summary>
    /// Gets the list of users from Seerr.
    /// </summary>
    /// <param name="take">The number of users to retrieve.</param>
    /// <param name="sort">The sort order.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Seerr user list response.</returns>
    [HttpGet("Users")]
    public Task<IActionResult> GetUsers(
        [FromQuery] int take = 1000,
        [FromQuery] string sort = "displayname",
        CancellationToken cancellationToken = default)
        => this.ProxyGetAsync($"/user?take={Math.Max(1, take).ToString(CultureInfo.InvariantCulture)}&sort={Uri.EscapeDataString(sort)}", cancellationToken);

    /// <summary>Gets profiles and folders for a request service.</summary>
    /// <param name="mediaType">The Seerr media type.</param>
    /// <param name="serverId">The configured service identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The service profiles and folders.</returns>
    [HttpGet("Services/{mediaType}/{serverId:int}")]
    public async Task<IActionResult> GetServiceDetails([FromRoute] string mediaType, [FromRoute] int serverId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        var service = GetServiceName(mediaType);
        if (service == null)
        {
            return this.BadRequest(new { message = "MediaType must be movie or tv." });
        }

        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await this.ProxyAsync(HttpMethod.Get, $"/service/{service}/{serverId.ToString(CultureInfo.InvariantCulture)}", null, cancellationToken, userId).ConfigureAwait(false);
    }

    /// <summary>Adds a title to the authenticated user's Seerr watchlist.</summary>
    /// <param name="payload">The validated watchlist payload forwarded to Seerr.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The created watchlist item.</returns>
    [HttpPost("Watchlist")]
    public async Task<IActionResult> AddToWatchlist([FromBody] JsonElement payload, CancellationToken cancellationToken)
    {
        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await this.ProxyAsync(HttpMethod.Post, "/watchlist", payload, cancellationToken, userId).ConfigureAwait(false);
    }

    /// <summary>Gets the authenticated user's Seerr watchlist.</summary>
    /// <param name="page">The result page.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The user's watchlist.</returns>
    [HttpGet("Watchlist")]
    public async Task<IActionResult> GetWatchlist([FromQuery] int page = 1, CancellationToken cancellationToken = default)
    {
        try
        {
            // Resolve Seerr user identifier
            var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
            if (!userId.HasValue)
            {
                // Unlinked users have an empty watchlist
                return this.Ok(new
                {
                    page = 1,
                    totalPages = 1,
                    totalResults = 0,
                    results = Array.Empty<object>(),
                });
            }

            var path = $"/user/{userId.Value.ToString(CultureInfo.InvariantCulture)}/watchlist?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}";
            return await this.ProxyAsync(HttpMethod.Get, path, null, cancellationToken, userId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Gracefully return empty watchlist payload on network or resolution error
            this.logger.LogWarning(ex, "Failed to retrieve Seerr watchlist for authenticated user");
            return this.Ok(new
            {
                page = 1,
                totalPages = 1,
                totalResults = 0,
                results = Array.Empty<object>(),
            });
        }
    }

    /// <summary>Removes a title from the authenticated user's Seerr watchlist.</summary>
    /// <param name="mediaType">The Seerr media type.</param>
    /// <param name="tmdbId">The TMDB media identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>An empty successful response.</returns>
    [HttpDelete("Watchlist/{mediaType}/{tmdbId:int}")]
    public async Task<IActionResult> RemoveFromWatchlist([FromRoute] string mediaType, [FromRoute] int tmdbId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        var normalizedMediaType = mediaType.Equals("tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
        if (GetServiceName(mediaType) == null)
        {
            return this.BadRequest();
        }

        var userId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        if (!userId.HasValue)
        {
            return this.StatusCode(StatusCodes.Status403Forbidden);
        }

        var path = $"/watchlist/{tmdbId.ToString(CultureInfo.InvariantCulture)}?mediaType={normalizedMediaType}";
        return await this.ProxyAsync(HttpMethod.Delete, path, null, cancellationToken, userId).ConfigureAwait(false);
    }

    // Appends keyword and watch provider filters shared by the movie and tv discover routes.
    // The legacy single keywords identifier wins over keywordIds; malformed list values are
    // ignored so they never reach Seerr.
    private static void AppendCatalogFilters(
        List<string> queryParams,
        int? keywords,
        string? keywordIds,
        string? watchProviders,
        string? watchRegion)
    {
        if (keywords.HasValue)
        {
            queryParams.Add($"keywords={keywords.Value.ToString(CultureInfo.InvariantCulture)}");
        }
        else if (!string.IsNullOrWhiteSpace(keywordIds) && NumericIdListRegex.IsMatch(keywordIds))
        {
            queryParams.Add($"keywords={Uri.EscapeDataString(keywordIds)}");
        }

        // TMDB only honours watch providers together with a watch region
        if (!string.IsNullOrWhiteSpace(watchProviders)
            && NumericIdListRegex.IsMatch(watchProviders)
            && !string.IsNullOrWhiteSpace(watchRegion)
            && WatchRegionRegex.IsMatch(watchRegion))
        {
            queryParams.Add($"watchRegion={watchRegion}");
            queryParams.Add($"watchProviders={Uri.EscapeDataString(watchProviders)}");
        }
    }

    private static string? GetServiceName(string mediaType)
        => mediaType.Equals("tv", StringComparison.OrdinalIgnoreCase) ? "sonarr" :
            mediaType.Equals("movie", StringComparison.OrdinalIgnoreCase) ? "radarr" : null;

    private static bool TryGetConfiguration(out string baseUrl, out string apiKey)
    {
        var configuration = Plugin.Instance?.Configuration;
        return TryNormalizeConfiguration(configuration?.SeerrUrl, configuration?.SeerrApiKey, out baseUrl, out apiKey);
    }

    private static bool IsAllowedImagePathSegment(string segment)
        => segment != "." && segment != ".."
            && (ImagePathSegmentRegex.IsMatch(segment) || ImageDuotoneSegmentRegex.IsMatch(segment));

    private static bool TryNormalizeUrl(string? configuredUrl, out string baseUrl)
    {
        baseUrl = configuredUrl?.Trim().TrimEnd('/') ?? string.Empty;
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryNormalizeConfiguration(
        string? configuredUrl,
        string? configuredApiKey,
        out string baseUrl,
        out string apiKey)
    {
        apiKey = configuredApiKey?.Trim() ?? string.Empty;
        return TryNormalizeUrl(configuredUrl, out baseUrl) && !string.IsNullOrWhiteSpace(apiKey);
    }

    private static string? GetCookieHeader(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            var cookieList = cookies.Select(c => c.Split(';')[0].Trim()).Where(c => !string.IsNullOrWhiteSpace(c));
            return string.Join("; ", cookieList);
        }

        return null;
    }

    /// <summary>
    /// Parses a single cookie value from a Set-Cookie header string by cookie name.
    /// </summary>
    /// <param name="setCookieHeader">The raw Set-Cookie header string.</param>
    /// <param name="name">The name of the cookie to find.</param>
    /// <param name="value">The parsed cookie value if found.</param>
    /// <returns><c>true</c> if the cookie was found and non-empty; otherwise <c>false</c>.</returns>
    private static bool TryReadSetCookie(string setCookieHeader, string name, out string value)
    {
        value = string.Empty;

        // Verify parameter validity before attempting extraction
        if (string.IsNullOrWhiteSpace(setCookieHeader) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        // Standard Set-Cookie headers start directly with the cookie name followed by '='
        var prefix = name + "=";
        var startIndex = 0;

        if (!setCookieHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            // Fallback for cases where multiple cookies are joined or have leading whitespace
            var idx = setCookieHeader.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            // Ensure the match is preceded by a separator or whitespace, preventing partial substring matches
            if (idx > 0 && setCookieHeader[idx - 1] != ';' && setCookieHeader[idx - 1] != ' ' && setCookieHeader[idx - 1] != ',')
            {
                return false;
            }

            startIndex = idx;
        }

        // Extract value substring up to the next semicolon delimiter
        var raw = setCookieHeader[(startIndex + prefix.Length)..];
        var semiIndex = raw.IndexOf(';', StringComparison.Ordinal);
        if (semiIndex >= 0)
        {
            raw = raw[..semiIndex];
        }

        value = raw.Trim();
        return value.Length > 0;
    }

    /// <summary>
    /// Extracts the _csrf secret and XSRF-TOKEN verification token from an upstream HTTP response.
    /// </summary>
    /// <param name="response">The response message from Seerr.</param>
    /// <param name="secret">The extracted _csrf secret cookie value.</param>
    /// <param name="token">The extracted XSRF-TOKEN value.</param>
    /// <returns><c>true</c> if both the secret and token were found; otherwise <c>false</c>.</returns>
    private static bool TryExtractCsrfToken(HttpResponseMessage response, out string secret, out string token)
    {
        secret = string.Empty;
        token = string.Empty;

        // Inspect standard response headers for Set-Cookie directives
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
        {
            foreach (var header in setCookieHeaders)
            {
                // Capture the secret required for the _csrf cookie
                if (TryReadSetCookie(header, "_csrf", out var s))
                {
                    secret = s;
                }
                else if (TryReadSetCookie(header, "XSRF-TOKEN", out var t))
                {
                    // Capture the token generated by Seerr for header verification
                    token = t;
                }
            }
        }

        // Both parts are required for csurf verification
        return !string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(token);
    }

    /// <summary>
    /// Passively updates the in-memory CSRF cache using any Set-Cookie headers present on incoming Seerr responses.
    /// </summary>
    /// <param name="baseUrl">The normalized base URL of the Seerr server.</param>
    /// <param name="response">The response received from Seerr.</param>
    private static void UpdateCsrfCacheFromResponse(string baseUrl, HttpResponseMessage response)
    {
        // Skip processing if no cookie directives were returned by upstream
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
        {
            return;
        }

        string? newSecret = null;
        string? newToken = null;

        // Read all Set-Cookie headers in the response
        foreach (var header in setCookieHeaders)
        {
            if (TryReadSetCookie(header, "_csrf", out var s))
            {
                newSecret = s;
            }
            else if (TryReadSetCookie(header, "XSRF-TOKEN", out var t))
            {
                newToken = t;
            }
        }

        // If neither CSRF component was present, do not update cache
        if (string.IsNullOrEmpty(newSecret) && string.IsNullOrEmpty(newToken))
        {
            return;
        }

        // Update or add the token in the concurrent cache
        CsrfTokenCache.AddOrUpdate(
            baseUrl,
            _ =>
            {
                // Both must be present for a fresh entry
                if (!string.IsNullOrEmpty(newSecret) && !string.IsNullOrEmpty(newToken))
                {
                    return new SeerrCsrfToken(newSecret, newToken, DateTime.UtcNow.AddMinutes(30));
                }

                return null!;
            },
            (_, existing) =>
            {
                // Preserve existing secret if Seerr did not rotate it on this request
                var effectiveSecret = !string.IsNullOrEmpty(newSecret) ? newSecret : existing?.Secret;
                var effectiveToken = !string.IsNullOrEmpty(newToken) ? newToken : existing?.Token;

                if (!string.IsNullOrEmpty(effectiveSecret) && !string.IsNullOrEmpty(effectiveToken))
                {
                    return new SeerrCsrfToken(effectiveSecret, effectiveToken, DateTime.UtcNow.AddMinutes(30));
                }

                return existing!;
            });
    }

    /// <summary>
    /// Attaches the necessary CSRF cookie and headers to an outgoing request to satisfy Seerr's csurf middleware.
    /// </summary>
    /// <param name="request">The HTTP request message to enrich.</param>
    /// <param name="baseUrl">The base URL of the upstream Seerr server.</param>
    /// <param name="csrf">The active CSRF credentials, or null if CSRF protection is inactive.</param>
    private static void AttachCsrfHeaders(HttpRequestMessage request, string baseUrl, SeerrCsrfToken? csrf)
    {
        // If CSRF protection is not active on upstream, no extra headers are needed
        if (csrf == null || string.IsNullOrEmpty(csrf.Secret) || string.IsNullOrEmpty(csrf.Token))
        {
            return;
        }

        // Combine existing cookies with CSRF cookies
        var existingCookie = request.Headers.Contains("Cookie")
            ? string.Join("; ", request.Headers.GetValues("Cookie"))
            : null;

        var csrfCookies = $"_csrf={csrf.Secret}; XSRF-TOKEN={csrf.Token}";
        var combinedCookie = string.IsNullOrEmpty(existingCookie)
            ? csrfCookies
            : $"{existingCookie}; {csrfCookies}";

        // Replace the Cookie header with the enriched cookie string
        request.Headers.Remove("Cookie");
        request.Headers.TryAddWithoutValidation("Cookie", combinedCookie);

        // Attach CSRF verification tokens in standard headers accepted by csurf
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf.Token);
        request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", csrf.Token);

        // Provide Origin and Referer headers matching the upstream authority for strict reverse-proxy configurations
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            request.Headers.TryAddWithoutValidation("Origin", baseUri.GetLeftPart(UriPartial.Authority));
            request.Headers.TryAddWithoutValidation("Referer", baseUrl.TrimEnd('/') + "/");
        }
    }

    /// <summary>
    /// Evaluates whether an upstream HTTP response failed due to an invalid or missing CSRF token.
    /// </summary>
    /// <param name="statusCode">The HTTP response status code.</param>
    /// <param name="responseBody">The raw body string returned by the upstream server.</param>
    /// <returns><c>true</c> if the failure is caused by CSRF rejection; otherwise <c>false</c>.</returns>
    private static bool IsCsrfError(HttpStatusCode statusCode, string? responseBody)
    {
        // Seerr's csurf middleware explicitly rejects with HTTP 403 Forbidden
        if (statusCode != HttpStatusCode.Forbidden)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        // Check for CSRF keyword in the error response payload
        return responseBody.Contains("csrf", StringComparison.OrdinalIgnoreCase);
    }

    private static void SaveSeerrConfiguration(string baseUrl, string apiKey, Collection<SeerrCustomHeader>? customHeaders)
    {
        var plugin = Plugin.Instance;
        if (plugin != null)
        {
            var configuration = plugin.Configuration;
            configuration.SeerrCustomHeaders = customHeaders ?? [];
            configuration.SeerrUrl = baseUrl;
            configuration.SeerrApiKey = apiKey;
            plugin.SaveConfiguration();
        }
    }

    /// <summary>
    /// Checks whether a media item status property equals MediaStatus.BLOCKLISTED (value 6).
    /// </summary>
    /// <param name="prop">The JSON element representing the status value.</param>
    /// <returns><c>true</c> if the status represents a blocklisted title; otherwise <c>false</c>.</returns>
    private static bool IsBlocklistedStatus(JsonElement prop)
    {
        // Check numeric representation
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
        {
            return num == 6;
        }

        // Check string representation
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var strNum))
        {
            return strNum == 6;
        }

        return false;
    }

    /// <summary>
    /// Inspects a JSON element representing a media item or mediaInfo object to determine if it is blocklisted.
    /// </summary>
    /// <param name="element">The JSON element to test.</param>
    /// <returns><c>true</c> if marked as blocklisted; otherwise <c>false</c>.</returns>
    private static bool IsBlocklisted(JsonElement element)
    {
        // Must be a valid JSON object
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        // Check embedded mediaInfo object (standard format for discover, search, and detail responses)
        if (element.TryGetProperty("mediaInfo", out var mediaInfo) && mediaInfo.ValueKind == JsonValueKind.Object)
        {
            // Standard media status
            if (mediaInfo.TryGetProperty("status", out var statusProp) && IsBlocklistedStatus(statusProp))
            {
                return true;
            }

            // 4K media status
            if (mediaInfo.TryGetProperty("status4k", out var status4kProp) && IsBlocklistedStatus(status4kProp))
            {
                return true;
            }
        }

        // Check top-level status properties (common when querying /media or /recentlyadded directly)
        if (element.TryGetProperty("status", out var rootStatusProp) && IsBlocklistedStatus(rootStatusProp))
        {
            return true;
        }

        if (element.TryGetProperty("status4k", out var rootStatus4kProp) && IsBlocklistedStatus(rootStatus4kProp))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Filters out blocklisted items from an embedded container object containing a "results" array (e.g. similar or recommendations).
    /// </summary>
    /// <param name="container">The sub-container JSON element.</param>
    /// <param name="filteredResults">The resulting filtered items list.</param>
    /// <returns><c>true</c> if any blocklisted items were removed; otherwise <c>false</c>.</returns>
    private static bool TryFilterResultsArray(JsonElement container, out List<JsonElement> filteredResults)
    {
        filteredResults = new List<JsonElement>();

        // Ensure container is an object with an array property named "results"
        if (container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty("results", out var resProp)
            || resProp.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var modified = false;

        // Iterate through items and exclude blocklisted media
        foreach (var item in resProp.EnumerateArray())
        {
            if (IsBlocklisted(item))
            {
                modified = true;
            }
            else
            {
                filteredResults.Add(item.Clone());
            }
        }

        return modified;
    }

    /// <summary>
    /// Rebuilds a container object replacing its "results" array with the filtered item list.
    /// </summary>
    /// <param name="container">The original container element.</param>
    /// <param name="filteredResults">The filtered results array.</param>
    /// <returns>A dictionary representing the reconstructed container object.</returns>
    private static Dictionary<string, object> RebuildContainerWithResults(JsonElement container, List<JsonElement> filteredResults)
    {
        var dict = new Dictionary<string, object>();

        // Copy existing properties, substituting the filtered results array
        foreach (var prop in container.EnumerateObject())
        {
            if (prop.NameEquals("results"))
            {
                dict[prop.Name] = filteredResults;
            }
            else
            {
                dict[prop.Name] = prop.Value.Clone();
            }
        }

        return dict;
    }

    private static Collection<SeerrCustomHeader>? GetCustomHeaders(
        string baseUrl,
        Collection<SeerrCustomHeader>? explicitHeaders = null)
    {
        var configuration = Plugin.Instance?.Configuration;
        return explicitHeaders ?? (TryNormalizeUrl(configuration?.SeerrUrl, out var configuredUrl)
            && string.Equals(configuredUrl, baseUrl, StringComparison.Ordinal)
            ? configuration?.SeerrCustomHeaders
            : null);
    }

    private static bool HasCustomHeaderValue(SeerrCustomHeader? header)
        => header is { Enabled: true }
            && !string.IsNullOrWhiteSpace(header.Name)
            && !string.IsNullOrWhiteSpace(header.Value);

    private static bool IsSeerrJsonResponse(HttpResponseMessage response)
        => response.IsSuccessStatusCode
            && string.Equals(response.Content.Headers.ContentType?.MediaType, MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase);

    private static string DescribeConnectionFailure(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var location = response.Headers.Location;
        if (status is >= 300 and < 400)
        {
            if (location is { IsAbsoluteUri: true } && location.Host.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase))
            {
                return $"Cloudflare Access redirected the test to sign-in (HTTP {status}). Check both service token headers and the Access policy for Seerr.";
            }

            return $"HTTP {status} redirect. Enter the final Seerr URL, including the correct HTTPS scheme and base path.";
        }

        if (response.Headers.Contains("cf-mitigated"))
        {
            return $"Cloudflare returned a browser challenge (HTTP {status}). Check the security rules for the Seerr API.";
        }

        if (response.IsSuccessStatusCode)
        {
            return "Expected JSON from Seerr. Check the server URL and reverse proxy settings.";
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return $"HTTP {status}. Check the reverse proxy credentials and access policy, and the Seerr API key if supplied.";
        }

        return $"Seerr or its reverse proxy returned HTTP {status}.";
    }

    private static Task<HttpResponseMessage> SendSeerrRequestAsync(
        HttpClient client,
        HttpRequestMessage request,
        Collection<SeerrCustomHeader>? customHeaders,
        CancellationToken cancellationToken)
    {
        if (customHeaders != null)
        {
            foreach (var header in customHeaders)
            {
                if (header == null || !HasCustomHeaderValue(header))
                {
                    continue;
                }

                var name = header.Name.Trim();
                var value = header.Value.Trim();
                if (value.Contains('\r', StringComparison.Ordinal) || value.Contains('\n', StringComparison.Ordinal)
                    || name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("X-Api-User", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    && request.Headers.TryGetValues("Cookie", out var cookies))
                {
                    var combinedCookies = string.Join("; ", cookies) + "; " + value;
                    request.Headers.Remove("Cookie");
                    request.Headers.TryAddWithoutValidation("Cookie", combinedCookies);
                }
                else if (!request.Headers.NonValidated.Contains(name))
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }
        }

        return client.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Ensures that valid CSRF credentials exist for the specified Seerr instance.
    /// Probes Seerr's status endpoint if not cached or expired to seed the session cookies and token.
    /// </summary>
    /// <param name="baseUrl">The normalized base URL of the Seerr server.</param>
    /// <param name="apiKey">Optional API key to authenticate probe requests.</param>
    /// <param name="customHeaders">The reverse proxy headers for this Seerr connection.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="forceRefresh">Whether to bypass cache and force a new upstream probe.</param>
    /// <returns>The active CSRF credentials if CSRF protection is active; otherwise null.</returns>
    private async Task<SeerrCsrfToken?> EnsureCsrfTokenAsync(
        string baseUrl,
        string? apiKey,
        Collection<SeerrCustomHeader>? customHeaders,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        // Check whether active unexpired credentials or a verified disabled status already exist in cache
        if (!forceRefresh && CsrfTokenCache.TryGetValue(baseUrl, out var cached) && cached != null && !cached.IsExpired)
        {
            // If CSRF was determined to be disabled on this instance, return null immediately without any network calls
            return cached.IsEnabled ? cached : null;
        }

        var reachedSeerr = false;
        try
        {
            // Create client to probe the upstream server
            using var client = this.CreateSeerrClient(customHeaders);
            client.Timeout = TimeSpan.FromSeconds(10);

            // Probe Seerr's status endpoint to trigger the global csurf middleware
            using var probeRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/status");
            probeRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            // Attach API key if available
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                probeRequest.Headers.Add("X-Api-Key", apiKey);
            }

            // If an existing secret is known, pass it along so Seerr reuses the secret
            if (CsrfTokenCache.TryGetValue(baseUrl, out var existing) && existing != null && !string.IsNullOrWhiteSpace(existing.Secret))
            {
                probeRequest.Headers.TryAddWithoutValidation("Cookie", $"_csrf={existing.Secret}");
            }

            // Bound timeout for quick response
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromSeconds(10));

            // Send probe request
            using var response = await SendSeerrRequestAsync(client, probeRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);

            reachedSeerr = IsSeerrJsonResponse(response);

            // Extract CSRF secret and token from response headers
            if (reachedSeerr && TryExtractCsrfToken(response, out var secret, out var token))
            {
                var tokenState = new SeerrCsrfToken(secret, token, DateTime.UtcNow.AddMinutes(30));
                CsrfTokenCache[baseUrl] = tokenState;
                return tokenState;
            }

            // Fallback: If status did not yield cookies and API key is present, probe /api/v1/auth/me
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                using var authMeRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/auth/me");
                authMeRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
                authMeRequest.Headers.Add("X-Api-Key", apiKey);

                using var authMeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                authMeTimeout.CancelAfter(TimeSpan.FromSeconds(10));

                using var authMeResponse = await SendSeerrRequestAsync(client, authMeRequest, customHeaders, authMeTimeout.Token).ConfigureAwait(false);

                reachedSeerr |= IsSeerrJsonResponse(authMeResponse);
                if (IsSeerrJsonResponse(authMeResponse) && TryExtractCsrfToken(authMeResponse, out secret, out token))
                {
                    var tokenState = new SeerrCsrfToken(secret, token, DateTime.UtcNow.AddMinutes(30));
                    CsrfTokenCache[baseUrl] = tokenState;
                    return tokenState;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.logger.LogDebug(ex, "Failed to prefetch CSRF token from Seerr at {BaseUrl}", baseUrl);
        }

        // If Seerr has CSRF protection disabled, no cookies will be returned.
        // Cache this disabled state for 30 minutes so subsequent calls bypass all probing with zero overhead.
        if (reachedSeerr)
        {
            CsrfTokenCache[baseUrl] = new SeerrCsrfToken(DateTime.UtcNow.AddMinutes(30));
        }

        return null;
    }

    private async Task<string?> FetchSeerrApiKeyAsync(
        string baseUrl,
        string cookieHeader,
        Collection<SeerrCustomHeader>? customHeaders,
        CancellationToken cancellationToken)
    {
        using var client = this.CreateSeerrClient(customHeaders);
        using var settingsRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/settings/main");
        settingsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
        settingsRequest.Headers.Add("Cookie", cookieHeader);

        using var settingsResponse = await SendSeerrRequestAsync(client, settingsRequest, customHeaders, cancellationToken).ConfigureAwait(false);
        if (!settingsResponse.IsSuccessStatusCode)
        {
            this.logger.LogWarning("Failed to query Seerr main settings with status {StatusCode}", settingsResponse.StatusCode);
            return null;
        }

        using var stream = await settingsResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("apiKey", out var apiKeyProp))
        {
            return apiKeyProp.GetString();
        }

        return null;
    }

    /// <summary>
    /// Checks whether the client explicitly requested to ignore Litefin's app language
    /// so Seerr falls back to its own server and user language settings.
    /// </summary>
    /// <returns><c>true</c> when app-language localization should be bypassed; otherwise <c>false</c>.</returns>
    private bool ShouldIgnoreAppLanguage()
    {
        return this.Request?.Query.TryGetValue("ignoreAppLanguage", out var queryVal) == true
            && string.Equals(queryVal.ToString(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the effective language tag to request from Seerr/TMDB.
    /// Prefers an explicit query parameter, falling back to the client's Accept-Language header
    /// unless the client opted out via ignoreAppLanguage=true.
    /// </summary>
    /// <param name="explicitLanguage">The explicit language parameter from query string.</param>
    /// <returns>A normalized language string (e.g. "de", "pt-BR", "es"), or null if unspecified or ignored.</returns>
    private string? ResolveEffectiveLanguage(string? explicitLanguage)
    {
        // 1. If explicit query parameter is provided, sanitize and return it
        if (!string.IsNullOrWhiteSpace(explicitLanguage))
        {
            return explicitLanguage.Trim();
        }

        // 2. Respect client opt-out so bilingual users can rely on Seerr's own language settings
        if (this.ShouldIgnoreAppLanguage())
        {
            return null;
        }

        // 3. Fall back to client's Accept-Language HTTP header
        if (this.Request?.Headers.TryGetValue("Accept-Language", out var rawAcceptLanguage) == true
            && !string.IsNullOrWhiteSpace(rawAcceptLanguage))
        {
            // Accept-Language can be a comma-separated list like "de,en;q=0.8" or "pt-BR,pt;q=0.9"
            var primary = rawAcceptLanguage.ToString().Split(',')[0].Trim();

            // Strip any quality values (e.g. ";q=1.0")
            var clean = primary.Split(';')[0].Trim();
            if (!string.IsNullOrWhiteSpace(clean))
            {
                var parts = clean.Split(LanguageDelimiters, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    return $"{parts[0].ToLowerInvariant()}-{parts[1].ToUpperInvariant()}";
                }

                if (parts.Length == 1)
                {
                    return parts[0].ToLowerInvariant();
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Appends the effective language parameter to an upstream Seerr path if not already present.
    /// </summary>
    /// <param name="path">The relative API path.</param>
    /// <param name="explicitLanguage">The optional explicit language parameter.</param>
    /// <returns>The path with the language parameter appended if resolved.</returns>
    private string AppendEffectiveLanguage(string path, string? explicitLanguage = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        // Avoid adding duplicate language parameter if already in query string
        if (path.Contains("language=", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var effectiveLanguage = this.ResolveEffectiveLanguage(explicitLanguage);
        if (string.IsNullOrWhiteSpace(effectiveLanguage))
        {
            return path;
        }

        var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{path}{separator}language={Uri.EscapeDataString(effectiveLanguage)}";
    }

    /// <summary>
    /// Proxies a GET request to Seerr by fetching 5 consecutive upstream pages concurrently and merging them into a single 100-item page payload.
    /// </summary>
    /// <param name="pathWithoutPage">The API path without the page query parameter.</param>
    /// <param name="litefinPage">The Litefin page number (where page 1 maps to Seerr pages 1-5, page 2 maps to 6-10, etc.).</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The aggregated Seerr response payload.</returns>
    private async Task<IActionResult> ProxyGetMerged5PagesAsync(
        string pathWithoutPage,
        int litefinPage,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!TryGetConfiguration(out _, out _))
            {
                return this.StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Seerr is not configured." });
            }

            var normalizedPage = Math.Max(1, litefinPage);
            var startSeerrPage = ((normalizedPage - 1) * 5) + 1;
            var separator = pathWithoutPage.Contains('?', StringComparison.Ordinal) ? "&" : "?";

            // Resolve authenticated Seerr user ID to ensure upstream queries preserve user locale and context
            var seerrUserId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);

            // Concurrently query 5 upstream Seerr pages to construct 100-item Litefin page
            var fetchTasks = Enumerable.Range(0, 5).Select(async offset =>
            {
                var targetSeerrPage = startSeerrPage + offset;
                var targetPath = $"{pathWithoutPage}{separator}page={targetSeerrPage.ToString(CultureInfo.InvariantCulture)}";
                try
                {
                    using var response = await this.SendAsync(HttpMethod.Get, targetPath, null, cancellationToken, seerrUserId).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        return null;
                    }

                    using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                    return doc.RootElement.Clone();
                }
                catch (Exception ex)
                {
                    // Catch all exceptions on individual page queries so transient upstream payload flaws do not abort the merged batch
                    this.logger.LogWarning(ex, "Failed to fetch Seerr page {TargetPage} for path {Path}", targetSeerrPage, pathWithoutPage);
                    return (JsonElement?)null;
                }
            });

            var results = await Task.WhenAll(fetchTasks).ConfigureAwait(false);
            var validDocs = results.Where(d => d.HasValue && d.Value.ValueKind == JsonValueKind.Object).Select(d => d!.Value).ToList();

            if (validDocs.Count == 0)
            {
                return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Unable to reach Seerr." });
            }

            var firstDoc = validDocs[0];
            var upstreamTotalPages = firstDoc.TryGetProperty("totalPages", out var tpProp) && tpProp.TryGetInt32(out var tpVal) ? tpVal : 1;
            var upstreamTotalResults = firstDoc.TryGetProperty("totalResults", out var trProp) && trProp.TryGetInt32(out var trVal) ? trVal : 0;

            // Determine if the current authenticated user has administrative blocklist visibility
            var canViewBlocklist = await this.CanUserViewBlocklistAsync(cancellationToken).ConfigureAwait(false);

            // Collect and merge results across upstream pages, filtering blocklisted titles if non-admin
            var mergedResults = new List<JsonElement>();
            foreach (var doc in validDocs)
            {
                // Inspect document for results array
                if (doc.TryGetProperty("results", out var resProp) && resProp.ValueKind == JsonValueKind.Array)
                {
                    // Iterate through each candidate item
                    foreach (var item in resProp.EnumerateArray())
                    {
                        // Exclude blocklisted titles when browsing as a standard non-admin user
                        if (canViewBlocklist || !IsBlocklisted(item))
                        {
                            mergedResults.Add(item.Clone());
                        }
                    }
                }
            }

            var mergedTotalPages = (int)Math.Ceiling(upstreamTotalPages / 5.0);

            var mergedPayload = new Dictionary<string, object>
            {
                ["page"] = normalizedPage,
                ["totalPages"] = Math.Max(1, mergedTotalPages),
                ["totalResults"] = upstreamTotalResults,
                ["results"] = mergedResults,
            };

            return this.Ok(mergedPayload);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "ProxyGetMerged5PagesAsync encountered an unhandled exception for path {Path}", pathWithoutPage);
            return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Unable to reach Seerr." });
        }
    }

    private async Task<IActionResult> ProxyGetAsync(string path, CancellationToken cancellationToken)
    {
        // Resolve authenticated Seerr user identity to forward user locale and profile configuration
        var seerrUserId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
        return await this.ProxyAsync(HttpMethod.Get, path, null, cancellationToken, seerrUserId).ConfigureAwait(false);
    }

    private async Task<IActionResult> ProxyAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        int? seerrUserId = null)
    {
        if (!TryGetConfiguration(out _, out _))
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Seerr is not configured." });
        }

        try
        {
            using var response = await this.SendAsync(method, path, body, cancellationToken, seerrUserId).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? MediaTypeNames.Application.Json;

            // Only evaluate blocklist filtering on successful GET requests returning JSON payloads
            if (response.IsSuccessStatusCode && method == HttpMethod.Get && contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                // Verify whether the requesting user is allowed to view blocklisted entries
                var canViewBlocklist = await this.CanUserViewBlocklistAsync(cancellationToken).ConfigureAwait(false);
                if (!canViewBlocklist)
                {
                    // Apply filtering logic; if modified or rejected (e.g. 404 for direct blocklisted detail), return filtered result
                    var filteredResult = this.FilterBlocklistedContent(content);
                    if (filteredResult != null)
                    {
                        return filteredResult;
                    }
                }
            }

            return new ContentResult
            {
                Content = content,
                ContentType = contentType,
                StatusCode = (int)response.StatusCode,
            };
        }
        catch (HttpRequestException ex)
        {
            this.logger.LogWarning(ex, "Seerr request failed for {Path}", path);
            return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Unable to reach Seerr." });
        }
        catch (TaskCanceledException ex)
        {
            this.logger.LogWarning(ex, "Seerr request timed out for {Path}", path);
            return this.StatusCode(StatusCodes.Status504GatewayTimeout, new { message = "The Seerr request timed out." });
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Seerr request encountered an unhandled exception for {Path}", path);
            return this.StatusCode(StatusCodes.Status502BadGateway, new { message = "Unable to reach Seerr." });
        }
    }

    private HttpClient CreateSeerrClient(Collection<SeerrCustomHeader>? customHeaders)
        => customHeaders?.Any(HasCustomHeaderValue) == true
            ? this.httpClientFactory.CreateClient(SeerrHttpClientRegistration.ClientName)
            : this.httpClientFactory.CreateClient();

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        int? seerrUserId = null)
    {
        // -----------------------------------------------------------------
        // Validate Plugin Configuration
        // -----------------------------------------------------------------
        if (!TryGetConfiguration(out var baseUrl, out var apiKey))
        {
            throw new InvalidOperationException("Seerr is not configured.");
        }

        // Delegate to unified SendAsync implementation with resolved credentials
        return await this.SendAsync(method, path, body, baseUrl, apiKey, cancellationToken, seerrUserId, GetCustomHeaders(baseUrl)).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken,
        int? seerrUserId = null,
        Collection<SeerrCustomHeader>? customHeaders = null)
    {
        // Acquire an HTTP client from factory
        using var client = this.CreateSeerrClient(customHeaders);
        client.Timeout = RequestTimeout;

        // -----------------------------------------------------------------
        // CSRF Protection Handling
        // -----------------------------------------------------------------
        // Mutating HTTP methods (POST, PUT, DELETE, PATCH) are inspected by Seerr's csurf middleware.
        // If "Enable CSRF Protection" is enabled in Seerr, these calls strictly require:
        // 1. The httpOnly secret cookie (_csrf)
        // 2. The readable CSRF verification token in header (X-CSRF-Token or X-XSRF-TOKEN)
        var isStateChanging = method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options;
        SeerrCsrfToken? csrf = null;

        if (isStateChanging)
        {
            // Ensure valid CSRF credentials exist before dispatching the mutating call
            csrf = await this.EnsureCsrfTokenAsync(baseUrl, apiKey, customHeaders, cancellationToken).ConfigureAwait(false);
        }

        // Local factory creating a clean HttpRequestMessage (and fresh content stream if retried)
        HttpRequestMessage CreateRequestMessage()
        {
            var req = new HttpRequestMessage(method, $"{baseUrl}/api/v1{path}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
            req.Headers.Add("X-Api-Key", apiKey);

            // Forward targeted user identity if acting on behalf of a specific Seerr user account
            if (seerrUserId.HasValue)
            {
                req.Headers.Add("X-Api-User", seerrUserId.Value.ToString(CultureInfo.InvariantCulture));
            }

            // Forward incoming client Accept-Language header to ensure upstream localization,
            // unless the client opted out to use Seerr's own language configuration
            if (!this.ShouldIgnoreAppLanguage()
                && this.Request?.Headers.TryGetValue("Accept-Language", out var acceptLanguage) == true
                && !string.IsNullOrWhiteSpace(acceptLanguage))
            {
                req.Headers.TryAddWithoutValidation("Accept-Language", (string?)acceptLanguage);
            }

            // Serialize JSON body payload when present
            if (body != null)
            {
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, MediaTypeNames.Application.Json);
            }

            // Attach CSRF cookies and token headers for mutating requests
            if (isStateChanging)
            {
                AttachCsrfHeaders(req, baseUrl, csrf);
            }

            return req;
        }

        // Set up bounded execution timeout
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(RequestTimeout);

        // Execute initial HTTP request attempt
        using var request = CreateRequestMessage();
        var response = await SendSeerrRequestAsync(client, request, customHeaders, timeoutSource.Token).ConfigureAwait(false);

        // Fully buffer response content into memory for inspection and subsequent stream consumption
        await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);

        // -----------------------------------------------------------------
        // Handle CSRF Token Rejection & Automatic Retry
        // -----------------------------------------------------------------
        // If the upstream server returned 403 Forbidden with an invalid CSRF token message,
        // invalidate our cached credentials, fetch a fresh CSRF token, and retry the request once.
        if (isStateChanging && response.StatusCode == HttpStatusCode.Forbidden)
        {
            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (IsCsrfError(response.StatusCode, responseContent))
            {
                this.logger.LogWarning("Seerr rejected {Method} {Path} with invalid CSRF token. Refreshing CSRF credentials and retrying...", method, path);

                // Force refresh CSRF credentials from upstream
                csrf = await this.EnsureCsrfTokenAsync(baseUrl, apiKey, customHeaders, cancellationToken, forceRefresh: true).ConfigureAwait(false);

                // Build a fresh request message with updated CSRF credentials
                using var retryRequest = CreateRequestMessage();
                var retryResponse = await SendSeerrRequestAsync(client, retryRequest, customHeaders, timeoutSource.Token).ConfigureAwait(false);
                await retryResponse.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);

                // Dispose the failed response and replace with the retry outcome
                response.Dispose();
                response = retryResponse;
            }
        }

        // Passively update our in-memory CSRF cache with any Set-Cookie headers returned
        UpdateCsrfCacheFromResponse(baseUrl, response);

        return response;
    }

    private async Task<int?> ResolveSeerrUserIdAsync(Guid jellyfinUserId, CancellationToken cancellationToken)
    {
        // -----------------------------------------------------------------
        // In-Memory Cache Lookup
        // -----------------------------------------------------------------
        // Return cached Seerr user id if resolved within the last 15 minutes
        if (SeerrUserIdCache.TryGetValue(jellyfinUserId, out var cached) && DateTime.UtcNow < cached.ExpiresAt)
        {
            return cached.UserId;
        }

        try
        {
            const int pageSize = 100;
            var normalizedUserId = jellyfinUserId.ToString("N", CultureInfo.InvariantCulture);

            for (var skip = 0; skip < 10000; skip += pageSize)
            {
                var path = $"/user?take={pageSize.ToString(CultureInfo.InvariantCulture)}&skip={skip.ToString(CultureInfo.InvariantCulture)}";
                using var response = await this.SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    this.logger.LogWarning("Unable to resolve Seerr user: upstream returned {StatusCode}", response.StatusCode);
                    return null;
                }

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                var users = document.RootElement;
                if (users.ValueKind == JsonValueKind.Object && users.TryGetProperty("results", out var results))
                {
                    users = results;
                }

                if (users.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var currentUsername = this.User.Identity?.Name;

                foreach (var user in users.EnumerateArray())
                {
                    if (!user.TryGetProperty("id", out var idProperty) || !idProperty.TryGetInt32(out var seerrUserId))
                    {
                        continue;
                    }

                    // ------------------------------------------------------------
                    // 1. Primary Match: jellyfinUserId GUID (safe string validation)
                    // ------------------------------------------------------------
                    if (user.TryGetProperty("jellyfinUserId", out var jellyfinIdProperty)
                        && jellyfinIdProperty.ValueKind == JsonValueKind.String)
                    {
                        var candidate = jellyfinIdProperty.GetString()?.Replace("-", string.Empty, StringComparison.Ordinal);
                        if (candidate != null
                            && candidate.Equals(normalizedUserId, StringComparison.OrdinalIgnoreCase))
                        {
                            // Cache resolved user ID for 15 minutes
                            SeerrUserIdCache[jellyfinUserId] = (seerrUserId, DateTime.UtcNow.AddMinutes(15));
                            return seerrUserId;
                        }
                    }

                    // ------------------------------------------------------------
                    // 2. Secondary Match: username fallback
                    // Used when accounts were imported or created without GUID linking
                    // ------------------------------------------------------------
                    if (!string.IsNullOrWhiteSpace(currentUsername))
                    {
                        if (user.TryGetProperty("jellyfinUsername", out var jfUserProp)
                            && jfUserProp.ValueKind == JsonValueKind.String)
                        {
                            var jfUser = jfUserProp.GetString();
                            if (!string.IsNullOrWhiteSpace(jfUser) && jfUser.Equals(currentUsername, StringComparison.OrdinalIgnoreCase))
                            {
                                this.logger.LogInformation("Resolved Seerr user {SeerrUserId} via jellyfinUsername match '{Username}'", seerrUserId, currentUsername);

                                // Cache resolved user ID for 15 minutes
                                SeerrUserIdCache[jellyfinUserId] = (seerrUserId, DateTime.UtcNow.AddMinutes(15));
                                return seerrUserId;
                            }
                        }

                        if (user.TryGetProperty("username", out var userProp)
                            && userProp.ValueKind == JsonValueKind.String)
                        {
                            var uName = userProp.GetString();
                            if (!string.IsNullOrWhiteSpace(uName) && uName.Equals(currentUsername, StringComparison.OrdinalIgnoreCase))
                            {
                                this.logger.LogInformation("Resolved Seerr user {SeerrUserId} via username match '{Username}'", seerrUserId, currentUsername);

                                // Cache resolved user ID for 15 minutes
                                SeerrUserIdCache[jellyfinUserId] = (seerrUserId, DateTime.UtcNow.AddMinutes(15));
                                return seerrUserId;
                            }
                        }
                    }
                }

                if (users.GetArrayLength() < pageSize)
                {
                    break;
                }
            }

            // Cache negative lookup for 5 minutes so repeated misses don't flood upstream
            SeerrUserIdCache[jellyfinUserId] = (null, DateTime.UtcNow.AddMinutes(5));
            return null;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to resolve Seerr user for Jellyfin user {UserId}", jellyfinUserId);
            return null;
        }
    }

    private Task<int?> ResolveAuthenticatedSeerrUserIdAsync(CancellationToken cancellationToken)
    {
        var jellyfinUserId = this.GetAuthenticatedUserId();
        return jellyfinUserId.HasValue
            ? this.ResolveSeerrUserIdAsync(jellyfinUserId.Value, cancellationToken)
            : Task.FromResult<int?>(null);
    }

    private async Task<bool> HasSeerrPermissionAsync(int seerrUserId, int permission, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await this.SendAsync(HttpMethod.Get, "/auth/me", null, cancellationToken, seerrUserId).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("permissions", out var value) || !value.TryGetInt32(out var permissions))
            {
                return false;
            }

            const int adminPermission = 2;
            return (permissions & adminPermission) != 0 || (permissions & permission) != 0;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to evaluate Seerr permission bit {Permission} for user {UserId}", permission, seerrUserId);
            return false;
        }
    }

    private Guid? GetAuthenticatedUserId()
    {
        var claim = this.User.Claims.FirstOrDefault(
            candidate => candidate.Type.Equals("Jellyfin-UserId", StringComparison.OrdinalIgnoreCase));
        return Guid.TryParse(claim?.Value, out var userId) ? userId : null;
    }

    /// <summary>
    /// Checks whether the currently authenticated user is permitted to view blocklisted media.
    /// Returns true for Jellyfin administrators and users with Seerr MANAGE_BLOCKLIST or VIEW_BLOCKLIST permissions.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if blocklisted items should be visible; otherwise <c>false</c>.</returns>
    private async Task<bool> CanUserViewBlocklistAsync(CancellationToken cancellationToken)
    {
        try
        {
            // -------------------------------------------------------------------------
            // 1. Jellyfin Administrator Check
            // -------------------------------------------------------------------------
            // Fast synchronous check: Jellyfin administrators always have elevated privileges.
            if (this.User.IsInRole("Administrator")
                || this.User.Claims.Any(c => (c.Type == System.Security.Claims.ClaimTypes.Role || c.Type.Equals("Role", StringComparison.OrdinalIgnoreCase))
                    && c.Value.Equals("Administrator", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // -------------------------------------------------------------------------
            // 2. Memory Cache Lookup for Non-Admin Accounts
            // -------------------------------------------------------------------------
            // Check if we already resolved permission for this Jellyfin user in the last 5 minutes.
            var jellyfinUserId = this.GetAuthenticatedUserId();
            if (jellyfinUserId.HasValue && BlocklistPermissionCache.TryGetValue(jellyfinUserId.Value, out var cached) && DateTime.UtcNow < cached.ExpiresAt)
            {
                return cached.CanView;
            }

            var canView = false;

            // -------------------------------------------------------------------------
            // 3. Upstream Seerr User Permission Evaluation
            // -------------------------------------------------------------------------
            // Look up the matching Seerr user account and inspect their permission bits.
            // Permission bits: MANAGE_BLOCKLIST = 268435456 (0x10000000), VIEW_BLOCKLIST = 1073741824 (0x40000000)
            var seerrUserId = await this.ResolveAuthenticatedSeerrUserIdAsync(cancellationToken).ConfigureAwait(false);
            if (seerrUserId.HasValue)
            {
                const int manageBlocklist = 268435456;
                const int viewBlocklist = 1073741824;
                canView = await this.HasSeerrPermissionAsync(seerrUserId.Value, manageBlocklist | viewBlocklist, cancellationToken).ConfigureAwait(false);
            }

            // -------------------------------------------------------------------------
            // 4. Cache Update
            // -------------------------------------------------------------------------
            // Cache the result for 5 minutes so subsequent pagination and slider requests are instant.
            if (jellyfinUserId.HasValue)
            {
                BlocklistPermissionCache[jellyfinUserId.Value] = (canView, DateTime.UtcNow.AddMinutes(5));
            }

            return canView;
        }
        catch (Exception ex)
        {
            // Fail safely: non-admin mode hides blocklisted titles without throwing 500 error
            this.logger.LogWarning(ex, "Failed to evaluate Seerr blocklist viewing permissions; defaulting to safe non-admin view");
            return false;
        }
    }

    /// <summary>
    /// Filters blocklisted media items from a raw JSON string returned by Seerr.
    /// Handles lists, search results, collections, cast credits, and individual media details.
    /// </summary>
    /// <param name="content">The raw JSON content string.</param>
    /// <returns>An <see cref="IActionResult"/> if modified or rejected; otherwise <c>null</c>.</returns>
    private IActionResult? FilterBlocklistedContent(string content)
    {
        // Guard against empty strings
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;

            // ---------------------------------------------------------------------
            // Handle Object Payloads
            // ---------------------------------------------------------------------
            if (root.ValueKind == JsonValueKind.Object)
            {
                // Case 1: Direct Movie or TV Details (e.g. /movie/{id} or /tv/{id})
                // If the title itself is blocklisted, return a 404 NotFound so normal users cannot see it
                if (IsBlocklisted(root))
                {
                    return this.NotFound(new { message = "Media item not found." });
                }

                // Case 2: Standard Paged Lists (e.g. /discover/trending, /search, /media)
                if (root.TryGetProperty("results", out var resultsProp) && resultsProp.ValueKind == JsonValueKind.Array)
                {
                    var filteredResults = new List<JsonElement>();
                    var modified = false;

                    foreach (var item in resultsProp.EnumerateArray())
                    {
                        if (IsBlocklisted(item))
                        {
                            modified = true;
                        }
                        else
                        {
                            filteredResults.Add(item.Clone());
                        }
                    }

                    // Return Ok with filtered payload if items were removed
                    if (modified)
                    {
                        var dict = new Dictionary<string, object>();
                        foreach (var prop in root.EnumerateObject())
                        {
                            if (prop.NameEquals("results"))
                            {
                                dict[prop.Name] = filteredResults;
                            }
                            else
                            {
                                dict[prop.Name] = prop.Value.Clone();
                            }
                        }

                        return this.Ok(dict);
                    }
                }

                // Case 3: Collections (e.g. /collection/{id}) containing a "parts" array
                if (root.TryGetProperty("parts", out var partsProp) && partsProp.ValueKind == JsonValueKind.Array)
                {
                    var filteredParts = new List<JsonElement>();
                    var modified = false;

                    foreach (var part in partsProp.EnumerateArray())
                    {
                        if (IsBlocklisted(part))
                        {
                            modified = true;
                        }
                        else
                        {
                            filteredParts.Add(part.Clone());
                        }
                    }

                    if (modified)
                    {
                        var dict = new Dictionary<string, object>();
                        foreach (var prop in root.EnumerateObject())
                        {
                            if (prop.NameEquals("parts"))
                            {
                                dict[prop.Name] = filteredParts;
                            }
                            else
                            {
                                dict[prop.Name] = prop.Value.Clone();
                            }
                        }

                        return this.Ok(dict);
                    }
                }

                // Case 4: Person Filmography Credits (/person/{id}/combined_credits)
                if (root.TryGetProperty("cast", out var castProp) && castProp.ValueKind == JsonValueKind.Array)
                {
                    var filteredCast = new List<JsonElement>();
                    var filteredCrew = new List<JsonElement>();
                    var modified = false;

                    // Filter cast array
                    foreach (var item in castProp.EnumerateArray())
                    {
                        if (IsBlocklisted(item))
                        {
                            modified = true;
                        }
                        else
                        {
                            filteredCast.Add(item.Clone());
                        }
                    }

                    // Filter crew array if present
                    if (root.TryGetProperty("crew", out var crewProp) && crewProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in crewProp.EnumerateArray())
                        {
                            if (IsBlocklisted(item))
                            {
                                modified = true;
                            }
                            else
                            {
                                filteredCrew.Add(item.Clone());
                            }
                        }
                    }

                    if (modified)
                    {
                        var dict = new Dictionary<string, object>();
                        foreach (var prop in root.EnumerateObject())
                        {
                            if (prop.NameEquals("cast"))
                            {
                                dict[prop.Name] = filteredCast;
                            }
                            else if (prop.NameEquals("crew"))
                            {
                                dict[prop.Name] = filteredCrew;
                            }
                            else
                            {
                                dict[prop.Name] = prop.Value.Clone();
                            }
                        }

                        return this.Ok(dict);
                    }
                }

                // Case 5: Single Item Detail with embedded Similar or Recommendations
                var hasSimilar = false;
                List<JsonElement>? filteredSimilar = null;
                if (root.TryGetProperty("similar", out var similarProp))
                {
                    hasSimilar = TryFilterResultsArray(similarProp, out filteredSimilar);
                }

                var hasRecs = false;
                List<JsonElement>? filteredRecs = null;
                if (root.TryGetProperty("recommendations", out var recsProp))
                {
                    hasRecs = TryFilterResultsArray(recsProp, out filteredRecs);
                }

                if (hasSimilar || hasRecs)
                {
                    var dict = new Dictionary<string, object>();
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.NameEquals("similar") && hasSimilar && filteredSimilar != null)
                        {
                            dict[prop.Name] = RebuildContainerWithResults(similarProp, filteredSimilar);
                        }
                        else if (prop.NameEquals("recommendations") && hasRecs && filteredRecs != null)
                        {
                            dict[prop.Name] = RebuildContainerWithResults(recsProp, filteredRecs);
                        }
                        else
                        {
                            dict[prop.Name] = prop.Value.Clone();
                        }
                    }

                    return this.Ok(dict);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                // -----------------------------------------------------------------
                // Handle Direct Array Payloads
                // -----------------------------------------------------------------
                var filteredArray = new List<JsonElement>();
                var modified = false;

                foreach (var item in root.EnumerateArray())
                {
                    if (IsBlocklisted(item))
                    {
                        modified = true;
                    }
                    else
                    {
                        filteredArray.Add(item.Clone());
                    }
                }

                if (modified)
                {
                    return this.Ok(filteredArray);
                }
            }
        }
        catch (JsonException ex)
        {
            this.logger.LogWarning(ex, "Failed to parse JSON while evaluating blocklist filtering");
        }

        return null;
    }

    /// <summary>
    /// Holds cached CSRF credentials for communication with an upstream Seerr instance.
    /// </summary>
    private sealed class SeerrCsrfToken
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SeerrCsrfToken"/> class with active credentials.
        /// </summary>
        /// <param name="secret">The CSRF secret cookie value.</param>
        /// <param name="token">The CSRF verification token.</param>
        /// <param name="expiresAt">The timestamp after which the token should be refreshed.</param>
        public SeerrCsrfToken(string secret, string token, DateTime expiresAt)
        {
            this.Secret = secret;
            this.Token = token;
            this.ExpiresAt = expiresAt;
            this.IsEnabled = true;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SeerrCsrfToken"/> class indicating CSRF protection is disabled upstream.
        /// </summary>
        /// <param name="expiresAt">The timestamp after which upstream status may be re-checked.</param>
        public SeerrCsrfToken(DateTime expiresAt)
        {
            this.Secret = string.Empty;
            this.Token = string.Empty;
            this.ExpiresAt = expiresAt;
            this.IsEnabled = false;
        }

        /// <summary>
        /// Gets a value indicating whether CSRF protection is active on upstream.
        /// </summary>
        public bool IsEnabled { get; }

        /// <summary>
        /// Gets the secret value stored in the _csrf cookie.
        /// </summary>
        public string Secret { get; }

        /// <summary>
        /// Gets the verification token passed via the X-CSRF-Token or X-XSRF-TOKEN header.
        /// </summary>
        public string Token { get; }

        /// <summary>
        /// Gets the cache expiration timestamp in UTC.
        /// </summary>
        public DateTime ExpiresAt { get; }

        /// <summary>
        /// Gets a value indicating whether this cached token is expired.
        /// </summary>
        public bool IsExpired => DateTime.UtcNow >= this.ExpiresAt;
    }
}
