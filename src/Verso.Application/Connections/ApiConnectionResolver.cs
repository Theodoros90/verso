using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Connections;

namespace Verso.Application.Connections;

/// <summary>
/// What the Worker's API calls share before anything is sent (Fetch from API, ADR 0021; Extract fields, ADR 0027): the saved connection must exist and be
/// active, its stored addresses must pass the save rules (the token endpoint receives the client id and secret), and its hosts must be in
/// <c>ApiConnections:AllowedHosts</c> when that is set. Only then is the secret decrypted, in memory only. Failures are codes, never exceptions.
/// </summary>
internal static class ApiConnectionResolver
{
    public static async Task<(ApiConnection? Connection, string? Code)> FindAsync(IVersoDbContext db, ApiConnectionOptions options, string key, CancellationToken ct)
    {
        var connection = await db.ApiConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, ct);
        if (connection is null || !connection.IsActive)
        {
            return (null, "api.connection_unavailable");
        }

        // A stored address the save rules would refuse is never used, whatever AllowedHosts says.
        if (!ApiUrls.IsValidBaseUrl(connection.BaseUrl)
            || (ApiAuthTypes.UsesTokenEndpoint(connection.AuthType) && !ApiUrls.IsValidTokenUrl(connection.TokenUrl)))
        {
            return (null, "api.bad_request");
        }

        return HostsAllowed(options, connection) ? (connection, null) : (null, "api.host_not_allowed");
    }

    /// <summary>The settings for the sender, with the secret decrypted (only after <see cref="FindAsync"/> passed). Null with <c>api.secret_unreadable</c>.</summary>
    public static (ApiConnectionSettings? Settings, string? Code) Settings(ApiConnection connection, ISecretProtector secrets, TimeSpan timeout)
    {
        var secret = "";
        if (connection.SecretProtected is not null)
        {
            secret = secrets.Unprotect(connection.SecretProtected, ApiConnectionContexts.For(connection.Key)) ?? "";
            if (secret.Length == 0)
            {
                return (null, "api.secret_unreadable");
            }
        }

        return (new ApiConnectionSettings(connection.BaseUrl, connection.TestPath, connection.AuthType, connection.AuthName, secret, connection.TokenUrl, connection.Scope, timeout) { CertificateId = connection.CertificateId }, null);
    }

    private static bool HostsAllowed(ApiConnectionOptions options, ApiConnection connection)
    {
        if (options.AllowedHosts.Length == 0)
        {
            return true;
        }

        var hosts = new[] { ApiUrls.HostOf(connection.BaseUrl), ApiAuthTypes.UsesTokenEndpoint(connection.AuthType) ? ApiUrls.HostOf(connection.TokenUrl) : null };
        if (ApiAuthTypes.UsesTokenEndpoint(connection.AuthType) && hosts[1] is null)
        {
            return false; // OAuth without a valid token address: nothing to allow
        }

        return hosts.Where(h => h is not null).All(h => options.AllowedHosts.Contains(h!, StringComparer.OrdinalIgnoreCase));
    }
}
