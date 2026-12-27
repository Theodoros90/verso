using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Ftps;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Printing;

/// <summary>
/// Printer connection use cases (ADR 0084): create, update, deactivate and activate. Every change is audited with changed field names, never a value or the
/// password, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class PrinterConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "PrinterConnection";

    public static class Actions
    {
        public const string Created = "PrinterConnectionCreated";
        public const string Updated = "PrinterConnectionUpdated";
        public const string SecretChanged = "PrinterConnectionSecretChanged";
        public const string PrintingChanged = "PrinterConnectionPrintingChanged";
        public const string Deactivated = "PrinterConnectionDeactivated";
        public const string Activated = "PrinterConnectionActivated";
    }

    public async Task<IReadOnlyList<PrinterConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct) =>
        (await db.PrinterConnections.AsNoTracking().Where(c => includeInactive || c.IsActive).OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();

    /// <summary>What a workflow author needs to pick a printer: active connections, by name, with what the printer offers. Never the host or the login.</summary>
    public async Task<IReadOnlyList<PrinterConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        (await db.PrinterConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name).Select(c => new { c.Key, c.Name, c.AllowPrinting, c.Capabilities }).ToListAsync(ct))
        .Select(c => new PrinterConnectionOptionDto(c.Key, c.Name, c.AllowPrinting, PrinterRules.Read(c.Capabilities))).ToList();

    public async Task<Result<PrinterConnectionDto>> CreateAsync(SavePrinterConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, creating: true, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.PrinterConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = PrinterConnection.Create(key, user.Id, now);
        connection.Update(f!.Name, f.Host, f.Port, f.Path, f.Thumbprint, f.AuthType, f.UserName, f.Timeout, user.Id, now);
        db.PrinterConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, authType = f.AuthType, certificatePinned = f.Thumbprint.Length > 0, hasPassword = !string.IsNullOrEmpty(request.Password) });
        ApplySwitchAndPassword(connection, request, now);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.PrinterConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<PrinterConnectionDto>> UpdateAsync(Guid id, SavePrinterConnectionRequest request, CancellationToken ct)
    {
        if (await db.PrinterConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        var errors = Validate(request, creating: false, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var now = clock.GetUtcNow();
        string[] changed = [.. new (string Name, bool Differs)[]
        {
            ("name", connection.Name != f!.Name),
            ("host", connection.Host != f.Host),
            ("port", connection.Port != f.Port),
            ("path", connection.Path != f.Path),
            ("certificateThumbprint", connection.CertificateThumbprint != f.Thumbprint),
            ("authType", connection.AuthType != f.AuthType),
            ("userName", connection.UserName != f.UserName),
            ("timeout", connection.TimeoutSeconds != f.Timeout),
        }.Where(c => c.Differs).Select(c => c.Name)];
        if (changed.Length > 0)
        {
            connection.Update(f.Name, f.Host, f.Port, f.Path, f.Thumbprint, f.AuthType, f.UserName, f.Timeout, user.Id, now);
            Audit(Actions.Updated, id, now, new { key = connection.Key, changed });
        }

        ApplySwitchAndPassword(connection, request, now);
        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<PrinterConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<PrinterConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<PrinterConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.PrinterConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        if (connection.IsActive != active) // repeating the same change writes nothing
        {
            var now = clock.GetUtcNow();
            connection.SetActive(active, user.Id, now);
            Audit(active ? Actions.Activated : Actions.Deactivated, id, now, new { key = connection.Key });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(connection);
    }

    private void ApplySwitchAndPassword(PrinterConnection connection, SavePrinterConnectionRequest request, DateTimeOffset now)
    {
        if (request.AllowPrinting is { } printing && printing != connection.AllowPrinting)
        {
            connection.SetAllowPrinting(printing, user.Id, now);
            Audit(Actions.PrintingChanged, connection.Id, now, new { key = connection.Key, allowPrinting = printing });
        }

        // A printer that needs no login keeps no password either.
        if ((request.ClearPassword == true || connection.AuthType == PrinterConnection.AuthNone) && connection.PasswordProtected is not null)
        {
            connection.SetPassword(null, user.Id, now);
            Audit(Actions.SecretChanged, connection.Id, now, new { key = connection.Key, password = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.Password) && connection.AuthType != PrinterConnection.AuthNone)
        {
            connection.SetPassword(secrets.Protect(request.Password, PrinterRules.PasswordContext(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, connection.Id, now, new { key = connection.Key, password = "set" });
        }
    }

    private sealed record Fields(string Name, string Host, int Port, string Path, string Thumbprint, string AuthType, string UserName, int Timeout);

    private Dictionary<string, string[]>? Validate(SavePrinterConnectionRequest r, bool creating, out Fields? fields)
    {
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (creating && !PrinterRules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var host = (r.Host ?? "").Trim();
        if (!PrinterRules.IsValidHost(host))
        {
            Fail("host", "Enter a host name such as printer.example.com: no port, path or ipp:// (they are their own fields).");
        }

        var port = r.Port is null or 0 ? PrinterRules.DefaultPort : r.Port.Value;
        if (port is < 1 or > 65535)
        {
            Fail("port", "The port must be 1–65535.");
        }

        var path = string.IsNullOrWhiteSpace(r.Path) ? PrinterRules.DefaultPath : r.Path.Trim();
        if (!PrinterRules.IsValidPath(path))
        {
            Fail("path", "Enter the printer's path, such as /ipp/print: it starts with / and has no spaces, '?', '#' or '..'.");
        }

        var thumbprint = FtpsRules.NormaliseThumbprint(r.CertificateThumbprint);
        if (thumbprint.Length > 0 && !FtpsRules.IsValidThumbprint(thumbprint))
        {
            Fail("certificateThumbprint", "Enter the certificate's SHA-256 thumbprint: 64 hex characters (colons and spaces are fine). Leave it empty to rely on the Worker's trusted certificate authorities.");
        }

        var authType = string.IsNullOrWhiteSpace(r.AuthType) ? PrinterConnection.AuthNone : r.AuthType.Trim();
        if (authType is not (PrinterConnection.AuthNone or PrinterConnection.AuthBasic))
        {
            Fail("authType", "The sign-in must be none or basic (a user name and password).");
        }

        var userName = authType == PrinterConnection.AuthBasic ? (r.UserName ?? "").Trim() : "";
        if (authType == PrinterConnection.AuthBasic && (userName.Length is 0 or > 100 || userName.Contains(':', StringComparison.Ordinal) || userName.Any(char.IsControl)))
        {
            Fail("userName", "A user name of 1–100 characters without ':' is required.");
        }

        var timeout = r.TimeoutSeconds ?? 20;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.Password))
        {
            if (r.Password.Length > PrinterRules.MaxPasswordLength || r.Password.Any(char.IsControl))
            {
                Fail("password", $"The password can be at most {PrinterRules.MaxPasswordLength} characters and has no control characters.");
            }
            else if (!secrets.IsConfigured)
            {
                Fail("password", "A password can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(name, host, port, path, thumbprint, authType, userName, timeout);
        return null;
    }

    private static PrinterConnectionDto ToDto(PrinterConnection c) => new(
        c.Id, c.Key, c.Name, c.Host, c.Port, c.Path, c.CertificateThumbprint, c.AuthType, c.UserName, c.TimeoutSeconds, c.IsActive,
        c.PasswordProtected is not null, c.AllowPrinting, PrinterRules.Read(c.Capabilities), c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("printer_connection.not_found", $"Printer connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("printer_connection.key_taken", $"A printer connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0084): records the request (audited) and queues the Worker. The API never contacts a printer itself.</summary>
public sealed class PrinterConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IPrinterConnectionTestJobs jobs)
{
    public const string EntityType = "PrinterConnectionTest";
    public const string RequestedAction = "PrinterConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<PrinterConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.PrinterConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("printer_connection.not_found", $"Printer connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("printer_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = PrinterConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.PrinterConnectionTests.Add(test);
        db.AuditEntries.Add(AuditEntry.Record(
            RequestedAction, EntityType, test.Id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { connection = connection.Key }), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);

        try
        {
            jobs.Enqueue(test.Id);
        }
        catch
        {
            test.Fail("print.test_not_queued", "The test could not be queued. Is the job storage reachable?", null, null, null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<PrinterConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.PrinterConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("printer_connection_test.not_found", $"Printer connection test {testId} was not found (tests are kept for 24 hours).");

    private static PrinterConnectionTestDto ToDto(PrinterConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message, t.PresentedThumbprint, t.CertificateTrusted, PrinterRules.Read(t.Capabilities), t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: asks the printer what it offers and keeps that on the connection for the designer. Nothing is printed. A printer that can't
/// be used is a failed test, not an error of the job.
/// </summary>
public sealed class PrinterConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, IPrinterClient client, PrinterConnectionOptions options, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.PrinterConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.PrinterConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            var (settings, code) = PrinterConnectionChecks.Settings(connection, options, secrets, requirePrinting: false);
            var result = code is null ? await client.ProbeAsync(settings!, ct) : new PrinterProbeResult(code, null, null, null);
            var capabilities = result.Capabilities is null ? null : PrinterRules.Write(result.Capabilities);
            if (result.Ok && capabilities!.Length <= PrinterConnection.MaxCapabilitiesLength)
            {
                test.Succeed(capabilities, result.PresentedThumbprint, result.CertificateTrusted, clock.GetUtcNow());

                // Only this column, and only while the connection still points at the printer that was asked: the Worker may change nothing else on it.
                await db.PrinterConnections
                    .Where(c => c.Id == connection!.Id && c.Host == connection.Host && c.Port == connection.Port && c.Path == connection.Path)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.Capabilities, capabilities), ct);
            }
            else
            {
                var failure = result.Code ?? "print.protocol_error";
                test.Fail(failure, PrintMessages.For(failure), result.Ok ? null : capabilities, result.PresentedThumbprint, result.CertificateTrusted, clock.GetUtcNow());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("print.test_failed", "The test could not be run.", null, null, null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - PrinterConnectionTests.RetentionPeriod;
        return db.PrinterConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>
/// Worker side of the Print document step and of following its job (ADR 0084): checks the connection, decrypts the password last, then calls the client.
/// Following a job already sent doesn't need the printing switch, so switching it off never leaves a run without an answer.
/// </summary>
public sealed class PrintDocumentService(IVersoDbContext db, ISecretProtector secrets, IPrinterClient client, PrinterConnectionOptions options) : IPrintDocuments
{
    public async Task<PrintResult> RunAsync(string connectionKey, PrintPlan plan, CancellationToken ct)
    {
        var (settings, code) = await SettingsAsync(connectionKey, requirePrinting: true, ct);
        return code is null ? await client.PrintAsync(settings!, plan, ct) : PrintResult.Known(code);
    }

    public async Task<PrintJobStatus> JobStatusAsync(string connectionKey, int jobId, CancellationToken ct)
    {
        var (settings, code) = await SettingsAsync(connectionKey, requirePrinting: false, ct);
        return code is null ? await client.JobStatusAsync(settings!, jobId, ct) : PrintJobStatus.Failed(code);
    }

    private async Task<(PrinterSettings? Settings, string? Code)> SettingsAsync(string key, bool requirePrinting, CancellationToken ct) =>
        PrinterConnectionChecks.Settings(await db.PrinterConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, ct), options, secrets, requirePrinting);
}
