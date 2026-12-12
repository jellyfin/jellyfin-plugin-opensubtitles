using System;
using System.Net;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler.Models;
using Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler.Models.Responses;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OpenSubtitles.OpenSubtitlesHandler;

/// <summary>
/// Owns the OpenSubtitles login: logs in once, reuses the token until it expires, re-logs in at most once when a
/// token is rejected and stops logging in when the credentials are invalid or after a failed attempt (with backoff).
/// </summary>
public sealed class OpenSubtitlesAuthenticator : IDisposable
{
    /// <summary>
    /// Tokens are valid for 24h, renew a bit before the token actually expires.
    /// </summary>
    private static readonly TimeSpan _renewalMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Used when the expiration can't be read from the token, or looks wrong (e.g. due to clock skew).
    /// </summary>
    private static readonly TimeSpan _fallbackLifetime = TimeSpan.FromHours(23);

    private static readonly TimeSpan _minLoginBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _maxLoginBackoff = TimeSpan.FromHours(1);

    private readonly ILogger<OpenSubtitlesAuthenticator> _logger;

    // Only one login may be in flight at any time, concurrent callers wait for and reuse its result
    private readonly SemaphoreSlim _loginLock = new (1, 1);

    private LoginInfo? _login;
    private DateTime _renewAt = DateTime.MinValue;
    private DateTime _nextAttempt = DateTime.MinValue;
    private int _failures;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSubtitlesAuthenticator"/> class.
    /// </summary>
    /// <param name="logger">Instance of the <see cref="ILogger{OpenSubtitlesAuthenticator}"/> interface.</param>
    public OpenSubtitlesAuthenticator(ILogger<OpenSubtitlesAuthenticator> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Gets the current login, if logged in.
    /// </summary>
    public LoginInfo? CurrentLogin => Volatile.Read(ref _login);

    /// <summary>
    /// Returns the cached login, logging in if there is no valid token.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The login, or <c>null</c> if logging in is currently not possible (invalid credentials, backing off after a failure).</returns>
    /// <exception cref="AuthenticationException">No credentials are configured.</exception>
    public async Task<LoginInfo?> GetLoginAsync(CancellationToken cancellationToken)
    {
        if (TryGetValidLogin() is { } login)
        {
            return login;
        }

        var configuration = OpenSubtitlesPlugin.Instance?.Configuration;
        if (configuration is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(configuration.Username) || string.IsNullOrWhiteSpace(configuration.Password))
        {
            throw new AuthenticationException("Account username and/or password are not set up");
        }

        if (configuration.CredentialsInvalid)
        {
            _logger.LogDebug("Skipping login due to credentials being invalid, update them in the plugin settings");
            return null;
        }

        await _loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may have logged in while we were waiting
            if (TryGetValidLogin() is { } fresh)
            {
                return fresh;
            }

            if (DateTime.UtcNow < _nextAttempt)
            {
                _logger.LogDebug("Skipping login, previous attempt failed, next attempt after {NextAttempt}", _nextAttempt);
                return null;
            }

            var response = await OpenSubtitlesApi.LogInAsync(configuration.Username, configuration.Password, cancellationToken).ConfigureAwait(false);
            if (!response.Ok || string.IsNullOrWhiteSpace(response.Data?.Token))
            {
                OnLoginFailed(response, configuration.Username);
                return null;
            }

            login = response.Data;
            await LoadUserInfo(login, cancellationToken).ConfigureAwait(false);

            var now = DateTime.UtcNow;
            var expiration = login.ExpirationDate;
            _renewAt = expiration - _renewalMargin > now + _renewalMargin ? expiration - _renewalMargin : now + _fallbackLifetime;
            _failures = 0;
            _nextAttempt = DateTime.MinValue;
            Volatile.Write(ref _login, login);

            _logger.LogDebug("Logged in, download limit reset at {ResetTime}, token renewal at {RenewAt}", login.User?.ResetTime, _renewAt);
            return login;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    /// <summary>
    /// Sends an authenticated request. If the token is rejected (401) it logs in again once and retries;
    /// if the new token is rejected too, the credentials are marked invalid until they're changed.
    /// </summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="send">Sends the request with the given login.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The login used and its response.</returns>
    /// <exception cref="AuthenticationException">Logging in is not possible or the login was rejected.</exception>
    public async Task<(LoginInfo Login, ApiResponse<T> Response)> SendAuthenticatedAsync<T>(
        Func<LoginInfo, Task<ApiResponse<T>>> send,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(send);

        var login = await GetLoginAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new AuthenticationException("Unable to login to OpenSubtitles");

        var response = await send(login).ConfigureAwait(false);
        if (response.Code != HttpStatusCode.Unauthorized)
        {
            return (login, response);
        }

        _logger.LogInformation("OpenSubtitles rejected the login token, logging in again");
        Interlocked.CompareExchange(ref _login, null, login); // unless another caller already replaced it

        login = await GetLoginAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new AuthenticationException("Unable to login to OpenSubtitles");

        response = await send(login).ConfigureAwait(false);
        if (response.Code == HttpStatusCode.Unauthorized)
        {
            MarkCredentialsInvalid(response.Code, response.Body);
            throw new AuthenticationException("OpenSubtitles rejected the login, please check the credentials in the plugin settings");
        }

        return (login, response);
    }

    /// <summary>
    /// Refreshes the user info (remaining downloads, reset time) of the current login.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task RefreshUserInfoAsync(CancellationToken cancellationToken)
    {
        if (CurrentLogin is { } login)
        {
            await LoadUserInfo(login, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Forgets the login and any login backoff, e.g. after the credentials were changed.
    /// </summary>
    public void Reset()
    {
        Volatile.Write(ref _login, null);
        _failures = 0;
        _nextAttempt = DateTime.MinValue;
    }

    /// <inheritdoc />
    public void Dispose() => _loginLock.Dispose();

    private LoginInfo? TryGetValidLogin()
    {
        var login = CurrentLogin;
        return login is not null && DateTime.UtcNow < _renewAt ? login : null;
    }

    private void OnLoginFailed(ApiResponse<LoginInfo> response, string username)
    {
        // 400 = Using email, 401 = invalid credentials
        if (response.Code == HttpStatusCode.Unauthorized
            || (response.Code == HttpStatusCode.BadRequest && username.Contains('@', StringComparison.Ordinal)))
        {
            MarkCredentialsInvalid(response.Code, response.Body);
            return;
        }

        if (response.Code == HttpStatusCode.UpgradeRequired)
        {
            // Already logged, and no request will be sent anymore
            return;
        }

        _failures++;
        var backoff = TimeSpan.FromTicks(Math.Min(_minLoginBackoff.Ticks << Math.Min(_failures - 1, 10), _maxLoginBackoff.Ticks));
        _nextAttempt = DateTime.UtcNow + backoff;
        _logger.LogError("Login failed: {Code} - {Body}, retrying in {Backoff}", response.Code, response.Body, backoff);
    }

    private void MarkCredentialsInvalid(HttpStatusCode code, string body)
    {
        _logger.LogError("Login failed due to invalid credentials, invalidating them until they're updated in the plugin settings ({Code} - {Body})", code, body);
        Volatile.Write(ref _login, null);

        var plugin = OpenSubtitlesPlugin.Instance;
        if (plugin is not null && !plugin.Configuration.CredentialsInvalid)
        {
            plugin.Configuration.CredentialsInvalid = true;
            plugin.SaveConfiguration();
        }
    }

    private async Task LoadUserInfo(LoginInfo login, CancellationToken cancellationToken)
    {
        var response = await OpenSubtitlesApi.GetUserInfo(login, cancellationToken).ConfigureAwait(false);
        if (response.Ok)
        {
            login.User = response.Data?.Data;
        }
        else
        {
            // Not fatal: the token is still used, a rejected token is handled by SendAuthenticatedAsync
            _logger.LogDebug("Failed to get user info: {Code} - {Body}", response.Code, response.Body);
        }
    }
}
