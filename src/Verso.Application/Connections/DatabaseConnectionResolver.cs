using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;

namespace Verso.Application.Connections;

/// <summary>
/// Shared by the Query database and Write to database steps: finds a saved database connection by key, checks it is active and on an allowed server,
/// and decrypts its password in memory. With <c>requireWrites</c> a connection whose "Allow writes" is off is refused with <c>db.writes_not_allowed</c>
/// before its password is decrypted (and so before any connection is opened). Failures are codes, never exceptions (except cancellation).
/// </summary>
public sealed class DatabaseConnectionResolver(IVersoDbContext db, ISecretProtector secrets, DatabaseConnectionOptions options)
{
    public async Task<(DatabaseConnectionSettings? Settings, string? Code)> ResolveAsync(string key, bool requireWrites, CancellationToken ct) =>
        await ResolveAsync(key, requireWrites, requireProcedures: false, ct);

    /// <summary>
    /// As above; with <paramref name="requireProcedures"/> a connection whose "Allow stored procedures" is off is refused with <c>db.procedures_not_allowed</c>
    /// (ADR 0039), checked before writes and before the password is decrypted.
    /// </summary>
    public async Task<(DatabaseConnectionSettings? Settings, string? Code)> ResolveAsync(string key, bool requireWrites, bool requireProcedures, CancellationToken ct)
    {
        var connection = await db.DatabaseConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, ct);
        if (connection is null || !connection.IsActive)
        {
            return (null, "db.connection_unavailable");
        }

        if (options.AllowedServers.Length > 0 && !options.AllowedServers.Contains(DatabaseServers.HostOf(connection.Server), StringComparer.OrdinalIgnoreCase))
        {
            return (null, "db.server_not_allowed");
        }

        if (requireProcedures && !connection.AllowProcedures)
        {
            return (null, "db.procedures_not_allowed"); // before the password is decrypted
        }

        if (requireWrites && !connection.AllowWrites)
        {
            return (null, "db.writes_not_allowed"); // before the password is decrypted
        }

        var password = "";
        if (connection.PasswordProtected is not null)
        {
            password = secrets.Unprotect(connection.PasswordProtected, DatabaseConnectionContexts.For(connection.Key)) ?? "";
            if (password.Length == 0)
            {
                return (null, "db.password_unreadable");
            }
        }

        var settings = new DatabaseConnectionSettings(
            connection.Provider, connection.Server, connection.Port, connection.Database, connection.UserName, password, connection.Encrypt, connection.TrustServerCertificate,
            TimeSpan.FromSeconds(connection.TimeoutSeconds));
        return (settings, null);
    }
}
