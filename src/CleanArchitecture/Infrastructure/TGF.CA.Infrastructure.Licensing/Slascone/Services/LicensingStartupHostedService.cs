using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Slascone.Client;
using TGF.CA.Infrastructure.Licensing.Slascone.Contracts;
using TGF.CA.Infrastructure.Licensing.Slascone.Helpers;

namespace TGF.CA.Infrastructure.Licensing.Slascone.Services;

/// <summary>
/// Hosted service that manages the licensing startup process, including license activation, seat acquisition, and maintaining the license session through periodic heartbeats.
/// </summary>
/// <remarks>
/// <paramref name="activationGate"/> is an opt-in delayed activation: when supplied, no licensing work (device detection, activation, heartbeats)
/// starts before it completes. Default registrations pass no gate and keep the previous immediate activation.
/// </remarks>
internal sealed class LicensingStartupHostedService(
    ILicensingService licensingService,
    IOptions<SlasconeOptions> slasconeOptions,
    ILogger<LicensingStartupHostedService> logger,
    Func<CancellationToken, Task>? activationGate = null
) : BackgroundService {

    private const double RenewalThreshold = 0.8; // 80% of session duration

    /// <summary>
    /// Executes the licensing startup process. It first attempts to ensure activation and acquire a license seat. If successful, it enters a loop to keep the license session open by sending periodic heartbeats.
    /// </summary>
    /// <remarks>The <see cref="SlasconeLicensingHealthCheck"/> with the <seealso cref="LicensingGateMiddleware"/> ensure that only if <seealso cref="ILicensingService.ComplianceStatus"/> is compliant the api can be used. </remarks>
    protected override async Task ExecuteAsync(CancellationToken cancellationToken) {
        if (activationGate is not null) {
            try {
                await activationGate(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                return; // shutting down before activation was ever allowed
            }

            // A gate that ignored the token and opened late must not activate anything after shutdown began.
            if (cancellationToken.IsCancellationRequested) {
                return;
            }
        }

        logger.LogInformation("[LICENSE] Licensing startup service started. Beginning preflight seat acquisition...");
        await EnsureActivationAsync(cancellationToken);
        await EnsureFloatingLicenseSeatAsync(cancellationToken);
        logger.LogInformation("[LICENSE] Licensing startup service is stopping (KeepLicenseSessionOpenAsync loop ended).");
    }

    /// <summary>
    /// Cleans up the license session on application shutdown by attempting to close the session gracefully.
    /// </summary>
    /// <remarks>
    /// The owned execution is first cancelled and awaited within the shutdown budget (so no background renewal races the close), and the
    /// sanitized close policy below runs even if that wait or the close itself fails.
    /// </remarks>
    public override async Task StopAsync(CancellationToken cancellationToken) {
        try {
            await base.StopAsync(cancellationToken);
        }
        finally {
            await CloseSessionOnShutdownAsync(cancellationToken);
        }
    }

    private async Task CloseSessionOnShutdownAsync(CancellationToken cancellationToken) {
        try {
            await licensingService.CloseSessionAsync(cancellationToken);
        }
        catch (OperationCanceledException ex) {
            // Cancellation stays cancellation, but the original message/inner/Data never leave this boundary.
            throw new OperationCanceledException("Closing the license session was cancelled.", ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : cancellationToken);
        }
        catch (Exception ex) {
            // Secret-read, client-creation, parse and SDK failures escape CloseSessionAsync with raw provider text. The failed stop must stay
            // visible to the generic host, but only as a fixed exception carrying no original inner exception or Data.
            logger.LogError("[LICENSE] Closing the license session failed during shutdown. Exception type: {ExceptionType}", ex.GetType().Name);
            throw new InvalidOperationException("The license session could not be closed during shutdown.");
        }

        if (licensingService.LastOpenSessionAttemptStatus is LicenseSessionStatus.Closed) {
            logger.LogInformation("[LICENSE] Session closed successfully during shutdown.");
            return;
        }
        logger.LogError("[LICENSE] Failed to close session during shutdown, this seat will not be freed until the session expires or is manually released by the license server.");
    }

    #region Private Methods

    /// <summary>Ensures license activation and retries with exponential backoff until successful or cancellation.</summary>
    private async Task EnsureActivationAsync(CancellationToken cancellationToken) {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested) {
            try {
                logger.LogInformation("[LICENSE] Ensuring license activation, attempt {Attempt}", attempt + 1);
                await licensingService.AddHeartbeatAsync();

                if (licensingService.HeartbeatStatus == LicenseHeartbeatStatus.Success) {
                    logger.LogInformation("[LICENSE] Device already activated. Skipping activation.");
                    return;
                }

                await licensingService.ActivateLicenseAsync();
                if (licensingService.ActivationStatus == LicenseActivationStatus.Activated) {
                    logger.LogInformation("[LICENSE] Activation completed successfully.");
                    return;
                }

                logger.LogWarning("[LICENSE] Activation attempt {Attempt} failed. Retrying...", attempt + 1);
            }
            catch (Exception ex) {
                logger.LogWarning("[LICENSE] Activation attempt {Attempt} failed; retrying... Exception type: {ExceptionType}", attempt + 1, ex.GetType().Name);
            }

            await BackoffDelayAsync(attempt++, cancellationToken);
        }
    }

    /// <summary>Manages floating license sessions: sends periodic heartbeats, renews sessions before expiry,and attempts to reopen sessions when lost. </summary>
    private async Task EnsureFloatingLicenseSeatAsync(CancellationToken cancellationToken) {
        var attempt = 0;
        var renewalAttempt = 0;
        DateTimeOffset? renewalExpiration = null;
        // Start of the current validity window. Renewal timing is measured over [windowStart, valid until], and only the first
        // window of a session picked up as-is uses Session_created_date: the license server keeps that at the session's original
        // start across renewals, so timing every renewal from it would eventually put each target in the past and renew in a
        // tight loop.
        DateTimeOffset? windowStart = null;
        while (!cancellationToken.IsCancellationRequested) {
            try {
                await licensingService.AddHeartbeatAsync();

                if (cancellationToken.IsCancellationRequested) {
                    break; // Exit immediately if shutdown budget exhausted during heartbeat
                }

                if (licensingService.ActivationStatus is not LicenseActivationStatus.Activated) {
                    await EnsureActivationAsync(cancellationToken);
                    continue;
                }

                if (licensingService.HeartbeatStatus is not LicenseHeartbeatStatus.Success) {
                    await BackoffDelayAsync(attempt++, cancellationToken);
                    continue;
                }

                if (!IsLicenseValid()) {
                    logger.LogError("[LICENSE] License invalid. Retrying after backoff.");
                    await BackoffDelayAsync(attempt++, cancellationToken);
                    continue;
                }

                var session = licensingService.SessionInfo;
                if (session is null || !LicenseSessionValidity.IsValid(session, DateTimeOffset.UtcNow)) {
                    await TryOpenSessionAsync(cancellationToken);
                    renewalAttempt = 0;
                    renewalExpiration = null;
                    // Opened just now: its window starts now, whatever creation date the server reports for a reused session.
                    windowStart = IsSessionValid() ? DateTimeOffset.UtcNow : null;
                    // If reopen succeeded, don't apply backoff; otherwise apply it and retry
                    if (IsSessionValid()) {
                        attempt = 0;
                    } else {
                        await BackoffDelayAsync(attempt++, cancellationToken);
                    }
                    continue;
                }

                attempt = 0; // reset after success
                if (renewalExpiration is null || session.Session_valid_until > renewalExpiration) {
                    var observedAt = DateTimeOffset.UtcNow;
                    // A session this loop has not opened or renewed yet (e.g. one picked up after a restart) is timed from its
                    // own creation, so an old one is renewed right away; after that every new expiry starts a fresh window.
                    windowStart = windowStart is null && session.Session_created_date is { } createdAt && createdAt < observedAt ? createdAt : observedAt;
                    renewalExpiration = session.Session_valid_until;
                    renewalAttempt = 0;
                }

                var refreshInterval = TimeSpan.FromSeconds(slasconeOptions.Value.StartupOptions.LicenseRefreshIntervalSeconds);
                var nowBeforeDelay = DateTimeOffset.UtcNow;
                var (renewAt, delay) = renewalAttempt > 0
                    ? (nowBeforeDelay, TimeSpan.Zero)
                    : CalculateRenewalTiming(session, windowStart ?? nowBeforeDelay, nowBeforeDelay, refreshInterval);

                await DelaySafe(delay, cancellationToken);

                if (DateTimeOffset.UtcNow >= renewAt) {
                    try {
                        await RenewSessionAsync();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) {
                        logger.LogWarning("[LICENSE] Session renewal failed. Exception type: {ExceptionType}", ex.GetType().Name);
                    }
                    var renewedSession = licensingService.SessionInfo;
                    var now = DateTimeOffset.UtcNow;
                    if (renewedSession is not null && LicenseSessionValidity.IsValid(renewedSession, now)) {
                        if (renewedSession.Session_valid_until > renewalExpiration) {
                            // A renewal that moved the expiry forward succeeded: the next one is scheduled over the new window.
                            renewalExpiration = renewedSession.Session_valid_until;
                            renewalAttempt = 0;
                            windowStart = now;
                        } else {
                            renewalAttempt = await ApplyRenewalRetry(renewedSession, now, renewalAttempt, cancellationToken);
                        }
                        continue;
                    }

                    // Session invalid or renewal failed: apply retry backoff and loop will retry on next iteration
                    renewalAttempt = await ApplyRenewalRetry(session, now, renewalAttempt, cancellationToken);
                    continue;
                }
            }
            catch (TaskCanceledException) {
                break; // shutting down gracefully
            }
            catch (Exception ex) {
                logger.LogWarning("[LICENSE] Error in session loop; retrying after backoff. Exception type: {ExceptionType}", ex.GetType().Name);
                await BackoffDelayAsync(attempt++, cancellationToken);
            }
        }
    }



    /// <summary>Checks if the license is currently valid.</summary>
    private bool IsLicenseValid() => licensingService.LicenseInfo?.Is_license_valid == true;
    /// <summary>Checks if the session is currently valid.</summary>
    private bool IsSessionValid() => LicenseSessionValidity.IsValid(licensingService.SessionInfo, DateTimeOffset.UtcNow);

    private static TimeSpan Backoff(int attempt, int initialSeconds, int maxSecconds) {
        var BackoffSeconds = Math.Min(maxSecconds, Math.Max(1, Math.Pow(2, attempt) * Math.Max(1, initialSeconds)));
        return TimeSpan.FromSeconds(BackoffSeconds);
    }

    internal static TimeSpan CalculateRenewalRetryDelay(SessionStatusDto session, DateTimeOffset now, int attempt, StartupOptions options) {
        var remaining = (session.Session_valid_until ?? now) - now;
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        var backoff = Backoff(attempt, options.InitialBackoffSeconds, options.MaxBackoffSeconds);
        return backoff < remaining ? backoff : remaining;
    }

    private async Task<int> ApplyRenewalRetry(SessionStatusDto session, DateTimeOffset now, int renewalAttempt, CancellationToken cancellationToken) {
        var retryDelay = CalculateRenewalRetryDelay(session, now, renewalAttempt, slasconeOptions.Value.StartupOptions);
        renewalAttempt = Math.Min(renewalAttempt + 1, 31);
        logger.LogWarning("[LICENSE] Session renewal is still due. Retrying after {Delay}.", retryDelay);
        await DelaySafe(retryDelay, cancellationToken);
        return renewalAttempt;
    }

    private async Task BackoffDelayAsync(int attempt, CancellationToken cancellationToken) {
        var delay = Backoff(attempt, slasconeOptions.Value.StartupOptions.InitialBackoffSeconds,
                                   slasconeOptions.Value.StartupOptions.MaxBackoffSeconds);
        logger.LogInformation("[LICENSE] Waiting {Delay} before retrying...", delay);
        await DelaySafe(delay, cancellationToken);
    }

    /// <summary>Attempts to open a session if none is valid.</summary>
    private async Task TryOpenSessionAsync(CancellationToken cancellationToken) {
        logger.LogWarning("[LICENSE] Session invalid. Attempting to open...");
        await licensingService.OpenSessionAsync();

        if (IsSessionValid()) {
            logger.LogInformation("[LICENSE] Session opened. Valid until {ValidUntil}.",
                licensingService.SessionInfo?.Session_valid_until);
        } else {
            logger.LogWarning("[LICENSE] Failed to open session. Will retry with backoff.");
            await DelaySafe(Backoff(0, slasconeOptions.Value.StartupOptions.InitialBackoffSeconds,
                                       slasconeOptions.Value.StartupOptions.MaxBackoffSeconds), cancellationToken);
        }
    }

    /// <summary>
    /// Renews at <see cref="RenewalThreshold"/> of the validity window [<paramref name="windowStart"/>, valid until] and never waits longer
    /// than <paramref name="refreshInterval"/>. After the first window the start is when the current expiry was learned, not the
    /// session's creation date.
    /// </summary>
    internal static (DateTimeOffset renewAt, TimeSpan delay) CalculateRenewalTiming(SessionStatusDto session, DateTimeOffset windowStart, DateTimeOffset now, TimeSpan refreshInterval) {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(refreshInterval, TimeSpan.Zero);

        var validUntil = session.Session_valid_until ?? now;
        var window = validUntil - windowStart;
        var renewAt = windowStart + TimeSpan.FromTicks((long)(window.Ticks * RenewalThreshold));
        var delay = renewAt - now;
        return (renewAt, delay < TimeSpan.Zero ? TimeSpan.Zero : delay < refreshInterval ? delay : refreshInterval);
    }

    /// <summary>Renews the session by calling OpenSessionAsync again.</summary>
    private async Task RenewSessionAsync() {
        logger.LogInformation("[LICENSE] Renewing session before expiry...");
        await licensingService.OpenSessionAsync();

        if (IsSessionValid() && licensingService.LastOpenSessionAttemptStatus == LicenseSessionStatus.Opened) {
            logger.LogInformation("[LICENSE] Session renewed. New valid until {ValidUntil}.",
                licensingService.SessionInfo?.Session_valid_until);
        } else {
            logger.LogError("[LICENSE] Renewal failed. Seat may be lost.");
        }
    }

    /// <summary>Safe delay wrapper to handle cancellation gracefully.</summary>
    private static async Task DelaySafe(TimeSpan delay, CancellationToken cancellationToken) {
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        await Task.Delay(delay, cancellationToken);
    }

    #endregion

}
