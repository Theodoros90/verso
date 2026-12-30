using Verso.Application.Mail;

namespace Verso.Application.Connections;

/// <summary>
/// Worker side of the Fetch from API step: clamps the limits, re-checks the path and query, reads the saved connection (active, base host and, for OAuth,
/// token host allowed), decrypts the secret in memory only after those checks, and hands one GET to the sender. Failures are results with a code, never
/// exceptions (except cancellation); no message carries the address, a value, the answer or the secret.
/// </summary>
public sealed class ApiFetchService(IVersoDbContext db, ISecretProtector secrets, IApiFetchSender sender, ApiConnectionOptions options) : IApiFetch
{
    public const int MinResponseBytes = 1024;
    public const int MaxResponseBytesLimit = 256 * 1024;
    /// <summary>A list of ERP records (ADR 0096); each run's data still has its own limit.</summary>
    public const int MaxScheduledResponseBytes = 4 * 1024 * 1024;
    public const int MaxTimeoutSeconds = 60;
    public const int MaxQueryValues = 20;

    public async Task<ApiFetchResult> RunAsync(ApiFetchRequest request, CancellationToken ct)
    {
        // Defence in depth: whatever the caller asked for, 1 KB..256 KB and 1..60 seconds (out of range is clamped, not refused).
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, 1, MaxTimeoutSeconds));
        request = request with
        {
            MaxResponseBytes = Math.Clamp(request.MaxResponseBytes, MinResponseBytes, request.Scheduled ? MaxScheduledResponseBytes : MaxResponseBytesLimit),
            Timeout = timeout,
        };

        if (!IsValidPath(request.Path) || !IsValidQuery(request.Query))
        {
            return ApiFetchResult.Failure("api.bad_request", retryable: false);
        }

        // Active, stored addresses valid (the token endpoint receives the client id and secret), hosts allowed (shared with Extract fields, ADR 0027).
        var (connection, problem) = await ApiConnectionResolver.FindAsync(db, options, request.ConnectionKey, ct);
        if (connection is null)
        {
            return ApiFetchResult.Failure(problem!, retryable: false);
        }

        if (request.Scheduled && !connection.AllowReading)
        {
            return ApiFetchResult.Failure("api.reading_not_allowed", retryable: false);
        }

        if (connection.AuthType == ApiAuthTypes.ApiKeyQuery && request.Query.Any(p => string.Equals(p.Key, connection.AuthName, StringComparison.OrdinalIgnoreCase)))
        {
            return ApiFetchResult.Failure("api.bad_request", retryable: false); // a value must not stand in for (or beside) the connection's key
        }

        // Only now, with the host known to be allowed, is the secret decrypted (in memory only).
        var (settings, secretProblem) = ApiConnectionResolver.Settings(connection, secrets, timeout);
        if (settings is null)
        {
            return ApiFetchResult.Failure(secretProblem!, retryable: false);
        }

        try
        {
            return await sender.SendAsync(settings, request, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ApiFetchResult.Failure("api.timeout", retryable: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiFetchResult.Failure("api.unreachable", retryable: true); // a sender should not throw; if it does, say nothing about why
        }
    }

    /// <summary>
    /// The connection test's path rules (single leading "/", no spaces, control characters or backslash), plus: no "?" or "#" (the query goes in
    /// <see cref="ApiFetchRequest.Query"/>), and no "." or ".." segment, even percent-encoded (it would climb out of the connection's base path).
    /// </summary>
    internal static bool IsValidPath(string? path)
    {
        if (!ApiUrls.IsValidTestPath(path) || path!.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        return path.Split('/').All(segment => Uri.UnescapeDataString(segment) is not ("." or ".."));
    }

    private static bool IsValidQuery(IReadOnlyList<KeyValuePair<string, string>>? query) =>
        query is not null && query.Count <= MaxQueryValues && query.All(p => !string.IsNullOrEmpty(p.Key) && p.Value is not null);
}
